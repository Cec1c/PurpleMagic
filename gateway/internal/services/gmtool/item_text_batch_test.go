package gmtool

import (
	"bytes"
	"context"
	"os"
	"path/filepath"
	"reflect"
	"testing"

	platformpvf "dnf90.local/gateway/internal/platform/pvf"
)

// batchItemSource 在 itemCacheTestSource 上额外实现归档批量读接口，用来验证
// 索引构建的批量路径与逐条路径结果一致、且不再逐条 ReadText。
type batchItemSource struct {
	*itemCacheTestSource
	batchCalls int
	batchPaths int
}

func (s *batchItemSource) ReadTexts(paths []string, visit platformpvf.TextBatchVisitor) error {
	s.batchCalls++
	s.batchPaths += len(paths)
	documents := make(map[string]string, len(s.readonlyTestSource))
	for key, value := range s.readonlyTestSource {
		documents[itemTextBatchKey(key)] = value
	}
	seen := make(map[string]bool, len(paths))
	for _, value := range paths {
		key := itemTextBatchKey(value)
		if key == "" || seen[key] {
			continue
		}
		seen[key] = true
		text, ok := documents[key]
		if !ok {
			continue
		}
		if err := visit(value, text); err != nil {
			return err
		}
	}
	return nil
}

func batchItemDocuments() readonlyTestSource {
	return readonlyTestSource{
		itemListStackable:    "1 `old.stk`\n3 `missing.stk`\n",
		itemListEquipment:    "42 `test.equ`\n",
		"stackable/old.stk":  "[name]\n`old item`\n[stackable type]\n`[material]` 0\n[rarity]\n1\n",
		"equipment/test.equ": "[name]\n`test sword`\n[equipment type]\n`[weapon]` 1\n",
	}
}

func batchDetailDocuments() readonlyTestSource {
	return readonlyTestSource{
		itemListStackable:                         "",
		itemListEquipment:                         "42 `test.equ`\n43 `other.equ`\n",
		"equipment/test.equ":                      "[name]\n`test sword`\n[equipment type]\n`[weapon]` 1\n[part set index]\n10\n[basic explain]\n`first line`\n",
		"equipment/other.equ":                     "[name]\n`other sword`\n[equipment type]\n`[weapon]` 1\n",
		equipmentPartSetListPath:                  "[equipment part set]\n10 `character/partset/testset.equ` `test set` \n[/equipment part set]\n",
		"equipment/character/partset/testset.equ": "[piece set ability]\n3\n[parameter basic explain]\n`three piece bonus`\n[physical attack]\n10\n[/piece set ability]\n",
	}
}

func TestItemIndexBatchSourceMatchesSingleReads(t *testing.T) {
	plain := newItemCacheTestSource(batchItemDocuments())
	batch := &batchItemSource{itemCacheTestSource: newItemCacheTestSource(batchItemDocuments())}
	dir := t.TempDir()
	plainIndex := itemCacheTestIndex(filepath.Join(dir, "plain.json"), plain)
	plainIndex.start(context.Background())
	batchIndex := itemCacheTestIndex(filepath.Join(dir, "batch.json"), batch)
	batchIndex.start(context.Background())
	if !plainIndex.isReady() || !batchIndex.isReady() {
		t.Fatal("index build failed", plainIndex.failure(), batchIndex.failure())
	}
	want, got := plainIndex.snapshot(), batchIndex.snapshot()
	if !reflect.DeepEqual(want, got) {
		t.Fatalf("batch item index differs from single-read build:\ngot  %+v\nwant %+v", got, want)
	}
	if batch.batchCalls != 1 {
		t.Fatalf("batch read calls = %d, want 1", batch.batchCalls)
	}
	if batch.batchPaths != 3 {
		t.Fatalf("batch requested %d paths, want all 3 entries (including the missing document)", batch.batchPaths)
	}
	// 两个 .lst 仍逐条读取；3 份条目文档全部由批量路径提供，不再触发逐条 ReadText。
	if batch.reads != 2 || plain.reads != 5 {
		t.Fatalf("single reads: batch=%d plain=%d, want 2 / 5", batch.reads, plain.reads)
	}
}

