package launcherhub

import (
	"dnf90.local/gateway/internal/services/baidudelivery"
	"dnf90.local/gateway/internal/services/openlistdelivery"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
)

func TestCloudOnlyProfileValidation(t *testing.T) {
	for _, value := range []string{"", "direct-or-cloud", "cloud-only"} {
		if (Profile{DownloadTransportPolicy: value}).validateDirectory() != nil {
			t.Fatal("valid policy rejected", value)
		}
	}
	for _, value := range []string{"unknown", "CLOUD-ONLY", " cloud-only"} {
		if (Profile{DownloadTransportPolicy: value}).validateDirectory() == nil {
			t.Fatal("unknown policy accepted", value)
		}
	}
	h, _ := fixture(t)
	p := h.profile
	p.DownloadTransportPolicy = "cloud-only"
	raw, _ := json.Marshal(p)
	os.WriteFile(h.cfg.ProfileFile, raw, 0600)
	if _, err := New(h.cfg); err == nil {
		t.Fatal("cloud-only gateway started without a provider")
	}
}

func TestCloudArtifactRouteMatrix(t *testing.T) {
	for _, prefix := range []string{"/launcher/v2", "/launcher/anticheat/v2"} {
		for _, provider := range []string{"openlist", "baidu"} {
			t.Run(prefix+"/"+provider, func(t *testing.T) {
				h, _ := fixture(t)
				h.cfg.PublicPrefix = prefix
				raw := []byte("origin-only-bytes-must-never-be-served")
				hash := digest(raw)
				missing := strings.Repeat("d", 64)
				h.state.Published.Launcher = &Bundle{Version: "1.2.0", URL: h.profile.ApiURL + prefix + "/bundles/" + hash + ".zip", Size: int64(len(raw)), SHA256: hash}
				h.state.Published.Content = &Content{Endpoint: h.profile.ApiURL, Files: []File{{Path: "DNF.exe", Length: int64(len(raw)), Sha256: hash, Downloadable: true}}}
				for _, name := range []string{filepath.Join("bundles", hash+".zip"), filepath.Join("bundles", missing+".zip"), filepath.Join("content-blobs", hash), filepath.Join("content-blobs", missing)} {
					p := filepath.Join(h.cfg.DataDir, name)
					os.MkdirAll(filepath.Dir(p), 0700)
					os.WriteFile(p, raw, 0600)
				}
				var upstream atomic.Int32
				srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
					upstream.Add(1)
					http.Error(w, "fixture upstream unavailable", 503)
				}))
				defer srv.Close()
				dir := t.TempDir()
				registry := filepath.Join(dir, "registry.json")
				if provider == "openlist" {
					token := filepath.Join(dir, "token")
					os.WriteFile(token, []byte("synthetic-token"), 0600)
					b, _ := json.Marshal(map[string]openlistdelivery.Artifact{hash: {Path: "/fixture/" + hash + ".zip", Size: int64(len(raw))}})
					os.WriteFile(registry, b, 0600)
					resolver, err := openlistdelivery.New(openlistdelivery.Config{Endpoint: srv.URL, TokenFile: token, ArtifactsFile: registry})
					if err != nil {
						t.Fatal(err)
					}
					h.openlist = resolver
				} else {
					credentials := filepath.Join(dir, "credentials")
					os.WriteFile(credentials, []byte(`{"AccessToken":"synthetic-access","RefreshToken":"synthetic-refresh"}`), 0600)
					b, _ := json.Marshal(map[string]baidudelivery.Artifact{missing: {FSID: 1, Path: "/fixture/unused", Size: int64(len(raw))}})
					os.WriteFile(registry, b, 0600)
					resolver, err := baidudelivery.New(baidudelivery.Config{CredentialsFile: credentials, ArtifactsFile: registry})
					if err != nil {
						t.Fatal(err)
					}
					h.baidu = resolver
				}
				originBodies := 0
				for _, path := range []string{prefix + "/bundles/" + hash + ".zip", "/blobs/" + hash} {
					for _, mode := range []string{"", "unknown", "supported"} {
						req := httptest.NewRequest("GET", h.profile.ApiURL+path, nil)
						req.Header.Set(openlistdelivery.CapabilityHeader, mode)
						req.Header.Set(baidudelivery.CapabilityHeader, mode)
						if mode == "supported" {
							req.Header.Set(openlistdelivery.CapabilityHeader, openlistdelivery.Capability)
							req.Header.Set(baidudelivery.CapabilityHeader, baidudelivery.Capability)
						}
						w := httptest.NewRecorder()
						h.PublicHandler().ServeHTTP(w, req)
						if strings.Contains(w.Body.String(), string(raw)) {
							originBodies++
						}
						if w.Code != 503 || w.Header().Get("Retry-After") == "" || w.Header().Get("Cache-Control") != "private, no-store" || w.Header().Get("Vary") == "" {
							t.Fatal("cloud route fell through", path, mode, w.Code)
						}
					}
					req := httptest.NewRequest("HEAD", h.profile.ApiURL+path, nil)
					w := httptest.NewRecorder()
					h.PublicHandler().ServeHTTP(w, req)
					if w.Code != 200 || w.Body.Len() != 0 {
						t.Fatal("published HEAD changed", path, w.Code)
					}
				}
				if originBodies != 0 {
					t.Fatal("origin payload escaped cloud interception")
				}
				if provider == "openlist" && upstream.Load() != 2 {
					t.Fatal("route retries bypassed per-hash failure cooldown", upstream.Load())
				}
				for _, method := range []string{"GET", "HEAD"} {
					for _, path := range []string{prefix + "/bundles/" + missing + ".zip", "/blobs/" + missing} {
						w := httptest.NewRecorder()
						h.PublicHandler().ServeHTTP(w, httptest.NewRequest(method, h.profile.ApiURL+path, nil))
						if w.Code != 404 {
							t.Fatal("unpublished object hidden by cloud route", method, path, w.Code)
						}
					}
					w := httptest.NewRecorder()
					h.PublicHandler().ServeHTTP(w, httptest.NewRequest(method, h.profile.ApiURL+prefix+"/bootstrap.json", nil))
					if w.Code != 200 || (method == "HEAD" && w.Body.Len() != 0) || (method == "GET" && w.Body.Len() == 0) {
						t.Fatal("bootstrap small manifest intercepted", method, w.Code)
					}
				}
			})
		}
	}
}
