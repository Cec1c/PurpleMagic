package gmtool

import (
	"compress/gzip"
	"io"
	"net/http"
	"strconv"
	"strings"
	"sync"
)

const gatewayGzipMinBytes = 1024

var gatewayGzipPool = sync.Pool{
	New: func() any {
		w, _ := gzip.NewWriterLevel(io.Discard, gzip.DefaultCompression)
		return w
	},
}

func acceptsGzip(header string) bool {
	if header == "" {
		return false
	}
	for _, item := range strings.Split(header, ",") {
		parts := strings.Split(strings.TrimSpace(item), ";")
		if len(parts) == 0 {
			continue
		}
		coding := strings.ToLower(strings.TrimSpace(parts[0]))
		if coding != "gzip" {
			continue
		}
		allowed := true
		for _, param := range parts[1:] {
			kv := strings.SplitN(strings.TrimSpace(param), "=", 2)
			if len(kv) == 2 && strings.EqualFold(strings.TrimSpace(kv[0]), "q") {
				q, err := strconv.ParseFloat(strings.TrimSpace(kv[1]), 64)
				if err != nil || q <= 0 {
					allowed = false
				}
			}
		}
		if allowed {
			return true
		}
	}
	return false
}

func addVaryHeader(h http.Header, value string) {
	for _, existing := range h.Values("Vary") {
		for _, token := range strings.Split(existing, ",") {
			if strings.EqualFold(strings.TrimSpace(token), value) {
				return
			}
		}
	}
	h.Add("Vary", value)
}

func nonBodyStatus(code int) bool {
	return code < 200 || code == http.StatusNoContent || code == http.StatusNotModified
}

type gatewayGzipWriter struct {
	w             http.ResponseWriter
	status        int
	headerWritten bool
	passthrough   bool
	compressing   bool
	buf           []byte
	gz            *gzip.Writer
}

func (g *gatewayGzipWriter) Header() http.Header {
	return g.w.Header()
}

func (g *gatewayGzipWriter) Unwrap() http.ResponseWriter {
	return g.w
}

func (g *gatewayGzipWriter) WriteHeader(code int) {
	if g.headerWritten || g.status != 0 {
		return
	}
	g.status = code
	if nonBodyStatus(code) || g.w.Header().Get("Content-Encoding") != "" {
		g.passthrough = true
		g.headerWritten = true
		g.w.WriteHeader(code)
	}
}

func (g *gatewayGzipWriter) Write(p []byte) (int, error) {
	if len(p) == 0 {
		return 0, nil
	}
	if g.passthrough {
		return g.w.Write(p)
	}
	if g.compressing {
		return g.gz.Write(p)
	}
	if g.status == 0 {
		g.status = http.StatusOK
	}
	if nonBodyStatus(g.status) || g.w.Header().Get("Content-Encoding") != "" {
		g.passthrough = true
		if !g.headerWritten {
			g.headerWritten = true
			g.w.WriteHeader(g.status)
		}
		if len(g.buf) > 0 {
			_, _ = g.w.Write(g.buf)
			g.buf = nil
		}
		return g.w.Write(p)
	}
	if len(g.buf)+len(p) < gatewayGzipMinBytes {
		g.buf = append(g.buf, p...)
		return len(p), nil
	}
	// Threshold reached: switch to pooled gzip streaming.
	if g.w.Header().Get("Content-Type") == "" {
		sample := g.buf
		if len(sample) < 512 {
			need := 512 - len(sample)
			if need > len(p) {
				need = len(p)
			}
			sample = append(append([]byte(nil), sample...), p[:need]...)
		}
		g.w.Header().Set("Content-Type", http.DetectContentType(sample))
	}
	g.w.Header().Del("Content-Length")
	g.w.Header().Set("Content-Encoding", "gzip")
	addVaryHeader(g.w.Header(), "Accept-Encoding")
	g.headerWritten = true
	g.w.WriteHeader(g.status)
	gz := gatewayGzipPool.Get().(*gzip.Writer)
	gz.Reset(g.w)
	g.gz = gz
	g.compressing = true
	if len(g.buf) > 0 {
		if _, err := g.gz.Write(g.buf); err != nil {
			g.buf = nil
			return 0, err
		}
		g.buf = nil
	}
	return g.gz.Write(p)
}

func (g *gatewayGzipWriter) finish() {
	if g.compressing && g.gz != nil {
		_ = g.gz.Close()
		g.gz.Reset(io.Discard)
		gatewayGzipPool.Put(g.gz)
		g.gz = nil
		return
	}
	if g.passthrough {
		return
	}
	if !g.headerWritten && (g.status != 0 || len(g.buf) > 0) {
		if g.status == 0 {
			g.status = http.StatusOK
		}
		g.headerWritten = true
		g.w.WriteHeader(g.status)
	}
	if len(g.buf) > 0 {
		_, _ = g.w.Write(g.buf)
		g.buf = nil
	}
}

// gatewayGzipMiddleware compresses GatewayHandler responses >= 1 KiB when the
// caller advertises gzip support, reducing cross-region payload transfer sizes.
func gatewayGzipMiddleware(next http.Handler) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Method == http.MethodHead || !acceptsGzip(r.Header.Get("Accept-Encoding")) {
			addVaryHeader(w.Header(), "Accept-Encoding")
			next.ServeHTTP(w, r)
			return
		}
		addVaryHeader(w.Header(), "Accept-Encoding")
		gw := &gatewayGzipWriter{w: w}
		defer gw.finish()
		next.ServeHTTP(gw, r)
	})
}
