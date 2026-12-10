package gmtool

import (
	"context"
	"encoding/json"
	"io"
	"net/http"
	"net/http/httptest"
	"net/url"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"

	"dnf90.local/gateway/internal/servicehttp"
)

func s5TestJSON(w http.ResponseWriter, v any) {
	w.Header().Set("Content-Type", "application/json")
	json.NewEncoder(w).Encode(v)
}
func s5TestProvider(t *testing.T, handle http.HandlerFunc) (*S5A9Provider, *atomic.Int64) {
	t.Helper()
	t.Setenv("PURPLEMAGIC_S5A9_ADMIN_TOKEN", "")
	calls := new(atomic.Int64)
	up := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		calls.Add(1)
		if r.Header.Get("X-GM-Token") != strings.Repeat("u", 40) || r.Header.Get("X-GM-Request") != "1" || r.Header.Get("Cookie") != "" || r.Header.Get("Authorization") != "" {
			t.Error("upstream identity boundary")
			w.WriteHeader(403)
			s5TestJSON(w, s5Object{"error": "unauthorized"})
			return
		}
		if r.URL.Path == "/api/admin/v1/meta" {
			s5TestJSON(w, s5Object{"contractVersion": "s5a9-admin-v1", "gameLine": "s5a9", "maxLevel": 95, "pvfChecksum": strings.Repeat("a", 64), "capabilities": s5Object{"accounts": true, "characters": true, "mail": true, "inventory": true, "broadcast": true, "catalog": true, "idempotency": true, "banMutate": true, "expectedCharacterId": true, "questCatalog": true}})
			return
		}
		handle(w, r)
	}))
	t.Cleanup(up.Close)
	p, e := NewS5A9Provider(context.Background(), S5A9Config{up.URL, strings.Repeat("u", 40), strings.Repeat("s", 40), strings.Repeat("a", 64)})
	if e != nil {
		t.Fatal(e)
	}
	t.Cleanup(p.Close)
	return p, calls
}
func s5TestRequest(t *testing.T, p *S5A9Provider, method, path string, body any, key string) *httptest.ResponseRecorder {
	t.Helper()
	raw, _ := json.Marshal(body)
	r := httptest.NewRequest(method, path, strings.NewReader(string(raw)))
	r.Header.Set("Authorization", "Bearer "+p.config.ServiceToken)
	r.Header.Set("X-PurpleMagic-Protocol", servicehttp.Version)
	r.Header.Set("X-PVF-SHA256", p.config.PVFSHA256)
	if key != "" {
		r.Header.Set("Idempotency-Key", key)
	}
	w := httptest.NewRecorder()
	p.Handler().ServeHTTP(w, r)
	return w
}
func s5TestData(t *testing.T, w *httptest.ResponseRecorder) s5Object {
	t.Helper()
	if w.Code != 200 {
		t.Fatalf("status %d: %s", w.Code, w.Body.String())
	}
	var v s5Object
	if s5Decode(w.Body.Bytes(), &v) != nil {
		t.Fatal(w.Body.String())
	}
	return v
}

