package gmtool

import (
	"context"
	"encoding/json"
	"fmt"
	"strings"
	"sync"
	"testing"
	"time"

	dnfpvf "dnf90.local/gateway/internal/modules/dnf/pvf"
	"dnf90.local/gateway/internal/modules/dnf/repository"
	"dnf90.local/gateway/internal/modules/dnf/testbenefits"
)

func TestDirectMailMySQL(t *testing.T) {
	s, _, open := currencyFixture(t, 1)
	ctx := context.Background()
	g := open()
	check := func(err error) {
		t.Helper()
		if err != nil {
			t.Fatal(err)
		}
	}
	store, err := testbenefits.NewStore(s.db, "web_accounts")
	check(err)
	check(store.EnsureSchema(ctx))
	s.deps.Benefits = store
	source := newItemCacheTestSource(readonlyTestSource{})
	s.deps.PVF = func() (dnfpvf.Source, error) { return source, nil }
	s.pvf = newPVFCache()
	s.items = newItemIndex("", s, func(string, ...any) {})
	s.items.setEntriesLocked([]itemEntry{{ID: 910001, Name: "fixture", Kind: "stackable"}, {ID: 910002, Name: "equipment", Kind: "equipment", Tag: "weapon"}})
	var mu sync.Mutex
	audits := []string{}
	s.cfg.Logger = func(event string, args ...any) {
		if event == "gm-v1-mail-delivery" || event == "gm-v1-operation" {
			mu.Lock()
			audits = append(audits, event+fmt.Sprint(args...))
			mu.Unlock()
		}
	}
	targets := []testbenefits.MailTarget{}
	for i := 1; i <= 20; i++ {
		id := fmt.Sprint(i)
		account := fmt.Sprintf("wallet:%d", i%2+1)
		check(g.Character.Save(ctx, repository.CharacterRecord{CharacterID: id, AccountID: account, Slot: i / 2, Name: id, CreatedAt: time.Now().UTC().Truncate(time.Microsecond)}))
		targets = append(targets, testbenefits.MailTarget{AccountID: account, CharacterID: id})
	}
	token, err := s.startSession()
	check(err)
	// Advertise the new path only while the write service is available.
	for _, enabled := range []bool{false, true} {
		s.deps.Benefits = nil
		if enabled {
			s.deps.Benefits = store
		}
		status, cap := v1TestCall(t, s, token, "GET", "/api/v1/capabilities")
		if status != 200 {
			t.Fatal(status)
		}
		features := cap["data"].(map[string]any)["features"].(map[string]any)
		if features["mail.direct"] != enabled || features["mail.multiAttachment"] != enabled {
			t.Fatal("unexpected direct mail capabilities", features)
		}
	}
	post := func(input testbenefits.DirectMailInput, key string, want int) map[string]any {
		t.Helper()
		raw, _ := json.Marshal(input)
		status, out := operationCall(s, token, "mail/send", string(raw), key, nil)
		if status != want {
			t.Fatalf("status %d want %d: %v", status, want, out)
		}
		if want == 200 {
			return out["data"].(map[string]any)
		}
		return out
	}
	for _, n := range []int{0, 1, 10} {
		input := testbenefits.DirectMailInput{Recipients: append(append([]testbenefits.MailTarget{}, targets...), targets[0]), Title: "批量", Body: "正文", Gold: 7}
		for i := 0; i < n; i++ {
			input.Attachments = append(input.Attachments, testbenefits.DirectMailItem{ItemID: "910001", Count: int64(i + 1)})
		}
		if n > 0 {
			input.PVFChecksum = source.checksum
		}
		key := fmt.Sprintf("direct-mail-%016d", n)
		data := post(input, key, 200)
		if data["sent"] != float64(20) || data["failed"] != float64(0) {
			t.Fatal(data)
		}
		results := data["results"].([]any)
		for _, raw := range results {
			v := raw.(map[string]any)
			ids := v["mailIds"].([]any)
			if len(ids) != 1 {
				t.Fatal(ids)
			}
			box, _, e := g.Mailbox.Load(ctx, v["characterId"].(string))
			check(e)
			m := box.Mails[ids[0].(string)]
			if m.Gold != 7 || len(m.Attachments) != n {
				t.Fatal(m)
			}
			for i, a := range m.Attachments {
				if a.ItemID != 910001 || int(a.Count) != i+1 {
					t.Fatal(m.Attachments)
				}
			}
		}
		replay := post(input, key, 200)
		a, _ := json.Marshal(data["results"])
		b, _ := json.Marshal(replay["results"])
		if string(a) != string(b) {
			t.Fatal("replay changed receipts")
		}
		var mails, slots int
		mailID := results[0].(map[string]any)["mailIds"].([]any)[0]
		check(s.db.QueryRow("SELECT COUNT(*) FROM dnf_mails WHERE character_id=? AND mail_id=?", "1", mailID).Scan(&mails))
		check(s.db.QueryRow("SELECT COUNT(*) FROM dnf_mail_attachments WHERE character_id=? AND mail_id=?", "1", mailID).Scan(&slots))
		t.Logf("recipient=1 mails=%d attachments=%d after replay", mails, slots)
		if mails != 1 || slots != n {
			t.Fatal(mails, slots)
		}
		if n == 10 {
			receipt := results[0].(map[string]any)
			legacy := []string{"101", "102", "103", "104", "105", "106", "107", "108", "109", "110"}
			receipt["mailIds"] = legacy
			payload, _ := json.Marshal(receipt)
			account, found, e := g.Account.Load(ctx, targets[0].AccountID)
			check(e)
			if !found {
				t.Fatal("missing account")
			}
			check(repository.SaveAccountMetadataEntry(ctx, g.Account, account, "gm_direct_"+data["id"].(string)+"_1", string(payload), time.Now().UTC()))
			old := post(input, key, 200)
			if old["failed"] != float64(0) || len(old["results"].([]any)[0].(map[string]any)["mailIds"].([]any)) != 10 {
				t.Fatal(old)
			}
		}
		input.Body = "changed"
		post(input, key, 409)
	}
	invalid := testbenefits.DirectMailInput{Recipients: targets[:1], Title: "装备", PVFChecksum: source.checksum, Attachments: []testbenefits.DirectMailItem{{ItemID: "910002", Count: 2}}}
	post(invalid, "direct-equip-invalid", 422)
	invalid.PVFChecksum = strings.Repeat("0", 64)
	post(invalid, "direct-stale-items", 409)
	invalid.PVFChecksum = source.checksum
	invalid.Attachments = make([]testbenefits.DirectMailItem, 11)
	post(invalid, "direct-slots-invalid", 422)
	invalid.Attachments = nil
	invalid.Recipients = append(append([]testbenefits.MailTarget{}, targets...), testbenefits.MailTarget{AccountID: "wallet:1", CharacterID: "21"})
	post(invalid, "direct-target-invalid", 422)
	var before int
	check(s.db.QueryRow("SELECT COUNT(*) FROM dnf_mails").Scan(&before))
	// A failure after inserting mail rows rolls back the whole recipient, while
	// another recipient commits. Replaying the same request repairs only the gap.
	_, err = s.db.Exec("CREATE TRIGGER fail_direct_mail BEFORE INSERT ON dnf_mail_metadata FOR EACH ROW BEGIN IF NEW.character_id='1' THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='fixture write failure'; END IF; END")
	check(err)
	input := testbenefits.DirectMailInput{Recipients: targets[:2], Title: "部分重放", Gold: 9}
	data := post(input, "direct-partial-0001", 200)
	if data["sent"] != float64(1) || data["failed"] != float64(1) {
		t.Fatal(data)
	}
	var count int
	check(s.db.QueryRow("SELECT COUNT(*) FROM dnf_mails").Scan(&count))
	if count != before+1 {
		t.Fatal("partial recipient not atomic", count, before)
	}
	_, err = s.db.Exec("DROP TRIGGER fail_direct_mail")
	check(err)
	data = post(input, "direct-partial-0001", 200)
	if data["sent"] != float64(2) {
		t.Fatal(data)
	}
	check(s.db.QueryRow("SELECT COUNT(*) FROM dnf_mails").Scan(&count))
	if count != before+2 {
		t.Fatal("replay duplicated committed recipient", count)
	}
	input.Gold = 0
	input.Recipients = targets[:1]
	if text := post(input, "direct-text-only-01", 200); text["sent"] != float64(1) {
		t.Fatal(text)
	}
	var receipts int
	for _, target := range targets[:2] {
		account, _, e := g.Account.Load(ctx, target.AccountID)
		check(e)
		for key := range account.Metadata {
			if strings.HasPrefix(key, "gm_direct_") {
				receipts++
			}
		}
	}
	if receipts != 63 {
		t.Fatal(receipts)
	}
	mu.Lock()
	defer mu.Unlock()
	if len(audits) < 63 {
		t.Fatal("structured delivery audit missing")
	}
	for _, field := range []string{"request_id", "operation_id", "fingerprint", "accountId", "characterId", "mailIds"} {
		if !strings.Contains(audits[0], field) {
			t.Fatal("delivery audit field missing", field)
		}
	}
	t.Logf("delivery audit readback: %s", audits[0])
}
