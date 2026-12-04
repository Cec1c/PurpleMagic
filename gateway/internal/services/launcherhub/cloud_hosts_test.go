package launcherhub

import (
	"bytes"
	"crypto"
	"crypto/rsa"
	"crypto/sha256"
	"encoding/base64"
	"encoding/json"
	"net/http/httptest"
	"os"
	"path/filepath"
	"reflect"
	"strings"
	"testing"
)

func TestCloudHostsPublication(t *testing.T) {
	h, key := fixture(t)
	cookie, csrf := auth(t, h, false)
	capReq := httptest.NewRequest("GET", "/admin/api/state", nil)
	capReq.Header.Set("Authorization", "Bearer "+testToken)
	capW := httptest.NewRecorder()
	h.AdminHandler().ServeHTTP(capW, capReq)
	var caps map[string]any
	if json.Unmarshal(capW.Body.Bytes(), &caps) != nil || caps["cloudDeliveryV2"] != true {
		t.Fatal("missing delivery capability")
	}
	before := h.state.Published
	rev := cloudHostsRevision(before.Profile)
	write := func(body, revision, token string) *httptest.ResponseRecorder {
		r := httptest.NewRequest("PUT", "https://admin.example.test/admin/api/cloud-hosts", strings.NewReader(body))
		r.AddCookie(cookie)
		r.Header.Set("Content-Type", "application/json")
		r.Header.Set("Origin", "https://admin.example.test")
		r.Header.Set("X-CSRF-Token", token)
		if revision != "" {
			r.Header.Set("If-Match", `"`+revision+`"`)
		}
		w := httptest.NewRecorder()
		h.AdminHandler().ServeHTTP(w, r)
		return w
	}
	body := `{"allowedCloudDownloadHosts":["*.ctyunxs.cn"]}`
	if w := write(body, rev, ""); w.Code != 403 {
		t.Fatal("CSRF", w.Code)
	}
	if w := write(body, "", csrf); w.Code != 428 {
		t.Fatal("missing revision", w.Code)
	}
	if w := write(body, rev, csrf); w.Code != 200 {
		t.Fatal(w.Code, w.Body.String())
	}
	expected := before
	expected.Profile.AllowedCloudDownloadHosts = []string{"*.ctyunxs.cn"}
	expected.Sequence++
	if !reflect.DeepEqual(expected, h.state.Published) {
		t.Fatal("unrelated publication changed")
	}
	if w := write(body, rev, csrf); w.Code != 409 {
		t.Fatal("stale revision accepted")
	}
	if w := write(body, cloudHostsRevision(expected.Profile), csrf); w.Code != 200 || h.state.Published.Sequence != expected.Sequence {
		t.Fatal("no-op bumped sequence")
	}
	for _, bad := range []string{`{}`, `{"allowedCloudDownloadHosts":null}`, `{"allowedCloudDownloadHosts":["*.com.cn"]}`, `{"allowedCloudDownloadHosts":["127.0.0.1"]}`, `{"allowedCloudDownloadHosts":[],"ExeSha256":"bad"}`} {
		if w := write(bad, rev, csrf); w.Code != 400 {
			t.Fatal("bad input", w.Code, bad)
		}
	}
	restarted, err := New(h.cfg)
	if err != nil {
		t.Fatal(err)
	}
	if !reflect.DeepEqual(restarted.state.Published, expected) {
		t.Fatal("lost durable state")
	}
	w := httptest.NewRecorder()
	restarted.PublicHandler().ServeHTTP(w, httptest.NewRequest("GET", "/launcher/v2/bootstrap.json", nil))
	var env Envelope
	json.Unmarshal(w.Body.Bytes(), &env)
	payload, _ := base64.StdEncoding.DecodeString(env.Payload)
	sig, _ := base64.StdEncoding.DecodeString(env.Signature)
	hash := sha256.Sum256(payload)
	if rsa.VerifyPSS(&key.PublicKey, crypto.SHA256, hash[:], sig, &rsa.PSSOptions{SaltLength: rsa.PSSSaltLengthEqualsHash}) != nil {
		t.Fatal("PSS signature")
	}
	var doc Bootstrap
	json.Unmarshal(payload, &doc)
	if !reflect.DeepEqual(doc, expected) {
		t.Fatal("signed hosts not published")
	}
	for _, method := range []string{"GET", "PUT"} {
		w := httptest.NewRecorder()
		h.PublicHandler().ServeHTTP(w, httptest.NewRequest(method, "/admin/api/cloud-hosts", strings.NewReader(body)))
		if w.Code != 404 {
			t.Fatal("public admin exposure")
		}
	}
	h.cfg.PublicPrefix = "/launcher/anticheat/v2"
	if w := write(body, cloudHostsRevision(expected.Profile), csrf); w.Code != 403 {
		t.Fatal("protected authoring accepted", w.Code)
	}
}