func TestS5A9ReadMappingsAndPagination(t *testing.T) {
	p, _ := s5TestProvider(t, func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/api/admin/v1/dashboard":
			s5TestJSON(w, s5Object{"observedAt": "2026-01-01T00:00:00Z", "totalAccounts": 7, "totalCharacters": 8, "online": 2, "disabledAccounts": 3, "runtimeBannedAccounts": 4, "recent24Hours": s5Object{"activeAccounts": 5}})
		case "/api/online":
			s5TestJSON(w, []s5Object{{"account": "alpha", "characterId": 101}})
		case "/api/admin/v1/accounts":
			if r.URL.Query().Get("pageSize") != "1" || r.URL.Query().Get("q") != "alpha" {
				t.Error(r.URL.String())
			}
			s5TestJSON(w, s5Object{"items": []s5Object{{"accountId": "alpha", "username": "alpha", "characters": 2, "disabled": true, "revision": 3}}, "total": 2, "page": r.URL.Query().Get("page")})
		case "/api/admin/v1/characters":
			s5TestJSON(w, s5Object{"items": []s5Object{{"id": 101, "accountId": "alpha", "name": "Hero", "job": 15, "growType": 1, "level": 95, "gold": 50, "revision": 7}}, "total": 1})
		case "/api/items/search":
			if r.URL.Query().Get("kind") != "e" {
				t.Error("kind was not mapped")
			}
			s5TestJSON(w, s5Object{"items": []s5Object{{"id": 7, "name": "Fixture", "equipment": true, "minLevel": 95}}, "total": 1})
		case "/api/admin/v1/quests":
			s5TestJSON(w, s5Object{"items": []s5Object{{"id": 10, "name": "Quest", "minLevel": 95, "grade": "epic"}}, "total": 1, "catalogAvailable": true})
		default:
			t.Error(r.URL.String())
			w.WriteHeader(404)
		}
	})
	cap := s5Map(s5TestData(t, s5TestRequest(t, p, "GET", "/api/v1/capabilities", nil, ""))["data"])
	if cap["gameLine"] != "s5a9" || s5Int(cap["maxLevel"]) != 95 || cap["pvfChecksum"] != p.config.PVFSHA256 {
		t.Fatal(cap)
	}
	f := s5Map(cap["features"])
	for _, key := range []string{"level.write", "inventory.write", "benefits.write", "qqBinding.read", "accounts.password-reset"} {
		if f[key] != false {
			t.Fatal(key, f[key])
		}
	}
	d := s5Map(s5TestData(t, s5TestRequest(t, p, "GET", "/api/v1/dashboard", nil, ""))["data"])
	if s5Map(d["metrics"])["dailyActive"] != nil || s5Int(s5Map(d["s5a9"])["disabledAccounts"]) != 3 || s5Int(s5Map(d["s5a9"])["runtimeBannedAccounts"]) != 4 {
		t.Fatal(d)
	}
	v := s5TestData(t, s5TestRequest(t, p, "GET", "/api/v1/accounts?q=alpha&limit=1", nil, ""))
	cursor := s5String(s5Map(v["page"])["nextCursor"])
	if cursor == "" || s5Map(s5Rows(v["data"])[0])["accountId"] != "alpha" {
		t.Fatal(v)
	}
	s5TestData(t, s5TestRequest(t, p, "GET", "/api/v1/accounts?q=alpha&limit=1&cursor="+url.QueryEscape(cursor), nil, ""))
	if w := s5TestRequest(t, p, "GET", "/api/v1/accounts?q=other&limit=1&cursor="+url.QueryEscape(cursor), nil, ""); w.Code != 400 {
		t.Fatal(w.Code)
	}
	for _, path := range []string{"/api/v1/characters?limit=20", "/api/v1/presence", "/api/v1/items?kind=equipment&limit=20", "/api/v1/quests?limit=20"} {
		s5TestData(t, s5TestRequest(t, p, "GET", path, nil, ""))
	}
}

func TestS5A9MalformedReadsAreNotEmptySuccess(t *testing.T) {
	for _, tc := range []struct {
		path string
		body any
	}{
		{"/api/v1/dashboard", []any{}},
		{"/api/v1/items/7", nil},
		{"/api/v1/items", s5Object{"items": []any{nil}, "total": 1}},
		{"/api/v1/quests", s5Object{"items": "invalid", "total": 1}},
		{"/api/v1/accounts", s5Object{"items": []any{}, "total": "invalid"}},
		{"/api/v1/accounts/alpha", s5Object{}},
		{"/api/v1/characters/101", s5Object{"items": []any{nil}, "total": 1}},
		{"/api/v1/accounts/alpha/characters", []any{nil}},
		{"/api/v1/audit", s5Object{}},
		{"/api/v1/security/bans", s5Object{"accounts": nil}},
	} {
		t.Run(tc.path, func(t *testing.T) {
			p, _ := s5TestProvider(t, func(w http.ResponseWriter, r *http.Request) { s5TestJSON(w, tc.body) })
			w := s5TestRequest(t, p, "GET", tc.path, nil, "")
			if w.Code != 502 || !strings.Contains(w.Body.String(), "s5a9_response") {
				t.Fatalf("%d %s", w.Code, w.Body.String())
			}
		})
	}
}

