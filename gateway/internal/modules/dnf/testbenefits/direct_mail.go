package testbenefits

import (
	"context"
	"encoding/json"
	"sort"
	"strconv"
	"strings"
	"time"

	"dnf90.local/gateway/internal/modules/dnf/repository"
)

type DirectMailItem struct {
	ItemID  string      `json:"itemId"`
	Count   int64       `json:"count"`
	Options MailOptions `json:"options"`
}
type DirectMailInput struct {
	Recipients  []MailTarget     `json:"recipients"`
	Title       string           `json:"title"`
	Body        string           `json:"body"`
	Gold        int64            `json:"gold"`
	Attachments []DirectMailItem `json:"attachments"`
	PVFChecksum string           `json:"pvfChecksum"`
}
type DirectMailPlan struct {
	ID                 string                      `json:"id"`
	RequestFingerprint string                      `json:"requestFingerprint"`
	CreatedAt          time.Time                   `json:"createdAt"`
	Input              DirectMailInput             `json:"input"`
	Recipients         []Recipient                 `json:"recipients"`
	Attachments        []repository.MailAttachment `json:"attachments"`
}
type DirectMailReceipt struct {
	Replayed    bool      `json:"-"`
	Fingerprint string    `json:"fingerprint"`
	AccountID   string    `json:"accountId"`
	CharacterID string    `json:"characterId"`
	CreatedAt   time.Time `json:"characterCreatedAt"`
	MailIDs     []string  `json:"mailIds"`
	Error       string    `json:"error,omitempty"`
}

func normalizeDirectMail(in DirectMailInput) (DirectMailInput, error) {
	if len(in.Recipients) == 0 || len(in.Recipients) > 100 || len(in.Attachments) > 10 || in.Gold < 0 || in.Gold > MaxAmount {
		return in, ErrMailSelection
	}
	// Reuse the legacy text limits without changing welfare's reward requirement.
	if err := (Job{Title: in.Title, Body: in.Body, Gold: 1}).Validate(); err != nil {
		return in, ErrMailSelection
	}
	seen := map[string]string{}
	out := make([]MailTarget, 0, len(in.Recipients))
	for _, r := range in.Recipients {
		n, e := strconv.ParseUint(r.CharacterID, 10, 32)
		if e != nil || n == 0 || strconv.FormatUint(n, 10) != r.CharacterID || r.AccountID == "" || strings.TrimSpace(r.AccountID) != r.AccountID || len(r.AccountID) > 128 {
			return in, ErrMailSelection
		}
		if owner, ok := seen[r.CharacterID]; ok {
			if owner != r.AccountID {
				return in, ErrMailSelection
			}
			continue
		}
		seen[r.CharacterID] = r.AccountID
		out = append(out, r)
	}
	if len(out) > 20 {
		return in, ErrMailSelection
	}
	sort.Slice(out, func(i, j int) bool { return out[i].CharacterID < out[j].CharacterID })
	in.Recipients = out
	if len(in.Attachments) > 0 && len(in.PVFChecksum) != 64 {
		return in, ErrMailSelection
	}
	for _, a := range in.Attachments {
		n, e := strconv.ParseUint(a.ItemID, 10, 31)
		if e != nil || n == 0 || strconv.FormatUint(n, 10) != a.ItemID || a.Count < 1 || a.Count > MaxAmount {
			return in, ErrMailSelection
		}
	}
	return in, nil
}

func (s *Store) PrepareDirectMail(ctx context.Context, g repository.Group, key string, in DirectMailInput, project func(MailDraft, time.Time) (Job, error)) (DirectMailPlan, error) {
	in, err := normalizeDirectMail(in)
	if err != nil {
		return DirectMailPlan{}, err
	}
	raw, err := s.createOnce(ctx, "direct_mail", key, in, func(id, fp string) (GrantScope, any, error) {
		reader, ok := g.Character.(repository.CharacterBatchSummaryReader)
		if !ok {
			return "", nil, ErrRecipient
		}
		ids := []string{}
		for _, r := range in.Recipients {
			ids = append(ids, r.CharacterID)
		}
		rows, err := reader.SummariesForCharacters(ctx, ids)
		if err != nil {
			return "", nil, err
		}
		byID := map[string]repository.CharacterSummary{}
		for _, r := range rows {
			if _, dup := byID[r.CharacterID]; dup {
				return "", nil, ErrRecipient
			}
			byID[r.CharacterID] = r
		}
		p := DirectMailPlan{ID: id, RequestFingerprint: fp, CreatedAt: time.Now().UTC().Truncate(time.Microsecond), Input: in}
		for _, r := range in.Recipients {
			c, ok := byID[r.CharacterID]
			if !ok || c.AccountID != r.AccountID {
				return "", nil, ErrRecipient
			}
			p.Recipients = append(p.Recipients, Recipient{AccountID: c.AccountID, CharacterID: c.CharacterID, Name: c.Name, CreatedAt: c.CreatedAt})
		}
		for _, a := range in.Attachments {
			if project == nil {
				return "", nil, ErrRewardProjection
			}
			j, err := project(MailDraft{Title: in.Title, Body: in.Body, ItemID: a.ItemID, Count: a.Count, Options: a.Options, PVFChecksum: in.PVFChecksum}, p.CreatedAt)
			if err != nil {
				return "", nil, err
			}
			if len(j.Attachments) != 1 {
				return "", nil, ErrRewardProjection
			}
			p.Attachments = append(p.Attachments, j.Attachments[0])
		}
		return ScopeCharacter, p, nil
	})
	var p DirectMailPlan
	if err == nil {
		err = json.Unmarshal(raw, &p)
	}
	return p, err
}

