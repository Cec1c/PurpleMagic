package openlistdelivery

import (
	"errors"
	"net/http"
	"regexp"
	"sort"
	"strings"
)

const CapabilityV1 = "tianyi-v1"
const CapabilityV2 = "tianyi-v2"

var dnsLabel = regexp.MustCompile(`^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$`)
var dnsTLD = regexp.MustCompile(`^(?:[a-z]{2,63}|xn--[a-z0-9-]{1,59})$`)

// ValidateHostPatterns bounds the input before deduplication. It does not use
// DNS resolution: only administrator-approved public DNS names are accepted.
func ValidateHostPatterns(patterns []string) ([]string, error) {
	if len(patterns) > 32 {
		return nil, errors.New("too many cloud hosts")
	}
	out := make([]string, 0, len(patterns))
	seen := map[string]bool{}
	for _, input := range patterns {
		for _, ch := range input {
			if ch > 127 {
				return nil, errors.New("cloud hosts must be ASCII")
			}
		}
		p := strings.ToLower(input)
		if err := ValidateHostPattern(p); err != nil {
			return nil, err
		}
		if !seen[p] {
			seen[p] = true
			out = append(out, p)
		}
	}
	sort.Strings(out)
	return out, nil
}

func ValidateHostPattern(pattern string) error {
	bad := errors.New("invalid cloud host pattern")
	wildcard := strings.HasPrefix(pattern, "*.")
	host := strings.TrimPrefix(pattern, "*.")
	if len(pattern) > 253 || host != strings.ToLower(host) {
		return bad
	}
	labels := strings.Split(host, ".")
	if len(labels) < 2 || !dnsTLD.MatchString(labels[len(labels)-1]) {
		return bad
	}
	for _, label := range labels {
		if !dnsLabel.MatchString(label) {
			return bad
		}
	}
	switch labels[len(labels)-1] {
	case "localhost", "local", "internal", "lan", "arpa", "invalid":
		return bad
	}
	if wildcard && len(labels) == 2 && len(labels[1]) == 2 {
		switch labels[0] {
		case "com", "net", "org", "gov", "edu", "mil", "ac", "co", "ne", "or", "go":
			return bad
		}
	}
	return nil
}

func MatchHostPatterns(host string, patterns []string) bool {
	for _, ch := range host {
		if ch > 127 {
			return false
		}
	}
	host = strings.ToLower(host)
	if strings.Contains(host, "*") || ValidateHostPattern(host) != nil {
		return false
	}
	for _, p := range patterns {
		p = strings.ToLower(p)
		if p == host || (strings.HasPrefix(p, "*.") && strings.HasSuffix(host, p[1:])) {
			return true
		}
	}
	return false
}

func IsTianyiV1Host(host string) bool { return MatchHostPatterns(host, []string{"cloudcube.wuxi.cn"}) }
func IsTianyiV2BuiltinHost(host string) bool {
	return MatchHostPatterns(host, []string{"cloudcube.wuxi.cn", "*.mini189.cn"})
}

// Header.Get alone accepts duplicated fields. Negotiation must be one exact
// value; comma lists, whitespace and unknown future protocols fail closed.
func ParseCapability(header http.Header) string {
	v := header.Values(CapabilityHeader)
	if len(v) == 1 && (v[0] == CapabilityV1 || v[0] == CapabilityV2) {
		return v[0]
	}
	return ""
}