func TestItemIndexBatchSourceMatchesMixedCasePath(t *testing.T) {
	documents := batchItemDocuments()
	documents[itemListStackable] = "2 `Mixed.STK`\n"
	documents["stackable/mixed.stk"] = "[name]\n`mixed item`\n[stackable type]\n`[waste]` 0\n"
	batch := &batchItemSource{itemCacheTestSource: newItemCacheTestSource(documents)}
	index := itemCacheTestIndex(filepath.Join(t.TempDir(), "items.json"), batch)
	index.start(context.Background())
	if !index.isReady() {
		t.Fatal(index.failure())
	}
	if entry, ok := index.lookup(2); !ok || entry.Name != "mixed item" {
		t.Fatalf("mixed-case list path not resolved through the batch reader: %+v", entry)
	}
	if batch.batchCalls != 1 || batch.reads != 2 {
		t.Fatalf("batch=%d single=%d, want 1 / 2", batch.batchCalls, batch.reads)
	}
}

func TestItemDetailBuildBatchSourceMatchesSingleReads(t *testing.T) {
	plain := newItemCacheTestSource(batchDetailDocuments())
	batch := &batchItemSource{itemCacheTestSource: newItemCacheTestSource(batchDetailDocuments())}
	dir := t.TempDir()
	plainReport, err := BuildItemDetails(context.Background(), plain, filepath.Join(dir, "plain", "items.json"), nil)
	if err != nil {
		t.Fatal(err)
	}
	batchReport, err := BuildItemDetails(context.Background(), batch, filepath.Join(dir, "batch", "items.json"), nil)
	if err != nil {
		t.Fatal(err)
	}
	if plainReport.Items != 2 || batchReport.Items != 2 || plainReport.Failed != 0 || batchReport.Failed != 0 {
		t.Fatalf("reports: plain=%+v batch=%+v", plainReport, batchReport)
	}
	if plainReport.Bytes != batchReport.Bytes {
		t.Fatalf("index size differs: plain=%d batch=%d", plainReport.Bytes, batchReport.Bytes)
	}
	plainBytes, err := os.ReadFile(plainReport.Path)
	if err != nil {
		t.Fatal(err)
	}
	batchBytes, err := os.ReadFile(batchReport.Path)
	if err != nil {
		t.Fatal(err)
	}
	if !bytes.Equal(plainBytes, batchBytes) {
		t.Fatal("batch detail index bytes differ from single-read build")
	}
	// 物品索引、套装预取、条目详情投影各批量读一次。
	if batch.batchCalls != 3 {
		t.Fatalf("batch read calls = %d, want 3 (items index + set prefetch + item details)", batch.batchCalls)
	}
	if batch.batchPaths != 5 {
		t.Fatalf("batch requested %d paths, want 5 (2 index items + 1 set + 2 detail items)", batch.batchPaths)
	}
	// 批量路径下逐条读只剩两个 .lst 与套装列表：plain=4(索引)+2(套装预取)+2(详情)，batch=2+1。
	if batch.reads != 3 || plain.reads != 8 {
		t.Fatalf("single reads: batch=%d plain=%d, want 3 / 8", batch.reads, plain.reads)
	}
	for _, id := range []uint32{42, 43} {
		plainValue, err := readItemDetailIndex(context.Background(), plainReport.Path, plain.checksum, id)
		if err != nil {
			t.Fatal(id, err)
		}
		batchValue, err := readItemDetailIndex(context.Background(), batchReport.Path, batch.checksum, id)
		if err != nil {
			t.Fatal(id, err)
		}
		if !reflect.DeepEqual(plainValue, batchValue) {
			t.Fatalf("item %d detail differs: plain=%+v batch=%+v", id, plainValue, batchValue)
		}
	}
}

func TestItemTextBatchKeyAndPartSetDocumentPath(t *testing.T) {
	for input, want := range map[string]string{
		"  Equipment/Test.EQU  ":  "equipment/test.equ",
		"equipment\\test.equ":     "equipment/test.equ",
		"./equipment//test.equ":   "equipment/test.equ",
		"/equipment/test.equ/":    "equipment/test.equ",
		"equipment/a/../test.equ": "equipment/test.equ",
		"":                        "",
		"./":                      "",
		".":                       "",
		"\\":                      "",
	} {
		if got := itemTextBatchKey(input); got != want {
			t.Fatalf("itemTextBatchKey(%q) = %q, want %q", input, got, want)
		}
	}
	for input, want := range map[string]string{
		"":                                "",
		"   ":                             "",
		".":                               "",
		"./":                              "",
		"character/partset/testset.equ":   "equipment/character/partset/testset.equ",
		"character\\partset\\testset.equ": "equipment/character/partset/testset.equ",
		"Equipment/Foo.EQU":               "Equipment/Foo.EQU",
		" equipment/foo.equ ":             "equipment/foo.equ",
		"equipment/a/../foo.equ":          "equipment/foo.equ",
	} {
		if got := partSetDocumentPath(input); got != want {
			t.Fatalf("partSetDocumentPath(%q) = %q, want %q", input, got, want)
		}
	}
}
