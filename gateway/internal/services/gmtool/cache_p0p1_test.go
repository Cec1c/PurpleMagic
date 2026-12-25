package gmtool

import (
	"bytes"
	"compress/gzip"
	"context"
	"encoding/json"
	"io"
	"net/http"
	"net/http/httptest"
	"net/url"
	"os"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"dnf90.local/gateway/internal/servicehttp"
)

func TestConsoleStaticCachingAndSecurityHeaders(t *testing.T) {
	webRoot := t.TempDir()
	for rel, content := range map[string]string{
		"index.html":                "<!doctype html><title>GM</title>",
		"assets/index-AbC12345.js":  "console.log('gm');",
		"assets/style-ZyX98765.css": "body{}",
		"brand/witch-112.webp":      "RIFF....WEBP",
	} {
		full := filepath.Join(webRoot, filepath.FromSlash(rel))
		if err := os.MkdirAll(filepath.Dir(full), 0o755); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(full, []byte(content), 0o644); err != nil {
			t.Fatal(err)
		}
		// Simulate reproducible-build epoch-zero mtimes used in release tarballs.
		if err := os.Chtimes(full, time.Unix(0, 0), time.Unix(0, 0)); err != nil {
			t.Fatal(err)
		}
	}

	hash := strings.Repeat("a", 64)
	peerSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("X-PurpleMagic-Protocol", servicehttp.Version)
		w.Header().Set("X-PVF-SHA256", hash)
		w.Header().Set("Content-Type", "application/json")
		_, _ = w.Write([]byte(`{"data":{"features":{}}}`))
	}))
	defer peerSrv.Close()
	peer, err := servicehttp.New(servicehttp.Config{
		URL:       peerSrv.URL,
		Token:     strings.Repeat("t", 48),
		PVFSHA256: hash,
	})
	if err != nil {
		t.Fatal(err)
	}

	s := &Server{
		cfg:      Config{Password: strings.Repeat("p", 48), Logger: func(string, ...any) {}},
		sessions: map[string]time.Time{},
		failures: map[string][]time.Time{},
	}
	handler := s.ExternalHandler(webRoot, "https://console.example.invalid", peer)

	cases := []struct {
		path string
		cc   string
	}{
		{"/console/", "no-store"},
		{"/console/index.html", "no-store"},
		{"/console/assets/index-AbC12345.js", "public, max-age=31536000, immutable"},
		{"/console/assets/style-ZyX98765.css", "public, max-age=31536000, immutable"},
		{"/console/brand/witch-112.webp", "public, max-age=604800, stale-while-revalidate=86400"},
	}
	for _, tc := range cases {
		req := httptest.NewRequest(http.MethodGet, tc.path, nil)
		rec := httptest.NewRecorder()
		handler.ServeHTTP(rec, req)
		if rec.Code != http.StatusOK {
			t.Fatalf("%s: got status %d, want 200", tc.path, rec.Code)
		}
		if got := rec.Header().Get("Cache-Control"); got != tc.cc {
			t.Fatalf("%s: Cache-Control = %q, want %q", tc.path, got, tc.cc)
		}
		etag := rec.Header().Get("ETag")
		if etag == "" || !strings.HasPrefix(etag, `"`) {
			t.Fatalf("%s: missing strong ETag (%q)", tc.path, etag)
		}
		if rec.Header().Get("Content-Security-Policy") == "" {
			t.Fatalf("%s: missing CSP header", tc.path)
		}
		// Conditional request must return 304 even with epoch-zero file mtime.
		req304 := httptest.NewRequest(http.MethodGet, tc.path, nil)
		req304.Header.Set("If-None-Match", etag)
		rec304 := httptest.NewRecorder()
		handler.ServeHTTP(rec304, req304)
		if rec304.Code != http.StatusNotModified {
			t.Fatalf("%s: If-None-Match got %d, want 304", tc.path, rec304.Code)
		}
		if got := rec304.Header().Get("Cache-Control"); got != tc.cc {
			t.Fatalf("%s 304: Cache-Control = %q, want %q", tc.path, got, tc.cc)
		}
		if got := rec304.Header().Get("ETag"); got != etag {
			t.Fatalf("%s 304: ETag = %q, want %q", tc.path, got, etag)
		}
	}

	// Missing static asset & directory listing must return 404 with no-store.
	for _, missing := range []string{"/console/assets/missing-12345678.js", "/console/assets/"} {
		rec := httptest.NewRecorder()
		handler.ServeHTTP(rec, httptest.NewRequest(http.MethodGet, missing, nil))
		if rec.Code != http.StatusNotFound {
			t.Fatalf("%s: got %d, want 404", missing, rec.Code)
		}
		if got := rec.Header().Get("Cache-Control"); got != "no-store" {
			t.Fatalf("%s: 404 Cache-Control = %q, want no-store", missing, got)
		}
	}

	// Same-size in-place replacement of index.html preserving epoch-zero mtime must produce a NEW ETag (no false 304).
	recHTML1 := httptest.NewRecorder()
	handler.ServeHTTP(recHTML1, httptest.NewRequest(http.MethodGet, "/console/", nil))
	oldETag := recHTML1.Header().Get("ETag")
	indexPath := filepath.Join(webRoot, "index.html")
	// Exact same byte length as "<!doctype html><title>GM</title>" (32 bytes)
	if err := os.WriteFile(indexPath, []byte("<!doctype html><title>V2</title>"), 0o644); err != nil {
		t.Fatal(err)
	}
	if err := os.Chtimes(indexPath, time.Unix(0, 0), time.Unix(0, 0)); err != nil {
		t.Fatal(err)
	}
	reqHTML2 := httptest.NewRequest(http.MethodGet, "/console/", nil)
	reqHTML2.Header.Set("If-None-Match", oldETag)
	recHTML2 := httptest.NewRecorder()
	handler.ServeHTTP(recHTML2, reqHTML2)
	if recHTML2.Code != http.StatusOK || recHTML2.Header().Get("ETag") == oldETag {
		t.Fatalf("same-size replaced HTML returned false 304: status=%d oldETag=%q newETag=%q", recHTML2.Code, oldETag, recHTML2.Header().Get("ETag"))
	}

	// Root redirects cleanly to /console/#query with no-store.
	recRoot := httptest.NewRecorder()
	handler.ServeHTTP(recRoot, httptest.NewRequest(http.MethodGet, "/", nil))
	if recRoot.Code != http.StatusFound || recRoot.Header().Get("Location") != "/console/#query" || recRoot.Header().Get("Cache-Control") != "no-store" {
		t.Fatalf("root redirect = %d loc=%q cc=%q", recRoot.Code, recRoot.Header().Get("Location"), recRoot.Header().Get("Cache-Control"))
	}

	// API routes always retain Cache-Control: no-store.
	recStatus := httptest.NewRecorder()
	handler.ServeHTTP(recStatus, httptest.NewRequest(http.MethodGet, "/api/status", nil))
	if recStatus.Code != http.StatusOK || recStatus.Header().Get("Cache-Control") != "no-store" {
		t.Fatalf("/api/status = %d cc=%q", recStatus.Code, recStatus.Header().Get("Cache-Control"))
	}
}

