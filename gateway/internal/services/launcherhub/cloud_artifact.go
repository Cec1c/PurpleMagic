package launcherhub

import (
	"context"
	"dnf90.local/gateway/internal/services/baidudelivery"
	"dnf90.local/gateway/internal/services/openlistdelivery"
	"net/http"
	"strconv"
)

const cloudProviderHeader = "X-DNF90-Cloud-Provider"
const cloudProviderUsedHeader = "X-DNF90-Cloud-Provider-Used"

// Only the registry and validated URL resolution are needed by the route.
type baiduArtifactResolver interface {
	Has(string, int64) bool
	Resolve(context.Context, string, int64, bool) (string, error)
}

// Called only after publication, hash and size checks, never for bootstrap or
// unknown objects. Configuring cloud delivery retires byte fallback for GET.
func (h *Hub) routeCloudArtifact(w http.ResponseWriter, r *http.Request, hash string, size int64, bridge ...func(http.ResponseWriter)) bool {
	w.Header().Add("Vary", cloudProviderHeader)
	values := r.Header.Values(cloudProviderHeader)
	provider := ""
	if len(values) == 1 {
		provider = values[0]
	}
	if len(values) > 1 || (provider != "" && provider != "auto" && provider != "primary" && provider != "backup") {
		w.Header().Set("Cache-Control", "private, no-store")
		http.Error(w, "invalid cloud provider", http.StatusBadRequest)
		return true
	}
	if h.openlist == nil && h.baidu == nil {
		return false
	}
	w.Header().Add("Vary", openlistdelivery.CapabilityHeader)
	w.Header().Add("Vary", baidudelivery.CapabilityHeader)
	w.Header().Add("Vary", "X-DNF90-Refresh-Link")
	w.Header().Set("Cache-Control", "private, no-store")
	if r.Method == http.MethodHead {
		w.Header().Set("Content-Length", strconv.FormatInt(size, 10))
		w.Header().Set("ETag", `"`+hash+`"`)
		w.WriteHeader(http.StatusOK)
		return true
	}
	// An explicit empty/auto header belongs to the new client's own switching
	// policy. Only legacy requests without the header prefer backup on refresh.
	baiduFirst := len(values) == 0 && r.Header.Get("X-DNF90-Refresh-Link") == "1"
	if baiduFirst && h.tryBaiduArtifact(w, r, hash, size) {
		return true
	}
	allowBackup := provider != "primary" && !baiduFirst
	if provider != "backup" && h.openlist != nil {
		h.mu.Lock()
		published := append([]string(nil), h.state.Published.Profile.AllowedCloudDownloadHosts...)
		h.mu.Unlock()
		w.Header().Set(cloudProviderUsedHeader, "openlist")
		result, _ := h.openlist.TryRedirect(w, r, hash, size, published)
		if result == openlistdelivery.Redirected {
			return true
		}
		w.Header().Del(cloudProviderUsedHeader)
		if result == openlistdelivery.HostIncompatibleForV1 {
			if h.bridgeLimiter != nil && len(bridge) == 1 {
				h.bridgeBundle(w, r, bridge[0])
				return true
			}
			allowBackup = false
		}
	}
	if allowBackup && h.tryBaiduArtifact(w, r, hash, size) {
		return true
	}
	w.Header().Set("Retry-After", "3")
	http.Error(w, "cloud delivery unavailable", http.StatusServiceUnavailable)
	return true
}

// Resolve before writing any response so a failed legacy backup attempt can
// still use the primary provider or the existing APP upgrade bridge.
func (h *Hub) tryBaiduArtifact(w http.ResponseWriter, r *http.Request, hash string, size int64) bool {
	if h.baidu == nil || r.Header.Get(baidudelivery.CapabilityHeader) != baidudelivery.Capability || !h.baidu.Has(hash, size) {
		return false
	}
	link, err := h.baidu.Resolve(r.Context(), hash, size, r.Header.Get("X-DNF90-Refresh-Link") == "1")
	if err != nil {
		return false
	}
	w.Header().Set("Location", link)
	w.Header().Set(cloudProviderUsedHeader, "baidu")
	w.WriteHeader(http.StatusTemporaryRedirect)
	return true
}
