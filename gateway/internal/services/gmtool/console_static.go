package gmtool

import (
	"crypto/sha256"
	"encoding/hex"
	"io"
	"net/http"
	"path"
	"regexp"
	"strings"
	"sync"
)

var consoleHashedAssetRe = regexp.MustCompile(`^assets/.+-[A-Za-z0-9_-]{8,}\.(?:js|mjs|css|webp|png|jpe?g|svg|woff2?|ico)$`)

const consoleETagCacheLimit = 1024

type consoleETagEntry struct {
	size    int64
	modNano int64
	etag    string
}

type consoleStaticHandler struct {
	root http.Dir
	mu   sync.RWMutex
	tags map[string]consoleETagEntry
}

func newConsoleStaticHandler(webRoot string) http.Handler {
	return &consoleStaticHandler{
		root: http.Dir(webRoot),
		tags: make(map[string]consoleETagEntry),
	}
}

func consoleCacheControl(rel string) string {
	if consoleHashedAssetRe.MatchString(rel) {
		return "public, max-age=31536000, immutable"
	}
	if strings.HasPrefix(rel, "brand/") || strings.HasPrefix(rel, "assets/") {
		return "public, max-age=604800, stale-while-revalidate=86400"
	}
	return "no-store"
}

func (h *consoleStaticHandler) lookupOrHash(rel string, f http.File, size, modNano int64) (string, http.File, error) {
	// Never memoize mutable HTML (or epoch-zero non-hashed files) by size+mtime:
	// an in-place same-size deploy preserving epoch mtime would otherwise return a false 304.
	memoizable := consoleHashedAssetRe.MatchString(rel) || (!strings.HasSuffix(rel, ".html") && modNano > 0)
	if memoizable {
		h.mu.RLock()
		entry, ok := h.tags[rel]
		h.mu.RUnlock()
		if ok && entry.size == size && entry.modNano == modNano && entry.etag != "" {
			return entry.etag, f, nil
		}
	}
	sum := sha256.New()
	if _, err := io.Copy(sum, f); err != nil {
		return "", f, err
	}
	if _, err := f.Seek(0, io.SeekStart); err != nil {
		_ = f.Close()
		reopened, openErr := h.root.Open("/" + rel)
		if openErr != nil {
			return "", nil, openErr
		}
		f = reopened
	}
	etag := `"` + hex.EncodeToString(sum.Sum(nil)[:16]) + `"`
	if memoizable {
		h.mu.Lock()
		if len(h.tags) >= consoleETagCacheLimit {
			clear(h.tags)
		}
		h.tags[rel] = consoleETagEntry{size: size, modNano: modNano, etag: etag}
		h.mu.Unlock()
	}
	return etag, f, nil
}

func (h *consoleStaticHandler) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodGet && r.Method != http.MethodHead {
		w.Header().Set("Cache-Control", "no-store")
		http.Error(w, http.StatusText(http.StatusMethodNotAllowed), http.StatusMethodNotAllowed)
		return
	}
	raw := r.URL.Path
	if strings.ContainsRune(raw, 0) || strings.ContainsRune(raw, '\\') {
		w.Header().Set("Cache-Control", "no-store")
		http.NotFound(w, r)
		return
	}
	cleaned := path.Clean("/" + raw)
	rel := strings.TrimPrefix(cleaned, "/")
	if rel == "" {
		rel = "index.html"
	}
	f, err := h.root.Open("/" + rel)
	if err != nil {
		w.Header().Set("Cache-Control", "no-store")
		http.NotFound(w, r)
		return
	}
	stat, err := f.Stat()
	if err != nil {
		_ = f.Close()
		w.Header().Set("Cache-Control", "no-store")
		http.NotFound(w, r)
		return
	}
	if stat.IsDir() {
		_ = f.Close()
		rel = path.Join(rel, "index.html")
		f, err = h.root.Open("/" + rel)
		if err != nil {
			w.Header().Set("Cache-Control", "no-store")
			http.NotFound(w, r)
			return
		}
		stat, err = f.Stat()
		if err != nil || stat.IsDir() {
			_ = f.Close()
			w.Header().Set("Cache-Control", "no-store")
			http.NotFound(w, r)
			return
		}
	}
	defer func() {
		if f != nil {
			_ = f.Close()
		}
	}()
	etag, nextFile, err := h.lookupOrHash(rel, f, stat.Size(), stat.ModTime().UnixNano())
	f = nextFile
	if err != nil {
		w.Header().Set("Cache-Control", "no-store")
		http.Error(w, http.StatusText(http.StatusInternalServerError), http.StatusInternalServerError)
		return
	}
	w.Header().Set("Cache-Control", consoleCacheControl(rel))
	w.Header().Set("ETag", etag)
	w.Header().Add("Vary", "Accept-Encoding")
	http.ServeContent(w, r, stat.Name(), stat.ModTime(), f)
}
