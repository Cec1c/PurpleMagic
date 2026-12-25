package gmtool

import (
	"context"
	"encoding/json"
	"net/http"
	"net/url"
	"strings"
	"sync"
	"time"

	"dnf90.local/gateway/internal/diagnostics"
)

const (
	externalSWRMaxEntries     = 128
	externalSWRMaxTotalBytes  = 16 << 20
	externalSWRMaxEntryBytes  = 1 << 20
	externalSWRMaxWorkers     = 16
	externalSWRRefreshTimeout = 20 * time.Second
)

type externalSWRPolicy struct {
	softTTL        time.Duration
	hardTTL        time.Duration
	refreshTimeout time.Duration
	tags           []string
	dashboard      bool
}

func (p externalSWRPolicy) timeout() time.Duration {
	if p.refreshTimeout > 0 {
		return p.refreshTimeout
	}
	return externalSWRRefreshTimeout
}

func matchExternalSWRPolicy(u *url.URL) (externalSWRPolicy, bool) {
	p := u.Path
	// Local catalogs are intercepted before this cache. Remote definitions use
	// the same pinned PVF generation as the authenticated service link.
	if staticCatalogRoute(p) {
		return externalSWRPolicy{softTTL: 5 * time.Minute, hardTTL: time.Hour, tags: []string{"catalog"}}, true
	}
	switch p {
	case "/api/v1/capabilities":
		if u.RawQuery != "" {
			return externalSWRPolicy{}, false
		}
		return externalSWRPolicy{
			softTTL: 30 * time.Second,
			hardTTL: 5 * time.Minute,
			tags:    []string{"capabilities"},
		}, true
	case "/api/v1/dashboard":
		if u.RawQuery != "" {
			return externalSWRPolicy{}, false
		}
		return externalSWRPolicy{
			softTTL:   30 * time.Second,
			hardTTL:   10 * time.Minute,
			tags:      []string{"dashboard"},
			dashboard: true,
		}, true
	case "/api/v1/settings/system":
		if u.RawQuery != "" {
			return externalSWRPolicy{}, false
		}
		return externalSWRPolicy{
			softTTL: 30 * time.Second,
			hardTTL: 5 * time.Minute,
			tags:    []string{"settings"},
		}, true
	case "/api/v1/anti-cheat/account-stats", "/api/v1/anti-cheat/clears":
		return externalSWRPolicy{
			softTTL: 15 * time.Second,
			hardTTL: 5 * time.Minute,
			tags:    []string{"moderation"},
		}, true
	case "/api/v1/activities":
		if u.RawQuery != "" {
			return externalSWRPolicy{}, false
		}
		return externalSWRPolicy{
			softTTL: 30 * time.Second,
			hardTTL: 5 * time.Minute,
			tags:    []string{"activities"},
		}, true
	case "/api/v1/benefits":
		return externalSWRPolicy{
			softTTL: 30 * time.Second,
			hardTTL: 5 * time.Minute,
			tags:    []string{"benefits"},
		}, true
	default:
		return externalSWRPolicy{}, false
	}
}

// stripFreshQueryParam recognizes an explicit fresh=1 bypass parameter on SWR
// GET routes and strips it before cache keying or forwarding to PlayerGateway,
// which strictly rejects unknown query keys.
func stripFreshQueryParam(u *url.URL) (*url.URL, bool) {
	if u == nil || u.RawQuery == "" {
		return u, false
	}
	vals, err := url.ParseQuery(u.RawQuery)
	if err != nil {
		return u, false
	}
	raw, ok := vals["fresh"]
	if !ok || len(raw) != 1 || raw[0] != "1" {
		return u, false
	}
	vals.Del("fresh")
	cleaned := *u
	cleaned.RawQuery = vals.Encode()
	if _, matched := matchExternalSWRPolicy(&cleaned); !matched {
		return u, false
	}
	return &cleaned, true
}

