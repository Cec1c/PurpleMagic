package gmtool

import (
	"encoding/json"
	"io"
	"net/http"
	"strconv"
	"strings"
	"time"

	"dnf90.local/gateway/internal/diagnostics"
)

func s5Body(r *http.Request, out any) error {
	if r.URL.RawQuery != "" {
		return s5Bad("写操作不接受查询参数")
	}
	raw, e := io.ReadAll(io.LimitReader(r.Body, (128<<10)+1))
	if e != nil || len(raw) > 128<<10 {
		return &s5Error{413, "body_too_large", "请求内容过大"}
	}
	d := json.NewDecoder(strings.NewReader(string(raw)))
	d.DisallowUnknownFields()
	if d.Decode(out) != nil || d.Decode(new(any)) != io.EOF {
		return s5Bad("请求字段无效")
	}
	return nil
}
func s5Key(r *http.Request) (string, error) {
	values := r.Header.Values("Idempotency-Key")
	if len(values) == 0 {
		return "s5a9-" + diagnostics.ID(), nil
	}
	if len(values) != 1 || len(values[0]) < 1 || len(values[0]) > 128 {
		return "", s5Bad("幂等键无效")
	}
	for _, b := range []byte(values[0]) {
		if b < 32 || b > 126 {
			return "", s5Bad("幂等键无效")
		}
	}
	return values[0], nil
}

type s5GrantInput struct {
	CharacterID string `json:"characterId"`
	Delivery    string `json:"delivery"`
	ItemID      int64  `json:"itemId"`
	Count       int    `json:"count"`
	Upgrade     int    `json:"upgrade"`
	Refine      int    `json:"refine"`
	Gold        int64  `json:"gold"`
	Text        string `json:"text"`
	ReturnFirst bool   `json:"returnFirst"`
	PVFChecksum string `json:"pvfChecksum"`
}
type s5GrantPlan struct {
	Path, Hash  string
	Expires     int64
	CharacterID int64
	Body        s5Object
}

