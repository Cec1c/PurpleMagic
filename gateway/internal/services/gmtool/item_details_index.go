package gmtool

import (
	"bytes"
	"compress/zlib"
	"context"
	"crypto/sha256"
	"encoding/binary"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"path"
	"path/filepath"
	"sort"
	"strings"

	dnfpvf "dnf90.local/gateway/internal/modules/dnf/pvf"
	platformpvf "dnf90.local/gateway/internal/platform/pvf"
)

const detailIndexVersion = 3
const detailHeaderSize = 128
const detailRecordSize = 48
const maxItemDetailBytes = 8 << 20
const detailIndexMagic = "GMITEM02"

const detailProgressEvery = 20000

func itemDetailIndexPath(summaryPath, checksum string) string {
	if checksum == "" || summaryPath == "" {
		return ""
	}
	return filepath.Join(filepath.Dir(summaryPath), fmt.Sprintf("item-details-v%d-%s.bin", detailIndexVersion, checksum))
}

func openItemDetailIndex(path, checksum string) (*os.File, []byte, error) {
	if path == "" || checksum == "" {
		return nil, nil, os.ErrNotExist
	}
	f, err := os.Open(path)
	if err != nil {
		return nil, nil, err
	}
	fail := func(e error) (*os.File, []byte, error) { f.Close(); return nil, nil, e }
	header := make([]byte, detailHeaderSize)
	if _, err = f.ReadAt(header, 0); err != nil {
		return fail(err)
	}
	size, err := f.Stat()
	if err != nil {
		return fail(err)
	}
	count := binary.LittleEndian.Uint64(header[40:48])
	offset := binary.LittleEndian.Uint64(header[48:56])
	if string(header[:8]) != detailIndexMagic || hex.EncodeToString(header[8:40]) != checksum || binary.LittleEndian.Uint64(header[64:72]) != detailIndexVersion || count > 10_000_000 || offset < detailHeaderSize || offset > uint64(size.Size()) || offset+count*detailRecordSize != uint64(size.Size()) || binary.LittleEndian.Uint64(header[56:64]) != uint64(size.Size()) {
		return fail(errors.New("item detail index header mismatch"))
	}
	return f, header, nil
}

// Binary search reads at most one record per step; only the requested JSON
// projection is allocated. The full text/detail corpus never becomes a Go map.
func readItemDetailIndex(ctx context.Context, path, checksum string, id uint32) (*itemProjection, error) {
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	f, h, err := openItemDetailIndex(path, checksum)
	if err != nil {
		return nil, err
	}
	defer f.Close()
	indexOffset := binary.LittleEndian.Uint64(h[48:56])
	low, high := uint64(0), binary.LittleEndian.Uint64(h[40:48])
	var record [detailRecordSize]byte
	for low < high {
		if err = ctx.Err(); err != nil {
			return nil, err
		}
		mid := low + (high-low)/2
		if _, err = f.ReadAt(record[:], int64(indexOffset+mid*detailRecordSize)); err != nil {
			return nil, err
		}
		found := binary.LittleEndian.Uint32(record[:4])
		if found < id {
			low = mid + 1
			continue
		}
		if found > id {
			high = mid
			continue
		}
		length := binary.LittleEndian.Uint32(record[4:8])
		offset := binary.LittleEndian.Uint64(record[8:16])
		if length == 0 || length > maxItemDetailBytes || offset < detailHeaderSize || offset+uint64(length) > indexOffset {
			return nil, errors.New("invalid item detail record bounds")
		}
		raw := make([]byte, length)
		if _, err = f.ReadAt(raw, int64(offset)); err != nil {
			return nil, err
		}
		hash := sha256.Sum256(raw)
		if string(hash[:]) != string(record[16:]) {
			return nil, errors.New("item detail checksum mismatch")
		}
		decoder, e := zlib.NewReader(bytes.NewReader(raw))
		if e != nil {
			return nil, e
		}
		decoded, e := io.ReadAll(io.LimitReader(decoder, maxItemDetailBytes+1))
		decoder.Close()
		if e != nil || len(decoded) > maxItemDetailBytes {
			return nil, errors.New("invalid compressed item detail")
		}
		var value itemProjection
		if err = json.Unmarshal(decoded, &value); err != nil {
			return nil, err
		}
		projectedID, err := projectionItemID(&value)
		if err != nil || projectedID != id || value.PVFChecksum != checksum {
			return nil, errors.New("item detail identity mismatch")
		}
		return &value, ctx.Err()
	}
	return nil, os.ErrNotExist
}

