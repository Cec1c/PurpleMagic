package gmtool

import (
	"context"
	"crypto/tls"
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"net/url"
	"strings"
	"sync"
	"time"

	"dnf90.local/gateway/internal/diagnostics"
	"dnf90.local/gateway/internal/hubapi"
	"dnf90.local/gateway/internal/servicehttp"
)

func staticCatalogRoute(path string) bool {
	return path == "/api/v1/items" || strings.HasPrefix(path, "/api/v1/items/") || path == "/api/v1/quests" || strings.HasPrefix(path, "/api/v1/quests/")
}

func localGMRoute(path string) bool {
	return staticCatalogRoute(path) || path == "/api/v1/settings/pvf"
}

// GatewayHandler is mounted only on the private management listener. Browser
// credentials and legacy routes are absent in this deployment mode.
func (s *Server) GatewayHandler(token, hash string) http.Handler {
	api := s.v1Routes()
	var scan sync.Mutex
	mux := http.NewServeMux()
	mux.HandleFunc("POST /api/internal/gateway/v1/benefits/{id}/redelivery", s.redeliverBenefitPage)
	mux.HandleFunc("POST /api/internal/gateway/v1/scan-v2", func(w http.ResponseWriter, r *http.Request) {
		var in benefitScanPosition
		if !v1Decode(w, r, &in) {
			return
		}
		if in.Account < 0 || len(in.Character) > 128 || len(in.Campaign) > 32 || (in.Character == "") != (in.Campaign == "") {
			http.Error(w, "scan position invalid", 400)
			return
		}
		if !scan.TryLock() {
			http.Error(w, "scan in progress", 409)
			return
		}
		defer scan.Unlock()
		ctx, stop := context.WithTimeout(r.Context(), 20*time.Second)
		defer stop()
		out, err := s.scanBenefitPage(ctx, in)
		if err != nil {
			diagnostics.Log(s.cfg.Logger, ctx, "benefit-scan-retry", err, "account_cursor", out.Position.Account)
		}
		w.Header().Set("Content-Type", "application/json")
		json.NewEncoder(w).Encode(out)
	})
	mux.HandleFunc("POST /api/internal/gateway/v1/scan", func(w http.ResponseWriter, r *http.Request) {
		var in struct {
			Cursor int64 `json:"cursor"`
			Limit  int   `json:"limit"`
		}
		if !v1Decode(w, r, &in) {
			return
		}
		if in.Cursor < 0 || in.Limit < 1 || in.Limit > 5 {
			http.Error(w, "scan range invalid", 400)
			return
		}
		if !scan.TryLock() {
			http.Error(w, "scan in progress", 409)
			return
		}
		defer scan.Unlock()
		ctx, stop := context.WithTimeout(r.Context(), 20*time.Second)
		defer stop()
		cursor, e := s.ScanNewCharacters(ctx, in.Cursor, in.Limit)
		out := struct {
			Cursor int64 `json:"cursor"`
			Retry  bool  `json:"retry"`
		}{cursor, e != nil}
		w.Header().Set("Content-Type", "application/json")
		json.NewEncoder(w).Encode(out)
	})
	mux.Handle("/api/v1/", http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if localGMRoute(r.URL.Path) {
			http.NotFound(w, r)
			return
		}
		api.ServeHTTP(w, r)
	}))
	return diagnostics.Wrap("game-gateway", s.cfg.Logger, servicehttp.Protect(token, hash, gatewayGzipMiddleware(mux)))
}

func (s *Server) enrichCapabilitiesData(data map[string]any, csrfToken, peerHash string, queue *ExternalQueue) {
	data["csrfToken"] = csrfToken
	data["deployment"] = "external-gm-v1"
	data["backgroundMail"] = queue != nil
	data["backgroundBenefits"] = queue != nil
	if peerHash != "" {
		data["pvfChecksum"] = peerHash
	}
	if features, ok := data["features"].(map[string]any); ok {
		features["pvf.mode"] = s.pvfModeControl() != nil
		features["ipRanges.write"] = queue != nil && queue.ipRanges != nil && features["moderation.write"] == true
	}
}

// ExternalHandler owns browser authentication, static catalog queries, and the
// private peer identity. Only typed v1 routes reach the game-side gateway.
func (s *Server) ExternalHandler(webRoot, publicOrigin string, peer *servicehttp.Client, queues ...*ExternalQueue) http.Handler {
	return s.ExternalHandlerContext(context.Background(), webRoot, publicOrigin, peer, queues...)
}

