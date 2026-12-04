package launcherhub

import (
	"encoding/json"
	"math"
	"net/http"
	"slices"

	"dnf90.local/gateway/internal/services/openlistdelivery"
)

func cloudHostsRevision(p Profile) string {
	hosts, _ := openlistdelivery.ValidateHostPatterns(p.AllowedCloudDownloadHosts)
	raw, _ := json.Marshal(hosts)
	return digest(raw)
}

// Called by the authenticated primary admin router after its CSRF check.
func (h *Hub) publishCloudHosts(w http.ResponseWriter, r *http.Request) {
	if h.cfg.PublicPrefix != "/launcher/v2" {
		failure(w, 403, "请在主通道发布云下载主机")
		return
	}
	var input struct {
		Hosts []string `json:"allowedCloudDownloadHosts"`
	}
	if readBody(w, r, &input) != nil || input.Hosts == nil {
		failure(w, 400, "需要云下载主机列表")
		return
	}
	hosts, err := openlistdelivery.ValidateHostPatterns(input.Hosts)
	if err != nil {
		failure(w, 400, "云下载主机格式无效")
		return
	}
	h.mu.Lock()
	defer h.mu.Unlock()
	before := cloudHostsRevision(h.state.Published.Profile)
	if r.Header.Get("If-Match") == "" {
		failure(w, 428, "请先读取当前云下载主机配置")
		return
	}
	if len(r.Header.Values("If-Match")) != 1 || r.Header.Get("If-Match") != `"`+before+`"` {
		failure(w, 409, "云下载主机已被修改，请重新读取")
		return
	}
	current, _ := openlistdelivery.ValidateHostPatterns(h.state.Published.Profile.AllowedCloudDownloadHosts)
	if !slices.Equal(current, hosts) {
		if h.state.Published.Sequence == math.MaxInt64 {
			failure(w, 409, "发布序列已达上限")
			return
		}
		previous := h.state.Published
		h.state.Published.Profile.AllowedCloudDownloadHosts = hosts
		h.state.Published.Sequence++
		if h.save() != nil {
			h.state.Published = previous
			failure(w, 500, "云下载主机发布失败")
			return
		}
	}
	reply(w, 200, map[string]any{"ok": true, "cloudHostsRevision": cloudHostsRevision(h.state.Published.Profile), "sequence": h.state.Published.Sequence})
}

// A private, read-only candidate check for B2. It never broadens the public
// immutable-object boundary or forwards the administrator's credentials.
func (h *Hub) probeCloud(w http.ResponseWriter, r *http.Request) {
	if h.cfg.PublicPrefix != "/launcher/v2" {
		failure(w, 403, "请在主通道检查云下载")
		return
	}
	var input struct {
		SHA256 string `json:"sha256"`
		Size   int64  `json:"size"`
	}
	if readBody(w, r, &input) != nil || !digestPattern.MatchString(input.SHA256) || input.Size < 1 || input.Size > 300<<20 {
		failure(w, 400, "无效的候选包身份")
		return
	}
	h.mu.Lock()
	hosts := append([]string(nil), h.state.Published.Profile.AllowedCloudDownloadHosts...)
	h.mu.Unlock()
	probe := r.Clone(r.Context())
	probe.Method = http.MethodGet
	probe.Header = make(http.Header)
	probe.Header.Set(openlistdelivery.CapabilityHeader, openlistdelivery.CapabilityV2)
	result, _ := h.openlist.TryRedirect(w, probe, input.SHA256, input.Size, hosts)
	if result != openlistdelivery.Redirected {
		w.Header().Set("Retry-After", "3")
		http.Error(w, "cloud candidate unavailable", http.StatusServiceUnavailable)
	}
}
