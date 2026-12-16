package gmtool

import (
	"fmt"
	"net/http"
	"net/http/httptest"
	"net/url"
	"os"
	"path/filepath"
	"regexp"
	"strings"
	"testing"
)

const localConsoleDist = "../../../../gm-console/dist"

// Both opt-in local harnesses keep the root page and API while serving the
// current console build at the same prefix as the managed gateway.
func newLocalConsoleHandler(s *Server, webRoot string) (http.Handler, error) {
	index := filepath.Join(webRoot, "index.html")
	info, err := os.Stat(index)
	if err != nil {
		return nil, fmt.Errorf("gm-console/dist unavailable at %s; first run npm --prefix gm-console run build from the repository root: %w", index, err)
	}
	if !info.Mode().IsRegular() {
		return nil, fmt.Errorf("gm-console/dist index is not a regular file at %s; first run npm --prefix gm-console run build from the repository root", index)
	}
	s.www, err = newStaticHandler("wwwroot")
	if err != nil {
		return nil, err
	}
	mux := http.NewServeMux()
	mux.Handle("GET /console/", http.StripPrefix("/console/", newConsoleStaticHandler(webRoot)))
	mux.Handle("/", s.routes())
	return mux, nil
}

func TestLocalConsoleHandler(t *testing.T) {
	t.Run("pages_assets_and_api", func(t *testing.T) {
		dist := filepath.Join(t.TempDir(), "gm-console", "dist")
		if err := os.MkdirAll(filepath.Join(dist, "assets"), 0700); err != nil {
			t.Fatal(err)
		}
		html := `<html><script type="module" src="./assets/index-12345678.js"></script></html>`
		js := `window.consoleFixture = true;`
		for name, body := range map[string]string{"index.html": html, "assets/index-12345678.js": js} {
			if err := os.WriteFile(filepath.Join(dist, name), []byte(body), 0600); err != nil {
				t.Fatal(err)
			}
		}
		handler, err := newLocalConsoleHandler(&Server{}, dist)
		if err != nil {
			t.Fatal(err)
		}
		get := func(path string, status int) string {
			t.Helper()
			response := httptest.NewRecorder()
			handler.ServeHTTP(response, httptest.NewRequest(http.MethodGet, path, nil))
			if response.Code != status {
				t.Fatalf("GET %s: got %d, want %d: %s", path, response.Code, status, response.Body.String())
			}
			return response.Body.String()
		}
		get("/", http.StatusOK)
		page := get("/console/", http.StatusOK)
		if page != html {
			t.Fatalf("console did not serve the current build: %s", page)
		}
		match := regexp.MustCompile(`<script[^>]+src="([^"]+)"`).FindStringSubmatch(page)
		if len(match) != 2 {
			t.Fatal("console HTML has no script reference")
		}
		asset, err := (&url.URL{Path: "/console/"}).Parse(match[1])
		if err != nil {
			t.Fatal(err)
		}
		if body := get(asset.String(), http.StatusOK); body != js {
			t.Fatalf("console script mismatch: %s", body)
		}
		get("/api/v1/accounts", http.StatusUnauthorized)
	})
	for _, state := range []string{"missing_dist", "missing_index", "index_directory"} {
		t.Run(state, func(t *testing.T) {
			dist := filepath.Join(t.TempDir(), "gm-console", "dist")
			if state != "missing_dist" {
				directory := dist
				if state == "index_directory" {
					directory = filepath.Join(dist, "index.html")
				}
				if err := os.MkdirAll(directory, 0700); err != nil {
					t.Fatal(err)
				}
			}
			handler, err := newLocalConsoleHandler(&Server{}, dist)
			if handler != nil || err == nil || !strings.Contains(err.Error(), "npm --prefix gm-console run build") {
				t.Fatalf("missing build must fail with build instructions: handler=%v err=%v", handler, err)
			}
		})
	}
}