func TestCloudHostsSaveFailureAndProbeAdmission(t *testing.T) {
	h, _ := fixture(t)
	cookie, csrf := auth(t, h, false)
	for _, path := range []string{"cloud-hosts", "cloud-probe"} {
		method := "PUT"
		if path == "cloud-probe" {
			method = "POST"
		}
		w := call(h.AdminHandler(), method, "/admin/api/"+path, `{}`, nil, "", "https://admin.example.test")
		if w.Code != 401 {
			t.Fatal("unauthenticated admin", path, w.Code)
		}
	}
	before := h.state.Published
	originalDir := h.cfg.DataDir
	file := filepath.Join(t.TempDir(), "not-a-directory")
	if err := os.WriteFile(file, []byte("fixture"), 0600); err != nil {
		t.Fatal(err)
	}
	h.cfg.DataDir = file
	req := httptest.NewRequest("PUT", "https://admin.example.test/admin/api/cloud-hosts", strings.NewReader(`{"allowedCloudDownloadHosts":["*.future.example.com"]}`))
	req.Header.Set("Authorization", "Bearer "+testToken)
	req.Header.Set("Content-Type", "application/json")
	req.Header.Set("If-Match", `"`+cloudHostsRevision(before.Profile)+`"`)
	w := httptest.NewRecorder()
	h.AdminHandler().ServeHTTP(w, req)
	h.cfg.DataDir = originalDir
	if w.Code != 500 || !reflect.DeepEqual(before, h.state.Published) {
		t.Fatal("failed save mutated publication", w.Code)
	}
	for _, tc := range []struct {
		body   string
		status int
	}{
		{`{"sha256":"` + strings.Repeat("a", 64) + `","size":22}`, 503},
		{`{"sha256":"bad","size":22}`, 400}, {`{"sha256":"` + strings.Repeat("a", 64) + `","size":0}`, 400},
	} {
		w = call(h.AdminHandler(), "POST", "/admin/api/cloud-probe", tc.body, cookie, csrf, "https://admin.example.test")
		if w.Code != tc.status || w.Header().Get("Location") != "" || !reflect.DeepEqual(before, h.state.Published) {
			t.Fatal("probe admission", w.Code)
		}
	}
}

func TestAPPPublicationPreservesCloudHosts(t *testing.T) {
	h, _ := fixture(t)
	h.profile.AllowedCloudDownloadHosts = []string{"*.initial.example.com"}
	for i, version := range []string{"1.2.0", "1.2.1"} {
		if i == 1 {
			h.state.Published.Profile.AllowedCloudDownloadHosts = []string{"*.daytwo.example.com"}
		}
		req := httptest.NewRequest("POST", "https://admin.example.test/admin/api/bundle/"+version, bytes.NewReader(bundleFixture(t, "")))
		req.Header.Set("Authorization", "Bearer "+testToken)
		req.Header.Set("Content-Type", "application/zip")
		w := httptest.NewRecorder()
		h.AdminHandler().ServeHTTP(w, req)
		want := "*.initial.example.com"
		if i == 1 {
			want = "*.daytwo.example.com"
		}
		if w.Code != 200 || !reflect.DeepEqual(h.state.Published.Profile.AllowedCloudDownloadHosts, []string{want}) {
			t.Fatal("APP erased hosts", w.Code, w.Body.String())
		}
	}
}