// ExternalHandlerContext is like ExternalHandler, binding detached SWR background
// refreshes to the caller-owned service lifecycle context.
func (s *Server) ExternalHandlerContext(serviceCtx context.Context, webRoot, publicOrigin string, peer *servicehttp.Client, queues ...*ExternalQueue) http.Handler {
	var queue *ExternalQueue
	if len(queues) > 0 {
		queue = queues[0]
	}
	base := s.ManagementHandler(webRoot)
	catalog := s.v1Routes()
	swr := newExternalReadCache(serviceCtx)
	callPeer := func(ctx context.Context, method, requestURI string, body []byte, headers http.Header) externalPeerPayload {
		res, e := peer.Do(ctx, method, requestURI, body, headers)
		if e != nil {
			if errors.Is(ctx.Err(), context.Canceled) {
				return externalPeerPayload{errStatus: statusClientClosedRequest, errCode: "request_canceled", errMsg: "请求已取消"}
			}
			diagnostics.Log(s.cfg.Logger, ctx, "gm-gateway-failed", e)
			return externalPeerPayload{errStatus: 503, errCode: "gateway_unavailable", errMsg: "游戏网关连接暂不可用", errRetry: true}
		}
		defer res.Body.Close()
		if res.Header.Get("X-PurpleMagic-Protocol") != servicehttp.Version || res.Header.Get("X-PVF-SHA256") != peer.Hash() {
			diagnostics.Log(s.cfg.Logger, ctx, "gm-gateway-failed", &servicehttp.PeerError{Kind: "generation_mismatch", Status: res.StatusCode})
			return externalPeerPayload{errStatus: 503, errCode: "gateway_generation", errMsg: "游戏网关与 PVF 代次不一致", errRetry: true}
		}
		readDone := diagnostics.Start(ctx, "peer.response_body")
		raw, e := io.ReadAll(io.LimitReader(res.Body, servicehttp.MaxResponse+1))
		if e != nil || len(raw) > servicehttp.MaxResponse {
			kind := "response_read"
			if len(raw) > servicehttp.MaxResponse {
				kind = "response_limit"
			}
			err := &servicehttp.PeerError{Kind: kind, Status: res.StatusCode, Cause: e}
			readDone(err)
			diagnostics.Log(s.cfg.Logger, ctx, "gm-gateway-failed", err)
			return externalPeerPayload{errStatus: 503, errCode: "gateway_response", errMsg: "游戏网关响应读取失败", errRetry: true}
		}
		readDone(nil)
		if res.StatusCode >= 400 {
			var envelope v1Envelope
			if json.Unmarshal(raw, &envelope) == nil && envelope.Error != nil {
				diagnostics.Code(ctx, envelope.Error.Code)
			}
		}
		return externalPeerPayload{
			replayed:       res.Header.Get("X-Idempotency-Replayed"),
			idempotencyKey: res.Header.Get("Idempotency-Key"),
			status:         res.StatusCode,
			contentType:    res.Header.Get("Content-Type"),
			requestID:      res.Header.Get("X-Request-ID"),
			body:           raw,
		}
	}
	return diagnostics.Wrap("external-gm", s.cfg.Logger, http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		isStaticConsole := strings.HasPrefix(r.URL.Path, "/console/") && (r.Method == http.MethodGet || r.Method == http.MethodHead)
		if !isStaticConsole {
			w.Header().Set("Cache-Control", "no-store")
		}
		w.Header().Set("X-Content-Type-Options", "nosniff")
		w.Header().Set("Referrer-Policy", "no-referrer")
		// This listener is loopback-only behind the configured HTTPS origin.
		if publicOrigin != "" {
			if origin := r.Header.Get("Origin"); origin != "" && origin != publicOrigin {
				w.Header().Set("Cache-Control", "no-store")
				http.Error(w, "来源验证失败", 403)
				return
			}
			if strings.HasPrefix(publicOrigin, "https://") {
				r = r.Clone(r.Context())
				r.TLS = &tls.ConnectionState{}
			}
		}
		if r.Method == http.MethodPost && r.URL.Path == "/api/auth/login" {
			if !managementOriginAllowed(r) {
				http.Error(w, "来源验证失败", http.StatusForbidden)
				return
			}
			token, ok := s.authenticateLogin(w, r)
			if !ok {
				return
			}
			reply := map[string]any{"authenticated": true}
			if peer != nil {
				capCtx, cancel := context.WithTimeout(diagnostics.New(r.Context()), 5*time.Second)
				capURL := &url.URL{Path: "/api/v1/capabilities"}
				payload, warm := swr.fresh(peer.Hash(), capURL)
				if !warm {
					payload = callPeer(capCtx, http.MethodGet, capURL.RequestURI(), nil, http.Header{})
				}
				cancel()
				if payload.errStatus == 0 && payload.status == http.StatusOK {
					var env map[string]any
					if json.Unmarshal(payload.body, &env) == nil {
						if data, ok := env["data"].(map[string]any); ok {
							s.enrichCapabilitiesData(data, s.v1CSRFForToken(token), peer.Hash(), queue)
							reply["capabilities"] = data
							if hash := peer.Hash(); hash != "" {
								reply["pvfChecksum"] = hash
							}
						}
					}
				}
			}
			writeOK(w, reply)
			return
		}
		if !s.cfg.RemoteCatalog && strings.HasPrefix(r.URL.Path, "/console/icons/") {
			s.consoleIcon(w, r)
			return
		}
		if !strings.HasPrefix(r.URL.Path, "/api/v1/") {
			base.ServeHTTP(w, r)
			return
		}
		id := diagnostics.RequestID(r.Context())
		r = r.WithContext(context.WithValue(r.Context(), v1RequestIDKey{}, id))
		w.Header().Set("X-Request-ID", id)
		if !s.authenticated(r) {
			v1Fail(w, r, 401, "authentication_required", "请先登录管理工作台", false)
			return
		}
		if r.Header.Get("Sec-Fetch-Site") == "cross-site" || !managementOriginAllowed(r) {
			v1Fail(w, r, 403, "origin_required", "来源验证失败", false)
			return
		}
		if strings.HasPrefix(r.URL.Path, hubapi.BrowserPrefix) {
			s.externalHub(w, r, peer)
			return
		}
		if localGMRoute(r.URL.Path) && !s.cfg.RemoteCatalog {
			catalog.ServeHTTP(w, r)
			return
		}
		if r.Method != http.MethodGet && r.Method != http.MethodPost {
			v1Fail(w, r, 405, "method_not_allowed", "此接口不支持该请求方法", false)
			return
		}
		isWrite := r.Method == http.MethodPost
		if isWrite && s.cfg.RemoteCatalog && len(r.Header.Values("Idempotency-Key")) > 1 {
			v1Fail(w, r, 400, "invalid_idempotency_key", "幂等键只能传入一次", false)
			return
		}
		if isWrite && !s.v1CheckWrite(w, r) {
			return
		}
		if isWrite {
			swr.invalidateForMutation(r.URL.Path)
			defer swr.invalidateForMutation(r.URL.Path)
		}
		if queue != nil && queue.HandleBenefitReconciliation(w, r) {
			return
		}
		if queue != nil && queue.ipRanges != nil && queue.ipRanges.handle(w, r) {
			return
		}
		if queue != nil && strings.HasPrefix(r.URL.Path, "/api/v1/benefits/") && queue.HandleBenefit(w, r) {
			return
		}
		if queue != nil && strings.HasPrefix(r.URL.Path, "/api/v1/tasks/") && queue.Handle(w, r) {
			return
		}
		if r.Method == http.MethodGet {
			swrURL, freshParam := stripFreshQueryParam(r.URL)
			forceFresh := r.Header.Get("X-GM-Refresh") == "1" || freshParam
			requestURI := swrURL.RequestURI()
			headersClone := r.Header.Clone()
			if payload, cacheState, matched := swr.fetch(r.Context(), peer.Hash(), swrURL, forceFresh, func(bgCtx context.Context) externalPeerPayload {
				return callPeer(bgCtx, http.MethodGet, requestURI, nil, headersClone)
			}); matched {
				if payload.errStatus != 0 {
					v1Fail(w, r, payload.errStatus, payload.errCode, payload.errMsg, payload.errRetry)
					return
				}
				if r.URL.Path == "/api/v1/capabilities" && payload.status == http.StatusOK {
					var envelope map[string]any
					if json.Unmarshal(payload.body, &envelope) != nil {
						v1Fail(w, r, 503, "gateway_response", "游戏网关响应读取失败", true)
						return
					}
					data, ok := envelope["data"].(map[string]any)
					if !ok {
						v1Fail(w, r, 503, "gateway_response", "游戏网关响应读取失败", true)
						return
					}
					s.enrichCapabilitiesData(data, s.v1CSRF(r), peer.Hash(), queue)
					payload.body, _ = json.Marshal(envelope)
				}
				w.Header().Set("Content-Type", payload.contentType)
				w.Header().Set("X-GM-Cache", cacheState)
				if payload.requestID != "" && (cacheState == "miss" || cacheState == "bypass") {
					w.Header().Set("X-Request-ID", payload.requestID)
				}
				w.WriteHeader(payload.status)
				done := diagnostics.Start(r.Context(), "response.write")
				_, e := w.Write(payload.body)
				done(e)
				return
			}
		}
		raw, e := io.ReadAll(http.MaxBytesReader(w, r.Body, 1<<20))
		if e != nil {
			v1Fail(w, r, 413, "body_too_large", "请求内容过大", false)
			return
		}
		taskSchedule := ""
		if queue != nil && r.Method == "GET" && strings.HasPrefix(r.URL.Path, "/api/v1/tasks/") {
			id := strings.TrimPrefix(r.URL.Path, "/api/v1/tasks/")
			if queueID(id) {
				taskSchedule = queue.Status(id)
			}
		}
		payload := callPeer(r.Context(), r.Method, r.URL.RequestURI(), raw, r.Header)
		if payload.errStatus != 0 {
			v1Fail(w, r, payload.errStatus, payload.errCode, payload.errMsg, payload.errRetry)
			return
		}
		raw = payload.body
		if queue != nil && r.Method == http.MethodPost && payload.status >= 200 && payload.status < 300 &&
			(strings.HasPrefix(r.URL.Path, "/api/v1/benefits/") || r.URL.Path == "/api/v1/benefits") &&
			!strings.HasSuffix(r.URL.Path, "/pvf-preview") && !strings.HasSuffix(r.URL.Path, "/preview") {
			if err := queue.RequestBenefitReconciliation(); err != nil {
				diagnostics.Log(s.cfg.Logger, r.Context(), "benefit-reconciliation-request-failed", err)
			}
		}
		if r.URL.Path == "/api/v1/capabilities" && payload.status == 200 {
			var v map[string]any
			if json.Unmarshal(raw, &v) != nil {
				v1Fail(w, r, 503, "gateway_response", "游戏网关响应读取失败", true)
				return
			}
			data, ok := v["data"].(map[string]any)
			if !ok {
				v1Fail(w, r, 503, "gateway_response", "游戏网关响应读取失败", true)
				return
			}
			s.enrichCapabilitiesData(data, s.v1CSRF(r), peer.Hash(), queue)
			raw, _ = json.Marshal(v)
		}
		if queue != nil && payload.status == 200 && r.Method == "GET" && strings.HasPrefix(r.URL.Path, "/api/v1/tasks/") {
			id := strings.TrimPrefix(r.URL.Path, "/api/v1/tasks/")
			if queueID(id) {
				var v map[string]any
				if json.Unmarshal(raw, &v) == nil {
					if d, ok := v["data"].(map[string]any); ok {
						d["schedule"] = taskSchedule
						raw, _ = json.Marshal(v)
					}
				}
			}
		}
		w.Header().Set("Content-Type", payload.contentType)
		w.Header().Set("X-Request-ID", payload.requestID)
		if payload.replayed != "" {
			w.Header().Set("X-Idempotency-Replayed", payload.replayed)
		}
		if payload.idempotencyKey != "" {
			w.Header().Set("Idempotency-Key", payload.idempotencyKey)
		}
		w.WriteHeader(payload.status)
		done := diagnostics.Start(r.Context(), "response.write")
		_, e = w.Write(raw)
		done(e)
	}))
}