func TestExternalCapabilitiesIncludesPVFChecksumAndSWRCache(t *testing.T) {
	hash := strings.Repeat("b", 64)
	var dashboardCalls atomic.Int32
	var settingsCalls atomic.Int32
	var carbonMode atomic.Bool

	peerSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("X-PurpleMagic-Protocol", servicehttp.Version)
		w.Header().Set("X-PVF-SHA256", hash)
		w.Header().Set("Content-Type", "application/json; charset=utf-8")
		w.Header().Set("X-Request-ID", "peer-req-1")
		switch r.URL.Path {
		case "/api/v1/capabilities":
			_, _ = w.Write([]byte(`{"data":{"features":{"query.cacheGeneration":true,"system.settings":true}}}`))
		case "/api/v1/dashboard":
			n := dashboardCalls.Add(1)
			_ = json.NewEncoder(w).Encode(map[string]any{
				"data": map[string]any{
					"observedAt": time.Now().UTC().Format(time.RFC3339),
					"timezone":   "Asia/Shanghai",
					"metrics":    map[string]int32{"accounts": 100 + n},
				},
			})
		case "/api/v1/settings/system":
			if r.Method == http.MethodPost {
				carbonMode.Store(true)
			} else {
				settingsCalls.Add(1)
			}
			_ = json.NewEncoder(w).Encode(map[string]any{
				"data": map[string]any{"carbonMode": carbonMode.Load()},
			})
		default:
			http.NotFound(w, r)
		}
	}))
	defer peerSrv.Close()

	peer, err := servicehttp.New(servicehttp.Config{
		URL:       peerSrv.URL,
		Token:     strings.Repeat("g", 48),
		PVFSHA256: hash,
	})
	if err != nil {
		t.Fatal(err)
	}
	s := &Server{
		cfg:      Config{Password: strings.Repeat("p", 48), Logger: func(string, ...any) {}},
		sessions: map[string]time.Time{},
		failures: map[string][]time.Time{},
	}
	token, err := s.startSession()
	if err != nil {
		t.Fatal(err)
	}
	handler := s.ExternalHandler("", "", peer)

	// 1. Capabilities injects pvfChecksum matching peer hash.
	reqCap := httptest.NewRequest(http.MethodGet, "/api/v1/capabilities", nil)
	reqCap.AddCookie(&http.Cookie{Name: CookieName, Value: token})
	recCap := httptest.NewRecorder()
	handler.ServeHTTP(recCap, reqCap)
	if recCap.Code != http.StatusOK {
		t.Fatalf("capabilities status = %d body=%s", recCap.Code, recCap.Body.String())
	}
	var capBody struct {
		Data struct {
			CSRFToken   string `json:"csrfToken"`
			PVFChecksum string `json:"pvfChecksum"`
		} `json:"data"`
	}
	if err := json.Unmarshal(recCap.Body.Bytes(), &capBody); err != nil {
		t.Fatal(err)
	}
	if capBody.Data.PVFChecksum != hash {
		t.Fatalf("capabilities pvfChecksum = %q, want %q", capBody.Data.PVFChecksum, hash)
	}
	if recCap.Header().Get("Cache-Control") != "no-store" {
		t.Fatalf("capabilities Cache-Control = %q, want no-store", recCap.Header().Get("Cache-Control"))
	}
	// Capabilities is a read-only SWR route too. The second request must use
	// the warm snapshot while still receiving this session's CSRF projection.
	recCapWarm := httptest.NewRecorder()
	handler.ServeHTTP(recCapWarm, reqCap)
	if recCapWarm.Code != http.StatusOK || recCapWarm.Header().Get("X-GM-Cache") != "hit" {
		t.Fatalf("warm capabilities cache = %q status=%d", recCapWarm.Header().Get("X-GM-Cache"), recCapWarm.Code)
	}

	// 2. Dashboard SWR: first call misses, second call hits, X-GM-Refresh bypasses.
	for i, wantState := range []string{"miss", "hit"} {
		req := httptest.NewRequest(http.MethodGet, "/api/v1/dashboard", nil)
		req.AddCookie(&http.Cookie{Name: CookieName, Value: token})
		rec := httptest.NewRecorder()
		handler.ServeHTTP(rec, req)
		if rec.Code != http.StatusOK || rec.Header().Get("X-GM-Cache") != wantState || rec.Header().Get("Cache-Control") != "no-store" {
			t.Fatalf("call %d: status=%d cache=%q cc=%q", i, rec.Code, rec.Header().Get("X-GM-Cache"), rec.Header().Get("Cache-Control"))
		}
	}
	if dashboardCalls.Load() != 1 {
		t.Fatalf("dashboardCalls = %d, want 1", dashboardCalls.Load())
	}

	// Unauthenticated request must still be rejected with 401 even when cache is warm.
	recUnauth := httptest.NewRecorder()
	handler.ServeHTTP(recUnauth, httptest.NewRequest(http.MethodGet, "/api/v1/dashboard", nil))
	if recUnauth.Code != http.StatusUnauthorized {
		t.Fatalf("unauthenticated warm cache got %d, want 401", recUnauth.Code)
	}

	// Explicit X-GM-Refresh bypasses SWR and updates cached value.
	reqFresh := httptest.NewRequest(http.MethodGet, "/api/v1/dashboard", nil)
	reqFresh.AddCookie(&http.Cookie{Name: CookieName, Value: token})
	reqFresh.Header.Set("X-GM-Refresh", "1")
	recFresh := httptest.NewRecorder()
	handler.ServeHTTP(recFresh, reqFresh)
	if recFresh.Code != http.StatusOK || recFresh.Header().Get("X-GM-Cache") != "bypass" || dashboardCalls.Load() != 2 {
		t.Fatalf("fresh dashboard status=%d cache=%q calls=%d", recFresh.Code, recFresh.Header().Get("X-GM-Cache"), dashboardCalls.Load())
	}

	// 3. Settings mutation invalidates cached /api/v1/settings/system.
	getSettings := func() bool {
		req := httptest.NewRequest(http.MethodGet, "/api/v1/settings/system", nil)
		req.AddCookie(&http.Cookie{Name: CookieName, Value: token})
		rec := httptest.NewRecorder()
		handler.ServeHTTP(rec, req)
		if rec.Code != http.StatusOK {
			t.Fatalf("get settings status=%d", rec.Code)
		}
		var out struct {
			Data struct {
				CarbonMode bool `json:"carbonMode"`
			} `json:"data"`
		}
		_ = json.Unmarshal(rec.Body.Bytes(), &out)
		return out.Data.CarbonMode
	}
	if getSettings() || getSettings() || settingsCalls.Load() != 1 {
		t.Fatalf("settings cache did not hit: calls=%d", settingsCalls.Load())
	}
	reqPost := httptest.NewRequest(http.MethodPost, "/api/v1/settings/system", strings.NewReader(`{"carbonMode":true}`))
	reqPost.AddCookie(&http.Cookie{Name: CookieName, Value: token})
	reqPost.Header.Set("Content-Type", "application/json")
	reqPost.Header.Set("X-CSRF-Token", capBody.Data.CSRFToken)
	recPost := httptest.NewRecorder()
	handler.ServeHTTP(recPost, reqPost)
	if recPost.Code != http.StatusOK {
		t.Fatalf("post settings status=%d body=%s", recPost.Code, recPost.Body.String())
	}
	if !getSettings() || settingsCalls.Load() != 2 {
		t.Fatalf("settings mutation did not invalidate SWR cache: calls=%d", settingsCalls.Load())
	}
}

