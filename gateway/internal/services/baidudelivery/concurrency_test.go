package baidudelivery

import (
	"context"
	"fmt"
	"net/http"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

func moreArtifacts(r *Resolver) (string, string, string) {
	a, b, c := strings.Repeat("a", 64), strings.Repeat("b", 64), strings.Repeat("c", 64)
	r.artifacts[b] = Artifact{43, "/approved/b", 123}
	r.artifacts[c] = Artifact{44, "/approved/c", 123}
	return a, b, c
}
func metadata(q *http.Request) *http.Response {
	id, path := 42, "/approved/blob"
	switch q.URL.Query().Get("fsids") {
	case "[43]":
		id, path = 43, "/approved/b"
	case "[44]":
		id, path = 44, "/approved/c"
	}
	return response(200, fmt.Sprintf(`{"list":[{"fs_id":%d,"path":%q,"size":123,"dlink":"https://d.pcs.baidu.com/file"}]}`, id, path))
}
func providerResponse() *http.Response {
	v := response(302, "")
	v.Header.Set("Location", "https://cdn.baidupcs.com/synthetic")
	return v
}

func TestHasIdentityDuringConcurrentResolution(t *testing.T) {
	r := fixture(t)
	hash := strings.Repeat("a", 64)
	entered, release := make(chan struct{}), make(chan struct{})
	var calls atomic.Int32
	r.client.Transport = transport(func(q *http.Request) (*http.Response, error) {
		if q.Method == "HEAD" {
			return providerResponse(), nil
		}
		if calls.Add(1) == 1 {
			close(entered)
		}
		select {
		case <-release:
			return metadata(q), nil
		case <-q.Context().Done():
			return nil, q.Context().Err()
		}
	})
	done := make(chan error, 1)
	go func() { _, err := r.Resolve(context.Background(), hash, 123, false); done <- err }()
	<-entered
	var wg sync.WaitGroup
	for i := 0; i < 64; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			if !r.Has(hash, 123) || r.Has(hash, 124) || r.Has(strings.ToUpper(hash), 123) || r.Has(strings.Repeat("b", 64), 123) {
				t.Error("Has accepted a different hash/size or rejected the registered identity")
			}
		}()
	}
	checked := make(chan struct{})
	go func() { wg.Wait(); close(checked) }()
	select {
	case <-checked:
	case <-time.After(time.Second):
		t.Error("Has waited for provider I/O")
	}
	close(release)
	if err := <-done; err != nil {
		t.Fatal(err)
	}
	<-checked
	if calls.Load() != 1 {
		t.Fatal("registry lookup triggered network resolution")
	}
}

