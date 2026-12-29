package gmtool

import (
	"context"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"regexp"
	"sort"
	"strconv"
	"strings"
	"sync"
	"time"

	"dnf90.local/gateway/internal/modules/dnf/jobmap"
	dnfpvf "dnf90.local/gateway/internal/modules/dnf/pvf"
	platformpvf "dnf90.local/gateway/internal/platform/pvf"
)

// 物品索引：A21 的发放页依赖一个可搜索的物品表（id/名称/类型/品级/等级/期限）。
// 90CN 侧没有现成索引，这里从运行时 PVF 的 stackable.lst / equipment.lst
// 逐条解析生成，并缓存到磁盘，避免每次重启都重新解析。
const (
	itemListStackable  = "stackable/stackable.lst"
	itemListEquipment  = "equipment/equipment.lst"
	itemIndexCacheFile = "gm-item-index.json"
	itemIndexVersion   = 7
)

var (
	itemTagPattern = regexp.MustCompile(`\[([^\]\[]+)\]`)
	itemIndexDate  = time.FixedZone("CST", 8*60*60)
)

type itemEntry struct {
	Primary            string   `json:"primary"`
	Sub                string   `json:"sub"`
	AttachType         string   `json:"attachType"`
	IconPath           string   `json:"iconPath"`
	IconIndex          int      `json:"iconIndex"`
	ID                 uint32   `json:"itemId"`
	Name               string   `json:"name"`
	Kind               string   `json:"kind"`
	Tag                string   `json:"tag"`
	Segment            string   `json:"segment,omitempty"`
	Special            string   `json:"special,omitempty"`
	Rarity             int      `json:"rarity"`
	MinLevel           int      `json:"minLevel"`
	Grade              int      `json:"grade"`
	StackLimit         int64    `json:"stackLimit"`
	SlotStart          int16    `json:"-"`
	SlotEnd            int16    `json:"-"`
	PVFPath            string   `json:"pvfPath"`
	UsableJob          string   `json:"usableJob"`
	UsableJobLabels    []string `json:"usableJobLabels"`
	UsablePeriodDays   int64    `json:"usablePeriodDays"`
	AbsoluteExpireUnix int64    `json:"absoluteExpireTime"`
	Invalid            bool     `json:"invalid,omitempty"`
}

// documentPath 返回该条目在 PVF 归档里的完整读取路径：`.lst` 里记的通常是相对
// 该种类根的路径（如 stackable.lst 里的 `490007001/chn_490007493.stk`），
// 这里补上种类根前缀。parseItemEntry 与物品详情共用这一处实现，避免两套规则漂移。
func (e itemEntry) documentPath() string {
	if e.Kind == "" {
		return e.PVFPath
	}
	if strings.HasPrefix(strings.ToLower(e.PVFPath), strings.ToLower(e.Kind)+"/") {
		return e.PVFPath
	}
	return e.Kind + "/" + strings.TrimPrefix(e.PVFPath, "/")
}

type itemIndexFile struct {
	Version     int         `json:"version"`
	BuiltAt     string      `json:"builtAt"`
	PVFChecksum string      `json:"pvfChecksum"`
	Entries     []itemEntry `json:"entries"`
}

// Bind disk caches to the loaded archive, not its path or modification time.
// Sources without an archive SHA256 are still searchable, but never reuse disk caches.
func itemIndexSourceChecksum(source dnfpvf.Source) string {
	snapshotter, ok := source.(envPVFSnapshotter)
	if !ok {
		return ""
	}
	checksum := strings.ToLower(strings.TrimSpace(snapshotter.Snapshot().Checksum))
	digest, err := hex.DecodeString(checksum)
	if err != nil || len(digest) != 32 {
		return ""
	}
	return checksum
}

type itemIndex struct {
	mu      sync.RWMutex
	ready   bool
	buildEr error

	counts  itemFacets
	version int
	entries []itemEntry
	byID    map[uint32]int

	cachePath string
	srv       *Server

	startOnce sync.Once
}