func TestExternalSWRCacheStaleRefreshEpochGuardAndMidnightCap(t *testing.T) {
	now := time.Date(2026, 11, 27, 15, 59, 50, 0, time.UTC) // 23:59:50 Asia/Shanghai
	cache := newExternalReadCache(context.Background())
	cache.now = func() time.Time { return now }

	dashURL, _ := url.Parse("/api/v1/dashboard")
	// Empty metrics response must not be cached.
	emptyPayload := externalPeerPayload{
		status:      http.StatusOK,
		contentType: "application/json",
		body:        []byte(`{"data":{"observedAt":"2026-11-27T15:59:50Z","metrics":{}}}`),
	}
	var calls atomic.Int32
	_, state, ok := cache.fetch(context.Background(), "h", dashURL, false, func(context.Context) externalPeerPayload {
		calls.Add(1)
		return emptyPayload
	})
	if !ok || state != "miss" || len(cache.entries) != 0 {
		t.Fatalf("empty dashboard metrics cached unexpectedly: ok=%v state=%q entries=%d", ok, state, len(cache.entries))
	}

	// Valid dashboard near Asia/Shanghai midnight must expire at midnight (10s later), not softTTL/hardTTL past midnight.
	validPayload := externalPeerPayload{
		status:      http.StatusOK,
		contentType: "application/json",
		body:        []byte(`{"data":{"observedAt":"2026-11-27T15:59:50Z","metrics":{"accounts":42}}}`),
	}
	_, _, _ = cache.fetch(context.Background(), "h", dashURL, false, func(context.Context) externalPeerPayload {
		calls.Add(1)
		return validPayload
	})
	now = now.Add(12 * time.Second) // 00:00:02 next day Asia/Shanghai
	// A response whose observedAt is still from yesterday (spanning midnight) must NOT be cached.
	_, state, _ = cache.fetch(context.Background(), "h", dashURL, false, func(context.Context) externalPeerPayload {
		calls.Add(1)
		return validPayload
	})
	if state != "miss" || len(cache.entries) != 0 {
		t.Fatalf("yesterday observedAt across Beijing midnight should not cache: state=%q entries=%d", state, len(cache.entries))
	}

	// Post-mutation GET must NOT join a pre-mutation in-flight GET.
	modURL, _ := url.Parse("/api/v1/anti-cheat/clears?offset=0&limit=50")
	flightStarted := make(chan struct{})
	releaseOldFlight := make(chan struct{})
	firstDone := make(chan externalPeerPayload, 1)
	go func() {
		p, _, _ := cache.fetch(context.Background(), "h", modURL, false, func(bgCtx context.Context) externalPeerPayload {
			close(flightStarted)
			select {
			case <-releaseOldFlight:
				return externalPeerPayload{status: 200, contentType: "application/json", body: []byte(`{"data":{"v":"pre-mutation"}}`)}
			case <-bgCtx.Done():
				return externalPeerPayload{errStatus: statusClientClosedRequest, errCode: "request_canceled", errMsg: "canceled"}
			}
		})
		firstDone <- p
	}()
	<-flightStarted
	// Mutation invalidates flights before the old flight finishes.
	cache.invalidateForMutation("/api/v1/anti-cheat/bans")
	pPost, statePost, _ := cache.fetch(context.Background(), "h", modURL, false, func(context.Context) externalPeerPayload {
		return externalPeerPayload{status: 200, contentType: "application/json", body: []byte(`{"data":{"v":"post-mutation"}}`)}
	})
	close(releaseOldFlight)
	<-firstDone
	if statePost != "miss" || !strings.Contains(string(pPost.body), `"post-mutation"`) {
		t.Fatalf("post-mutation GET joined pre-mutation flight: state=%q body=%s", statePost, string(pPost.body))
	}

	// Older stale background refresh must NOT overwrite a newer explicit X-GM-Refresh: 1 bypass.
	now = now.Add(20 * time.Second) // Past 15s softTTL, inside 5m hardTTL
	bgStarted := make(chan struct{})
	bgRelease := make(chan struct{})
	bgDone := make(chan struct{})
	pStale, stateStale, _ := cache.fetch(context.Background(), "h", modURL, false, func(context.Context) externalPeerPayload {
		close(bgStarted)
		<-bgRelease
		defer close(bgDone)
		return externalPeerPayload{status: 200, contentType: "application/json", body: []byte(`{"data":{"v":"older-bg"}}`)}
	})
	if stateStale != "stale" || !strings.Contains(string(pStale.body), `"post-mutation"`) {
		t.Fatalf("expected stale post-mutation, got state=%q body=%s", stateStale, string(pStale.body))
	}
	<-bgStarted
	// Explicit refresh completes with v="fresh-bypass" while older bg refresh is still running.
	pBypass, stateBypass, _ := cache.fetch(context.Background(), "h", modURL, true, func(context.Context) externalPeerPayload {
		return externalPeerPayload{status: 200, contentType: "application/json", body: []byte(`{"data":{"v":"fresh-bypass"}}`)}
	})
	if stateBypass != "bypass" || !strings.Contains(string(pBypass.body), `"fresh-bypass"`) {
		t.Fatalf("expected bypass fresh-bypass, got state=%q body=%s", stateBypass, string(pBypass.body))
	}
	close(bgRelease)
	<-bgDone
	time.Sleep(15 * time.Millisecond)
	pCheck, stateCheck, _ := cache.fetch(context.Background(), "h", modURL, false, func(context.Context) externalPeerPayload {
		t.Fatal("unexpected peer call after fresh bypass")
		return externalPeerPayload{}
	})
	if stateCheck != "hit" || !strings.Contains(string(pCheck.body), `"fresh-bypass"`) {
		t.Fatalf("older bg refresh overwrote newer fresh bypass: state=%q body=%s", stateCheck, string(pCheck.body))
	}

	// Ordinary read started WHILE X-GM-Refresh: 1 is in flight must NOT overwrite the refresh result.
	overlapURL, _ := url.Parse("/api/v1/benefits?limit=30")
	freshStarted := make(chan struct{})
	releaseFresh := make(chan struct{})
	freshDone := make(chan struct{})
	go func() {
		defer close(freshDone)
		_, _, _ = cache.fetch(context.Background(), "h", overlapURL, true, func(context.Context) externalPeerPayload {
			close(freshStarted)
			<-releaseFresh
			return externalPeerPayload{status: 200, contentType: "application/json", body: []byte(`{"data":{"v":"fresh-v2"}}`)}
		})
	}()
	<-freshStarted
	ordStarted := make(chan struct{})
	releaseOrd := make(chan struct{})
	ordDone := make(chan struct{})
	go func() {
		defer close(ordDone)
		_, _, _ = cache.fetch(context.Background(), "h", overlapURL, false, func(bgCtx context.Context) externalPeerPayload {
			close(ordStarted)
			select {
			case <-releaseOrd:
				return externalPeerPayload{status: 200, contentType: "application/json", body: []byte(`{"data":{"v":"overlap-v1"}}`)}
			case <-bgCtx.Done():
				return externalPeerPayload{errStatus: statusClientClosedRequest, errCode: "canceled"}
			}
		})
	}()
	<-ordStarted
	close(releaseFresh)
	<-freshDone
	close(releaseOrd)
	<-ordDone
	time.Sleep(15 * time.Millisecond)
	pOverlap, stateOverlap, _ := cache.fetch(context.Background(), "h", overlapURL, false, func(context.Context) externalPeerPayload {
		t.Fatal("unexpected peer call after fresh-v2")
		return externalPeerPayload{}
	})
	if stateOverlap != "hit" || !strings.Contains(string(pOverlap.body), `"fresh-v2"`) {
		t.Fatalf("overlapping ordinary read overwrote fresh-v2: state=%q body=%s", stateOverlap, string(pOverlap.body))
	}

	// Service baseCtx cancellation terminates detached in-flight work.
	svcCtx, svcCancel := context.WithCancel(context.Background())
	c2 := newExternalReadCache(svcCtx)
	u2, _ := url.Parse("/api/v1/activities")
	started2 := make(chan struct{})
	bgCanceled := make(chan bool, 1)
	go func() {
		_, _, _ = c2.fetch(context.Background(), "h", u2, false, func(bgCtx context.Context) externalPeerPayload {
			close(started2)
			<-bgCtx.Done()
			bgCanceled <- true
			return externalPeerPayload{errStatus: 499, errCode: "canceled"}
		})
	}()
	<-started2
	svcCancel()
	select {
	case <-bgCanceled:
	case <-time.After(2 * time.Second):
		t.Fatal("service context cancel did not cancel detached SWR flight")
	}
}

