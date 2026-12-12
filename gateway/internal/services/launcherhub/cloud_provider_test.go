package launcherhub

import (
	"context"
	"dnf90.local/gateway/internal/services/baidudelivery"
	"dnf90.local/gateway/internal/services/openlistdelivery"
	"encoding/json"
	"errors"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
)

type backupFixture struct {
	artifacts map[string]int64
	fail      bool
	calls     atomic.Int32
	fresh     atomic.Int32
}

func (b *backupFixture) Has(hash string, size int64) bool {
	known, ok := b.artifacts[hash]
	return ok && known == size
}
func (b *backupFixture) Resolve(ctx context.Context, hash string, size int64, fresh bool) (string, error) {
	b.calls.Add(1)
	if fresh {
		b.fresh.Add(1)
	}
	if err := ctx.Err(); err != nil {
		return "", err
	}
	if b.fail || !b.Has(hash, size) {
		return "", errors.New("synthetic provider failure")
	}
	return "https://cdn.baidupcs.com/fixture", nil
}

type cloudRouteFixture struct {
	h       *Hub
	hash    string
	paths   []string
	backup  *backupFixture
	primary atomic.Int32
}

func newCloudRouteFixture(t *testing.T, primary, backup string) *cloudRouteFixture {
	t.Helper()
	h, _ := fixture(t)
	raw := []byte("immutable-origin-fixture")
	hash := digest(raw)
	f := &cloudRouteFixture{h: h, hash: hash, paths: []string{h.cfg.PublicPrefix + "/bundles/" + hash + ".zip", "/blobs/" + hash}}
	h.state.Published.Launcher = &Bundle{Version: "1.2.0", SHA256: hash, Size: int64(len(raw))}
	h.state.Published.Content = &Content{Endpoint: h.profile.ApiURL, Files: []File{{Path: "DNF.exe", Length: int64(len(raw)), Sha256: hash, Downloadable: true}}}
	for _, name := range []string{filepath.Join("bundles", hash+".zip"), filepath.Join("content-blobs", hash)} {
		name = filepath.Join(h.cfg.DataDir, name)
		if err := os.MkdirAll(filepath.Dir(name), 0700); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(name, raw, 0600); err != nil {
			t.Fatal(err)
		}
	}
	if primary != "" {
		upstream := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			f.primary.Add(1)
			if primary == "failed" {
				http.Error(w, "synthetic failure", http.StatusServiceUnavailable)
				return
			}
			json.NewEncoder(w).Encode(map[string]any{"code": 200, "data": map[string]any{"size": len(raw), "name": hash + ".zip", "raw_url": "https://fixture.mini189.cn/content"}})
		}))
		t.Cleanup(upstream.Close)
		dir := t.TempDir()
		token, registry := filepath.Join(dir, "token"), filepath.Join(dir, "artifacts.json")
		if err := os.WriteFile(token, []byte("synthetic-openlist-token"), 0600); err != nil {
			t.Fatal(err)
		}
		data, _ := json.Marshal(map[string]openlistdelivery.Artifact{hash: {Path: "/fixture/" + hash + ".zip", Size: int64(len(raw))}})
		if err := os.WriteFile(registry, data, 0600); err != nil {
			t.Fatal(err)
		}
		var err error
		h.openlist, err = openlistdelivery.New(openlistdelivery.Config{Endpoint: upstream.URL, TokenFile: token, ArtifactsFile: registry})
		if err != nil {
			t.Fatal(err)
		}
	}
	if backup != "" {
		f.backup = &backupFixture{artifacts: map[string]int64{}, fail: backup == "failed"}
		if backup != "missing" {
			f.backup.artifacts[hash] = int64(len(raw))
		}
		h.baidu = f.backup
	}
	return f
}

type cloudResponse struct {
	*httptest.ResponseRecorder
	writes int
}

func (w *cloudResponse) WriteHeader(code int) {
	w.writes++
	w.ResponseRecorder.WriteHeader(code)
}
func (w *cloudResponse) Write(data []byte) (int, error) {
	if w.writes == 0 {
		w.WriteHeader(http.StatusOK)
	}
	return w.ResponseRecorder.Write(data)
}

func (f *cloudRouteFixture) request(method, path string, provider []string, fresh, baidu bool, primaryCapability string) *cloudResponse {
	r := httptest.NewRequest(method, f.h.profile.ApiURL+path, nil)
	for _, value := range provider {
		r.Header.Add(cloudProviderHeader, value)
	}
	if fresh {
		r.Header.Set("X-DNF90-Refresh-Link", "1")
	}
	if baidu {
		r.Header.Set(baidudelivery.CapabilityHeader, baidudelivery.Capability)
	}
	r.Header.Set(openlistdelivery.CapabilityHeader, primaryCapability)
	w := &cloudResponse{ResponseRecorder: httptest.NewRecorder()}
	f.h.PublicHandler().ServeHTTP(w, r)
	return w
}