func newItemIndex(cachePath string, srv *Server, logger func(string, ...any)) *itemIndex {
	if strings.TrimSpace(cachePath) == "" {
		cachePath = filepath.Join(os.TempDir(), itemIndexCacheFile)
	}
	return &itemIndex{cachePath: cachePath, srv: srv, byID: make(map[uint32]int)}
}

func (ix *itemIndex) start(ctx context.Context) {
	ix.startOnce.Do(func() {
		if err := ix.loadCache(); err != nil {
			ix.srv.cfg.Logger("dnf90 gm item index cache unusable", "error", err)
		}
		if ix.isReady() {
			return
		}
		started := time.Now()
		if err := ix.build(ctx); err != nil {
			if ix.isReady() {
				ix.srv.cfg.Logger("dnf90 gm item index cache write failed", "error", err)
				return
			}
			ix.mu.Lock()
			ix.buildEr = err
			ix.mu.Unlock()
			ix.srv.cfg.Logger("dnf90 gm item index build failed", "error", err)
			return
		}
		ix.mu.RLock()
		count := len(ix.entries)
		ix.mu.RUnlock()
		ix.srv.cfg.Logger("dnf90 gm item index ready",
			"items", count, "elapsed_ms", time.Since(started).Milliseconds())
	})
}

// 下面几个读取方法都带 nil 守卫：Server 在测试里可以只装配需要的部分，
// 缓存未注入时应当「查不到」而不是 panic。

func (ix *itemIndex) isReady() bool {
	if ix == nil {
		return false
	}
	ix.mu.RLock()
	defer ix.mu.RUnlock()
	return ix.ready
}

func (ix *itemIndex) failure() error {
	if ix == nil {
		return nil
	}
	ix.mu.RLock()
	defer ix.mu.RUnlock()
	return ix.buildEr
}

func (ix *itemIndex) snapshot() []itemEntry {
	if ix == nil {
		return nil
	}
	ix.mu.RLock()
	defer ix.mu.RUnlock()
	return ix.entries
}

func (ix *itemIndex) lookup(itemID uint32) (itemEntry, bool) {
	if ix == nil {
		return itemEntry{}, false
	}
	if ix.srv != nil && ix.srv.deps.Catalog != nil {
		v, ok, e := ix.srv.deps.Catalog.item(itemID)
		ix.mu.Lock()
		ix.buildEr = e
		ix.mu.Unlock()
		return v, ok
	}
	ix.mu.RLock()
	defer ix.mu.RUnlock()
	pos, ok := ix.byID[itemID]
	if !ok {
		return itemEntry{}, false
	}
	return ix.entries[pos], true
}

func (ix *itemIndex) name(itemID uint32) string {
	if ix == nil {
		return ""
	}
	if entry, ok := ix.lookup(itemID); ok {
		return entry.Name
	}
	return ""
}

