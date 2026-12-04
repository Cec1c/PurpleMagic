package launcherhub

import (
	"dnf90.local/gateway/internal/services/baidudelivery"
	"dnf90.local/gateway/internal/services/openlistdelivery"
	"net/http"
	"strconv"
)

// Called only after publication, hash and size checks, never for bootstrap or
// unknown objects. Configuring cloud delivery retires byte fallback for GET.
func (h *Hub) routeCloudArtifact(w http.ResponseWriter, r *http.Request, hash string, size int64) bool {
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
	if h.openlist != nil && r.Header.Get(openlistdelivery.CapabilityHeader) == openlistdelivery.Capability {
		return h.openlist.Redirect(w, r, hash, size)
	}
	if h.baidu != nil {
		return h.baidu.Redirect(w, r, hash, size)
	}
	return h.openlist.Redirect(w, r, hash, size)
}
