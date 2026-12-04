package openlistdelivery

import (
	"net/http"
	"reflect"
	"strings"
	"testing"
)

func TestCloudHostGrammar(t *testing.T) {
	for _, p := range []string{"cloudcube.wuxi.cn", "*.mini189.cn", "*.shusheng2.mini189.cn", "*.ctyunxs.cn", "cdn.example.test", "xn--fiqs8s.example", "cdn.xn--fiqs8s"} {
		if _, err := ValidateHostPatterns([]string{p}); err != nil {
			t.Errorf("valid %q: %v", p, err)
		}
	}
	for _, p := range []string{"", " example.com", "example.com ", "example.com\n", "*", "*.*", "*.cn", "*.com", "*.com.cn", "*.co.uk", "*.or.jp", "*.*.mini189.cn", "a*.mini189.cn", "foo.*.mini189.cn", "mini189.cn.", "a..com", "-bad.com", "bad-.com", "127.0.0.1", "2130706433", "a.123", "[::1]", "example.com:443", "https://example.com", "localhost", "a.localhost", "a.local", "a.internal", "a.lan", "a.arpa", "a.invalid", "K.example.com", strings.Repeat("x", 64) + ".com", strings.Repeat("a.", 126) + "com"} {
		if _, err := ValidateHostPatterns([]string{p}); err == nil {
			t.Errorf("unsafe pattern accepted %q", p)
		}
	}
	got, err := ValidateHostPatterns([]string{"CDN.EXAMPLE.COM", "cdn.example.com", "*.mini189.cn"})
	if err != nil || !reflect.DeepEqual(got, []string{"*.mini189.cn", "cdn.example.com"}) {
		t.Fatal(got, err)
	}
	if _, err := ValidateHostPatterns(make([]string, 33)); err == nil {
		t.Fatal("unbounded list")
	}
	for host, allowed := range map[string]bool{"a.mini189.cn": true, "a.b.mini189.cn": true, "mini189.cn": false, "a.mini189.cn.evil.com": false, "evilmini189.cn": false, "a..mini189.cn": false, "*.mini189.cn": false} {
		if IsTianyiV2BuiltinHost(host) != allowed {
			t.Fatal(host)
		}
	}
	for _, raw := range []string{"https://a.b.mini189.cn/file", "https://cloudcube.wuxi.cn:443/file", "https://cdn.example.com/file"} {
		if !provider(raw, "fixture-secret", "cdn.example.com") {
			t.Fatal(raw)
		}
	}
	for _, raw := range []string{"https://a.mini189.cn/f x", "https://a.mini189.cn/f\n", "http://a.mini189.cn/f", "https://a.mini189.cn:444/f", "https://a.mini189.cn:/f", "https://a.mini189.cn/f#", "https://a.mini189.cn/f#x", "https://u@a.mini189.cn/f", "https://a.mini189.cn./f", "https://a.mini189.cn/f?access_token=x", "https://a.mini189.cn/fixture-secret", "https://127.0.0.1/f"} {
		if provider(raw, "fixture-secret") {
			t.Fatal("unsafe URL", raw)
		}
	}
	for _, cap := range []string{CapabilityV1, CapabilityV2} {
		h := make(http.Header)
		h.Set(CapabilityHeader, cap)
		if ParseCapability(h) != cap {
			t.Fatal("valid protocol rejected", cap)
		}
	}
	if !IsTianyiV1Host("CLOUDCUBE.WUXI.CN") || IsTianyiV1Host("cloudcube.wuxi.cn.") {
		t.Fatal("v1 DNS normalization")
	}
	for _, values := range [][]string{nil, {""}, {"unknown"}, {"tianyi-v1", "tianyi-v1"}, {"tianyi-v1,tianyi-v2"}, {" tianyi-v1"}} {
		h := make(http.Header)
		for _, v := range values {
			h.Add(CapabilityHeader, v)
		}
		if ParseCapability(h) != "" {
			t.Fatal("ambiguous protocol", values)
		}
	}
}