func (ix *itemIndex) loadCache() error {
	if ix.srv != nil && ix.srv.deps.Catalog != nil {
		ix.mu.Lock()
		ix.ready = true
		ix.mu.Unlock()
		return nil
	}
	f, err := os.Open(ix.cachePath)
	if err != nil {
		return err
	}
	defer f.Close()
	info, err := f.Stat()
	if err != nil {
		return err
	}
	if info.Size() > 512<<20 {
		return fmt.Errorf("item summary exceeds size limit")
	}
	decoder := json.NewDecoder(io.LimitReader(f, 512<<20))
	first, err := decoder.Token()
	if err != nil || first != json.Delim('{') {
		return fmt.Errorf("invalid item summary object")
	}
	var payload itemIndexFile
	seen := make(map[string]bool)
	stringsByValue := make(map[string]string)
	labelsByValue := make(map[string][]string)
	intern := func(value string) string {
		if old, ok := stringsByValue[value]; ok {
			return old
		}
		if len(stringsByValue) < 4096 {
			stringsByValue[value] = value
		}
		return value
	}
	for decoder.More() {
		token, e := decoder.Token()
		if e != nil {
			return e
		}
		key, ok := token.(string)
		if !ok || seen[key] {
			return fmt.Errorf("invalid item summary field")
		}
		seen[key] = true
		switch key {
		case "version":
			err = decoder.Decode(&payload.Version)
		case "builtAt":
			err = decoder.Decode(&payload.BuiltAt)
		case "pvfChecksum":
			err = decoder.Decode(&payload.PVFChecksum)
		case "entries":
			token, err = decoder.Token()
			if err != nil || token != json.Delim('[') {
				return fmt.Errorf("invalid item summary entries")
			}
			for decoder.More() {
				if len(payload.Entries) >= 1_000_000 {
					return fmt.Errorf("item summary entry limit exceeded")
				}
				var entry itemEntry
				if err = decoder.Decode(&entry); err != nil {
					return err
				}
				entry.Primary = intern(entry.Primary)
				entry.Sub = intern(entry.Sub)
				entry.IconPath = intern(entry.IconPath)
				entry.AttachType = intern(entry.AttachType)
				entry.Kind = intern(entry.Kind)
				entry.Tag = intern(entry.Tag)
				entry.Segment = intern(entry.Segment)
				entry.Special = intern(entry.Special)
				entry.UsableJob = intern(entry.UsableJob)
				labelsKey := strings.Join(entry.UsableJobLabels, "\x00")
				if labels, ok := labelsByValue[labelsKey]; ok {
					entry.UsableJobLabels = labels
				} else if len(labelsByValue) < 4096 {
					labelsByValue[labelsKey] = entry.UsableJobLabels
				}
				payload.Entries = append(payload.Entries, entry)
			}
			_, err = decoder.Token()
		default:
			return fmt.Errorf("unknown item summary field")
		}
		if err != nil {
			return err
		}
	}
	if _, err = decoder.Token(); err != nil {
		return err
	}
	if decoder.Decode(new(any)) != io.EOF {
		return fmt.Errorf("trailing item summary data")
	}
	if (payload.Version != 6 && payload.Version != itemIndexVersion) || len(payload.Entries) == 0 {
		return fmt.Errorf("item index cache version %d is stale", payload.Version)
	}
	source, err := ix.srv.source()
	if err != nil {
		return err
	}
	checksum := itemIndexSourceChecksum(source)
	if checksum == "" || payload.PVFChecksum != checksum {
		return fmt.Errorf("item index cache does not match the loaded PVF")
	}
	ix.mu.Lock()
	ix.version = payload.Version
	ix.setEntriesLocked(payload.Entries)
	ix.mu.Unlock()
	return nil
}

func (ix *itemIndex) setEntriesLocked(entries []itemEntry) {
	ix.entries = entries
	ix.byID = make(map[uint32]int, len(entries))
	for pos := range entries {
		e := &entries[pos]
		if e.Primary == "" {
			// v6 has only the type tag. Never guess the missing icon or binding.
			e.Primary, e.Sub = itemCategory(e.Kind, e.Tag, "")
			e.AttachType = "unknown"
			e.UsableJobLabels = usableJobLabels(e.UsableJob)
		}
		ix.byID[e.ID] = pos
	}
	ix.counts = countItems(entries, itemFilters{job: -1})
	ix.ready = true
	ix.buildEr = nil
}

