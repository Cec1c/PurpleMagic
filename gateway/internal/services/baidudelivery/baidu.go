// Package baidudelivery resolves only operator-registered immutable artifacts.
// OAuth stays on the gateway; clients receive a short-lived provider URL.
package baidudelivery

import (
	"context"
	"encoding/json"
	"errors"
	"io"
	"log"
	"math"
	"net/http"
	"net/url"
	"os"
	"path/filepath"
	"regexp"
	"strconv"
	"strings"
	"sync"
	"time"
)

const CapabilityHeader = "X-DNF90-Bundle-Transport"
const Capability = "baidu-v1"

type Config struct {
	CredentialsFile string `json:"credentials_file"`
	ArtifactsFile   string `json:"artifacts_file"`
}
type Artifact struct {
	FSID int64  `json:"fs_id"`
	Path string `json:"path"`
	Size int64  `json:"size"`
}
type credentials struct{ AccessToken, RefreshToken string }
type cached struct {
	URL        string
	Until      time.Time
	ResolvedAt time.Time
}
type inflight struct {
	done chan struct{}
	url  string
	err  error
}
type Resolver struct {
	mu          sync.Mutex
	cfg         Config
	credentials credentials
	artifacts   map[string]Artifact
	cache       map[string]cached
	client      *http.Client
	now         func() time.Time
	refreshMu   sync.Mutex
	credGen     uint64
	flights     map[string]*inflight
	failUntil   map[string]time.Time
	baseCtx     context.Context
	slots       chan struct{}
}

var hashPattern = regexp.MustCompile(`^[a-f0-9]{64}$`)
var unavailable = errors.New("Baidu delivery unavailable")

func readPrivate(name string, value any) error {
	info, err := os.Lstat(name)
	if err != nil || !info.Mode().IsRegular() || info.Size() > 4<<20 {
		return unavailable
	}
	b, err := os.ReadFile(name)
	if err != nil || json.Unmarshal(b, value) != nil {
		return unavailable
	}
	return nil
}

func New(cfg Config) (*Resolver, error) {
	r := &Resolver{cfg: cfg, artifacts: map[string]Artifact{}, cache: map[string]cached{}, now: time.Now, flights: map[string]*inflight{}, failUntil: map[string]time.Time{}, baseCtx: context.Background(), slots: make(chan struct{}, 8),
		client: &http.Client{Timeout: 20 * time.Second, Transport: &http.Transport{Proxy: nil, MaxIdleConnsPerHost: 4}, CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}}
	if readPrivate(cfg.CredentialsFile, &r.credentials) != nil || r.credentials.AccessToken == "" || r.credentials.RefreshToken == "" || readPrivate(cfg.ArtifactsFile, &r.artifacts) != nil || len(r.artifacts) == 0 || len(r.artifacts) > 2000 {
		return nil, unavailable
	}
	for hash, a := range r.artifacts {
		if !hashPattern.MatchString(hash) || a.FSID <= 0 || a.Size <= 0 || a.Size > 8<<30 || !strings.HasPrefix(a.Path, "/") || strings.ContainsAny(a.Path, "\x00\r\n") {
			return nil, unavailable
		}
	}
	return r, nil
}

func provider(raw string) bool {
	u, err := url.Parse(raw)
	if err != nil || u.Scheme != "https" || u.User != nil || u.Fragment != "" || (u.Port() != "" && u.Port() != "443") {
		return false
	}
	h := strings.ToLower(u.Hostname())
	return h == "pan.baidu.com" || h == "d.pcs.baidu.com" || h == "baidupcs.com" || strings.HasSuffix(h, ".baidupcs.com")
}

func (r *Resolver) request(ctx context.Context, method, raw string) (*http.Response, error) {
	req, err := http.NewRequestWithContext(ctx, method, raw, nil)
	if err != nil {
		return nil, unavailable
	}
	req.Header.Set("User-Agent", "pan.baidu.com")
	resp, err := r.client.Do(req)
	if err != nil {
		return nil, unavailable
	}
	return resp, nil
}
func decode(resp *http.Response, value any) error {
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		return unavailable
	}
	b, err := io.ReadAll(io.LimitReader(resp.Body, (1<<20)+1))
	if err != nil || len(b) > 1<<20 || json.Unmarshal(b, value) != nil {
		return unavailable
	}
	return nil
}

// Has checks the registered immutable identity without resolving a provider URL.
func (r *Resolver) Has(sha256Hex string, expectedSize int64) bool {
	r.mu.Lock()
	defer r.mu.Unlock()
	a, ok := r.artifacts[sha256Hex]
	return ok && a.Size == expectedSize
}

