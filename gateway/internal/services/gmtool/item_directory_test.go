package gmtool

import (
	"context"
	"encoding/json"
	"fmt"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func TestItemDirectoryExplicitBuildUpgradesV6(t *testing.T) {
	docs := itemCacheTestDocuments("卡片", false)
	docs["stackable/old.stk"] = "[name]\n`卡片`\n[stackable type]\n`[material expert job]` 0\n[item category]\n`monster card`\n[attach type]\n`[account`\n[icon]\n`Sprite/ITEM//icons.img` 0\n"
	src := newItemCacheTestSource(docs)
	path := filepath.Join(t.TempDir(), "items.json")
	old, _ := json.Marshal(itemIndexFile{Version: 6, PVFChecksum: src.checksum, Entries: []itemEntry{{ID: 1, Kind: "stackable", Name: "旧卡片"}}})
	if err := os.WriteFile(path, old, 0600); err != nil {
		t.Fatal(err)
	}
	report, err := BuildItemIndex(context.Background(), src, path)
	if err != nil || report.Reused {
		t.Fatal(report, err)
	}
	if again, err := BuildItemIndex(context.Background(), src, path); err != nil || !again.Reused || again.Items == 0 {
		t.Fatal(again, err)
	}
	if _, err := BuildItemIndex(context.Background(), src, filepath.Join(path, "items.json")); err == nil {
		t.Fatal("offline write error was ignored")
	}
	ix := itemCacheTestIndex(path, src)
	if err := ix.loadCache(); err != nil {
		t.Fatal(err)
	}
	e, ok := ix.lookup(1)
	if !ok || ix.version != 7 || e.Primary != "enchant" || e.Sub != "card" || e.AttachType != "account" || e.IconPath != "item/icons.img" || e.IconIndex != 0 {
		t.Fatal(e)
	}
}

func TestItemDirectoryV6AndV7(t *testing.T) {
	src := newItemCacheTestSource(readonlyTestSource{})
	ix := itemCacheTestIndex(filepath.Join(t.TempDir(), "items.json"), src)
	raw, _ := json.Marshal(itemIndexFile{Version: 6, PVFChecksum: src.checksum, Entries: []itemEntry{{ID: 1, Kind: "equipment", Tag: "weapon", UsableJob: "[creator mage]"}}})
	if err := os.WriteFile(ix.cachePath, raw, 0600); err != nil {
		t.Fatal(err)
	}
	if err := ix.loadCache(); err != nil {
		t.Fatal(err)
	}
	e, _ := ix.lookup(1)
	if e.Primary != "equipment" || e.Sub != "weapon" || e.UsableJobLabels[0] != "缔造者" {
		t.Fatal(e)
	}
	if p, sub := itemCategory("stackable", "material expert job", "monster card"); p != "enchant" || sub != "card" {
		t.Fatal(p, sub)
	}
	for job, tag := range []string{"swordman", "fighter", "gunner", "mage", "priest", "at gunner", "thief", "at fighter", "at mage", "demonic swordman", "creator mage", "at swordman", "knight", "demonic lancer", "at priest", "gun blader"} {
		if !usableByJob("["+tag+"]", job) || usableByJob("["+tag+"]", (job+1)%16) || !usableByJob("[all]", job) {
			t.Fatal(job)
		}
	}
	s := &Server{items: ix, www: http.NotFoundHandler(), sessions: map[string]time.Time{}}
	ix.setEntriesLocked([]itemEntry{
		{ID: 1, Name: "剑", Kind: "equipment", Tag: "weapon", Primary: "equipment", Sub: "weapon", UsableJob: "[gun blader]", MinLevel: 90, AttachType: "trade", Rarity: 6},
		{ID: 2, Name: "剑", Kind: "equipment", Tag: "weapon", Primary: "equipment", Sub: "weapon", MinLevel: 85, AttachType: "free", Rarity: 5, AbsoluteExpireUnix: 1},
		{ID: 3, Kind: "stackable", Tag: "material", Rarity: -1},
	})
	token, err := s.startSession()
	if err != nil {
		t.Fatal(err)
	}
	for q, want := range map[string]int{"maxLevel=0": 3, "primary=equipment&sub=weapon&rarity=5,6&minLevel=85&maxLevel=90&attach=free,trade&stack=non_stackable&usableJob=15&expiration=active": 1,
		"rarity=-1&stack=stackable":       3,
		"usableJob=-2&expiration=limited": 2, "q=剑&sort=level&offset=1": 2, "sort=grade&limit=1": 1} {
		status, v := v1TestCall(t, s, token, "GET", "/api/v1/items?"+q)
		if status != 200 {
			t.Fatal(status, v)
		}
		rows := v["data"].(map[string]any)["items"].([]any)
		if len(rows) != 1 || rows[0].(map[string]any)["itemId"] != fmt.Sprint(want) || rows[0].(map[string]any)["iconKey"] != "" {
			t.Fatal(q, rows)
		}
	}
	for _, q := range []string{"rarity=7", "attach=bad", "usableJob=16", "stack=all&stack=stackable", "expiration=expired", "offset=-1", "minLevel=3&maxLevel=2", "sort=bad"} {
		if status, _ := v1TestCall(t, s, token, "GET", "/api/v1/items?"+q); status != 400 {
			t.Fatal(q)
		}
	}
	for _, q := range []string{"", "&expiration=active"} {
		status, v := v1TestCall(t, s, token, "GET", "/api/v1/items/facets?primary=equipment"+q)
		if status != 200 {
			t.Fatal(status, v)
		}
		d := v["data"].(map[string]any)
		want := 2
		if strings.Contains(q, "active") {
			want = 1
		}
		if len(d["primary"].(map[string]any)) != 9 || d["sub"].(map[string]any)["weapon"] != float64(want) {
			t.Fatal(d)
		}
	}
}