func TestS5A9MutationsNoBanCASAndStableBodies(t *testing.T) {
	var calls []string
	var kicks []s5Object
	p, _ := s5TestProvider(t, func(w http.ResponseWriter, r *http.Request) {
		raw, _ := io.ReadAll(r.Body)
		var b s5Object
		if s5Decode(raw, &b) != nil {
			t.Fatal("invalid body")
		}
		if r.Header.Get("Idempotency-Key") != "fixture-operation" || b["confirm"] != true {
			t.Error("write boundary")
		}
		if _, ok := b["expectedRevision"]; ok {
			t.Error("single-target ban must omit CAS")
		}
		calls = append(calls, r.URL.Path+string(raw))
		if r.URL.Path == "/api/kick" {
			kicks = append(kicks, b)
		}
		s5TestJSON(w, s5Object{"ok": true, "data": s5Object{"action": b["action"], "target": b["target"]}})
	})
	for _, tc := range []struct {
		path string
		body s5Object
	}{
		{"/api/v1/security/bans", s5Object{"kind": "account", "target": "alpha", "action": "ban", "reason": "fixture", "confirm": true}},
		{"/api/v1/security/bans", s5Object{"kind": "account", "target": "alpha", "action": "unban", "confirm": true}},
		{"/api/v1/accounts/alpha/password", s5Object{"password": "fixture-new-password", "revision": 2, "confirm": true}},
		{"/api/v1/accounts/alpha/disconnect", s5Object{"confirm": true}},
		{"/api/v1/accounts/alpha/kick", s5Object{"confirm": true}},
		{"/api/v1/accounts/alpha/kick", s5Object{"name": "Hero", "confirm": true}},
		{"/api/v1/broadcast", s5Object{"style": "both", "message": "fixture", "confirm": true}},
		{"/api/v1/notice", s5Object{"text": "fixture", "confirm": true}},
	} {
		s5TestData(t, s5TestRequest(t, p, "POST", tc.path, tc.body, "fixture-operation"))
	}
	if len(calls) != 8 || len(kicks) != 2 {
		t.Fatal(calls)
	}
	if _, hasName := kicks[0]["name"]; hasName {
		t.Fatal("account-wide kick must omit name", kicks[0])
	}
	if kicks[1]["name"] != "Hero" || kicks[1]["account"] != "alpha" {
		t.Fatal("character kick target was not preserved", kicks[1])
	}
	w := s5TestRequest(t, p, "POST", "/api/v1/security/bans", s5Object{"kind": "account", "target": "alpha", "action": "ban", "expectedRevision": 0, "confirm": true}, "fixture-operation")
	if w.Code != 400 || len(calls) != 8 {
		t.Fatal("CAS was forwarded")
	}
}

func TestS5A9GrantIdentityIdempotencyAndFailures(t *testing.T) {
	var writes int
	var firstBody string
	var fail string
	p, _ := s5TestProvider(t, func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/api/admin/v1/characters":
			s5TestJSON(w, s5Object{"items": []s5Object{{"id": 101, "accountId": "alpha", "name": "Hero", "level": 95}}, "total": 1})
		case "/api/items/7":
			s5TestJSON(w, s5Object{"ok": true, "data": s5Object{"id": 7, "name": "Fixture"}})
		case "/api/mail/item", "/api/mail/gold", "/api/direct/item":
			raw, _ := io.ReadAll(r.Body)
			var body s5Object
			s5Decode(raw, &body)
			if s5Int(body["expectedCharacterId"]) != 101 || body["name"] != "Hero" || body["account"] != "alpha" {
				t.Error(body)
			}
			if fail != "" {
				status := 409
				if fail == "idempotency_outcome_unknown" {
					status = 500
				}
				w.WriteHeader(status)
				s5TestJSON(w, s5Object{"ok": false, "code": fail, "error": "fixture rejection"})
				return
			}
			if firstBody == "" {
				writes++
				firstBody = string(raw)
			} else if firstBody != string(raw) {
				t.Error("retry changed body")
			} else {
				w.Header().Set("X-Idempotency-Replayed", "true")
			}
			s5TestJSON(w, s5Object{"ok": true, "data": s5Object{"characterId": 101, "mail": 123}})
		default:
			t.Error(r.URL.String())
			w.WriteHeader(404)
		}
	})
	for _, delivery := range []string{"mail-item", "mail-gold", "direct-item"} {
		firstBody = ""
		before := writes
		input := s5Object{"characterId": "101", "delivery": delivery, "pvfChecksum": p.config.PVFSHA256}
		if delivery == "mail-gold" {
			input["gold"] = 100
			input["text"] = "Fixture"
		} else {
			input["itemId"] = 7
			input["count"] = 1
		}
		preview := s5Map(s5TestData(t, s5TestRequest(t, p, "POST", "/api/v1/grants/preview", input, "preview-key"))["data"])
		if writes != before {
			t.Fatal("preview mutated upstream")
		}
		body := s5Object{"planToken": preview["planToken"], "confirm": true}
		s5TestData(t, s5TestRequest(t, p, "POST", "/api/v1/grants", body, "same-operation"))
		w := s5TestRequest(t, p, "POST", "/api/v1/grants", body, "same-operation")
		s5TestData(t, w)
		if writes != before+1 || w.Header().Get("X-Idempotency-Replayed") != "true" {
			t.Fatal(w.Header(), writes)
		}
		for _, code := range []string{"idempotency_conflict", "idempotency_in_progress", "character_identity_mismatch", "idempotency_outcome_unknown"} {
			fail = code
			w = s5TestRequest(t, p, "POST", "/api/v1/grants", body, "same-operation")
			status := 409
			if code == "idempotency_outcome_unknown" {
				status = 500
			}
			if w.Code != status || !strings.Contains(w.Body.String(), code) {
				t.Fatal(w.Code, w.Body.String())
			}
		}
		fail = ""
		body["planToken"] = s5String(preview["planToken"]) + "tampered"
		if w = s5TestRequest(t, p, "POST", "/api/v1/grants", body, "new-operation"); w.Code != 409 {
			t.Fatal(w.Code)
		}
	}
}

