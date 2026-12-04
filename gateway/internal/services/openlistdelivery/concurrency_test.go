package openlistdelivery

import (
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

type roundTrip func(*http.Request) (*http.Response, error)

func (f roundTrip) RoundTrip(r *http.Request) (*http.Response, error) { return f(r) }
func concurrentFixture(t *testing.T) *Resolver {
	t.Helper()
	dir := t.TempDir()
	cfg := Config{Endpoint: "http://127.0.0.1:1", TokenFile: filepath.Join(dir, "token"), ArtifactsFile: filepath.Join(dir, "registry")}
	os.WriteFile(cfg.TokenFile, []byte("isolated-token"), 0600)
	artifacts := map[string]Artifact{}
	for _, letter := range []string{"a", "b", "c"} {
		h := strings.Repeat(letter, 64)
		artifacts[h] = Artifact{"/fixture/" + h + ".zip", 123}
	}
	raw, _ := json.Marshal(artifacts)
	os.WriteFile(cfg.ArtifactsFile, raw, 0600)
	r, err := New(cfg)
	if err != nil {
		t.Fatal(err)
	}
	return r
}
func successful(q *http.Request) *http.Response {
	var body struct{ Path string }
	json.NewDecoder(q.Body).Decode(&body)
	name := filepath.Base(body.Path)
	return &http.Response{StatusCode: 200, Header: http.Header{}, Body: io.NopCloser(strings.NewReader(fmt.Sprintf(`{"code":200,"data":{"name":%q,"size":123,"raw_url":"https://cloudcube.wuxi.cn/synthetic","is_dir":false}}`, name)))}
}
func TestUnifiedFlightCancellationAndIndependentResources(t *testing.T) {
	r := concurrentFixture(t)
	a, b, c := strings.Repeat("a", 64), strings.Repeat("b", 64), strings.Repeat("c", 64)
	entered, release := make(chan struct{}), make(chan struct{})
	var calls atomic.Int32
	defer close(release)
	r.client.Transport = roundTrip(func(q *http.Request) (*http.Response, error) {
		body, _ := io.ReadAll(q.Body)
		q.Body = io.NopCloser(strings.NewReader(string(body)))
		if strings.Contains(string(body), a) {
			if calls.Add(1) == 1 {
				close(entered)
			}
			select {
			case <-release:
			case <-q.Context().Done():
				return nil, q.Context().Err()
			}
		}
		return successful(q), nil
	})
	r.cache[b] = cached{url: "https://cloudcube.wuxi.cn/cached", until: time.Now().Add(time.Minute)}
	ctx, cancel := context.WithCancel(context.Background())
	first := make(chan error, 1)
	go func() { _, e := r.Resolve(ctx, a, 123, false); first <- e }()
	<-entered
	second := make(chan error, 1)
	go func() { _, e := r.Resolve(context.Background(), a, 123, true); second <- e }()
	cancel()
	if <-first == nil {
		t.Fatal("cancelled waiter did not leave")
	}
	for _, hash := range []string{b, c} {
		result := make(chan error, 1)
		go func() { _, e := r.Resolve(context.Background(), hash, 123, false); result <- e }()
		select {
		case e := <-result:
			if e != nil {
				t.Fatal(e)
			}
		case <-time.After(time.Second):
			t.Fatal("resource blocked behind unrelated flight")
		}
	}
	// The shared request is still alive after its initiating waiter cancels.
	select {
	case e := <-second:
		t.Fatal("shared request cancelled with one waiter", e)
	case <-time.After(20 * time.Millisecond):
	}
	release <- struct{}{}
	select {
	case e := <-second:
		if e != nil {
			t.Fatal(e)
		}
	case <-time.After(time.Second):
		t.Fatal("shared flight did not complete")
	}
	if calls.Load() != 1 {
		t.Fatal("ordinary and fresh requests used separate flights", calls.Load())
	}
}
func TestFailureCooldownAndExpiredLinks(t *testing.T) {
	r := concurrentFixture(t)
	hash := strings.Repeat("a", 64)
	other := strings.Repeat("b", 64)
	clock := time.Now()
	r.now = func() time.Time { return clock }
	var calls atomic.Int32
	r.cache[hash] = cached{url: "https://cloudcube.wuxi.cn/expired", until: clock.Add(-time.Second)}
	r.cache[other] = cached{url: "https://cloudcube.wuxi.cn/valid", until: clock.Add(time.Minute)}
	r.client.Transport = roundTrip(func(*http.Request) (*http.Response, error) {
		calls.Add(1)
		return &http.Response{StatusCode: 503, Body: io.NopCloser(strings.NewReader("failure"))}, nil
	})
	for i := 0; i < 20; i++ {
		if _, e := r.Resolve(context.Background(), hash, 123, i%2 == 0); e == nil {
			t.Fatal("expired link reused")
		}
	}
	if calls.Load() != 2 || r.RetryAfter(hash) != 3 {
		t.Fatal("failure storm or retry count", calls.Load())
	}
	clock = clock.Add(1200 * time.Millisecond)
	if _, e := r.Resolve(context.Background(), hash, 123, true); e == nil || calls.Load() != 2 || r.RetryAfter(hash) != 2 {
		t.Fatal("cooldown did not match remaining time")
	}
	if _, e := r.Resolve(context.Background(), other, 123, false); e != nil || calls.Load() != 2 {
		t.Fatal("unrelated valid cache blocked")
	}
	clock = clock.Add(2 * time.Second)
	if _, e := r.Resolve(context.Background(), hash, 123, false); e == nil || calls.Load() != 4 {
		t.Fatal("cooldown did not allow one new bounded flight")
	}
}