func checkCloudResponse(t *testing.T, w *cloudResponse, code int, used string) {
	t.Helper()
	header := w.Result().Header // Inspect headers actually committed, not late mutations.
	if w.Code != code || header.Get(cloudProviderUsedHeader) != used || w.writes != 1 {
		t.Fatalf("status=%d used=%q writes=%d; want %d/%q/1", w.Code, header.Get(cloudProviderUsedHeader), w.writes, code, used)
	}
	if !strings.Contains(strings.Join(header.Values("Vary"), ","), cloudProviderHeader) {
		t.Fatal("provider selection absent from Vary")
	}
	if code == 307 && ((used == "baidu" && header.Get("Location") != "https://cdn.baidupcs.com/fixture") || (used == "openlist" && header.Get("Location") != "https://fixture.mini189.cn/content")) {
		t.Fatal("wrong provider URL", header.Get("Location"))
	}
	if code >= 400 && (header.Get("Location") != "" || used != "" || strings.Contains(w.Body.String(), "immutable-origin-fixture")) {
		t.Fatal("failed cloud route leaked a location, provider, or origin payload")
	}
	if code == 503 && header.Get("Retry-After") != "3" && header.Get("Retry-After") != "5" {
		t.Fatal("missing bounded retry hint")
	}
}

func TestCloudProviderConfigurationMatrix(t *testing.T) {
	for _, cfg := range []struct{ name, primary, backup string }{{"dual", "ready", "ready"}, {"primary-only", "ready", ""}, {"backup-only", "", "ready"}, {"direct", "", ""}} {
		t.Run(cfg.name, func(t *testing.T) {
			f := newCloudRouteFixture(t, cfg.primary, cfg.backup)
			for _, selection := range []struct {
				name   string
				values []string
			}{{"absent", nil}, {"empty", []string{""}}, {"auto", []string{"auto"}}, {"primary", []string{"primary"}}, {"backup", []string{"backup"}}} {
				t.Run(selection.name, func(t *testing.T) {
					code, used := 307, "openlist"
					switch {
					case cfg.name == "direct":
						code, used = 200, ""
					case selection.name == "backup":
						used = "baidu"
						if cfg.backup == "" {
							code, used = 503, ""
						}
					case selection.name == "primary" && cfg.primary == "":
						code, used = 503, ""
					case cfg.primary == "":
						used = "baidu"
					}
					for _, path := range f.paths {
						w := f.request("GET", path, selection.values, false, true, openlistdelivery.CapabilityV2)
						checkCloudResponse(t, w, code, used)
						if code == 200 && w.Body.String() != "immutable-origin-fixture" {
							t.Fatal("direct delivery changed")
						}
						w = f.request("HEAD", path, selection.values, true, false, "")
						checkCloudResponse(t, w, 200, "")
						if w.Body.Len() != 0 || w.Result().Header.Get("ETag") != `"`+f.hash+`"` || w.Result().Header.Get("Content-Length") != "24" {
							t.Fatal("HEAD metadata changed")
						}
					}
				})
			}
		})
	}
}

func TestCloudProviderRefreshAndFailover(t *testing.T) {
	for _, tc := range []struct {
		name, primary, backup       string
		selection                   []string
		fresh, capability           bool
		code                        int
		used                        string
		primaryCalled, backupCalled bool
	}{
		{"legacy-refresh", "ready", "ready", nil, true, true, 307, "baidu", false, true},
		{"legacy-backup-failure", "ready", "failed", nil, true, true, 307, "openlist", true, true},
		{"legacy-backup-missing", "ready", "missing", nil, true, true, 307, "openlist", true, false},
		{"legacy-no-capability", "ready", "ready", nil, true, false, 307, "openlist", true, false},
		{"explicit-empty", "ready", "ready", []string{""}, true, true, 307, "openlist", true, false},
		{"explicit-auto", "ready", "ready", []string{"auto"}, true, true, 307, "openlist", true, false},
		{"explicit-primary", "ready", "ready", []string{"primary"}, true, true, 307, "openlist", true, false},
		{"auto-failover", "failed", "ready", []string{"auto"}, false, true, 307, "baidu", true, true},
		{"default-failover", "failed", "ready", nil, false, true, 307, "baidu", true, true},
		{"primary-failure", "failed", "ready", []string{"primary"}, true, true, 503, "", true, false},
		{"backup-failure", "ready", "failed", []string{"backup"}, false, true, 503, "", false, true},
		{"backup-no-capability", "ready", "ready", []string{"backup"}, false, false, 503, "", false, false},
		{"backup-missing", "ready", "missing", []string{"backup"}, false, true, 503, "", false, false},
		{"both-fail", "failed", "failed", []string{"auto"}, false, true, 503, "", true, true},
		{"legacy-both-fail", "failed", "failed", nil, true, true, 503, "", true, true},
	} {
		t.Run(tc.name, func(t *testing.T) {
			f := newCloudRouteFixture(t, tc.primary, tc.backup)
			for _, path := range f.paths {
				checkCloudResponse(t, f.request("GET", path, tc.selection, tc.fresh, tc.capability, openlistdelivery.CapabilityV2), tc.code, tc.used)
			}
			if (f.primary.Load() != 0) != tc.primaryCalled || (f.backup.calls.Load() != 0) != tc.backupCalled {
				t.Fatal("unexpected provider resolution")
			}
			if tc.backupCalled && (f.backup.calls.Load() != 2 || (f.backup.fresh.Load() != 0) != tc.fresh) {
				t.Fatal("duplicate backup attempt or lost refresh hint")
			}
		})
	}
}

