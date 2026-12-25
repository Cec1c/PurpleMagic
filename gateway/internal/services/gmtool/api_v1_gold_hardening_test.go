package gmtool

import (
	"context"
	"encoding/json"
	"fmt"
	"net/http"
	"net/http/httptest"
	"reflect"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"dnf90.local/gateway/internal/modules/dnf/adminapi"
	"dnf90.local/gateway/internal/modules/dnf/adminops"
	"dnf90.local/gateway/internal/modules/dnf/repository"
)

type stubGoldReceipts struct {
	mu     sync.Mutex
	values map[string][]byte
}

func (r *stubGoldReceipts) Load(_ context.Context, key string) ([]byte, bool, error) {
	r.mu.Lock()
	defer r.mu.Unlock()
	v, ok := r.values[key]
	return append([]byte(nil), v...), ok, nil
}

func (r *stubGoldReceipts) Append(_ context.Context, key string, raw []byte) error {
	r.mu.Lock()
	defer r.mu.Unlock()
	r.values[key] = append([]byte(nil), raw...)
	return nil
}

type stubGoldCharStore struct {
	repository.CharacterRepository
	repository.CharacterSummaryReader
	repository.CharacterResourceReader
	mu       sync.Mutex
	char     repository.CharacterRecord
	receipts *stubGoldReceipts
	inTx     atomic.Bool
	txCalls  atomic.Int32
}

type stubGoldSkillRepo struct{ repository.SkillRepository }
type stubGoldInventoryRepo struct{ repository.InventoryRepository }
type stubGoldMailboxRepo struct{ repository.MailboxRepository }

func (s *stubGoldCharStore) FindSummary(_ context.Context, id string) (repository.CharacterSummary, bool, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if id != s.char.CharacterID {
		return repository.CharacterSummary{}, false, nil
	}
	return repository.CharacterSummary{
		CharacterID: s.char.CharacterID,
		AccountID:   s.char.AccountID,
		Name:        s.char.Name,
	}, true, nil
}

func (s *stubGoldCharStore) Load(_ context.Context, id string) (repository.CharacterRecord, bool, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if id != s.char.CharacterID {
		return repository.CharacterRecord{}, false, nil
	}
	return repository.CloneCharacter(s.char), true, nil
}

func (s *stubGoldCharStore) LoadCharacterGold(_ context.Context, id string) (repository.CharacterRecord, bool, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if id != s.char.CharacterID {
		return repository.CharacterRecord{}, false, nil
	}
	return repository.CloneCharacter(s.char), true, nil
}

func (s *stubGoldCharStore) SaveCharacterGold(_ context.Context, c repository.CharacterRecord) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.char = repository.CloneCharacter(c)
	return nil
}

func (s *stubGoldCharStore) WithinCharacterGold(_ context.Context, _, _ string, apply func(repository.CharacterGoldRepository, repository.ManagementReceiptStore) error) error {
	s.inTx.Store(true)
	s.txCalls.Add(1)
	defer s.inTx.Store(false)
	return apply(s, s.receipts)
}

func (s *stubGoldCharStore) CharacterGoldLog(context.Context, string, int64, int) ([]repository.ManagementLogRow, error) {
	return nil, nil
}