func (ix *itemIndex) build(ctx context.Context) error {
	source, err := ix.srv.source()
	if err != nil {
		return err
	}
	refs := make(map[uint32]itemEntry, 4096)
	if err := collectItemRefs(source, itemListStackable, "stackable", refs); err != nil {
		return err
	}
	if err := collectItemRefs(source, itemListEquipment, "equipment", refs); err != nil {
		return err
	}
	ids := make([]uint32, 0, len(refs))
	for id := range refs {
		ids = append(ids, id)
	}
	sort.Slice(ids, func(i, j int) bool { return ids[i] < ids[j] })

	entries := make([]itemEntry, len(ids))
	paths := make([]string, len(ids))
	for pos, id := range ids {
		entries[pos] = refs[id]
		paths[pos] = entries[pos].documentPath()
	}
	if batch, ok := source.(textBatchReader); ok {
		// 归档来源按归档顺序批量读文本：每个压缩组只解压一次，避免 20 万条物品
		// 逐条随机解压所在组。结果仍按物品 ID 顺序回填，条目顺序不变。
		positions := make(map[string][]int, len(paths))
		for pos, documentPath := range paths {
			key := itemTextBatchKey(documentPath)
			positions[key] = append(positions[key], pos)
		}
		if err := batch.ReadTexts(paths, func(documentPath, text string) error {
			if err := ctx.Err(); err != nil {
				return err
			}
			for _, pos := range positions[itemTextBatchKey(documentPath)] {
				parseItemEntryText(&entries[pos], text)
			}
			return nil
		}); err != nil {
			return err
		}
	} else {
		for pos := range entries {
			if err := ctx.Err(); err != nil {
				return err
			}
			parseItemEntry(source, &entries[pos])
		}
	}
	kept := make([]itemEntry, 0, len(entries))
	for pos := range entries {
		if strings.TrimSpace(entries[pos].Name) == "" {
			// 没有名字的条目对发放页没有意义，且会让搜索出现空白行。
			continue
		}
		kept = append(kept, entries[pos])
	}
	entries = kept

	if err := ctx.Err(); err != nil {
		return err
	}
	if len(entries) == 0 {
		return fmt.Errorf("item summary has no named entries")
	}
	ix.mu.Lock()
	ix.version = itemIndexVersion
	ix.setEntriesLocked(entries)
	ix.mu.Unlock()
	checksum := itemIndexSourceChecksum(source)
	if checksum == "" {
		return nil
	}
	f, err := os.CreateTemp(filepath.Dir(ix.cachePath), ".items-*.tmp")
	if err != nil {
		return err
	}
	defer os.Remove(f.Name())
	payload := itemIndexFile{Version: itemIndexVersion, BuiltAt: time.Now().UTC().Format(time.RFC3339), PVFChecksum: checksum, Entries: entries}
	err = json.NewEncoder(f).Encode(payload)
	if closeErr := f.Close(); err == nil {
		err = closeErr
	}
	if err != nil {
		return err
	}
	if err := ctx.Err(); err != nil {
		return err
	}
	return os.Rename(f.Name(), ix.cachePath)
}

type ItemIndexReport struct {
	Path        string `json:"path"`
	Items       int    `json:"items"`
	Version     int    `json:"version"`
	PVFChecksum string `json:"pvfChecksum"`
	Reused      bool   `json:"reused"`
}

// BuildItemIndex upgrades v6 on explicit builds. Runtime readers accept both versions.
func BuildItemIndex(ctx context.Context, source dnfpvf.Source, path string) (ItemIndexReport, error) {
	report := ItemIndexReport{Path: path, Version: itemIndexVersion, PVFChecksum: itemIndexSourceChecksum(source)}
	if report.PVFChecksum == "" || strings.TrimSpace(path) == "" {
		return report, fmt.Errorf("item index requires an archive SHA256 and summary path")
	}
	if err := ctx.Err(); err != nil {
		return report, err
	}
	s := &Server{deps: Deps{PVF: func() (dnfpvf.Source, error) { return source, nil }}, pvf: newPVFCache()}
	ix := newItemIndex(path, s, nil)
	if err := ix.loadCache(); err == nil && ix.version == itemIndexVersion {
		report.Reused = true
	} else if err := ix.build(ctx); err != nil {
		return report, err
	}
	report.Items = len(ix.entries)
	return report, nil
}

func collectItemRefs(source dnfpvf.Source, listPath, kind string, out map[uint32]itemEntry) error {
	text, err := source.ReadText(listPath)
	if err != nil {
		return fmt.Errorf("read %s: %w", listPath, err)
	}
	document, err := dnfpvf.Parse(listPath, text)
	if err != nil {
		return fmt.Errorf("parse %s: %w", listPath, err)
	}
	for _, entry := range dnfpvf.ParseList(document) {
		if entry.ID <= 0 || entry.ID > int64(^uint32(0)) {
			continue
		}
		id := uint32(entry.ID)
		if kind == "equipment" {
			if _, exists := out[id]; exists {
				continue
			}
		}
		out[id] = itemEntry{ID: id, Kind: kind, PVFPath: entry.Path}
	}
	return nil
}

