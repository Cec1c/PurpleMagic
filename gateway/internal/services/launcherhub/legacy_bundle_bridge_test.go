package launcherhub

import (
	"bytes"
	"context"
	"encoding/json"
	"io"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"

	"dnf90.local/gateway/internal/services/openlistdelivery"
)

func bridgeConfig() *LegacyBundleBridgeConfig {
	return &LegacyBundleBridgeConfig{Enabled: true, MaxConcurrent: 3, RateBytesPerSec: 196608, MaxWaiters: 16, WaitTimeoutSeconds: 12, RetryAfterSeconds: 5}
}

func TestLegacyBridgeRouteMatrix(t *testing.T) {
	for _, host := range []string{"cloudcube.wuxi.cn", "a.b.mini189.cn", "cdn.future.example.com"} {
		for _, enabled := range []bool{false, true} {
			h, _ := fixture(t)
			data := []byte("PK-test-bundle-content")
			hash := digest(data)
			h.state.Published.Launcher = &Bundle{Version: "1.2.0", SHA256: hash, Size: int64(len(data))}
			h.state.Published.Content = &Content{Endpoint: h.profile.ApiURL, Files: []File{{Path: "DNF.exe", Length: int64(len(data)), Sha256: hash, Downloadable: true}}}
			dir := t.TempDir()
			token := filepath.Join(dir, "token")
			registry := filepath.Join(dir, "registry.json")
			os.WriteFile(token, []byte("bridge-fixture-secret"), 0600)
			raw, _ := json.Marshal(map[string]openlistdelivery.Artifact{hash: {Path: "/test/" + hash + ".zip", Size: int64(len(data))}})
			os.WriteFile(registry, raw, 0600)
			upstream := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
				if r.Header.Get("Authorization") != "bridge-fixture-secret" || r.Header.Get("Cookie") != "" || r.Header.Get("X-CSRF-Token") != "" {
					t.Error("administrator credentials forwarded to OpenList")
				}
				json.NewEncoder(w).Encode(map[string]any{"code": 200, "data": map[string]any{"size": len(data), "name": hash + ".zip", "raw_url": "https://" + host + "/fixture?signature=fixture"}})
			}))
			defer upstream.Close()
			resolver, err := openlistdelivery.New(openlistdelivery.Config{Endpoint: upstream.URL, TokenFile: token, ArtifactsFile: registry, AllowedDownloadHosts: []string{"*.future.example.com"}})
			if err != nil {
				t.Fatal(err)
			}
			h.openlist = resolver
			cfg := bridgeConfig()
			cfg.Enabled = enabled
			h.bridgeLimiter, _ = newBridgeLimiter(cfg)
			for _, name := range []string{filepath.Join("bundles", hash+".zip"), filepath.Join("content-blobs", hash)} {
				p := filepath.Join(h.cfg.DataDir, name)
				os.MkdirAll(filepath.Dir(p), 0700)
				os.WriteFile(p, data, 0600)
			}
			// Probe an un-published registered candidate only on the private admin surface.
			saved := h.state.Published.Launcher
			h.state.Published.Launcher = nil
			cookie, csrf := auth(t, h, false)
			req := httptest.NewRequest("POST", "https://admin.example.test/admin/api/cloud-probe", strings.NewReader(`{"sha256":"`+hash+`","size":22}`))
			req.AddCookie(cookie)
			req.Header.Set("Content-Type", "application/json")
			req.Header.Set("X-CSRF-Token", csrf)
			req.Header.Set("Origin", "https://admin.example.test")
			before := h.state.Published.Sequence
			probe := httptest.NewRecorder()
			h.AdminHandler().ServeHTTP(probe, req)
			expected := 307
			if host == "cdn.future.example.com" {
				expected = 503
			}
			if probe.Code != expected || (expected == 307 && probe.Body.Len() != 0) || h.state.Published.Sequence != before {
				t.Fatal("private candidate probe", probe.Code, probe.Body.String())
			}
			public := httptest.NewRecorder()
			h.PublicHandler().ServeHTTP(public, httptest.NewRequest("GET", h.cfg.PublicPrefix+"/bundles/"+hash+".zip", nil))
			if public.Code != 404 {
				t.Fatal("probe broadened unpublished public route")
			}
			unknown := call(h.AdminHandler(), "POST", "/admin/api/cloud-probe", `{"sha256":"`+strings.Repeat("f", 64)+`","size":22}`, cookie, csrf, "https://admin.example.test")
			if unknown.Code != 503 || unknown.Header().Get("Location") != "" {
				t.Fatal("unknown object probe", unknown.Code)
			}
			noCSRF := call(h.AdminHandler(), "POST", "/admin/api/cloud-probe", `{"sha256":"`+hash+`","size":22}`, cookie, "", "https://admin.example.test")
			if noCSRF.Code != 403 {
				t.Fatal("probe CSRF bypass", noCSRF.Code)
			}
			h.state.Published.Launcher = saved
			for _, signed := range []bool{false, true} {
				if signed {
					h.state.Published.Profile.AllowedCloudDownloadHosts = []string{"*.future.example.com"}
				}
				for _, bundle := range []bool{false, true} {
					path := "/blobs/" + hash
					if bundle {
						path = h.cfg.PublicPrefix + "/bundles/" + hash + ".zip"
					}
					for _, cap := range []string{"", "unknown-v0", "tianyi-v1", "tianyi-v2", "multiple", "tianyi-v1,tianyi-v2"} {
						r := httptest.NewRequest("GET", path, nil)
						r.Header.Set(openlistdelivery.CapabilityHeader, cap)
						r.Header.Set("Range", "bytes=0-1")
						if cap == "multiple" {
							r.Header[http.CanonicalHeaderKey(openlistdelivery.CapabilityHeader)] = []string{"tianyi-v1", "tianyi-v1"}
						}
						w := httptest.NewRecorder()
						h.PublicHandler().ServeHTTP(w, r)
						want := 503
						if cap == "tianyi-v2" && (host != "cdn.future.example.com" || signed) || cap == "tianyi-v1" && host == "cloudcube.wuxi.cn" {
							want = 307
						}
						if cap == "tianyi-v1" && host != "cloudcube.wuxi.cn" && enabled && bundle {
							want = 206
						}
						if w.Code != want {
							t.Fatalf("host=%s enabled=%v signed=%v bundle=%v cap=%s got=%d want=%d", host, enabled, signed, bundle, cap, w.Code, want)
						}
						if w.Header().Get("Cache-Control") != "private, no-store" {
							t.Fatal("cache guard")
						}
						if want == 206 && (w.Body.String() != "PK" || w.Header().Get("Content-Range") != "bytes 0-1/22") {
							t.Fatal("range", w.Header(), w.Body.String())
						}
						if want == 503 && (w.Header().Get("Retry-After") != "3" || w.Header().Get("Location") != "" || bytes.Contains(w.Body.Bytes(), data)) {
							t.Fatal("unnegotiated bytes or redirect")
						}
					}
					w := httptest.NewRecorder()
					h.PublicHandler().ServeHTTP(w, httptest.NewRequest("HEAD", path, nil))
					if w.Code != 200 || w.Body.Len() != 0 || w.Header().Get("ETag") != `"`+hash+`"` {
						t.Fatal("HEAD")
					}
				}
			}
		}
	}
}

