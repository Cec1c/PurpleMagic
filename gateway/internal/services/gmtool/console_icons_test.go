package gmtool

import (
	"bytes"
	"crypto/sha256"
	"encoding/binary"
	"fmt"
	"net/http/httptest"
	"os"
	"path/filepath"
	"sync"
	"testing"
)

func iconFixture(t *testing.T, layer uint32, hash uint64) string {
	t.Helper()
	b := make([]byte, 128+16+16+24)
	copy(b, "GMICON01")
	le := binary.LittleEndian
	le.PutUint32(b[8:], 1)
	le.PutUint32(b[12:], layer)
	for i, value := range []uint64{1, 144, 1, 160, 128, uint64(len(b))} {
		le.PutUint64(b[16+i*8:], value)
	}
	copy(b[128:], "RIFF\x08\x00\x00\x00WEBP")
	le.PutUint32(b[140:], layer)
	key := sha256.Sum256([]byte("item/a.img\x0012"))
	copy(b[144:], key[:8])
	le.PutUint64(b[152:], hash)
	le.PutUint64(b[160:], hash)
	le.PutUint64(b[168:], 128)
	le.PutUint32(b[176:], 16)
	le.PutUint32(b[180:], 1)
	sum := sha256.Sum256(b[128:])
	copy(b[64:], sum[:])
	path := filepath.Join(t.TempDir(), "icons.bin")
	if err := os.WriteFile(path, b, 0600); err != nil {
		t.Fatal(err)
	}
	return path
}

func TestConsoleIconsReadAt(t *testing.T) {
	cfg := Config{IconBasePackPath: iconFixture(t, 0, 10), IconOverlayPackPath: iconFixture(t, 1, 11), Logger: func(s string, a ...any) { t.Log(s, a) }}
	s := &Server{icons: loadConsoleIcons(cfg), items: &itemIndex{}}
	defer s.Stop()
	e := itemEntry{ID: 42, IconPath: ` /SPRITE\\ITEM//A.IMG `, IconIndex: 12}
	s.items.setEntriesLocked([]itemEntry{e})
	if s.icons.key(e) != "000000000000000b" {
		t.Fatal(s.icons.rev)
	}
	h := s.ExternalHandler("", "", nil)
	var wg sync.WaitGroup
	for i := 0; i < 12; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			for path, want := range map[string]int{"h/000000000000000a": 0, "h/000000000000000b": 1, "i/" + s.icons.rev + "/42": 1, "i/stale/42": -1, "h/123": -1, "h/000000000000000c": -1} {
				w := httptest.NewRecorder()
				h.ServeHTTP(w, httptest.NewRequest("GET", "/console/icons/"+path+".webp", nil))
				if want < 0 {
					if w.Code != 404 || w.Header().Get("Cache-Control") != "public, max-age=300" {
						t.Error(path, w.Code)
					}
				} else if w.Code != 200 || w.Header().Get("Content-Type") != "image/webp" || w.Header().Get("Cache-Control") != "public, max-age=31536000, immutable" || w.Body.Len() != 16 || int(w.Body.Bytes()[12]) != want {
					t.Error(path, w.Code, w.Body.Len())
				}
			}
		}()
	}
	wg.Wait()
	bad := iconFixture(t, 1, 11)
	b, _ := os.ReadFile(bad)
	b[140]++
	if err := os.WriteFile(bad, b, 0600); err != nil {
		t.Fatal(err)
	}
	for _, path := range []string{bad, bad + ".missing", t.TempDir(), ""} {
		cfg.IconOverlayPackPath = path
		c := loadConsoleIcons(cfg)
		if c.rev == s.icons.rev || c.key(e) != "000000000000000a" {
			t.Error("base fallback failed")
		}
		c.close()
	}
	cfg.IconBasePackPath = ""
	if loadConsoleIcons(cfg).rev != "" {
		t.Fatal("empty pack revision")
	}
}

func TestConsoleIconsInvalidLayout(t *testing.T) {
	for _, pos := range []int{0, 8, 12, 16, 24, 32, 40, 48, 56, 64, 152, 168, 176, 180} {
		path := iconFixture(t, 0, 10)
		b, _ := os.ReadFile(path)
		b[pos] ^= 255
		if pos >= 128 {
			sum := sha256.Sum256(b[128:])
			copy(b[64:], sum[:])
		}
		if err := os.WriteFile(path, b, 0600); err != nil {
			t.Fatal(err)
		}
		if p, err := openIconPack(path, 0); err == nil {
			p.file.Close()
			t.Fatal(pos)
		}
	}
}

func TestConsoleIconsReal(t *testing.T) {
	base := os.Getenv("GM_TEST_ICON_BASE")
	if base == "" {
		t.Skip("optional real icon packs")
	}
	c := loadConsoleIcons(Config{IconBasePackPath: base, IconOverlayPackPath: os.Getenv("GM_TEST_ICON_OVERLAY"), Logger: func(s string, a ...any) { t.Log(s, a) }})
	defer c.close()
	for _, p := range []*iconPack{c.base, c.overlay} {
		if p == nil || len(p.frames) == 0 {
			t.Fatal("missing real pack")
		}
		for i := 0; i < len(p.frames); i += 16 {
			key := fmt.Sprintf("%016x", binary.LittleEndian.Uint64(p.frames[i+8:]))
			if i%1024 == 0 && !bytes.HasPrefix(c.read(key), []byte("RIFF")) {
				t.Fatal(key)
			}
		}
		t.Logf("rev=%s frames=%d blobs=%d", c.rev, len(p.frames)/16, len(p.blobs)/24)
	}
}
