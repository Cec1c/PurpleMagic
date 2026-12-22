package gmtool

import (
	"bytes"
	"crypto/sha256"
	"encoding/binary"
	"errors"
	"fmt"
	"io"
	"net/http"
	"os"
	"sort"
	"strconv"
	"strings"
)

// GMICON01 stores the data before two sorted, little-endian tables. Keep
// only the tables resident. Each request reads its own WebP at a fixed offset.
type iconPack struct {
	file          *os.File
	frames, blobs []byte
	digest        [32]byte
}
type consoleIcons struct {
	overlay, base *iconPack
	rev           string
}

func iconFrameKey(path string, index int) uint64 {
	sum := sha256.Sum256([]byte(normalizeIconPath(path) + "\x00" + strconv.Itoa(index)))
	return binary.LittleEndian.Uint64(sum[:])
}

func iconRecord(table []byte, width int, key uint64) []byte {
	n := len(table) / width
	i := sort.Search(n, func(i int) bool { return binary.LittleEndian.Uint64(table[i*width:]) >= key })
	if i == n || binary.LittleEndian.Uint64(table[i*width:]) != key {
		return nil
	}
	return table[i*width : (i+1)*width]
}

func openIconPack(path string, flags uint32) (*iconPack, error) {
	const header = 128
	invalid := errors.New("invalid GMICON01 layout")
	info, err := os.Stat(path)
	if err != nil {
		return nil, err
	}
	if !info.Mode().IsRegular() || info.Size() < header {
		return nil, invalid
	}
	f, err := os.Open(path)
	if err != nil {
		return nil, err
	}
	keep := false
	defer func() {
		if !keep {
			_ = f.Close()
		}
	}()
	var h [header]byte
	if _, err = io.ReadFull(f, h[:]); err != nil {
		return nil, err
	}
	le := binary.LittleEndian
	n, fo := le.Uint64(h[16:]), le.Uint64(h[24:])
	m, bo := le.Uint64(h[32:]), le.Uint64(h[40:])
	total := le.Uint64(h[56:])
	if string(h[:8]) != "GMICON01" || le.Uint32(h[8:]) != 1 || le.Uint32(h[12:]) != flags ||
		le.Uint64(h[48:]) != header || total != uint64(info.Size()) ||
		fo < header || fo > bo || bo > total || total-fo > 128<<20 ||
		(bo-fo)%16 != 0 || n != (bo-fo)/16 || (total-bo)%24 != 0 || m != (total-bo)/24 {
		return nil, invalid
	}
	hash := sha256.New()
	if _, err = io.CopyN(hash, f, int64(fo-header)); err != nil {
		return nil, err
	}
	tables := make([]byte, total-fo)
	if _, err = io.ReadFull(f, tables); err != nil {
		return nil, err
	}
	hash.Write(tables)
	if !bytes.Equal(hash.Sum(nil), h[64:96]) {
		return nil, errors.New("GMICON01 contentSHA256 mismatch")
	}
	p := &iconPack{file: f, frames: tables[:bo-fo], blobs: tables[bo-fo:]}
	copy(p.digest[:], h[64:96])
	end := uint64(header)
	for i := 0; i < len(p.blobs); i += 24 {
		b := p.blobs[i:]
		off, size := le.Uint64(b[8:]), uint64(le.Uint32(b[16:]))
		if (i > 0 && le.Uint64(b) <= le.Uint64(p.blobs[i-24:])) || off != end || size < 12 || size > 1<<20 || size > fo-end || le.Uint32(b[20:]) != 1 {
			return nil, invalid
		}
		end += size
	}
	if end != fo {
		return nil, invalid
	}
	for i := 0; i < len(p.frames); i += 16 {
		b := p.frames[i:]
		if (i > 0 && le.Uint64(b) <= le.Uint64(p.frames[i-16:])) || iconRecord(p.blobs, 24, le.Uint64(b[8:])) == nil {
			return nil, invalid
		}
	}
	keep = true
	return p, nil
}

func loadConsoleIcons(cfg Config) consoleIcons {
	load := func(path string, layer uint32) *iconPack {
		if path == "" {
			return nil
		}
		p, err := openIconPack(path, layer)
		if err != nil {
			cfg.Logger("WARN console icon pack unavailable", "layer", layer, "error", err)
		}
		return p
	}
	c := consoleIcons{base: load(cfg.IconBasePackPath, 0), overlay: load(cfg.IconOverlayPackPath, 1)}
	if c.base == nil && c.overlay == nil {
		cfg.Logger("WARN console icons disabled")
		return c
	}
	sum := sha256.New()
	for layer, p := range []*iconPack{c.base, c.overlay} {
		if p != nil {
			sum.Write([]byte{byte(layer)})
			sum.Write(p.digest[:])
		}
	}
	c.rev = fmt.Sprintf("%x", sum.Sum(nil)[:8])
	return c
}

func (c consoleIcons) close() {
	for _, p := range []*iconPack{c.base, c.overlay} {
		if p != nil {
			_ = p.file.Close()
		}
	}
}

func (c consoleIcons) key(e itemEntry) string {
	if e.IconPath == "" || e.IconIndex < 0 || c.rev == "" {
		return ""
	}
	k := iconFrameKey(e.IconPath, e.IconIndex)
	for _, p := range []*iconPack{c.overlay, c.base} {
		if p == nil {
			continue
		}
		if rec := iconRecord(p.frames, 16, k); rec != nil {
			return fmt.Sprintf("%016x", binary.LittleEndian.Uint64(rec[8:]))
		}
	}
	return ""
}

func (c consoleIcons) read(key string) []byte {
	if len(key) != 16 {
		return nil
	}
	id, err := strconv.ParseUint(key, 16, 64)
	if err != nil {
		return nil
	}
	le := binary.LittleEndian
	for _, p := range []*iconPack{c.overlay, c.base} {
		if p == nil {
			continue
		}
		if rec := iconRecord(p.blobs, 24, id); rec != nil {
			b := make([]byte, le.Uint32(rec[16:]))
			if _, err := p.file.ReadAt(b, int64(le.Uint64(rec[8:]))); err == nil && string(b[:4]) == "RIFF" && string(b[8:12]) == "WEBP" && int(le.Uint32(b[4:])) == len(b)-8 {
				return b
			}
		}
	}
	return nil
}

func (s *Server) consoleIcon(w http.ResponseWriter, r *http.Request) {
	w.Header().Set("Cache-Control", "public, max-age=300")
	if r.Method != http.MethodGet && r.Method != http.MethodHead {
		http.Error(w, "method not allowed", 405)
		return
	}
	path, ok := strings.CutSuffix(strings.TrimPrefix(r.URL.Path, "/console/icons/"), ".webp")
	key := ""
	if ok && s.icons.rev != "" {
		if raw, found := strings.CutPrefix(path, "h/"); found {
			key = raw
		} else if raw, found := strings.CutPrefix(path, "i/"+s.icons.rev+"/"); found {
			if id, err := strconv.ParseUint(raw, 10, 32); err == nil && id > 0 {
				if entry, exists := s.items.lookup(uint32(id)); exists {
					key = s.icons.key(entry)
				}
			}
		}
	}
	b := s.icons.read(key)
	if b == nil {
		http.NotFound(w, r)
		return
	}
	w.Header().Set("Content-Type", "image/webp")
	w.Header().Set("Content-Length", strconv.Itoa(len(b)))
	w.Header().Set("Cache-Control", "public, max-age=31536000, immutable")
	if r.Method != http.MethodHead {
		_, _ = w.Write(b)
	}
}