type ItemDetailBuildReport struct {
	Path        string `json:"path"`
	PVFChecksum string `json:"pvfChecksum"`
	Items       int    `json:"items"`
	Failed      int    `json:"failed"`
	Reused      bool   `json:"reused"`
	Bytes       int64  `json:"bytes"`
}

// BuildItemDetails performs an offline, sequential compilation. A validated
// archive digest and parser version identify each immutable index generation.
func BuildItemDetails(ctx context.Context, source dnfpvf.Source, summaryPath string, log func(string, ...any)) (ItemDetailBuildReport, error) {
	if log == nil {
		log = func(string, ...any) {}
	}
	checksum := itemIndexSourceChecksum(source)
	report := ItemDetailBuildReport{Path: itemDetailIndexPath(summaryPath, checksum), PVFChecksum: checksum}
	if report.Path == "" {
		return report, errors.New("item details require an archive SHA256 and summary path")
	}
	if err := ctx.Err(); err != nil {
		return report, err
	}
	if f, h, err := openItemDetailIndex(report.Path, checksum); err == nil {
		hash := sha256.New()
		offset := binary.LittleEndian.Uint64(h[48:56])
		_, err = io.Copy(hash, io.NewSectionReader(f, int64(offset), int64(binary.LittleEndian.Uint64(h[56:64])-offset)))
		indexOK := err == nil && string(hash.Sum(nil)) == string(h[72:104])
		hash.Reset()
		_, err = io.Copy(hash, io.NewSectionReader(f, detailHeaderSize, int64(offset-detailHeaderSize)))
		f.Close()
		if indexOK && err == nil && string(hash.Sum(nil)[:24]) == string(h[104:128]) {
			report.Reused = true
			report.Items = int(binary.LittleEndian.Uint64(h[40:48]))
			report.Bytes = int64(binary.LittleEndian.Uint64(h[56:64]))
			return report, ctx.Err()
		}
	}
	if err := os.MkdirAll(filepath.Dir(report.Path), 0700); err != nil {
		return report, err
	}
	s := &Server{cfg: Config{Logger: log}, deps: Deps{PVF: func() (dnfpvf.Source, error) { return source, nil }}, pvf: newPVFCache()}
	ix := newItemIndex(summaryPath, s, log)
	s.items = ix
	ix.start(ctx)
	if !ix.isReady() {
		return report, ix.failure()
	}
	// 索引已就绪：投影阶段改用批量预取源。套装文档整轮常驻内存；物品文档在
	// 一次归档顺序扫描中逐篇投影——基线逐条随机 ReadText 时每条物品都要解压
	// 一个压缩组，整批扫描后每个组只解压一次。
	prefetch := newPrefetchedSource(source)
	s.deps.PVF = func() (dnfpvf.Source, error) { return prefetch, nil }
	if err := prefetchItemDetailSets(ctx, source, s, prefetch); err != nil {
		return report, err
	}
	entries := ix.snapshot()
	f, err := os.CreateTemp(filepath.Dir(report.Path), ".item-details-*")
	if err != nil {
		return report, err
	}
	tmp := f.Name()
	defer os.Remove(tmp)
	defer f.Close()
	if _, err = f.Write(make([]byte, detailHeaderSize)); err != nil {
		return report, err
	}
	type detailRecord [detailRecordSize]byte
	records := make([]detailRecord, 0, len(entries))
	offset := uint64(detailHeaderSize)
	dataHash := sha256.New()
	var compressed bytes.Buffer
	encoder, _ := zlib.NewWriterLevel(&compressed, zlib.BestSpeed)
	nextProgress := detailProgressEvery
	overlay := make(map[string]string, 1)
	writeDetail := func(entry itemEntry, text string) error {
		if err := ctx.Err(); err != nil {
			return err
		}
		documentPath := entry.documentPath()
		overlay[itemTextBatchKey(documentPath)] = text
		prefetch.overlay = overlay
		value, e := s.projectItem(ctx, prefetch, entry)
		delete(overlay, itemTextBatchKey(documentPath))
		prefetch.overlay = nil
		if e != nil {
			report.Failed++
			log("item detail omitted", "itemId", entry.ID, "error", e)
			return nil
		}
		raw, e := json.Marshal(value)
		if e != nil || len(raw) > maxItemDetailBytes {
			return fmt.Errorf("item %d detail exceeds format limits", entry.ID)
		}
		compressed.Reset()
		encoder.Reset(&compressed)
		if _, err = encoder.Write(raw); err != nil {
			return err
		}
		if err = encoder.Close(); err != nil {
			return err
		}
		raw = compressed.Bytes()
		if len(raw) > maxItemDetailBytes {
			return fmt.Errorf("item %d compressed detail exceeds format limits", entry.ID)
		}
		var record detailRecord
		binary.LittleEndian.PutUint32(record[:4], entry.ID)
		binary.LittleEndian.PutUint32(record[4:8], uint32(len(raw)))
		binary.LittleEndian.PutUint64(record[8:16], offset)
		hash := sha256.Sum256(raw)
		copy(record[16:], hash[:])
		if _, err = f.Write(raw); err != nil {
			return err
		}
		dataHash.Write(raw)
		offset += uint64(len(raw))
		records = append(records, record)
		report.Items++
		if report.Items >= nextProgress {
			log("item detail progress", "items", report.Items, "total", len(entries))
			nextProgress += detailProgressEvery
		}
		return nil
	}
	if batch, ok := source.(textBatchReader); ok {
		// 一次扫描归档，按归档顺序（组内偏移升序）回传文本。详情数据区按到达
		// 顺序写入（记录自带偏移，数据区无须有序），记录表写完后按物品 ID 排序，
		// 以保证在线二分查找。
		byKey := make(map[string][]int, len(entries))
		paths := make([]string, len(entries))
		for pos := range entries {
			documentPath := entries[pos].documentPath()
			paths[pos] = documentPath
			key := itemTextBatchKey(documentPath)
			byKey[key] = append(byKey[key], pos)
		}
		processed := make([]bool, len(entries))
		// 批量回调发生在归档写锁内部：此时不得再向底层归档回读（会自锁）。
		// 所有文档文本都在 overlay/shared 里，未预取到的路径按缺失处理。
		prefetch.frozen = true
		if err := batch.ReadTexts(paths, func(documentPath, text string) error {
			for _, pos := range byKey[itemTextBatchKey(documentPath)] {
				processed[pos] = true
				if e := writeDetail(entries[pos], text); e != nil {
					return e
				}
			}
			return nil
		}); err != nil {
			prefetch.frozen = false
			return report, err
		}
		prefetch.frozen = false
		for pos := range entries {
			if processed[pos] {
				continue
			}
			report.Failed++
			log("item detail omitted", "itemId", entries[pos].ID, "error", errors.New("item document is missing from the archive"))
		}
	} else {
		for _, entry := range entries {
			text, e := source.ReadText(entry.documentPath())
			if e != nil {
				report.Failed++
				log("item detail omitted", "itemId", entry.ID, "error", e)
				continue
			}
			if e := writeDetail(entry, text); e != nil {
				return report, e
			}
		}
	}
	if report.Items == 0 {
		return report, errors.New("no readable item details")
	}
	sort.Slice(records, func(i, j int) bool {
		return binary.LittleEndian.Uint32(records[i][:4]) < binary.LittleEndian.Uint32(records[j][:4])
	})
	recordsHash := sha256.New()
	for i := range records {
		if _, err = recordsHash.Write(records[i][:]); err != nil {
			return report, err
		}
		if _, err = f.Write(records[i][:]); err != nil {
			return report, err
		}
	}
	header := make([]byte, detailHeaderSize)
	copy(header[:8], detailIndexMagic)
	digest, _ := hex.DecodeString(checksum)
	copy(header[8:40], digest)
	binary.LittleEndian.PutUint64(header[40:48], uint64(report.Items))
	binary.LittleEndian.PutUint64(header[48:56], offset)
	report.Bytes = int64(offset) + int64(len(records)*detailRecordSize)
	binary.LittleEndian.PutUint64(header[56:64], uint64(report.Bytes))
	binary.LittleEndian.PutUint64(header[64:72], detailIndexVersion)
	copy(header[72:104], recordsHash.Sum(nil))
	copy(header[104:128], dataHash.Sum(nil)[:24])
	if _, err = f.WriteAt(header, 0); err != nil {
		return report, err
	}
	if err = f.Sync(); err != nil {
		return report, err
	}
	if err = f.Close(); err != nil {
		return report, err
	}
	if err = ctx.Err(); err != nil {
		return report, err
	}
	if err = os.Rename(tmp, report.Path); err != nil {
		return report, err
	}
	return report, nil
}