func (p *S5A9Provider) write(w http.ResponseWriter, r *http.Request, meta s5Object) (any, error) {
	key, e := s5Key(r)
	if e != nil {
		return nil, e
	}
	w.Header().Set("Idempotency-Key", key)
	parts := s5Parts(r.URL.EscapedPath())
	if len(parts) < 3 || parts[0] != "api" || parts[1] != "v1" {
		return nil, s5Unsupported()
	}
	cap := s5Map(meta["capabilities"])
	send := func(path string, body any) (any, error) {
		v, h, e := p.call(r.Context(), "POST", path, body, key)
		if h.Get("X-Idempotency-Replayed") == "true" {
			w.Header().Set("X-Idempotency-Replayed", "true")
		}
		return v, e
	}
	if len(parts) == 4 && parts[2] == "security" && parts[3] == "bans" {
		if cap["banMutate"] != true {
			return nil, s5Unsupported()
		}
		var b struct {
			Kind         string  `json:"kind"`
			Target       string  `json:"target"`
			Action       string  `json:"action"`
			Reason       string  `json:"reason"`
			ExpiresAtUTC *string `json:"expiresAtUtc,omitempty"`
			Confirm      bool    `json:"confirm"`
		}
		if e := s5Body(r, &b); e != nil {
			return nil, e
		}
		if !b.Confirm {
			return nil, s5Bad("请确认封禁操作")
		}
		// Single-target mutation is atomic upstream. Deliberately omit CAS: stale
		// browser cache generations must not prevent a new operator action.
		return send("/api/admin/v1/security/bans/mutate", b)
	}
	if len(parts) == 5 && parts[2] == "accounts" && cap["accounts"] == true {
		switch parts[4] {
		case "password":
			var b struct {
				Password string `json:"password"`
				Revision int64  `json:"revision"`
				Confirm  bool   `json:"confirm"`
			}
			if e := s5Body(r, &b); e != nil {
				return nil, e
			}
			if !b.Confirm || b.Revision < 0 || len(b.Password) < 1 || len(b.Password) > 256 {
				return nil, s5Bad("密码或确认字段无效")
			}
			return send("/api/accounts/password", s5Object{"account": parts[3], "password": b.Password, "revision": b.Revision, "confirm": true})
		case "disconnect", "kick":
			var b struct {
				Confirm bool   `json:"confirm"`
				Name    string `json:"name,omitempty"`
			}
			if e := s5Body(r, &b); e != nil {
				return nil, e
			}
			if !b.Confirm {
				return nil, s5Bad("请确认下线操作")
			}
			body := s5Object{"account": parts[3], "confirm": true}
			if b.Name != "" {
				body["name"] = b.Name
			}
			return send("/api/"+parts[4], body)
		}
	}
	if len(parts) == 3 && cap["broadcast"] == true {
		switch parts[2] {
		case "broadcast":
			var b struct {
				Style   string `json:"style"`
				Message string `json:"message"`
				Sender  string `json:"sender"`
				Title   string `json:"title"`
				Target  string `json:"target,omitempty"`
				Confirm bool   `json:"confirm"`
			}
			if e := s5Body(r, &b); e != nil {
				return nil, e
			}
			if !b.Confirm {
				return nil, s5Bad("请确认广播")
			}
			return send("/api/broadcast", b)
		case "notice":
			var b struct {
				Text    string `json:"text"`
				Confirm bool   `json:"confirm"`
			}
			if e := s5Body(r, &b); e != nil {
				return nil, e
			}
			if !b.Confirm {
				return nil, s5Bad("请确认公告")
			}
			return send("/api/notice", b)
		}
	}
	if len(parts) == 4 && parts[2] == "grants" && parts[3] == "preview" {
		var in s5GrantInput
		if e := s5Body(r, &in); e != nil {
			return nil, e
		}
		if cap["expectedCharacterId"] != true || cap["idempotency"] != true {
			return nil, s5Unsupported()
		}
		if in.PVFChecksum != p.config.PVFSHA256 {
			return nil, &s5Error{409, "pvf_mismatch", "物品代次已变化，请刷新词典"}
		}
		c, e := p.character(r.Context(), in.CharacterID)
		if e != nil {
			return nil, e
		}
		id, e := strconv.ParseInt(in.CharacterID, 10, 32)
		if e != nil || id < 1 {
			return nil, s5Bad("角色编号无效")
		}
		body := s5Object{"account": c["accountId"], "name": c["name"], "expectedCharacterId": id, "confirm": true}
		var path, notice string
		var item any
		switch in.Delivery {
		case "mail-gold":
			if cap["mail"] != true {
				return nil, s5Unsupported()
			}
			if in.Gold < 1 || in.Gold > 2000000000 || in.ItemID != 0 || in.Upgrade != 0 || in.Refine != 0 || in.ReturnFirst || len([]rune(in.Text)) > 60 {
				return nil, s5Bad("金币邮件参数无效；物品与金币分封发送")
			}
			path = "/api/mail/gold"
			body["gold"] = in.Gold
			body["text"] = in.Text
			notice = "金币单独一封；发送者为开发GM，正文采用填写的邮件文字。"
		case "mail-item", "direct-item":
			if (in.Delivery == "mail-item" && cap["mail"] != true) || (in.Delivery == "direct-item" && cap["inventory"] != true) {
				return nil, s5Unsupported()
			}
			if in.ItemID < 1 || in.ItemID > 2147483647 || in.Count < 1 || in.Count > 99999 || in.Upgrade < 0 || in.Upgrade > 31 || in.Refine < 0 || in.Refine > 99 || in.Gold != 0 || in.Text != "" || (in.Delivery == "mail-item" && in.ReturnFirst) {
				return nil, s5Bad("物品参数无效；物品邮件正文由游戏生成")
			}
			item, _, e = p.call(r.Context(), "GET", "/api/items/"+strconv.FormatInt(in.ItemID, 10), nil, "")
			if e != nil {
				return nil, e
			}
			body["itemId"] = in.ItemID
			body["count"] = in.Count
			body["upgrade"] = in.Upgrade
			body["refine"] = in.Refine
			path = "/api/mail/item"
			notice = "物品单独一封；发送者与正文由游戏生成，不附带金币；期限、堆叠和属性以游戏物品规则为准。"
			if in.Delivery == "direct-item" {
				path = "/api/direct/item"
				body["returnFirst"] = in.ReturnFirst
				notice = "直接加入背包；空间或属性不满足时整批拒绝。勾选先小退后，游戏会将正在游戏中的角色退回选角。"
			}
		default:
			return nil, s5Bad("发放方式无效")
		}
		plan := s5GrantPlan{path, p.config.PVFSHA256, time.Now().Add(15 * time.Minute).Unix(), id, body}
		return s5Object{"planToken": p.sign(plan), "character": s5Character(c), "delivery": in.Delivery, "nativeFields": notice, "request": body, "item": item, "expiresAt": plan.Expires}, nil
	}
	if len(parts) == 3 && parts[2] == "grants" {
		var b struct {
			PlanToken string `json:"planToken"`
			Confirm   bool   `json:"confirm"`
		}
		if e := s5Body(r, &b); e != nil {
			return nil, e
		}
		var plan s5GrantPlan
		if !b.Confirm || !p.verify(b.PlanToken, &plan) || plan.Hash != p.config.PVFSHA256 || plan.Expires <= time.Now().Unix() || plan.CharacterID < 1 {
			return nil, &s5Error{409, "preview_expired", "确认已失效，请重新预览本次发放"}
		}
		if plan.Path != "/api/mail/item" && plan.Path != "/api/mail/gold" && plan.Path != "/api/direct/item" {
			return nil, s5Bad("发放凭据无效")
		}
		if cap["expectedCharacterId"] != true || cap["idempotency"] != true || (plan.Path == "/api/direct/item" && cap["inventory"] != true) || (strings.HasPrefix(plan.Path, "/api/mail/") && cap["mail"] != true) {
			return nil, s5Unsupported()
		}
		v, e := send(plan.Path, plan.Body)
		if e != nil {
			return nil, e
		}
		if s5Int(s5Map(v)["characterId"]) != plan.CharacterID {
			return nil, &s5Error{500, "idempotency_outcome_unknown", "回执角色编号不符，请核对实际资产及审计"}
		}
		return v, nil
	}
	return nil, s5Unsupported()
}