func TestV1GoldCommitPreChecksOutsideTxAndPreservesIdempotentRecovery(t *testing.T) {
	store := &stubGoldCharStore{
		char: repository.CharacterRecord{
			CharacterID: "10",
			AccountID:   "wallet:1",
			Name:        "测试角色",
			Stats:       map[string]int64{"gold": 10000, "gm_gold_sequence_v1": 0, "delete_flag": 0},
			UpdatedAt:   time.Unix(100, 0).UTC(),
		},
		receipts: &stubGoldReceipts{values: map[string][]byte{}},
	}
	var txSeen atomic.Bool
	var stall atomic.Bool
	runtimeSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if store.inTx.Load() {
			txSeen.Store(true)
		}
		if stall.Load() {
			select {
			case <-r.Context().Done():
			case <-time.After(3 * time.Second):
			}
			return
		}
		writeAccountEditFixture(t, w, r, false)
	}))
	defer runtimeSrv.Close()
	rtClient, err := adminapi.NewClient(runtimeSrv.URL+adminapi.Path, strings.Repeat("x", 32))
	if err != nil {
		t.Fatal(err)
	}
	s := &Server{
		cfg: Config{
			Password:       strings.Repeat("p", 48),
			LoginKeySHA256: strings.Repeat("a", 64),
			Logger:         func(string, ...any) {},
		},
		deps: Deps{
			Repos: func() (repository.Group, bool) {
				return repository.Group{
					Character: store,
					Skill:     stubGoldSkillRepo{},
					Inventory: stubGoldInventoryRepo{},
					Mailbox:   stubGoldMailboxRepo{},
				}, true
			},
			Runtime: rtClient,
		},
		sessions: make(map[string]time.Time),
		failures: make(map[string][]time.Time),
		grants:   make(map[string]grantRecord),
	}
	token, err := s.startSession()
	if err != nil {
		t.Fatal(err)
	}

	status, body := v1TestCall(t, s, token, "GET", "/api/v1/characters/10/gold")
	if status != 200 {
		t.Fatalf("GET gold status=%d body=%v", status, body)
	}
	rev := body["data"].(map[string]any)["revision"].(string)
	payload := map[string]any{
		"accountId": "wallet:1",
		"action":    "add",
		"amount":    "123",
		"revision":  rev,
		"reason":    "单测补偿",
	}
	call := func(path, key string) (int, map[string]any) {
		raw, _ := json.Marshal(payload)
		return operationCall(s, token, path, string(raw), key, nil)
	}

	// 1. Preview
	status, body = call("characters/10/gold-operations/preview", "")
	if status != 200 {
		t.Fatalf("preview status=%d body=%v", status, body)
	}
	validToken := body["data"].(map[string]any)["planToken"]
	payload["planToken"] = validToken

	// 2. DeadlineExceeded on runtime check maps to 504 runtime_timeout.
	stall.Store(true)
	status, body = call("characters/10/gold-operations", "gold-timeout-key-001")
	if status != 504 || body["error"].(map[string]any)["code"] != "runtime_timeout" {
		t.Fatalf("expected 504 runtime_timeout, got status=%d body=%v", status, body)
	}
	stall.Store(false)

	// 3. Normal commit succeeds HTTP 200, executes runtime check OUTSIDE tx, and runs WithinCharacterGold once.
	store.txCalls.Store(0)
	txSeen.Store(false)
	status, body = call("characters/10/gold-operations", "gold-commit-key-001")
	if status != 200 || body["data"].(map[string]any)["after"] != "10123" {
		t.Fatalf("commit status=%d body=%v", status, body)
	}
	if txSeen.Load() {
		t.Fatal("character_edit_status RPC ran inside WithinCharacterGold transaction")
	}
	if got := store.txCalls.Load(); got != 1 {
		t.Fatalf("WithinCharacterGold called %d times on normal commit, want 1", got)
	}
	committed := body["data"]

	// 4. Idempotent recovery succeeds when runtime is unavailable, and an expired
	// planToken without a prior receipt still returns 409 plan_conflict while an
	// already-committed receipt with an expired planToken recovers 200.
	s.deps.Runtime = nil
	status, body = call("characters/10/gold-operations", "gold-commit-key-001")
	if status != 200 || !reflect.DeepEqual(body["data"], committed) {
		t.Fatalf("offline idempotent recovery failed: status=%d body=%v", status, body)
	}
	identity := adminops.GoldCommand{
		AccountID: "wallet:1", CharacterID: "10", Action: "add", Amount: "123",
		Revision: rev, Reason: "单测补偿", Actor: "管理凭据 " + s.cfg.LoginKeySHA256[:12],
	}
	expiredToken := s.v1CursorToken("gold-plan", adminops.GoldIdentity(identity), fmt.Sprint(time.Now().Add(-15*time.Minute).Unix()))
	payload["planToken"] = expiredToken
	status, body = call("characters/10/gold-operations", "gold-expired-fresh-001")
	if status != 409 || body["error"].(map[string]any)["code"] != "plan_conflict" {
		t.Fatalf("fresh expired plan status=%d body=%v", status, body)
	}
	expiredCmd := identity
	expiredCmd.PlanToken = expiredToken
	expiredCmd.Key = "gold-expired-committed-001"
	storedExpired, err := json.Marshal(map[string]any{
		"contentHash": adminops.GoldIdentity(expiredCmd),
		"receipt":     committed,
	})
	if err != nil {
		t.Fatal(err)
	}
	if err := store.receipts.Append(context.Background(), expiredCmd.Key, storedExpired); err != nil {
		t.Fatal(err)
	}
	status, body = call("characters/10/gold-operations", expiredCmd.Key)
	if status != 200 || !reflect.DeepEqual(body["data"], committed) {
		t.Fatalf("expired-plan idempotent recovery failed: status=%d body=%v", status, body)
	}

	// 5. Same key with tampered payload must return 409 idempotency_conflict.
	payload["planToken"] = validToken
	payload["amount"] = "999"
	status, body = call("characters/10/gold-operations", "gold-commit-key-001")
	if status != 409 || body["error"].(map[string]any)["code"] != "idempotency_conflict" {
		t.Fatalf("tampered replay status=%d body=%v", status, body)
	}
}
