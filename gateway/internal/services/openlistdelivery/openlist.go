// Package openlistdelivery exchanges registered content hashes for short-lived
// Tianyi links. OpenList owns provider credentials and session renewal.
package openlistdelivery

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"io"
	"log"
	"math"
	"net"
	"net/http"
	"net/url"
	"os"
	"path"
	"regexp"
	"strconv"
	"strings"
	"sync"
	"time"
)

const CapabilityHeader = "X-DNF90-Cloud-Transport"
const Capability = CapabilityV2

type Config struct {
	AllowedDownloadHosts []string `json:"allowed_download_hosts,omitempty"`
	Endpoint             string   `json:"endpoint"`
	TokenFile            string   `json:"token_file"`
	ArtifactsFile        string   `json:"artifacts_file"`
}
type Artifact struct {
	Path string `json:"path"`
	Size int64  `json:"size"`
}
type cached struct {
	url        string
	until      time.Time
	resolvedAt time.Time
}
type inflight struct {
	done chan struct{}
	url  string
	err  error
}
type Resolver struct {
	cfg       Config
	token     string
	artifacts map[string]Artifact
	client    *http.Client
	mu        sync.Mutex
	cache     map[string]cached
	slots     chan struct{}
	flights   map[string]*inflight
	failUntil map[string]time.Time
	baseCtx   context.Context
	now       func() time.Time
}

var unavailable = errors.New("cloud delivery unavailable")
var hashPattern = regexp.MustCompile(`^[a-f0-9]{64}$`)

func readFile(name string, limit int64) ([]byte, error) {
	f, e := os.Open(name)
	if e != nil {
		return nil, unavailable
	}
	defer f.Close()
	info, e := f.Stat()
	if e != nil || !info.Mode().IsRegular() || info.Size() > limit {
		return nil, unavailable
	}
	b, e := io.ReadAll(io.LimitReader(f, limit+1))
	if e != nil || int64(len(b)) > limit {
		return nil, unavailable
	}
	return b, nil
}
func New(c Config) (*Resolver, error) {
	patterns, err := ValidateHostPatterns(c.AllowedDownloadHosts)
	if err != nil {
		return nil, err
	}
	c.AllowedDownloadHosts = patterns
	u, e := url.Parse(c.Endpoint)
	if e != nil || u.Scheme != "http" || u.User != nil || u.RawQuery != "" || u.Fragment != "" || u.Path != "" || net.ParseIP(u.Hostname()) == nil || !net.ParseIP(u.Hostname()).IsLoopback() {
		return nil, unavailable
	}
	token, e := readFile(c.TokenFile, 16384)
	if e != nil {
		return nil, e
	}
	t := strings.TrimSpace(string(token))
	if t == "" || strings.ContainsAny(t, "\r\n") {
		return nil, unavailable
	}
	b, e := readFile(c.ArtifactsFile, 4<<20)
	if e != nil {
		return nil, e
	}
	r := &Resolver{cfg: c, token: t, cache: map[string]cached{}, flights: map[string]*inflight{}, failUntil: map[string]time.Time{}, baseCtx: context.Background(), now: time.Now, slots: make(chan struct{}, 8), client: &http.Client{Timeout: 8 * time.Second, Transport: &http.Transport{Proxy: nil, MaxIdleConnsPerHost: 8}, CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}}
	if json.Unmarshal(b, &r.artifacts) != nil || len(r.artifacts) == 0 || len(r.artifacts) > 2000 {
		return nil, unavailable
	}
	for h, a := range r.artifacts {
		if !hashPattern.MatchString(h) || a.Size <= 0 || a.Size > 8<<30 || !strings.HasPrefix(a.Path, "/") || path.Clean(a.Path) != a.Path || strings.ContainsAny(a.Path, "\x00\r\n\\") || !strings.HasPrefix(path.Base(a.Path), h+".") {
			return nil, unavailable
		}
	}
	return r, nil
}
func provider(raw, token string, extra ...string) bool {
	for _, ch := range raw {
		if ch <= 32 {
			return false
		}
	}
	u, e := url.Parse(raw)
	if e != nil || u.Scheme != "https" || u.User != nil || u.Fragment != "" || (u.Port() != "" && u.Port() != "443") || (u.Host != u.Hostname() && u.Host != u.Hostname()+":443") || strings.Contains(raw, "#") || !(IsTianyiV2BuiltinHost(u.Hostname()) || MatchHostPatterns(u.Hostname(), extra)) || (token != "" && strings.Contains(raw, token)) {
		return false
	}
	for k := range u.Query() {
		switch strings.ToLower(k) {
		case "access_token", "refreshtoken", "refresh_token", "accesstoken", "sessionkey", "sessionsecret":
			return false
		}
	}
	return true
}
func (r *Resolver) fetchOnce(ctx context.Context, a Artifact, size int64) (string, bool, error) {
	ctx, cancel := context.WithTimeout(ctx, 5*time.Second)
	defer cancel()
	select {
	case r.slots <- struct{}{}:
		defer func() { <-r.slots }()
	case <-ctx.Done():
		return "", true, unavailable
	}
	b, _ := json.Marshal(map[string]any{"path": a.Path, "password": ""})
	req, e := http.NewRequestWithContext(ctx, "POST", r.cfg.Endpoint+"/api/fs/get", bytes.NewReader(b))
	if e != nil {
		return "", true, unavailable
	}
	req.Header.Set("Authorization", r.token)
	req.Header.Set("Content-Type", "application/json")
	resp, e := r.client.Do(req)
	if e != nil {
		return "", true, unavailable
	}
	defer resp.Body.Close()
	if resp.StatusCode != 200 {
		return "", resp.StatusCode >= 500, unavailable
	}
	raw, e := io.ReadAll(io.LimitReader(resp.Body, (1<<20)+1))
	if e != nil || len(raw) > 1<<20 {
		return "", true, unavailable
	}
	var v struct {
		Code int `json:"code"`
		Data struct {
			Size  int64  `json:"size"`
			Name  string `json:"name"`
			URL   string `json:"raw_url"`
			IsDir bool   `json:"is_dir"`
		} `json:"data"`
	}
	if json.Unmarshal(raw, &v) != nil || v.Code != 200 || v.Data.IsDir || v.Data.Size != size || v.Data.Name != path.Base(a.Path) || !provider(v.Data.URL, r.token, r.cfg.AllowedDownloadHosts...) {
		return "", false, unavailable
	}
	return v.Data.URL, false, nil
}