// prefetchedSource 在底层 PVF 来源之上叠加已批量读出的文本：overlay 是当前批
// 次的物品文档，shared 是整轮常驻的套装等共享文档；未预取到的路径仍回落到原
// 来源（例如异常数据引用的其它文件）。Snapshot 透传，使索引校验与身份字段一致。
type prefetchedSource struct {
	base     dnfpvf.Source
	shared   map[string]string
	overlay  map[string]string
	snapshot platformpvf.ArchiveSnapshot
	// frozen 为真时（批量读回调内部，归档写锁已被持有）不再回落到 base，
	// 防止同一 goroutine 重入归档锁自锁；未预取到的路径按缺失报错。
	frozen bool
}

func newPrefetchedSource(base dnfpvf.Source) *prefetchedSource {
	p := &prefetchedSource{base: base, shared: map[string]string{}}
	if snapshotter, ok := base.(envPVFSnapshotter); ok {
		p.snapshot = snapshotter.Snapshot()
	}
	return p
}

func (p *prefetchedSource) ReadText(relativePath string) (string, error) {
	key := itemTextBatchKey(relativePath)
	if text, ok := p.overlay[key]; ok {
		return text, nil
	}
	if text, ok := p.shared[key]; ok {
		return text, nil
	}
	if p.frozen {
		return "", fmt.Errorf("PVF text %q was not prefetched", relativePath)
	}
	return p.base.ReadText(relativePath)
}