func TestS5A9AuthorizationAndRedirectBoundaries(t *testing.T) {
	var followed atomic.Int64
	target := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) { followed.Add(1) }))
	defer target.Close()
	p, calls := s5TestProvider(t, func(w http.ResponseWriter, r *http.Request) { http.Redirect(w, r, target.URL, 302) })
	before := calls.Load()
	for _, authorization := range []string{"", "Bearer invalid"} {
		r := httptest.NewRequest("GET", "/api/v1/capabilities", nil)
		r.Header.Set("Authorization", authorization)
		w := httptest.NewRecorder()
		p.Handler().ServeHTTP(w, r)
		if w.Code != 403 {
			t.Fatal(w.Code)
		}
	}
	if calls.Load() != before {
		t.Fatal("unauthorized request reached upstream")
	}
	w := s5TestRequest(t, p, "GET", "/api/v1/dashboard", nil, "")
	if w.Code != 502 || followed.Load() != 0 {
		t.Fatal(w.Code, followed.Load())
	}
	c := p.config
	c.Token = ""
	if c.Validate() == nil {
		t.Fatal("missing token accepted")
	}
	c = p.config
	c.URL = "http://example.invalid"
	if c.Validate() == nil {
		t.Fatal("plaintext remote accepted")
	}
	c = p.config
	c.Token = ""
	t.Setenv("PURPLEMAGIC_S5A9_ADMIN_TOKEN", strings.Repeat("e", 40))
	if c.Validate() != nil {
		t.Fatal("environment token rejected")
	}
}

func TestS5A9RemoteConsoleAuthCatalogCacheAndLoginMetadata(t *testing.T) {
	var catalogs atomic.Int64
	p, _ := s5TestProvider(t, func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path == "/api/items/search" {
			catalogs.Add(1)
			s5TestJSON(w, s5Object{"items": []s5Object{{"id": 7, "name": "fixture"}}, "total": 1})
			return
		}
		t.Error(r.URL.String())
		w.WriteHeader(404)
	})
	game := httptest.NewServer(p.Handler())
	defer game.Close()
	peer, e := servicehttp.New(servicehttp.Config{URL: game.URL, Token: p.config.ServiceToken, PVFSHA256: p.config.PVFSHA256})
	if e != nil {
		t.Fatal(e)
	}
	s, e := NewRemoteConsole(Config{Password: strings.Repeat("p", 40), SessionStorePath: filepath.Join(t.TempDir(), "sessions.json")})
	if e != nil {
		t.Fatal(e)
	}
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	h := s.ExternalHandlerContext(ctx, "", "", peer, nil)
	r := httptest.NewRequest("GET", "/api/v1/items?limit=20", nil)
	w := httptest.NewRecorder()
	h.ServeHTTP(w, r)
	if w.Code != 401 {
		t.Fatal(w.Code)
	}
	r = httptest.NewRequest("POST", "http://example.com/api/auth/login", strings.NewReader(`{"password":"`+strings.Repeat("p", 40)+`","remember":true}`))
	r.Header.Set("Origin", "http://example.com")
	w = httptest.NewRecorder()
	h.ServeHTTP(w, r)
	if w.Code != 200 {
		t.Fatal(w.Code, w.Body.String())
	}
	var login s5Object
	s5Decode(w.Body.Bytes(), &login)
	if s5Map(login["capabilities"])["gameLine"] != "s5a9" {
		t.Fatal(login)
	}
	cookies := w.Result().Cookies()
	if len(cookies) == 0 {
		t.Fatal("missing session")
	}
	for i := 0; i < 2; i++ {
		r = httptest.NewRequest("GET", "/api/v1/items?limit=20", nil)
		r.AddCookie(cookies[0])
		w = httptest.NewRecorder()
		h.ServeHTTP(w, r)
		s5TestData(t, w)
	}
	if catalogs.Load() != 1 {
		t.Fatal("remote catalog was not cached", catalogs.Load())
	}
	r = httptest.NewRequest("POST", "http://example.com/api/v1/grants", strings.NewReader(`{}`))
	r.AddCookie(cookies[0])
	r.Header.Set("Origin", "http://example.com")
	w = httptest.NewRecorder()
	h.ServeHTTP(w, r)
	if w.Code != 403 {
		t.Fatal("missing csrf accepted", w.Code)
	}
	if s.items != nil || s.db != nil || s.deps.PVF != nil {
		t.Fatal("remote console initialized local data")
	}
}