func (r *Resolver) Resolve(ctx context.Context, hash string, size int64, fresh bool) (string, error) {
	if err := ctx.Err(); err != nil {
		return "", err
	}
	r.mu.Lock()
	a, ok := r.artifacts[hash]
	if !ok || a.Size != size {
		r.mu.Unlock()
		return "", unavailable
	}
	now := r.now()
	if c, ok := r.cache[hash]; ok && now.Before(c.until) && (!fresh || now.Before(c.resolvedAt.Add(5*time.Second))) {
		r.mu.Unlock()
		return c.url, nil
	}
	call := r.flights[hash]
	if call == nil {
		if now.Before(r.failUntil[hash]) {
			r.mu.Unlock()
			return "", unavailable
		}
		call = &inflight{done: make(chan struct{})}
		r.flights[hash] = call
		go r.runFlight(hash, a, size, call)
	}
	r.mu.Unlock()
	select {
	case <-ctx.Done():
		return "", ctx.Err()
	case <-call.done:
		return call.url, call.err
	}
}
func (r *Resolver) runFlight(hash string, a Artifact, size int64, call *inflight) {
	ctx, cancel := context.WithTimeout(r.baseCtx, 10*time.Second)
	defer cancel()
	link, retryable, err := r.fetchOnce(ctx, a, size)
	if err != nil && retryable && ctx.Err() == nil {
		link, _, err = r.fetchOnce(ctx, a, size)
	}
	if err != nil {
		reason := "upstream"
		if ctx.Err() != nil {
			reason = "timeout"
		}
		log.Printf("cloud-link-failed provider=openlist hash_prefix=%s reason=%s", hash[:12], reason)
	}
	r.mu.Lock()
	defer r.mu.Unlock()
	now := r.now()
	if err == nil {
		r.cache[hash] = cached{link, now.Add(60 * time.Second), now}
		delete(r.failUntil, hash)
	} else {
		r.failUntil[hash] = now.Add(3 * time.Second)
	}
	call.url, call.err = link, err
	delete(r.flights, hash)
	close(call.done)
}
func (r *Resolver) RetryAfter(hash string) int {
	r.mu.Lock()
	defer r.mu.Unlock()
	if until, ok := r.failUntil[hash]; ok {
		return max(1, int(math.Ceil(until.Sub(r.now()).Seconds())))
	}
	return 3
}

type RedirectResult int

const (
	Unavailable RedirectResult = iota
	Redirected
	HostIncompatibleForV1
)

// TryRedirect resolves only a single negotiated protocol. Incompatible legacy
// hosts return without Location or body, so only the bundle handler can bridge.
func (r *Resolver) TryRedirect(w http.ResponseWriter, req *http.Request, hash string, size int64, published []string) (RedirectResult, string) {
	w.Header().Add("Vary", CapabilityHeader)
	w.Header().Add("Vary", "X-DNF90-Refresh-Link")
	w.Header().Set("Cache-Control", "private, no-store")
	capability := ParseCapability(req.Header)
	if r == nil || req.Method != http.MethodGet || capability == "" {
		return Unavailable, ""
	}
	link, err := r.Resolve(req.Context(), hash, size, req.Header.Get("X-DNF90-Refresh-Link") == "1")
	if err != nil {
		return Unavailable, ""
	}
	u, err := url.Parse(link)
	if err != nil {
		return Unavailable, ""
	}
	host := u.Hostname()
	if capability == CapabilityV1 && !IsTianyiV1Host(host) {
		return HostIncompatibleForV1, host
	}
	if !IsTianyiV2BuiltinHost(host) && !MatchHostPatterns(host, published) {
		return Unavailable, ""
	}
	w.Header().Set("Location", link)
	w.WriteHeader(http.StatusTemporaryRedirect)
	return Redirected, host
}

// Non-bundle callers never serve origin bytes for any negotiation failure.
func (r *Resolver) Redirect(w http.ResponseWriter, req *http.Request, hash string, size int64) bool {
	if r == nil || req.Method != http.MethodGet {
		return false
	}
	result, _ := r.TryRedirect(w, req, hash, size, nil)
	if result != Redirected {
		w.Header().Set("Retry-After", strconv.Itoa(r.RetryAfter(hash)))
		http.Error(w, "cloud delivery unavailable", http.StatusServiceUnavailable)
	}
	return true
}
