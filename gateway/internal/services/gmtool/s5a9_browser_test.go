package gmtool

import (
	"context"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"

	"dnf90.local/gateway/internal/servicehttp"
)

// Opt-in real browser -> GMService -> PlayerGateway -> synthetic S5A9 HTTP
// fixture. All state is in memory; no database, PVF, or game process is used.
func TestS5A9BrowserFixture(t *testing.T) {
	file := os.Getenv("PURPLEMAGIC_S5A9_BROWSER_FIXTURE")
	if file == "" {
		t.Skip("isolated browser fixture not requested")
	}
	webRoot := os.Getenv("PURPLEMAGIC_CONSOLE_DIST")
	if webRoot == "" {
		t.Fatal("console dist required")
	}
	character := s5Object{"id": 101, "accountId": "fixture-alpha", "slot": 0, "name": "FixtureHero", "job": 0, "growType": 1, "level": 95, "gold": 50, "revision": 1}
	account := s5Object{"accountId": "fixture-alpha", "username": "fixture-alpha", "disabled": false, "revision": 1, "characters": 1}
	var mu sync.Mutex
	history := []s5Object{}
	bans := []s5Object{}
	receipts := map[string]s5Object{}
	p, _ := s5TestProvider(t, func(w http.ResponseWriter, r *http.Request) {
		mu.Lock()
		defer mu.Unlock()
		if r.Method == "POST" {
			var body s5Object
			json.NewDecoder(r.Body).Decode(&body)
			key := r.URL.Path + "/" + r.Header.Get("Idempotency-Key")
			if v, ok := receipts[key]; ok {
				w.Header().Set("X-Idempotency-Replayed", "true")
				s5TestJSON(w, s5Object{"ok": true, "data": v})
				return
			}
			result := s5Object{"text": "合成操作已执行"}
			switch r.URL.Path {
			case "/api/mail/item", "/api/mail/gold", "/api/direct/item":
				result = s5Object{"characterId": 101, "mail": len(history) + 1, "target": "mail"}
			case "/api/admin/v1/security/bans/mutate":
				if body["action"] == "ban" {
					bans = append(bans, s5Object{"target": body["target"], "reason": body["reason"]})
				} else {
					bans = []s5Object{}
				}
				result = s5Object{"target": body["target"], "action": body["action"], "active": body["action"] == "ban"}
			case "/api/accounts/password", "/api/disconnect", "/api/kick", "/api/broadcast", "/api/notice":
			default:
				w.WriteHeader(404)
				s5TestJSON(w, s5Object{"error": "fixture route missing"})
				return
			}
			history = append([]s5Object{{"time": time.Now().UTC().Format(time.RFC3339), "action": r.URL.Path, "target": "fixture-alpha/101", "ok": true, "result": "fixture OK"}}, history...)
			receipts[key] = result
			s5TestJSON(w, s5Object{"ok": true, "data": result})
			return
		}
		switch r.URL.Path {
		case "/api/admin/v1/dashboard":
			s5TestJSON(w, s5Object{"observedAt": time.Now().UTC(), "totalAccounts": 1, "totalCharacters": 1, "online": 1, "disabledAccounts": 0, "runtimeBannedAccounts": len(bans), "recent24Hours": s5Object{"activeAccounts": 1, "successfulLogins": 2, "failedLogins": 0, "dungeonClears": 3}})
		case "/api/online":
			s5TestJSON(w, []s5Object{{"characterId": 101, "account": "fixture-alpha"}})
		case "/api/admin/v1/accounts":
			s5TestJSON(w, s5Object{"items": []s5Object{account}, "total": 1})
		case "/api/admin/v1/characters":
			s5TestJSON(w, s5Object{"items": []s5Object{character}, "total": 1})
		case "/api/accounts/fixture-alpha/characters":
			s5TestJSON(w, []s5Object{character})
		case "/api/characters/fixture-alpha/FixtureHero/summary":
			s5TestJSON(w, s5Object{"ok": true, "data": character})
		case "/api/items/search":
			s5TestJSON(w, s5Object{"items": []s5Object{{"id": 7, "name": "合成验证短剑", "equipment": true, "rarity": 4, "minLevel": 95}}, "total": 1})
		case "/api/items/7":
			s5TestJSON(w, s5Object{"ok": true, "data": s5Object{"id": 7, "name": "合成验证短剑", "description": "仅用于隔离接口验收。"}})
		case "/api/admin/v1/quests":
			s5TestJSON(w, s5Object{"items": []s5Object{{"id": 10, "name": "合成全局任务", "minLevel": 95, "grade": "epic"}}, "total": 1, "catalogAvailable": true})
		case "/api/audit":
			s5TestJSON(w, history)
		case "/api/security/bans":
			s5TestJSON(w, s5Object{"ok": true, "data": s5Object{"accounts": bans, "ips": []any{}, "cidrs": []any{}}})
		default:
			w.WriteHeader(404)
			s5TestJSON(w, s5Object{"error": "fixture route missing"})
		}
	})
	game := httptest.NewServer(p.Handler())
	defer game.Close()
	peer, e := servicehttp.New(servicehttp.Config{URL: game.URL, Token: p.config.ServiceToken, PVFSHA256: p.config.PVFSHA256})
	if e != nil {
		t.Fatal(e)
	}
	password := strings.Repeat("p", 40)
	s, e := NewRemoteConsole(Config{Password: password, SessionStorePath: filepath.Join(t.TempDir(), "sessions.json")})
	if e != nil {
		t.Fatal(e)
	}
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	console := httptest.NewServer(s.ExternalHandlerContext(ctx, webRoot, "", peer, nil))
	defer console.Close()
	raw, _ := json.Marshal(s5Object{"url": console.URL + "/console/#query", "password": password})
	if e = os.WriteFile(file, raw, 0600); e != nil {
		t.Fatal(e)
	}
	timer := time.NewTimer(20 * time.Minute)
	defer timer.Stop()
	tick := time.NewTicker(time.Second)
	defer tick.Stop()
	for {
		select {
		case <-timer.C:
			t.Fatal("browser fixture timeout")
		case <-tick.C:
			if _, e := os.Stat(file + ".stop"); e == nil {
				return
			}
		}
	}
}