func waitBridgeQueue(t *testing.T, b *bridgeLimiter, n int) {
	t.Helper()
	deadline := time.Now().Add(time.Second)
	for time.Now().Before(deadline) {
		b.mu.Lock()
		size := len(b.queue)
		b.mu.Unlock()
		if size == n {
			return
		}
		time.Sleep(time.Millisecond)
	}
	t.Fatalf("bridge queue did not reach %d", n)
}
func TestLegacyBridgeFIFOAndCancellation(t *testing.T) {
	cfg := bridgeConfig()
	cfg.MaxConcurrent = 1
	cfg.MaxWaiters = 2
	b, err := newBridgeLimiter(cfg)
	if err != nil {
		t.Fatal(err)
	}
	if !b.acquire(context.Background()) {
		t.Fatal("initial slot")
	}
	first, second := make(chan bool, 1), make(chan bool, 1)
	ctx, cancel := context.WithCancel(context.Background())
	go func() { first <- b.acquire(ctx) }()
	waitBridgeQueue(t, b, 1)
	go func() { second <- b.acquire(context.Background()) }()
	waitBridgeQueue(t, b, 2)
	if b.acquire(context.Background()) {
		t.Fatal("unbounded waiters")
	}
	cancel()
	if <-first {
		t.Fatal("cancelled waiter acquired")
	}
	waitBridgeQueue(t, b, 1)
	b.release()
	if !<-second {
		t.Fatal("next waiter lost")
	}
	b.release()
	b.mu.Lock()
	active := b.active
	b.mu.Unlock()
	if active != 0 {
		t.Fatal("slot leaked")
	}
	// FIFO handoff cannot be stolen by a newly arriving request.
	if !b.acquire(context.Background()) {
		t.Fatal("initial")
	}
	go func() { first <- b.acquire(context.Background()) }()
	waitBridgeQueue(t, b, 1)
	go func() { second <- b.acquire(context.Background()) }()
	waitBridgeQueue(t, b, 2)
	b.release()
	if !<-first {
		t.Fatal("first lost")
	}
	select {
	case <-second:
		t.Fatal("second bypassed FIFO")
	default:
	}
	b.release()
	if !<-second {
		t.Fatal("second lost")
	}
	b.release()
}