// textBatchReader 是归档来源（platformpvf.DiskArchive）提供的批量文本读取
// 能力：一次按归档顺序读多份文本，每个压缩组最多解压一次。离线索引构建
// 在来源支持时走批量路径；其它来源（测试替身、内存档）继续逐条 ReadText。
type textBatchReader interface {
	ReadTexts(paths []string, visit platformpvf.TextBatchVisitor) error
}

func parseItemEntry(source dnfpvf.Source, entry *itemEntry) {
	if source == nil || entry == nil {
		return
	}
	text, err := source.ReadText(entry.documentPath())
	if err != nil {
		entry.Invalid = true
		return
	}
	parseItemEntryText(entry, text)
}

// parseItemEntryText 解析已读出的物品文档文本，供逐条与批量两条路径共用。
func parseItemEntryText(entry *itemEntry, text string) {
	if entry == nil {
		return
	}
	path := entry.documentPath()
	document, err := dnfpvf.Parse(path, text)
	if err != nil {
		entry.Invalid = true
		return
	}
	entry.Name, _ = document.Text("name")
	entry.Name = strings.TrimSpace(entry.Name)
	if rarity, ok := document.Int("rarity"); ok {
		entry.Rarity = int(rarity)
	} else {
		entry.Rarity = -1
	}
	if grade, ok := document.Int("grade"); ok {
		entry.Grade = int(grade)
	}
	if limit, ok := document.Int("stack limit"); ok && limit > 0 {
		entry.StackLimit = limit
	}
	if minLevel, ok := document.Int("minimum level"); ok && minLevel > 0 {
		entry.MinLevel = int(minLevel)
	}
	if period, ok := document.Int("usable period"); ok && period > 0 {
		entry.UsablePeriodDays = period
	}
	if raw, ok := document.Text("expiration date"); ok {
		if parsed, err := time.ParseInLocation("2006-01-02 15:04:05", strings.TrimSpace(raw), itemIndexDate); err == nil {
			entry.AbsoluteExpireUnix = parsed.Unix()
		}
	}
	if usableJobs := document.Texts("usable job"); len(usableJobs) > 0 {
		entry.UsableJob = strings.TrimSpace(strings.Join(usableJobs, " "))
		entry.UsableJobLabels = usableJobLabels(entry.UsableJob)
	}
	if entry.Kind == "stackable" {
		stackableType, _ := document.Text("stackable type")
		entry.Tag = firstItemTag(stackableType)
		entry.Segment = stackSegment(entry.Tag)
	} else {
		equipmentType, _ := document.Text("equipment type")
		entry.Tag = firstItemTag(equipmentType)
	}
	entry.Special = itemSpecial(text)
	category, _ := document.Text("item category")
	entry.Primary, entry.Sub = itemCategory(entry.Kind, entry.Tag, category)
	binding, _ := document.Text("attach type")
	entry.AttachType = itemBinding(binding)
	iconPath, _ := document.Text("icon")
	if index, ok := document.Int("icon"); ok && index >= 0 {
		entry.IconPath, entry.IconIndex = normalizeIconPath(iconPath), int(index)
	}
}

// firstItemTag 返回类型串里的第一个 [tag]，lowercase，与 A21 的 FirstTag 同义。
func firstItemTag(value string) string {
	match := itemTagPattern.FindStringSubmatch(value)
	if len(match) < 2 {
		return ""
	}
	return strings.ToLower(strings.Join(strings.Fields(match[1]), " "))
}

func stackSegment(tag string) string {
	switch {
	case tag == "":
		return "消耗品"
	case strings.HasPrefix(tag, "creature"), strings.HasPrefix(tag, "feed"):
		return "宠物消耗品"
	case strings.HasPrefix(tag, "material expert job"):
		return "副职业材料"
	case strings.HasPrefix(tag, "material"):
		return "材料"
	case strings.HasPrefix(tag, "quest"):
		return "任务品"
	case strings.HasPrefix(tag, "avatar emblem"):
		return "徽章"
	default:
		return "消耗品"
	}
}