func externalSWRMutationTags(path string) ([]string, bool) {
	if strings.HasSuffix(path, "/preview") || strings.HasSuffix(path, "/pvf-preview") {
		return nil, false
	}
	if path == "/api/v1/settings/system" {
		return []string{"settings"}, true
	}
	if strings.HasPrefix(path, "/api/v1/anti-cheat/") {
		return []string{"moderation", "dashboard"}, true
	}
	if path == "/api/v1/activities" || strings.HasPrefix(path, "/api/v1/activities/") {
		return []string{"activities"}, true
	}
	if path == "/api/v1/benefits" || strings.HasPrefix(path, "/api/v1/benefits/") {
		return []string{"benefits", "dashboard"}, true
	}
	if strings.HasPrefix(path, "/api/v1/accounts/") || strings.HasPrefix(path, "/api/v1/characters/") {
		return []string{"dashboard", "moderation"}, true
	}
	return nil, true
}

func canonicalSWRKey(peerHash string, u *url.URL) string {
	if u.RawQuery == "" {
		return peerHash + "\x00" + u.Path
	}
	vals, err := url.ParseQuery(u.RawQuery)
	if err != nil {
		return peerHash + "\x00" + u.RequestURI()
	}
	encoded := vals.Encode()
	if encoded == "" {
		return peerHash + "\x00" + u.Path
	}
	return peerHash + "\x00" + u.Path + "?" + encoded
}

type externalPeerPayload struct {
	replayed, idempotencyKey string
	status                   int
	contentType              string
	requestID                string
	body                     []byte
	errCode                  string
	errMsg                   string
	errRetry                 bool
	errStatus                int
}

type externalSWREntry struct {
	key         string
	body        []byte
	contentType string
	tags        []string
	softUntil   time.Time
	hardUntil   time.Time
	observedDay time.Time
	dashboard   bool
	lastUsed    time.Time
	refreshing  bool
}

type externalSWRFlight struct {
	done        chan struct{}
	cancel      context.CancelFunc
	tags        []string
	globalEpoch uint64
	tagEpochs   map[string]uint64
	keyGen      uint64
	payload     externalPeerPayload
}

type externalReadCache struct {
	mu          sync.Mutex
	baseCtx     context.Context
	now         func() time.Time
	entries     map[string]*externalSWREntry
	flights     map[string]*externalSWRFlight
	keyGen      map[string]uint64
	totalBytes  int
	globalEpoch uint64
	tagEpochs   map[string]uint64
	sem         chan struct{}
}

func newExternalReadCache(baseCtx context.Context) *externalReadCache {
	if baseCtx == nil {
		baseCtx = context.Background()
	}
	return &externalReadCache{
		baseCtx:   baseCtx,
		now:       func() time.Time { return time.Now().UTC() },
		entries:   make(map[string]*externalSWREntry),
		flights:   make(map[string]*externalSWRFlight),
		keyGen:    make(map[string]uint64),
		tagEpochs: make(map[string]uint64),
		sem:       make(chan struct{}, externalSWRMaxWorkers),
	}
}

func (c *externalReadCache) epochSnapshotLocked(tags []string) (uint64, map[string]uint64) {
	snap := make(map[string]uint64, len(tags))
	for _, t := range tags {
		snap[t] = c.tagEpochs[t]
	}
	return c.globalEpoch, snap
}

func (c *externalReadCache) epochsMatchLocked(global uint64, snap map[string]uint64) bool {
	if c.globalEpoch != global {
		return false
	}
	for t, v := range snap {
		if c.tagEpochs[t] != v {
			return false
		}
	}
	return true
}

func tagsOverlap(owned []string, match map[string]bool) bool {
	for _, et := range owned {
		if match[et] {
			return true
		}
	}
	return false
}