func TestLegacyBridgeSharedRateAndWriter(t *testing.T) {
	b, _ := newBridgeLimiter(bridgeConfig())
	start := time.Now()
	var wg sync.WaitGroup
	for i := 0; i < 2; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			w := &bridgeWriter{output: httptest.NewRecorder(), limiter: b, ctx: context.Background()}
			if _, ok := any(w).(io.ReaderFrom); ok {
				t.Error("ReaderFrom bypass")
			}
			if _, err := io.Copy(w, strings.NewReader(strings.Repeat("x", 32768))); err != nil {
				t.Error(err)
			}
		}()
	}
	wg.Wait()
	if time.Since(start) < 200*time.Millisecond {
		t.Fatal("aggregate rate exceeded")
	}
	b.mu.Lock()
	b.tokens = 0
	b.updated = time.Now()
	b.mu.Unlock()
	ctx, cancel := context.WithCancel(context.Background())
	cancel()
	if b.take(ctx, 16384) == nil {
		t.Fatal("cancelled writer consumed tokens")
	}
}

func TestLegacyBridgeBusyAndQueueTimeout(t *testing.T) {
	cfg := bridgeConfig()
	cfg.MaxConcurrent = 1
	cfg.MaxWaiters = 1
	cfg.WaitTimeoutSeconds = 1
	b, err := newBridgeLimiter(cfg)
	if err != nil {
		t.Fatal(err)
	}
	if !b.acquire(context.Background()) {
		t.Fatal("initial slot")
	}
	done := make(chan bool, 1)
	start := time.Now()
	go func() { done <- b.acquire(context.Background()) }()
	waitBridgeQueue(t, b, 1)
	h := &Hub{bridgeLimiter: b}
	w := httptest.NewRecorder()
	w.Header().Set("Cache-Control", "private, no-store")
	h.bridgeBundle(w, httptest.NewRequest("GET", "/", nil), func(http.ResponseWriter) { t.Fatal("busy served bytes") })
	if w.Code != 503 || w.Header().Get("Retry-After") != "5" || w.Header().Get("Location") != "" {
		t.Fatal("busy response", w.Code, w.Header())
	}
	if <-done || time.Since(start) < 900*time.Millisecond {
		t.Fatal("queue timeout")
	}
	waitBridgeQueue(t, b, 0)
	b.release()
	if !b.acquire(context.Background()) {
		t.Fatal("timeout leaked slot")
	}
	b.release()
}
