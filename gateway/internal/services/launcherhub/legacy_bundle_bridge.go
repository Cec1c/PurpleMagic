package launcherhub

import (
	"context"
	"errors"
	"io"
	"log"
	"net/http"
	"strconv"
	"sync"
	"time"
)

type LegacyBundleBridgeConfig struct {
	Enabled            bool `json:"enabled"`
	MaxConcurrent      int  `json:"max_concurrent"`
	RateBytesPerSec    int  `json:"rate_bytes_per_sec"`
	MaxWaiters         int  `json:"max_waiters"`
	WaitTimeoutSeconds int  `json:"wait_timeout_seconds"`
	RetryAfterSeconds  int  `json:"retry_after_seconds"`
}

func newBridgeLimiter(c *LegacyBundleBridgeConfig) (*bridgeLimiter, error) {
	if c == nil || !c.Enabled {
		return nil, nil
	}
	if c.MaxConcurrent < 1 || c.MaxConcurrent > 3 || c.RateBytesPerSec < 16384 || c.RateBytesPerSec > 196608 ||
		c.MaxWaiters < 0 || c.MaxWaiters > 16 || c.WaitTimeoutSeconds < 1 || c.WaitTimeoutSeconds > 12 || c.RetryAfterSeconds != 5 {
		return nil, errors.New("invalid legacy bundle bridge limits")
	}
	return &bridgeLimiter{cfg: *c, tokens: 16384, updated: time.Now()}, nil
}

type bridgeWaiter struct {
	ready   chan struct{}
	granted bool
}
type bridgeLimiter struct {
	cfg     LegacyBundleBridgeConfig
	mu      sync.Mutex
	active  int
	queue   []*bridgeWaiter
	tokens  float64
	updated time.Time
}

func (b *bridgeLimiter) acquire(ctx context.Context) bool {
	b.mu.Lock()
	if ctx.Err() != nil {
		b.mu.Unlock()
		return false
	}
	if b.active < b.cfg.MaxConcurrent && len(b.queue) == 0 {
		b.active++
		b.mu.Unlock()
		return true
	}
	if len(b.queue) >= b.cfg.MaxWaiters {
		b.mu.Unlock()
		return false
	}
	w := &bridgeWaiter{ready: make(chan struct{})}
	deadline := time.Now().Add(time.Duration(b.cfg.WaitTimeoutSeconds) * time.Second)
	b.queue = append(b.queue, w)
	b.mu.Unlock()
	timer := time.NewTimer(time.Until(deadline))
	defer timer.Stop()
	select {
	case <-w.ready:
	case <-ctx.Done():
	case <-timer.C:
	}
	b.mu.Lock()
	defer b.mu.Unlock()
	if w.granted {
		if ctx.Err() == nil && time.Now().Before(deadline) {
			return true
		}
		b.releaseLocked()
	} else {
		for i, item := range b.queue {
			if item == w {
				b.queue = append(b.queue[:i], b.queue[i+1:]...)
				break
			}
		}
	}
	return false
}
func (b *bridgeLimiter) releaseLocked() {
	if len(b.queue) > 0 {
		w := b.queue[0]
		b.queue = b.queue[1:]
		w.granted = true
		close(w.ready)
	} else {
		b.active--
	}
}
func (b *bridgeLimiter) release() { b.mu.Lock(); defer b.mu.Unlock(); b.releaseLocked() }

// The single token bucket is shared across all current bundles and both Hubs.
func (b *bridgeLimiter) take(ctx context.Context, n int) error {
	for {
		if err := ctx.Err(); err != nil {
			return err
		}
		b.mu.Lock()
		now := time.Now()
		b.tokens = min(16384, b.tokens+now.Sub(b.updated).Seconds()*float64(b.cfg.RateBytesPerSec))
		b.updated = now
		if b.tokens >= float64(n) {
			b.tokens -= float64(n)
			b.mu.Unlock()
			return nil
		}
		wait := time.Duration((float64(n) - b.tokens) / float64(b.cfg.RateBytesPerSec) * float64(time.Second))
		b.mu.Unlock()
		timer := time.NewTimer(max(wait, time.Millisecond))
		select {
		case <-timer.C:
		case <-ctx.Done():
			timer.Stop()
			return ctx.Err()
		}
	}
}

// Do not embed ResponseWriter or expose ReaderFrom/Unwrap: both ServeFile and
// ArtifactStore must go through Write, including Range and multipart bodies.
type bridgeWriter struct {
	output  http.ResponseWriter
	limiter *bridgeLimiter
	ctx     context.Context
}

func (w *bridgeWriter) Header() http.Header { return w.output.Header() }
func (w *bridgeWriter) WriteHeader(status int) {
	w.Header().Set("Cache-Control", "private, no-store")
	if status != http.StatusOK && status != http.StatusPartialContent {
		w.Header().Del(cloudProviderUsedHeader)
	}
	w.output.WriteHeader(status)
}
func (w *bridgeWriter) Write(p []byte) (int, error) {
	w.Header().Set("Cache-Control", "private, no-store")
	total := 0
	for len(p) > 0 {
		n := min(len(p), 16384)
		if err := w.limiter.take(w.ctx, n); err != nil {
			return total, err
		}
		written, err := w.output.Write(p[:n])
		total += written
		p = p[written:]
		if err != nil {
			return total, err
		}
		if written != n {
			return total, io.ErrShortWrite
		}
	}
	return total, nil
}

func (h *Hub) bridgeBundle(w http.ResponseWriter, r *http.Request, serve func(http.ResponseWriter)) {
	b := h.bridgeLimiter
	if !b.acquire(r.Context()) {
		w.Header().Set("Retry-After", strconv.Itoa(b.cfg.RetryAfterSeconds))
		log.Printf("legacy-bundle-bridge action=busy")
		http.Error(w, "launcher upgrade busy", http.StatusServiceUnavailable)
		return
	}
	defer b.release()
	log.Printf("legacy-bundle-bridge action=serve")
	w.Header().Set(cloudProviderUsedHeader, "bridge")
	serve(&bridgeWriter{output: w, limiter: b, ctx: r.Context()})
}