// Cache access never holds a lock across provider I/O or credential persistence.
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
	if c, ok := r.cache[hash]; ok && now.Before(c.Until) && (!fresh || now.Before(c.ResolvedAt.Add(5*time.Second))) {
		r.mu.Unlock()
		return c.URL, nil
	}
	call := r.flights[hash]
	if call == nil {
		if now.Before(r.failUntil[hash]) {
			r.mu.Unlock()
			return "", unavailable
		}
		call = &inflight{done: make(chan struct{})}
		r.flights[hash] = call
		go r.runFlight(hash, a, call)
	}
	r.mu.Unlock()
	select {
	case <-ctx.Done():
		return "", ctx.Err()
	case <-call.done:
		return call.url, call.err
	}
}
func (r *Resolver) runFlight(hash string, a Artifact, call *inflight) {
	ctx, cancel := context.WithTimeout(r.baseCtx, 25*time.Second)
	defer cancel()
	var link string
	var err error
	select {
	case r.slots <- struct{}{}:
		link, err = r.resolve(ctx, a)
		<-r.slots
	case <-ctx.Done():
		err = unavailable
	}
	if err != nil {
		reason := "upstream"
		if ctx.Err() != nil {
			reason = "timeout"
		}
		log.Printf("cloud-link-failed provider=baidu hash_prefix=%s reason=%s", hash[:12], reason)
	}
	r.mu.Lock()
	defer r.mu.Unlock()
	now := r.now()
	if err == nil {
		r.cache[hash] = cached{link, now.Add(10 * time.Minute), now}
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
func (r *Resolver) credentialSnapshot() (credentials, uint64) {
	r.mu.Lock()
	defer r.mu.Unlock()
	return r.credentials, r.credGen
}

func (r *Resolver) resolve(ctx context.Context, a Artifact) (string, error) {
	creds, generation := r.credentialSnapshot()
	var data struct {
		Errno     int `json:"errno"`
		ErrorCode int `json:"error_code"`
		List      []struct {
			FSID  int64  `json:"fs_id"`
			Size  int64  `json:"size"`
			Path  string `json:"path"`
			Dlink string `json:"dlink"`
		} `json:"list"`
	}
	for attempt := 0; attempt < 2; attempt++ {
		data.Errno, data.ErrorCode, data.List = 0, 0, nil
		q := url.Values{"method": {"filemetas"}, "fsids": {"[" + strconv.FormatInt(a.FSID, 10) + "]"}, "dlink": {"1"}, "access_token": {creds.AccessToken}}
		resp, err := r.request(ctx, "GET", "https://pan.baidu.com/rest/2.0/xpan/multimedia?"+q.Encode())
		if err != nil || decode(resp, &data) != nil {
			return "", unavailable
		}
		code := data.Errno
		if code == 0 {
			code = data.ErrorCode
		}
		if code == 0 {
			break
		}
		if attempt != 0 || (code != 110 && code != 111) || r.refresh(ctx, generation) != nil {
			return "", unavailable
		}
		creds, generation = r.credentialSnapshot()
	}
	if len(data.List) != 1 {
		return "", unavailable
	}
	f := data.List[0]
	if f.FSID != a.FSID || f.Size != a.Size || f.Path != a.Path || !provider(f.Dlink) {
		return "", unavailable
	}
	u, _ := url.Parse(f.Dlink)
	q := u.Query()
	q.Set("access_token", creds.AccessToken)
	u.RawQuery = q.Encode()
	resp, err := r.request(ctx, "HEAD", u.String())
	if err != nil {
		return "", unavailable
	}
	defer resp.Body.Close()
	link := resp.Header.Get("Location")
	if (resp.StatusCode != 301 && resp.StatusCode != 302 && resp.StatusCode != 303 && resp.StatusCode != 307 && resp.StatusCode != 308) || !provider(link) || strings.Contains(link, creds.AccessToken) || strings.Contains(link, creds.RefreshToken) {
		return "", unavailable
	}
	u, _ = url.Parse(link)
	for key := range u.Query() {
		if strings.EqualFold(key, "access_token") || strings.EqualFold(key, "refresh_token") {
			return "", unavailable
		}
	}
	return link, nil
}

func (r *Resolver) refresh(ctx context.Context, failedGeneration uint64) error {
	r.refreshMu.Lock()
	defer r.refreshMu.Unlock()
	creds, generation := r.credentialSnapshot()
	if generation > failedGeneration {
		return nil
	}
	if ctx.Err() != nil {
		return unavailable
	}
	q := url.Values{"refresh_ui": {creds.RefreshToken}, "server_use": {"true"}, "driver_txt": {"baiduyun_go"}}
	resp, err := r.request(ctx, "GET", "https://api.oplist.org/baiduyun/renewapi?"+q.Encode())
	if err != nil {
		return unavailable
	}
	var data struct {
		Access  string `json:"access_token"`
		Refresh string `json:"refresh_token"`
	}
	if decode(resp, &data) != nil || data.Access == "" || data.Refresh == "" {
		return unavailable
	}
	next := credentials{data.Access, data.Refresh}
	raw, _ := json.Marshal(next)
	f, err := os.CreateTemp(filepath.Dir(r.cfg.CredentialsFile), ".baidu-credentials-")
	if err != nil {
		return unavailable
	}
	name := f.Name()
	defer os.Remove(name)
	if _, err = f.Write(raw); err == nil {
		err = f.Sync()
	}
	closeErr := f.Close()
	if err != nil || closeErr != nil {
		return unavailable
	}
	if err = os.Rename(name, r.cfg.CredentialsFile); err != nil {
		return unavailable
	}
	r.mu.Lock()
	r.credentials = next
	r.credGen++
	r.mu.Unlock()
	return nil
}

// A configured provider never falls through to origin bytes.
func (r *Resolver) Redirect(w http.ResponseWriter, req *http.Request, hash string, size int64) bool {
	if r == nil || req.Method != "GET" {
		return false
	}
	w.Header().Add("Vary", CapabilityHeader)
	w.Header().Add("Vary", "X-DNF90-Refresh-Link")
	w.Header().Set("Cache-Control", "private, no-store")
	if req.Header.Get(CapabilityHeader) == Capability {
		link, err := r.Resolve(req.Context(), hash, size, req.Header.Get("X-DNF90-Refresh-Link") == "1")
		if err == nil {
			w.Header().Set("Location", link)
			w.WriteHeader(http.StatusTemporaryRedirect)
			return true
		}
	}
	w.Header().Set("Retry-After", strconv.Itoa(r.RetryAfter(hash)))
	http.Error(w, "cloud delivery unavailable", http.StatusServiceUnavailable)
	return true
}