func TestExternalSWRFreshParamAndModerationInvalidation(t *testing.T) {
	hash := strings.Repeat("c", 64)
	var clearsCalls atomic.Int32
	var lastClearsQuery atomic.Value

	peerSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("X-PurpleMagic-Protocol", servicehttp.Version)
		w.Header().Set("X-PVF-SHA256", hash)
		w.Header().Set("Content-Type", "application/json; charset=utf-8")
		switch r.URL.Path {
		case "/api/v1/anti-cheat/clears":
			lastClearsQuery.Store(r.URL.RawQuery)
			if _, ok := r.URL.Query()["fresh"]; ok {
				w.WriteHeader(http.StatusBadRequest)
				_, _ = w.Write([]byte(`{"error":{"code":"invalid_query","message":"bad"}}`))
				return
			}
			n := clearsCalls.Add(1)
			_ = json.NewEncoder(w).Encode(map[string]any{
				"data": map[string]any{"rows": []any{}, "revision": n},
			})
		case "/api/v1/anti-cheat/bans":
			_ = json.NewEncoder(w).Encode(map[string]any{"data": map[string]any{"saved": true}})
		default:
			http.NotFound(w, r)
		}
	}))
	defer peerSrv.Close()

	peer, err := servicehttp.New(servicehttp.Config{
		URL:       peerSrv.URL,
		Token:     strings.Repeat("g", 48),
		PVFSHA256: hash,
	})
	if err != nil {
		t.Fatal(err)
	}
	s := &Server{
		cfg:      Config{Password: strings.Repeat("p", 48), Logger: func(string, ...any) {}},
		sessions: map[string]time.Time{},
		failures: map[string][]time.Time{},
	}
	token, err := s.startSession()
	if err != nil {
		t.Fatal(err)
	}
	csrf := s.v1CSRFForToken(token)
	handler := s.ExternalHandler("", "", peer)

	doGet := func(target string, refreshHeader bool) *httptest.ResponseRecorder {
		req := httptest.NewRequest(http.MethodGet, target, nil)
		req.AddCookie(&http.Cookie{Name: CookieName, Value: token})
		if refreshHeader {
			req.Header.Set("X-GM-Refresh", "1")
		}
		rec := httptest.NewRecorder()
		handler.ServeHTTP(rec, req)
		return rec
	}
	doPost := func(target string) *httptest.ResponseRecorder {
		req := httptest.NewRequest(http.MethodPost, target, strings.NewReader(`{}`))
		req.AddCookie(&http.Cookie{Name: CookieName, Value: token})
		req.Header.Set("Content-Type", "application/json")
		req.Header.Set("X-CSRF-Token", csrf)
		rec := httptest.NewRecorder()
		handler.ServeHTTP(rec, req)
		return rec
	}

	basePath := "/api/v1/anti-cheat/clears?offset=0&limit=50"
	// 1. Miss -> Hit within 15s softTTL
	if rec := doGet(basePath, false); rec.Code != 200 || rec.Header().Get("X-GM-Cache") != "miss" {
		t.Fatalf("first clears call: status=%d cache=%q", rec.Code, rec.Header().Get("X-GM-Cache"))
	}
	if rec := doGet(basePath, false); rec.Code != 200 || rec.Header().Get("X-GM-Cache") != "hit" {
		t.Fatalf("second clears call: status=%d cache=%q", rec.Code, rec.Header().Get("X-GM-Cache"))
	}
	if clearsCalls.Load() != 1 {
		t.Fatalf("clearsCalls = %d, want 1", clearsCalls.Load())
	}

	// 2. X-GM-Refresh: 1 bypasses SWR
	if rec := doGet(basePath, true); rec.Code != 200 || rec.Header().Get("X-GM-Cache") != "bypass" || clearsCalls.Load() != 2 {
		t.Fatalf("X-GM-Refresh bypass failed: status=%d cache=%q calls=%d", rec.Code, rec.Header().Get("X-GM-Cache"), clearsCalls.Load())
	}

	// 3. fresh=1 query param also bypasses SWR AND is stripped before forwarding to PlayerGateway
	if rec := doGet(basePath+"&fresh=1", false); rec.Code != 200 || rec.Header().Get("X-GM-Cache") != "bypass" || clearsCalls.Load() != 3 {
		t.Fatalf("fresh=1 bypass failed: status=%d cache=%q calls=%d body=%s", rec.Code, rec.Header().Get("X-GM-Cache"), clearsCalls.Load(), rec.Body.String())
	}
	if gotQuery, _ := lastClearsQuery.Load().(string); strings.Contains(gotQuery, "fresh") {
		t.Fatalf("fresh=1 leaked to PlayerGateway query: %q", gotQuery)
	}
	// Subsequent normal GET hits the refreshed cache entry (revision 3).
	if rec := doGet(basePath, false); rec.Code != 200 || rec.Header().Get("X-GM-Cache") != "hit" || !strings.Contains(rec.Body.String(), `"revision":3`) {
		t.Fatalf("post-fresh hit failed: status=%d cache=%q body=%s", rec.Code, rec.Header().Get("X-GM-Cache"), rec.Body.String())
	}

	// 4. Malformed fresh=invalid is NOT stripped and still rejected with 400 by PlayerGateway
	if rec := doGet(basePath+"&fresh=invalid", false); rec.Code != http.StatusBadRequest {
		t.Fatalf("invalid fresh param got %d, want 400", rec.Code)
	}

	// Public ban mutations invalidate the cached moderation response.
	if rec := doPost("/api/v1/anti-cheat/bans"); rec.Code != 200 {
		t.Fatalf("bans POST failed: %d", rec.Code)
	}
	if rec := doGet(basePath, false); rec.Code != 200 || rec.Header().Get("X-GM-Cache") != "miss" || clearsCalls.Load() != 4 {
		t.Fatalf("clears not invalidated after bans POST: status=%d cache=%q calls=%d", rec.Code, rec.Header().Get("X-GM-Cache"), clearsCalls.Load())
	}
}