func (c *externalReadCache) invalidate(tags []string) {
	c.mu.Lock()
	var cancels []context.CancelFunc
	if len(tags) == 0 {
		c.globalEpoch++
		clear(c.entries)
		c.totalBytes = 0
		for k, f := range c.flights {
			delete(c.flights, k)
			if f.cancel != nil {
				cancels = append(cancels, f.cancel)
			}
		}
	} else {
		match := make(map[string]bool, len(tags))
		for _, t := range tags {
			c.tagEpochs[t]++
			match[t] = true
		}
		for k, e := range c.entries {
			if tagsOverlap(e.tags, match) {
				c.totalBytes -= len(e.body)
				delete(c.entries, k)
			}
		}
		for k, f := range c.flights {
			if tagsOverlap(f.tags, match) {
				delete(c.flights, k)
				if f.cancel != nil {
					cancels = append(cancels, f.cancel)
				}
			}
		}
	}
	c.mu.Unlock()
	for _, cancel := range cancels {
		cancel()
	}
}

func (c *externalReadCache) invalidateForMutation(path string) {
	tags, should := externalSWRMutationTags(path)
	if !should {
		return
	}
	c.invalidate(tags)
}

func parseDashboardObservedDay(body []byte) (time.Time, bool) {
	var check struct {
		Data struct {
			ObservedAt string         `json:"observedAt"`
			Metrics    map[string]any `json:"metrics"`
		} `json:"data"`
	}
	if json.Unmarshal(body, &check) != nil || len(check.Data.Metrics) == 0 {
		return time.Time{}, false
	}
	if check.Data.ObservedAt == "" {
		return time.Time{}, false
	}
	obs, err := time.Parse(time.RFC3339Nano, check.Data.ObservedAt)
	if err != nil {
		obs, err = time.Parse(time.RFC3339, check.Data.ObservedAt)
		if err != nil {
			return time.Time{}, false
		}
	}
	day, _, _ := dashboardBounds(obs.UTC())
	return day, true
}

func shouldCacheExternalPayload(policy externalSWRPolicy, p externalPeerPayload, now time.Time) (time.Time, bool) {
	if p.errStatus != 0 || p.status != http.StatusOK || len(p.body) == 0 || len(p.body) > externalSWRMaxEntryBytes {
		return time.Time{}, false
	}
	if !strings.Contains(strings.ToLower(p.contentType), "application/json") {
		return time.Time{}, false
	}
	if policy.dashboard {
		obsDay, ok := parseDashboardObservedDay(p.body)
		if !ok {
			return time.Time{}, false
		}
		nowDay, _, _ := dashboardBounds(now)
		if !obsDay.Equal(nowDay) {
			return time.Time{}, false
		}
		return obsDay, true
	}
	return time.Time{}, true
}

func (c *externalReadCache) putLocked(key string, policy externalSWRPolicy, p externalPeerPayload, now time.Time) {
	obsDay, ok := shouldCacheExternalPayload(policy, p, now)
	if !ok {
		return
	}
	if old, exists := c.entries[key]; exists {
		c.totalBytes -= len(old.body)
		delete(c.entries, key)
	}
	bodyCopy := append([]byte(nil), p.body...)
	for len(c.entries) >= externalSWRMaxEntries || c.totalBytes+len(bodyCopy) > externalSWRMaxTotalBytes {
		if !c.evictOldestLocked() {
			return
		}
	}
	softUntil := now.Add(policy.softTTL)
	hardUntil := now.Add(policy.hardTTL)
	if policy.dashboard {
		midnight := obsDay.Add(24 * time.Hour)
		if softUntil.After(midnight) {
			softUntil = midnight
		}
		if hardUntil.After(midnight) {
			hardUntil = midnight
		}
	}
	c.entries[key] = &externalSWREntry{
		key:         key,
		body:        bodyCopy,
		contentType: p.contentType,
		tags:        append([]string(nil), policy.tags...),
		softUntil:   softUntil,
		hardUntil:   hardUntil,
		observedDay: obsDay,
		dashboard:   policy.dashboard,
		lastUsed:    now,
	}
	c.totalBytes += len(bodyCopy)
}