func itemSpecial(text string) string {
	lower := strings.ToLower(text)
	if idx := strings.Index(lower, "[item category]"); idx >= 0 {
		value := strings.TrimLeft(lower[idx+len("[item category]"):], " `\t")
		switch {
		case strings.HasPrefix(value, "legacy"):
			return "legacy"
		case strings.HasPrefix(value, "boss drop"):
			return "boss"
		}
	}
	if strings.Contains(lower, "[random option]") {
		return "sealed"
	}
	return ""
}

var usableJobTokenLabels = map[string]string{
	"swordman":         "鬼剑士",
	"fighter":          "格斗家",
	"gunner":           "神枪手",
	"mage":             "魔法师",
	"priest":           "圣职者",
	"thief":            "暗夜使者",
	"at swordman":      "女鬼剑士",
	"demonic swordman": "黑暗武士",
	"knight":           "守护者",
	"creator":          "缔造者",
	"creator mage":     "缔造者",
	"demonic lancer":   "魔枪士",
	"gun blader":       "枪剑士",
	"at gunner":        "女神枪手",
	"at fighter":       "男格斗家",
	"at mage":          "男魔法师",
	"at priest":        "圣职者(女)",
	"any":              "所有职业",
	"all":              "所有职业",
}

func usableJobLabels(usableJob string) []string {
	normalized := strings.ToLower(strings.ReplaceAll(strings.ReplaceAll(usableJob, "`", ""), "_", " "))
	normalized = strings.Join(strings.Fields(normalized), " ")
	if normalized == "" {
		return nil
	}
	tokens := itemTagPattern.FindAllStringSubmatch(usableJob, -1)
	labels := make([]string, 0, len(tokens))
	seen := make(map[string]struct{}, len(tokens))
	for _, token := range tokens {
		value := strings.ToLower(strings.Join(strings.Fields(token[1]), " "))
		if value == "" {
			continue
		}
		if _, exists := seen[value]; exists {
			continue
		}
		seen[value] = struct{}{}
		if label, ok := usableJobTokenLabels[value]; ok {
			labels = append(labels, label)
			continue
		}
		labels = append(labels, value)
	}
	if len(labels) == 0 {
		labels = append(labels, normalized)
	}
	return labels
}

// searchItems 复刻 A21 的 /api/items/browse 过滤语义。
type itemSearchQuery struct {
	Q          string
	Kind       string
	Tags       []string
	Segments   []string
	Special    string
	MinLevel   int
	MaxLevel   int
	Rarity     int
	Limit      int
	Offset     int
	UsableJob  int
	Expiration string
	// Group 是上游 GMSearchItemPage 的分组过滤（stackable/pet/avatar/equipment/other）。
	// 空串 = 不过滤（本仓既有行为不变）；"all" 是上游的显式逃生口，同样视为不过滤。
	Group string
}

func (ix *itemIndex) search(query itemSearchQuery) ([]itemEntry, int) {
	entries := ix.snapshot()
	now := time.Now().Unix()
	offset := max(0, query.Offset)
	limit := max(0, query.Limit)
	page := make([]itemEntry, 0, min(64, limit))
	total := 0
	for _, entry := range entries {
		if !matchItemEntry(entry, query, now) {
			continue
		}
		if total >= offset && len(page) < limit {
			page = append(page, entry)
		}
		total++
	}
	if offset >= total {
		return nil, total
	}
	return page, total
}