func TestResourceIsolationUnifiedFlightAndCancellation(t *testing.T) {
	r := fixture(t)
	a, b, c := moreArtifacts(r)
	entered, release := make(chan struct{}), make(chan struct{})
	defer close(release)
	var calls atomic.Int32
	r.client.Transport = transport(func(q *http.Request) (*http.Response, error) {
		if q.Method == "HEAD" {
			return providerResponse(), nil
		}
		if q.URL.Query().Get("fsids") == "[42]" {
			if calls.Add(1) == 1 {
				close(entered)
			}
			select {
			case <-release:
			case <-q.Context().Done():
				return nil, q.Context().Err()
			}
		}
		return metadata(q), nil
	})
	r.cache[b] = cached{URL: "https://cdn.baidupcs.com/cached", Until: time.Now().Add(time.Hour)}
	ctx, cancel := context.WithCancel(context.Background())
	first := make(chan error, 1)
	go func() { _, e := r.Resolve(ctx, a, 123, false); first <- e }()
	<-entered
	second := make(chan error, 1)
	go func() { _, e := r.Resolve(context.Background(), a, 123, true); second <- e }()
	cancel()
	if <-first == nil {
		t.Fatal("cancelled waiter remained")
	}
	for _, h := range []string{b, c} {
		done := make(chan error, 1)
		go func() { _, e := r.Resolve(context.Background(), h, 123, false); done <- e }()
		select {
		case e := <-done:
			if e != nil {
				t.Fatal(e)
			}
		case <-time.After(time.Second):
			t.Fatal("global lock blocked unrelated resource")
		}
	}
	release <- struct{}{}
	select {
	case e := <-second:
		if e != nil {
			t.Fatal(e)
		}
	case <-time.After(time.Second):
		t.Fatal("cancelled waiter killed flight")
	}
	if calls.Load() != 1 {
		t.Fatal("mixed ordinary/fresh calls did not share one flight")
	}
}
func TestConcurrentOAuthRefreshUsesOneGeneration(t *testing.T) {
	r := fixture(t)
	a, b, _ := moreArtifacts(r)
	both := make(chan struct{})
	var expired, renewals atomic.Int32
	r.client.Transport = transport(func(q *http.Request) (*http.Response, error) {
		if q.URL.Host == "api.oplist.org" {
			renewals.Add(1)
			return response(200, `{"access_token":"rotated-access","refresh_token":"rotated-refresh"}`), nil
		}
		if q.Method == "HEAD" {
			return providerResponse(), nil
		}
		if q.URL.Query().Get("access_token") == "isolated-access" {
			if expired.Add(1) == 2 {
				close(both)
			}
			select {
			case <-both:
			case <-q.Context().Done():
				return nil, q.Context().Err()
			}
			return response(200, `{"errno":110}`), nil
		}
		return metadata(q), nil
	})
	var wg sync.WaitGroup
	for _, h := range []string{a, b} {
		wg.Add(1)
		go func() {
			defer wg.Done()
			if _, e := r.Resolve(context.Background(), h, 123, true); e != nil {
				t.Error(e)
			}
		}()
	}
	wg.Wait()
	if renewals.Load() != 1 || r.credGen != 1 {
		t.Fatal("concurrent failures rotated credentials more than once", renewals.Load(), r.credGen)
	}
	var saved credentials
	if readPrivate(r.cfg.CredentialsFile, &saved) != nil || saved.RefreshToken != "rotated-refresh" {
		t.Fatal("rotated credentials not atomically persisted")
	}
}
func TestFailureCooldownIsPerResource(t *testing.T) {
	r := fixture(t)
	a, b, c := moreArtifacts(r)
	clock := time.Now()
	r.now = func() time.Time { return clock }
	var failures atomic.Int32
	r.cache[b] = cached{URL: "https://cdn.baidupcs.com/cached", Until: clock.Add(time.Hour)}
	r.client.Transport = transport(func(q *http.Request) (*http.Response, error) {
		if q.Method == "HEAD" {
			return providerResponse(), nil
		}
		if q.URL.Query().Get("fsids") == "[42]" {
			failures.Add(1)
			return response(503, "unavailable"), nil
		}
		return metadata(q), nil
	})
	for i := 0; i < 15; i++ {
		if _, e := r.Resolve(context.Background(), a, 123, i%2 == 0); e == nil {
			t.Fatal("failed resource accepted")
		}
	}
	if failures.Load() != 1 || r.RetryAfter(a) != 3 {
		t.Fatal("failure storm")
	}
	clock = clock.Add(1500 * time.Millisecond)
	if _, e := r.Resolve(context.Background(), a, 123, false); e == nil || failures.Load() != 1 || r.RetryAfter(a) != 2 {
		t.Fatal("remaining cooldown wrong")
	}
	for _, h := range []string{b, c} {
		if _, e := r.Resolve(context.Background(), h, 123, false); e != nil {
			t.Fatal("unrelated resource blocked", e)
		}
	}
	clock = clock.Add(2 * time.Second)
	if _, e := r.Resolve(context.Background(), a, 123, false); e == nil || failures.Load() != 2 {
		t.Fatal("cooldown did not expire")
	}
}
