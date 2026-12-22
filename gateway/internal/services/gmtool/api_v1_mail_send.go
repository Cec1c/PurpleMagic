package gmtool

import (
	"encoding/json"
	"net/http"

	"dnf90.local/gateway/internal/modules/dnf/testbenefits"
)

func (s *Server) v1SendMail(w http.ResponseWriter, r *http.Request) {
	var in testbenefits.DirectMailInput
	if !v1DecodeLimit(w, r, &in, 32<<10) || !s.v1OperationReady(w, r) {
		return
	}
	key, ok := v1Idempotency(w, r)
	if !ok {
		return
	}
	if in.PVFChecksum != "" && in.PVFChecksum != s.v1PVFChecksum() {
		v1Fail(w, r, 409, "pvf_conflict", "PVF 已变更，请重新读取发放参数", false)
		return
	}
	g, err := s.v1OperationGroup()
	if err != nil {
		s.v1OperationError(w, r, err)
		return
	}
	plan, err := s.deps.Benefits.PrepareDirectMail(r.Context(), g, key, in, s.v1ProjectMailDraft)
	if err != nil {
		s.v1OperationError(w, r, err)
		return
	}
	results := testbenefits.SendDirectMail(r.Context(), g, plan, func(receipt testbenefits.DirectMailReceipt) {
		// Synchronous structured operation log, through the configured GM logger.
		// The DB plan + recipient receipt retain identity even if output is lost.
		raw, _ := json.Marshal(receipt)
		s.logEvent("gm-v1-mail-delivery", "request_id", r.Context().Value(v1RequestIDKey{}), "operation_id", plan.ID, "fingerprint", plan.RequestFingerprint, "receipt", string(raw))
		if !receipt.Replayed && len(receipt.MailIDs) > 0 {
			s.notifyMailboxReceiptAfterCommit(r.Context(), testbenefits.DeliveryReceipt{CharacterID: receipt.CharacterID, MailID: receipt.MailIDs[0]})
		}
	})
	sent := 0
	for i := range results {
		if results[i].Error == "" {
			sent++
		} else {
			results[i].Error = v1DeliveryFailure(results[i].Error).Message
		}
	}
	s.logEvent("gm-v1-operation", "request_id", r.Context().Value(v1RequestIDKey{}), "operation", r.URL.Path, "resource_id", plan.ID, "fingerprint", plan.RequestFingerprint, "sent", sent, "failed", len(results)-sent)
	v1Reply(w, r, 200, v1Envelope{Data: map[string]any{"id": plan.ID, "sent": sent, "failed": len(results) - sent, "total": len(results), "results": results}})
}