// RunExternalScanner drives bounded gateway transactions. Cursor is disposable;
// restart recovery always relies on the original permanent delivery receipts.
func RunExternalScanner(ctx context.Context, peer *servicehttp.Client, interval time.Duration, log func(string, ...any)) error {
	if interval < 5*time.Second {
		return errors.New("scan interval must be at least five seconds")
	}
	timer := time.NewTimer(interval)
	defer timer.Stop()
	var position benefitScanPosition
	cycle := diagnostics.ID()
	for {
		select {
		case <-ctx.Done():
			return nil
		case <-timer.C:
		}
		for i := 0; i < 10; i++ {
			run := diagnostics.New(ctx)
			diagnostics.Field(run, "cycle_id", cycle)
			diagnostics.Field(run, "account_cursor", position.Account)
			diagnostics.Field(run, "character_id", position.Character)
			diagnostics.Field(run, "campaign_id", position.Campaign)
			var out struct {
				Position benefitScanPosition `json:"position"`
				Retry    bool                `json:"retry"`
			}
			e := peer.JSON(run, "/api/internal/gateway/v1/scan-v2", position, &out)
			if e != nil {
				if ctx.Err() == nil {
					diagnostics.Log(log, run, "external-benefit-scan-retry", e)
				}
				break
			}
			position = out.Position
			if out.Retry {
				diagnostics.Log(log, run, "external-benefit-scan-retry", nil, "retry_reason", "gateway_delivery_retry", "next_account_cursor", position.Account, "next_character_id", position.Character, "next_campaign_id", position.Campaign)
			}
			if position.Account == 0 {
				diagnostics.Log(log, run, "external-benefit-scan-cycle-complete", nil)
				cycle = diagnostics.ID()
			}
			if position.Account == 0 || out.Retry {
				break
			}
		}
		timer.Reset(interval)
	}
}