func (c *externalReadCache) evictOldestLocked() bool {
	var oldestKey string
	var oldestAt time.Time
	for k, e := range c.entries {
		if oldestKey == "" || e.lastUsed.Before(oldestAt) {
			oldestKey = k
			oldestAt = e.lastUsed
		}
	}
	if oldestKey == "" {
		return false
	}
	c.totalBytes -= len(c.entries[oldestKey].body)
	delete(c.entries, oldestKey)
	return true
}

func (c *externalReadCache) fetch(
	ctx context.Context,
	peerHash string,
	u *url.URL,
	forceFresh bool,
	fetchPeer func(context.Context) externalPeerPayload,
) (externalPeerPayload, string, bool) {
	policy, ok := matchExternalSWRPolicy(u)
	if !ok {
		return externalPeerPayload{}, "", false
	}
	key := canonicalSWRKey(peerHash, u)
	now := c.now()
	refreshTimeout := policy.timeout()

	if forceFresh {
		c.mu.Lock()
		c.keyGen[key]++
		gen := c.keyGen[key]
		// Detach any older in-flight miss so subsequent callers do not join stale work.
		var oldCancel context.CancelFunc
		if oldFlight, exists := c.flights[key]; exists {
			delete(c.flights, key)
			oldCancel = oldFlight.cancel
		}
		globalEpoch, snap := c.epochSnapshotLocked(policy.tags)
		c.mu.Unlock()
		if oldCancel != nil {
			oldCancel()
		}
		payload := fetchPeer(ctx)
		completeAt := c.now()
		if _, cacheable := shouldCacheExternalPayload(policy, payload, completeAt); cacheable {
			var overlapCancel context.CancelFunc
			c.mu.Lock()
			if c.epochsMatchLocked(globalEpoch, snap) && c.keyGen[key] == gen {
				c.putLocked(key, policy, payload, completeAt)
				// Advance keyGen on completion too so an ordinary read started while
				// forceFresh was in flight cannot overwrite the fresher result.
				c.keyGen[key]++
				if overlapping, exists := c.flights[key]; exists {
					delete(c.flights, key)
					overlapCancel = overlapping.cancel
				}
			}
			c.mu.Unlock()
			if overlapCancel != nil {
				overlapCancel()
			}
		}
		return payload, "bypass", true
	}

	c.mu.Lock()
	if entry, found := c.entries[key]; found {
		validDay := true
		if entry.dashboard {
			nowDay, _, _ := dashboardBounds(now)
			validDay = entry.observedDay.Equal(nowDay)
		}
		if validDay && now.Before(entry.softUntil) {
			entry.lastUsed = now
			body := append([]byte(nil), entry.body...)
			ct := entry.contentType
			c.mu.Unlock()
			return externalPeerPayload{status: http.StatusOK, contentType: ct, body: body}, "hit", true
		}
		if validDay && now.Before(entry.hardUntil) {
			entry.lastUsed = now
			body := append([]byte(nil), entry.body...)
			ct := entry.contentType
			if !entry.refreshing {
				// Bound detached background work with a non-blocking semaphore acquire.
				select {
				case c.sem <- struct{}{}:
					entry.refreshing = true
					gen := c.keyGen[key]
					globalEpoch, snap := c.epochSnapshotLocked(policy.tags)
					go func() {
						defer func() { <-c.sem }()
						bgCtx, cancel := context.WithTimeout(diagnostics.New(c.baseCtx), refreshTimeout)
						defer cancel()
						refreshed := fetchPeer(bgCtx)
						completeAt := c.now()
						c.mu.Lock()
						defer c.mu.Unlock()
						if cur, ok := c.entries[key]; ok && cur == entry {
							cur.refreshing = false
						}
						if c.epochsMatchLocked(globalEpoch, snap) && c.keyGen[key] == gen {
							c.putLocked(key, policy, refreshed, completeAt)
						}
					}()
				default:
					// Background worker pool saturated: still serve stale immediately without spawning unbounded work.
				}
			}
			c.mu.Unlock()
			return externalPeerPayload{status: http.StatusOK, contentType: ct, body: body}, "stale", true
		}
		// Expired beyond hardTTL or Beijing day boundary.
		c.totalBytes -= len(entry.body)
		delete(c.entries, key)
	}

	if flight, inflight := c.flights[key]; inflight {
		// Only join flights whose captured epoch & key generation are still current.
		if c.epochsMatchLocked(flight.globalEpoch, flight.tagEpochs) && c.keyGen[key] == flight.keyGen {
			c.mu.Unlock()
			select {
			case <-ctx.Done():
				return externalPeerPayload{
					errStatus: statusClientClosedRequest,
					errCode:   "request_canceled",
					errMsg:    "请求已取消",
				}, "miss", true
			case <-flight.done:
				return flight.payload, "coalesced", true
			}
		}
		delete(c.flights, key)
	}

	// Acquire bounded worker slot; if saturated, fall back to direct caller-bound read.
	var acquired bool
	select {
	case c.sem <- struct{}{}:
		acquired = true
	default:
		acquired = false
	}
	if !acquired || len(c.flights) >= externalSWRMaxEntries {
		if acquired {
			<-c.sem
		}
		gen := c.keyGen[key]
		globalEpoch, snap := c.epochSnapshotLocked(policy.tags)
		c.mu.Unlock()
		payload := fetchPeer(ctx)
		completeAt := c.now()
		c.mu.Lock()
		if c.epochsMatchLocked(globalEpoch, snap) && c.keyGen[key] == gen {
			c.putLocked(key, policy, payload, completeAt)
		}
		c.mu.Unlock()
		return payload, "miss", true
	}

	bgCtx, bgCancel := context.WithTimeout(diagnostics.New(c.baseCtx), refreshTimeout)
	gen := c.keyGen[key]
	globalEpoch, snap := c.epochSnapshotLocked(policy.tags)
	flight := &externalSWRFlight{
		done:        make(chan struct{}),
		cancel:      bgCancel,
		tags:        append([]string(nil), policy.tags...),
		globalEpoch: globalEpoch,
		tagEpochs:   snap,
		keyGen:      gen,
	}
	c.flights[key] = flight
	c.mu.Unlock()

	go func() {
		defer func() {
			bgCancel()
			<-c.sem
		}()
		payload := fetchPeer(bgCtx)
		completeAt := c.now()
		c.mu.Lock()
		if c.epochsMatchLocked(globalEpoch, snap) && c.keyGen[key] == gen {
			c.putLocked(key, policy, payload, completeAt)
		}
		flight.payload = payload
		if c.flights[key] == flight {
			delete(c.flights, key)
		}
		close(flight.done)
		c.mu.Unlock()
	}()

	select {
	case <-ctx.Done():
		return externalPeerPayload{
			errStatus: statusClientClosedRequest,
			errCode:   "request_canceled",
			errMsg:    "请求已取消",
		}, "miss", true
	case <-flight.done:
		return flight.payload, "miss", true
	}
}

// fresh returns only an unexpired warm entry. Login uses this non-blocking
// lookup so a previously fetched capabilities snapshot can be embedded
// instantly, while a cold login still performs the normal bounded probe.
func (c *externalReadCache) fresh(peerHash string, u *url.URL) (externalPeerPayload, bool) {
	_, ok := matchExternalSWRPolicy(u)
	if !ok {
		return externalPeerPayload{}, false
	}
	key := canonicalSWRKey(peerHash, u)
	now := c.now()
	c.mu.Lock()
	defer c.mu.Unlock()
	entry, found := c.entries[key]
	if !found || !now.Before(entry.softUntil) {
		return externalPeerPayload{}, false
	}
	if entry.dashboard {
		nowDay, _, _ := dashboardBounds(now)
		if !entry.observedDay.Equal(nowDay) {
			return externalPeerPayload{}, false
		}
	}
	entry.lastUsed = now
	return externalPeerPayload{status: http.StatusOK, contentType: entry.contentType, body: append([]byte(nil), entry.body...)}, true
}