func matchItemEntry(entry itemEntry, query itemSearchQuery, now int64) bool {
	if query.Kind != "" && entry.Kind != query.Kind {
		return false
	}
	if query.Group != "" && !strings.EqualFold(query.Group, "all") && itemGroup(entry) != strings.ToLower(query.Group) {
		return false
	}
	if len(query.Tags) > 0 && !containsFold(query.Tags, entry.Tag) {
		return false
	}
	if len(query.Segments) > 0 && !containsFold(query.Segments, entry.Segment) {
		return false
	}
	if query.Special != "" && !strings.EqualFold(entry.Special, query.Special) {
		return false
	}
	if query.Rarity >= 0 && entry.Rarity != query.Rarity {
		return false
	}
	if query.MinLevel > 0 && entry.MinLevel < query.MinLevel {
		return false
	}
	if query.MaxLevel > 0 && entry.MinLevel > query.MaxLevel {
		return false
	}
	if query.Q != "" {
		if numeric, err := strconv.ParseUint(query.Q, 10, 32); err == nil {
			if uint32(numeric) != entry.ID {
				return false
			}
		} else if !strings.Contains(strings.ToLower(entry.Name), strings.ToLower(query.Q)) {
			return false
		}
	}
	if query.UsableJob != -1 && entry.Kind == "equipment" {
		switch {
		case query.UsableJob == -2:
			if !isUnrestrictedUsableJob(entry.UsableJob) {
				return false
			}
		case query.UsableJob >= 0:
			if !usableByJob(entry.UsableJob, query.UsableJob) {
				return false
			}
		}
	}
	if !matchItemExpiration(entry, query.Expiration, now) {
		return false
	}
	return true
}

// itemGroup 是上游 gmItemGroup（gm_extended.go:756）在本仓 itemEntry 上的等价实现：
// 先按 kind 把 stackable 归为 "stackable"，其余按装备类型的第一个 [tag] 分到
// pet / avatar / equipment，都不匹配则落 "other"。
//
// 与上游的差异只有一处：上游对整串 `equipment type` 做首尾方括号裁剪
// （gmItemTypeTag，gm_extended.go:732），复合类型串会被裁歪；本仓用
// itemEntry.Tag（PVF 里的第一个 [tag]，见 firstItemTag）——单 tag 的常见形态
// 两者结果一致，复合串本仓更稳。
func itemGroup(entry itemEntry) string {
	if entry.Kind == "stackable" {
		return "stackable"
	}
	switch entry.Tag {
	case "creature", "artifact red", "artifact blue", "artifact green":
		return "pet"
	case "hat avatar", "hair avatar", "face avatar", "coat avatar", "breast avatar",
		"waist avatar", "pants avatar", "shoes avatar", "skin avatar", "aurora avatar",
		"weapon avatar":
		return "avatar"
	case "weapon", "coat", "shoulder", "pants", "shoes", "waist", "amulet", "wrist",
		"ring", "support", "magic stone", "support weapon", "title name", "name tag":
		return "equipment"
	default:
		return "other"
	}
}

func containsFold(values []string, candidate string) bool {
	for _, value := range values {
		if strings.EqualFold(value, candidate) {
			return true
		}
	}
	return false
}

func isUnrestrictedUsableJob(usableJob string) bool {
	normalized := strings.ToLower(strings.ReplaceAll(usableJob, "`", ""))
	normalized = strings.Join(strings.Fields(normalized), " ")
	return normalized == "" || normalized == "[any]" || normalized == "[all]"
}

func usableByJob(usableJob string, job int) bool {
	if !jobmap.Valid(job) {
		return false
	}
	if isUnrestrictedUsableJob(usableJob) {
		return true
	}
	return jobmap.MatchesQuestTag(usableJob, job) || job == 10 && strings.Contains(strings.ToLower(usableJob), "[creator]")
}

func matchItemExpiration(entry itemEntry, filter string, now int64) bool {
	filter = strings.ToLower(strings.TrimSpace(filter))
	if filter == "" || filter == "all" {
		return true
	}
	hasAbsolute := entry.AbsoluteExpireUnix > 0
	hasPeriod := entry.UsablePeriodDays > 0
	switch filter {
	case "active":
		return !hasAbsolute || entry.AbsoluteExpireUnix > now
	case "limited":
		return hasAbsolute || hasPeriod
	case "none":
		return !hasAbsolute && !hasPeriod
	case "relative":
		return hasPeriod
	case "absolute":
		return hasAbsolute
	case "expired":
		return hasAbsolute && entry.AbsoluteExpireUnix <= now
	default:
		return true
	}
}