func TestGatewayHandlerGzipCompressionAndPeerRoundtrip(t *testing.T) {
	smallBody := []byte(`{"data":{"ok":true}}`)
	largeItems := make([]map[string]any, 400)
	for i := range largeItems {
		largeItems[i] = map[string]any{
			"id":          i,
			"account":     "fixture-account-name",
			"character":   "测试角色名称",
			"dungeonName": "欲望之森中心区",
			"fastestMs":   12345,
		}
	}
	largeBody, err := json.Marshal(map[string]any{"data": map[string]any{"rows": largeItems}})
	if err != nil {
		t.Fatal(err)
	}

	inner := http.NewServeMux()
	inner.HandleFunc("GET /api/v1/small", func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Type", "application/json")
		_, _ = w.Write(smallBody)
	})
	inner.HandleFunc("GET /api/v1/large", func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Type", "application/json")
		_, _ = w.Write(largeBody)
	})
	inner.HandleFunc("GET /api/v1/empty", func(w http.ResponseWriter, r *http.Request) {
		w.WriteHeader(http.StatusNoContent)
	})
	inner.HandleFunc("HEAD /api/v1/large", func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Type", "application/json")
		w.WriteHeader(http.StatusOK)
	})

	wrapped := gatewayGzipMiddleware(inner)

	// 1. Small response (< 1 KiB) stays uncompressed.
	reqSmall := httptest.NewRequest(http.MethodGet, "/api/v1/small", nil)
	reqSmall.Header.Set("Accept-Encoding", "gzip")
	recSmall := httptest.NewRecorder()
	wrapped.ServeHTTP(recSmall, reqSmall)
	if recSmall.Header().Get("Content-Encoding") != "" {
		t.Fatalf("small body unexpectedly compressed: %q", recSmall.Header().Get("Content-Encoding"))
	}
	if !bytes.Equal(recSmall.Body.Bytes(), smallBody) {
		t.Fatalf("small body mismatch")
	}

	// 2. Large response (>= 1 KiB) with gzip is compressed and round-trips identically.
	reqLarge := httptest.NewRequest(http.MethodGet, "/api/v1/large", nil)
	reqLarge.Header.Set("Accept-Encoding", "deflate, gzip;q=0.9")
	recLarge := httptest.NewRecorder()
	wrapped.ServeHTTP(recLarge, reqLarge)
	if recLarge.Header().Get("Content-Encoding") != "gzip" {
		t.Fatalf("large body missing Content-Encoding: gzip, got %q", recLarge.Header().Get("Content-Encoding"))
	}
	if !strings.Contains(strings.Join(recLarge.Header().Values("Vary"), ","), "Accept-Encoding") {
		t.Fatalf("large body missing Vary: Accept-Encoding")
	}
	if recLarge.Body.Len() >= len(largeBody)/4 {
		t.Fatalf("gzip did not compress large JSON effectively: wire=%d raw=%d", recLarge.Body.Len(), len(largeBody))
	}
	zr, err := gzip.NewReader(bytes.NewReader(recLarge.Body.Bytes()))
	if err != nil {
		t.Fatalf("invalid gzip stream: %v", err)
	}
	decompressed, err := io.ReadAll(zr)
	_ = zr.Close()
	if err != nil || !bytes.Equal(decompressed, largeBody) {
		t.Fatalf("decompressed payload mismatch: err=%v len=%d want=%d", err, len(decompressed), len(largeBody))
	}

	// 3. gzip;q=0 and no Accept-Encoding stay uncompressed.
	for _, ae := range []string{"", "gzip;q=0", "gzip;q=0.000"} {
		req := httptest.NewRequest(http.MethodGet, "/api/v1/large", nil)
		if ae != "" {
			req.Header.Set("Accept-Encoding", ae)
		}
		rec := httptest.NewRecorder()
		wrapped.ServeHTTP(rec, req)
		if rec.Header().Get("Content-Encoding") != "" || !bytes.Equal(rec.Body.Bytes(), largeBody) {
			t.Fatalf("AE=%q should not compress: ce=%q len=%d", ae, rec.Header().Get("Content-Encoding"), rec.Body.Len())
		}
	}

	// 4. 204 No Content and HEAD stay uncompressed.
	req204 := httptest.NewRequest(http.MethodGet, "/api/v1/empty", nil)
	req204.Header.Set("Accept-Encoding", "gzip")
	rec204 := httptest.NewRecorder()
	wrapped.ServeHTTP(rec204, req204)
	if rec204.Code != http.StatusNoContent || rec204.Header().Get("Content-Encoding") != "" || rec204.Body.Len() != 0 {
		t.Fatalf("204 compressed unexpectedly: code=%d ce=%q len=%d", rec204.Code, rec204.Header().Get("Content-Encoding"), rec204.Body.Len())
	}
	reqHead := httptest.NewRequest(http.MethodHead, "/api/v1/large", nil)
	reqHead.Header.Set("Accept-Encoding", "gzip")
	recHead := httptest.NewRecorder()
	wrapped.ServeHTTP(recHead, reqHead)
	if recHead.Code != http.StatusOK || recHead.Header().Get("Content-Encoding") != "" || recHead.Body.Len() != 0 {
		t.Fatalf("HEAD compressed unexpectedly: code=%d ce=%q len=%d", recHead.Code, recHead.Header().Get("Content-Encoding"), recHead.Body.Len())
	}

	// 5. End-to-end ExternalHandler -> servicehttp.Client -> protected gzip handler:
	// wire transfer is gzip-compressed and GMService transparently decompresses res.Body.
	hash := strings.Repeat("d", 64)
	peerToken := strings.Repeat("k", 48)
	var wireEncoding atomic.Value
	var wireBytes atomic.Int64
	protected := servicehttp.Protect(peerToken, hash, gatewayGzipMiddleware(inner))
	peerSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		rec := &wireSpyWriter{ResponseWriter: w}
		protected.ServeHTTP(rec, r)
		wireEncoding.Store(w.Header().Get("Content-Encoding"))
		wireBytes.Store(rec.bytes)
	}))
	defer peerSrv.Close()

	peer, err := servicehttp.New(servicehttp.Config{
		URL:       peerSrv.URL,
		Token:     peerToken,
		PVFSHA256: hash,
	})
	if err != nil {
		t.Fatal(err)
	}
	s := &Server{
		cfg:      Config{Password: strings.Repeat("p", 48), Logger: func(string, ...any) {}},
		sessions: map[string]time.Time{},
		failures: map[string][]time.Time{},
	}
	sessionToken, err := s.startSession()
	if err != nil {
		t.Fatal(err)
	}
	ext := s.ExternalHandler("", "", peer)
	req := httptest.NewRequest(http.MethodGet, "/api/v1/large", nil)
	req.AddCookie(&http.Cookie{Name: CookieName, Value: sessionToken})
	rec := httptest.NewRecorder()
	ext.ServeHTTP(rec, req)
	if rec.Code != http.StatusOK {
		t.Fatalf("end-to-end gzip roundtrip status=%d body=%s", rec.Code, rec.Body.String())
	}
	if gotEnc, _ := wireEncoding.Load().(string); gotEnc != "gzip" {
		t.Fatalf("expected peer wire Content-Encoding=gzip, got %q", gotEnc)
	}
	if wireBytes.Load() <= 0 || wireBytes.Load() >= int64(len(largeBody)/4) {
		t.Fatalf("expected compressed wire bytes < %d, got %d", len(largeBody)/4, wireBytes.Load())
	}
	if !bytes.Equal(rec.Body.Bytes(), largeBody) {
		t.Fatalf("ExternalHandler did not return exact decompressed JSON: got %d want %d", rec.Body.Len(), len(largeBody))
	}
}