// Existing receipts can predate multi-attachment delivery. Preserve all original
// IDs on replay, including the former one-message-per-slot layout.
func validDirectMailIDs(ids []string, slots int) bool {
	if len(ids) != 1 && len(ids) != max(1, slots) {
		return false
	}
	seen := make(map[string]bool, len(ids))
	for _, id := range ids {
		if id == "" || seen[id] {
			return false
		}
		seen[id] = true
	}
	return true
}

func DeliverDirectMail(ctx context.Context, g repository.Group, p DirectMailPlan, r Recipient) (DirectMailReceipt, error) {
	result := DirectMailReceipt{Fingerprint: p.RequestFingerprint, AccountID: r.AccountID, CharacterID: r.CharacterID, CreatedAt: r.CreatedAt}
	if len(p.Attachments) > 10 {
		return result, ErrMailSelection
	}
	u, ok := g.MailboxAssets.(repository.AccountMailboxCharacterUnitOfWork)
	if !ok {
		return result, repository.ErrMailboxAssetTransactionUnavailable
	}
	key := "gm_direct_" + p.ID + "_" + r.CharacterID
	err := u.WithinAccountMailboxCharacter(ctx, r.AccountID, r.CharacterID, func(accounts repository.AccountRepository, c repository.CharacterRecord, m repository.MailboxRepository) error {
		account, found, err := accounts.Load(ctx, r.AccountID)
		if err != nil {
			return err
		}
		if !found || c.CharacterID != r.CharacterID || c.AccountID != r.AccountID {
			return ErrRecipient
		}
		if raw := account.Metadata[key]; raw != "" {
			var old DirectMailReceipt
			if json.Unmarshal([]byte(raw), &old) != nil || old.Fingerprint != p.RequestFingerprint || old.AccountID != r.AccountID || old.CharacterID != r.CharacterID || !old.CreatedAt.Equal(r.CreatedAt) || !validDirectMailIDs(old.MailIDs, len(p.Attachments)) {
				return ErrIdempotency
			}
			result = old
			result.Replayed = true
			return nil
		}
		if c.Stats["delete_flag"] != 0 || !c.CreatedAt.Equal(r.CreatedAt) {
			return ErrRecipient
		}
		// All slots and the receipt commit together under the owner lock.
		appendMail := repository.AppendSystemMail
		if len(p.Attachments) == 0 && p.Input.Gold == 0 {
			appendMail = repository.AppendSystemNotification
		}
		id, err := appendMail(ctx, m, repository.SystemMailDelivery{
			RecipientCharacterID: r.CharacterID, Title: p.Input.Title, Body: p.Input.Body,
			Source: "gm-direct:" + p.ID, CreatedAt: p.CreatedAt, Gold: p.Input.Gold, Attachments: p.Attachments,
		})
		if err != nil {
			return err
		}
		if id == "" {
			return repository.ErrSystemMailInvalid
		}
		result.MailIDs = []string{id}
		payload, err := json.Marshal(result)
		if err != nil {
			return err
		}
		return repository.SaveAccountMetadataEntry(ctx, accounts, account, key, string(payload), time.Now().UTC())
	})
	if err != nil {
		result.MailIDs = nil
	}
	return result, err
}

// Each recipient commits separately. Serialize this bounded batch so concurrent
// first deliveries do not contend on empty mailbox and metadata index ranges.
func SendDirectMail(ctx context.Context, g repository.Group, p DirectMailPlan, committed func(DirectMailReceipt)) []DirectMailReceipt {
	ctx, cancel := context.WithTimeout(ctx, 15*time.Second)
	defer cancel()
	results := make([]DirectMailReceipt, len(p.Recipients))
	for i, recipient := range p.Recipients {
		result, err := DeliverDirectMail(ctx, g, p, recipient)
		if err != nil {
			result.Error = err.Error()
		} else if committed != nil {
			committed(result)
		}
		results[i] = result
	}
	return results
}