func (p *prefetchedSource) Snapshot() platformpvf.ArchiveSnapshot {
	return p.snapshot
}

// prefetchItemDetailSets 一次性读入套装列表引用的全部套装文档。同一份套装文档
// 会被大量装备共享，整轮详情构建期间常驻内存（90CN 真档约数 MB）。
func prefetchItemDetailSets(ctx context.Context, source dnfpvf.Source, s *Server, prefetch *prefetchedSource) error {
	references, err := s.pvf.equipmentPartSets(s)
	if err != nil {
		// 精简或测试 PVF 可能没有套装表；投影阶段仍会按需读取并报错，这里只跳过预取。
		if s.cfg.Logger != nil {
			s.cfg.Logger("item detail set prefetch skipped", "error", err)
		}
		return nil
	}
	setPaths := make([]string, 0, len(references))
	seen := make(map[string]struct{}, len(references))
	for _, reference := range references {
		setPath := partSetDocumentPath(reference.Path)
		if setPath == "" {
			continue
		}
		key := itemTextBatchKey(setPath)
		if _, exists := seen[key]; exists {
			continue
		}
		seen[key] = struct{}{}
		setPaths = append(setPaths, setPath)
	}
	return readDetailTexts(ctx, source, setPaths, func(relativePath, text string) {
		prefetch.shared[itemTextBatchKey(relativePath)] = text
	})
}

// itemTextBatchKey 归一化批量文本回调里的路径键，对齐归档索引的 pathKey 规则
// （小写、反斜杠转正斜杠、去前导 ./ 与 /、path.Clean），使回调拼写与请求拼写
// 不同大小写时仍能对应到同一条目。
func itemTextBatchKey(value string) string {
	value = strings.TrimSpace(strings.ReplaceAll(value, "\\", "/"))
	for strings.HasPrefix(value, "./") || strings.HasPrefix(value, "/") {
		value = strings.TrimPrefix(value, "./")
		value = strings.TrimPrefix(value, "/")
	}
	if value == "" {
		return ""
	}
	clean := strings.TrimSuffix(path.Clean(value), "/")
	if clean == "." {
		return ""
	}
	return strings.ToLower(clean)
}

// readDetailTexts 用归档的批量接口读文本；来源不支持批量时逐条读取。缺失的
// 文档跳过（与批量接口一致），由投影阶段按需报错。
func readDetailTexts(ctx context.Context, source dnfpvf.Source, paths []string, visit func(relativePath, text string)) error {
	if batch, ok := source.(textBatchReader); ok {
		return batch.ReadTexts(paths, func(relativePath, text string) error {
			if err := ctx.Err(); err != nil {
				return err
			}
			visit(relativePath, text)
			return nil
		})
	}
	for _, relativePath := range paths {
		if err := ctx.Err(); err != nil {
			return err
		}
		text, err := source.ReadText(relativePath)
		if err != nil {
			continue
		}
		visit(relativePath, text)
	}
	return nil
}