func TestCloudProviderInvalidSelectionAndUnpublished(t *testing.T) {
	for _, configured := range []bool{false, true} {
		primary, backup := "", ""
		if configured {
			primary, backup = "ready", "ready"
		}
		f := newCloudRouteFixture(t, primary, backup)
		for _, values := range [][]string{{"unknown"}, {"AUTO"}, {" auto"}, {"auto,backup"}, {"auto", "auto"}, {"", ""}, {"primary", "backup"}} {
			for _, method := range []string{"GET", "HEAD"} {
				for _, path := range f.paths {
					checkCloudResponse(t, f.request(method, path, values, true, true, openlistdelivery.CapabilityV2), 400, "")
				}
			}
		}
		for _, path := range f.paths {
			w := f.request("GET", strings.ReplaceAll(path, f.hash, strings.Repeat("e", 64)), []string{"backup"}, true, true, openlistdelivery.CapabilityV2)
			if w.Code != 404 || w.Result().Header.Get("Location") != "" {
				t.Fatal("unpublished object reached cloud routing")
			}
		}
		if f.primary.Load() != 0 || (f.backup != nil && f.backup.calls.Load() != 0) {
			t.Fatal("invalid request reached provider")
		}
	}
}

func TestCloudProviderLegacyBridgeObservation(t *testing.T) {
	f := newCloudRouteFixture(t, "ready", "failed")
	f.h.bridgeLimiter, _ = newBridgeLimiter(bridgeConfig())
	checkCloudResponse(t, f.request("GET", f.paths[0], nil, true, true, openlistdelivery.CapabilityV1), 200, "bridge")
	checkCloudResponse(t, f.request("GET", f.paths[1], nil, true, true, openlistdelivery.CapabilityV1), 503, "")
	// A response error after acquiring the bridge must not advertise success.
	r := httptest.NewRequest("GET", "https://launcher.example.test/fixture", nil)
	r.Header.Set(openlistdelivery.CapabilityHeader, openlistdelivery.CapabilityV1)
	w := &cloudResponse{ResponseRecorder: httptest.NewRecorder()}
	f.h.routeCloudArtifact(w, r, f.hash, 24, func(out http.ResponseWriter) { http.Error(out, "fixture missing", 404) })
	checkCloudResponse(t, w, 404, "")
	cfg := bridgeConfig()
	cfg.MaxConcurrent, cfg.MaxWaiters = 1, 0
	f.h.bridgeLimiter, _ = newBridgeLimiter(cfg)
	if !f.h.bridgeLimiter.acquire(context.Background()) {
		t.Fatal("bridge slot unavailable")
	}
	defer f.h.bridgeLimiter.release()
	checkCloudResponse(t, f.request("GET", f.paths[0], nil, true, true, openlistdelivery.CapabilityV1), 503, "")
}

func TestCloudProviderConcurrentSelectionsAndObjectIsolation(t *testing.T) {
	f := newCloudRouteFixture(t, "ready", "ready")
	// A missing backup identity is a per-object decision, not a session disable.
	w := &cloudResponse{ResponseRecorder: httptest.NewRecorder()}
	r := httptest.NewRequest("GET", "https://launcher.example.test/fixture", nil)
	r.Header.Set(cloudProviderHeader, "backup")
	r.Header.Set(baidudelivery.CapabilityHeader, baidudelivery.Capability)
	f.h.routeCloudArtifact(w, r, strings.Repeat("e", 64), 24)
	checkCloudResponse(t, w, 503, "")
	var wg sync.WaitGroup
	for i := 0; i < 64; i++ {
		wg.Add(1)
		go func(i int) {
			defer wg.Done()
			selection, used := []string{"primary"}, "openlist"
			if i%2 == 0 {
				selection, used = nil, "baidu"
			}
			checkCloudResponse(t, f.request("GET", f.paths[i%2], selection, true, true, openlistdelivery.CapabilityV2), 307, used)
		}(i)
	}
	wg.Wait()
	if f.backup.calls.Load() != 32 || f.backup.fresh.Load() != 32 {
		t.Fatal("concurrent request routing crossed provider policies")
	}
}