type wireSpyWriter struct {
	http.ResponseWriter
	bytes int64
}

func (w *wireSpyWriter) Write(p []byte) (int, error) {
	n, err := w.ResponseWriter.Write(p)
	w.bytes += int64(n)
	return n, err
}

func TestExternalLoginEmbedsCapabilitiesAndDegradesGracefully(t *testing.T) {
	hash := strings.Repeat("e", 64)
	password := strings.Repeat("p", 48)
	var peerHealthy atomic.Bool
	peerHealthy.Store(true)
	var postSettingsCalls atomic.Int32

	peerSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if !peerHealthy.Load() {
			w.WriteHeader(http.StatusServiceUnavailable)
			return
		}
		w.Header().Set("X-PurpleMagic-Protocol", servicehttp.Version)
		w.Header().Set("X-PVF-SHA256", hash)
		w.Header().Set("Content-Type", "application/json; charset=utf-8")
		switch r.URL.Path {
		case "/api/v1/capabilities":
			_, _ = w.Write([]byte(`{"data":{"features":{"query.cacheGeneration":true,"system.settings":true}}}`))
		case "/api/v1/settings/system":
			postSettingsCalls.Add(1)
			_, _ = w.Write([]byte(`{"data":{"carbonMode":true}}`))
		default:
			http.NotFound(w, r)
		}
	}))
	defer peerSrv.Close()

	peer, err := servicehttp.New(servicehttp.Config{
		URL:       peerSrv.URL,
		Token:     strings.Repeat("t", 48),
		PVFSHA256: hash,
	})
	if err != nil {
		t.Fatal(err)
	}
	s := &Server{
		cfg:      Config{Password: password, Logger: func(string, ...any) {}},
		sessions: map[string]time.Time{},
		failures: map[string][]time.Time{},
	}
	handler := s.ExternalHandler("", "", peer)

	// 1. Healthy peer: POST /api/auth/login embeds enriched capabilities + pvfChecksum and valid CSRF token.
	loginReq := httptest.NewRequest(http.MethodPost, "/api/auth/login", strings.NewReader(`{"password":"`+password+`","remember":false}`))
	loginReq.Header.Set("Content-Type", "application/json")
	loginRec := httptest.NewRecorder()
	handler.ServeHTTP(loginRec, loginReq)
	if loginRec.Code != http.StatusOK {
		t.Fatalf("login status=%d body=%s", loginRec.Code, loginRec.Body.String())
	}
	if loginRec.Header().Get("Cache-Control") != "no-store" {
		t.Fatalf("login Cache-Control=%q, want no-store", loginRec.Header().Get("Cache-Control"))
	}
	var sessionCookie *http.Cookie
	for _, c := range loginRec.Result().Cookies() {
		if c.Name == CookieName {
			sessionCookie = c
		}
	}
	if sessionCookie == nil || sessionCookie.Value == "" {
		t.Fatalf("login did not set session cookie")
	}
	var loginBody struct {
		Success       bool   `json:"success"`
		Authenticated bool   `json:"authenticated"`
		PVFChecksum   string `json:"pvfChecksum"`
		Capabilities  *struct {
			CSRFToken   string          `json:"csrfToken"`
			Deployment  string          `json:"deployment"`
			PVFChecksum string          `json:"pvfChecksum"`
			Features    map[string]bool `json:"features"`
		} `json:"capabilities"`
	}
	if err := json.Unmarshal(loginRec.Body.Bytes(), &loginBody); err != nil {
		t.Fatalf("login json decode: %v", err)
	}
	if !loginBody.Success || !loginBody.Authenticated || loginBody.PVFChecksum != hash || loginBody.Capabilities == nil {
		t.Fatalf("unexpected login response: %+v", loginBody)
	}
	if loginBody.Capabilities.PVFChecksum != hash || loginBody.Capabilities.Deployment != "external-gm-v1" || loginBody.Capabilities.CSRFToken == "" {
		t.Fatalf("unexpected embedded capabilities: %+v", loginBody.Capabilities)
	}
	if !loginBody.Capabilities.Features["query.cacheGeneration"] {
		t.Fatalf("missing embedded feature flag: %+v", loginBody.Capabilities.Features)
	}

	// Verify embedded CSRF token immediately authorizes a write without calling /api/v1/capabilities.
	writeReq := httptest.NewRequest(http.MethodPost, "/api/v1/settings/system", strings.NewReader(`{"carbonMode":true}`))
	writeReq.AddCookie(sessionCookie)
	writeReq.Header.Set("Content-Type", "application/json")
	writeReq.Header.Set("X-CSRF-Token", loginBody.Capabilities.CSRFToken)
	writeRec := httptest.NewRecorder()
	handler.ServeHTTP(writeRec, writeReq)
	if writeRec.Code != http.StatusOK || postSettingsCalls.Load() != 1 {
		t.Fatalf("embedded CSRF failed write check: status=%d calls=%d body=%s", writeRec.Code, postSettingsCalls.Load(), writeRec.Body.String())
	}

	// 2. Peer unavailable: login STILL succeeds cleanly without capabilities (never fails auth).
	peerHealthy.Store(false)
	loginReq2 := httptest.NewRequest(http.MethodPost, "/api/auth/login", strings.NewReader(`{"password":"`+password+`","remember":false}`))
	loginReq2.Header.Set("Content-Type", "application/json")
	loginRec2 := httptest.NewRecorder()
	handler.ServeHTTP(loginRec2, loginReq2)
	if loginRec2.Code != http.StatusOK {
		t.Fatalf("degraded login status=%d body=%s", loginRec2.Code, loginRec2.Body.String())
	}
	var degraded map[string]any
	if err := json.Unmarshal(loginRec2.Body.Bytes(), &degraded); err != nil {
		t.Fatal(err)
	}
	if degraded["success"] != true || degraded["authenticated"] != true {
		t.Fatalf("degraded login failed: %+v", degraded)
	}
	if _, hasCap := degraded["capabilities"]; hasCap {
		t.Fatalf("degraded login should omit capabilities when peer fails: %+v", degraded)
	}
}
