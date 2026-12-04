package launcherhub

import (
	"dnf90.local/gateway/internal/services/baidudelivery"
	"dnf90.local/gateway/internal/services/openlistdelivery"
	"net/http"
	"strconv"
)

// Called only after publication, hash and size checks, never for bootstrap or
// unknown objects. Configuring cloud delivery retires byte fallback for GET.
func (h *Hub) routeCloudArtifact(w http.ResponseWriter, r *http.Request, hash string, size int64, bridge ...func(http.ResponseWriter)) bool {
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
	if h.openlist != nil {
		h.mu.Lock()
		published := append([]string(nil), h.state.Published.Profile.AllowedCloudDownloadHosts...)
		h.mu.Unlock()
		result, _ := h.openlist.TryRedirect(w, r, hash, size, published)
		if result == openlistdelivery.Redirected {
			return true
		}
		if result == openlistdelivery.HostIncompatibleForV1 && h.bridgeLimiter != nil && len(bridge) == 1 {
			h.bridgeBundle(w, r, bridge[0])
			return true
		}
		w.Header().Set("Retry-After", "3")
		http.Error(w, "cloud delivery unavailable", http.StatusServiceUnavailable)
		return true
	}
	return h.baidu.Redirect(w, r, hash, size)
}
