package gmtool

import (
	"context"
	"net/http"
	"net/url"
	"strconv"
	"strings"
	"time"
)

func s5Parts(path string) []string {
	parts := strings.Split(strings.TrimPrefix(path, "/"), "/")
	for i := range parts {
		v, e := url.PathUnescape(parts[i])
		if e != nil {
			return nil
		}
		parts[i] = v
	}
	return parts
}
func s5Numeric(id string) bool {
	n, e := strconv.ParseInt(id, 10, 32)
	return e == nil && n > 0 && strconv.FormatInt(n, 10) == id
}
func s5Unsupported() error {
	return &s5Error{404, "not_supported", "当前后端尚未开放此功能"}
}
func s5ReadFormat() error {
	return &s5Error{502, "s5a9_response", "游戏管理响应结构无效"}
}
func s5ReadRows(value any) ([]any, error) {
	rows, ok := value.([]any)
	if !ok {
		return nil, s5ReadFormat()
	}
	for _, row := range rows {
		if s5Map(row) == nil {
			return nil, s5ReadFormat()
		}
	}
	return rows, nil
}
func s5ReadPage(value any) (s5Object, error) {
	m := s5Map(value)
	if m == nil {
		return nil, s5ReadFormat()
	}
	rows, err := s5ReadRows(m["items"])
	total, parseErr := strconv.ParseInt(s5String(m["total"]), 10, 64)
	if err != nil || parseErr != nil || total < int64(len(rows)) {
		return nil, s5ReadFormat()
	}
	return m, nil
}
func s5Account(row s5Object) s5Object {
	return s5Object{"accountId": row["accountId"], "name": row["username"], "disabled": row["disabled"], "revision": row["revision"], "characterCount": row["characters"]}
}
func s5Character(row s5Object) s5Object {
	return s5Object{"characterId": s5String(row["id"]), "accountId": row["accountId"], "accountName": row["accountId"], "name": row["name"], "job": row["job"], "growType": row["growType"], "level": row["level"], "gold": row["gold"], "revision": row["revision"]}
}
func (p *S5A9Provider) capabilities(meta s5Object) s5Object {
	f := map[string]bool{}
	for _, name := range strings.Fields("accounts.read characters.read items.read mail.write benefits.write benefits.delete tasks.read bans.write dungeonRuns.read system.settings query.cacheGeneration currency.read currency.write premium.read premium.write containers.read containers.write vault.read vault.write gold.read gold.write skillPoints.read skillPoints.write level.read level.write characters.rename adventure.read adventure.rename profession.read profession.write expert-job.read expert-job.write dungeonQuotas.read dungeonQuotas.write inventory.read inventory.batch inventory.write inventory.account.write mailbox.read mailbox.write quests.read quests.write activities.read activities.write accounts.password-reset qqBinding.read qqBinding.write moderation.read moderation.write pvf.mode ipRanges.write") {
		f[name] = false
	}
	u := s5Map(meta["capabilities"])
	f["accounts.read"] = u["accounts"] == true
	f["characters.read"] = u["characters"] == true
	f["items.read"] = u["catalog"] == true
	f["quests.catalog"] = u["questCatalog"] == true
	f["s5a9.mail"] = u["mail"] == true && u["expectedCharacterId"] == true && u["idempotency"] == true
	f["s5a9.direct"] = u["inventory"] == true && u["expectedCharacterId"] == true && u["idempotency"] == true
	f["s5a9.bans"] = u["banMutate"] == true
	f["s5a9.broadcast"] = u["broadcast"] == true
	f["s5a9.accounts"] = u["accounts"] == true
	f["s5a9.operations"] = true
	f["query.cacheGeneration"] = true
	return s5Object{"apiVersion": "1", "gameLine": "s5a9", "maxLevel": 95, "pvfChecksum": meta["pvfChecksum"], "features": f, "csrfToken": "", "itemIndexReady": f["items.read"], "maxPageSize": 100, "backgroundMail": false, "backgroundBenefits": false}
}

type s5Cursor struct {
	Resource, Query, Hash string
	Page                  int
}

func (p *S5A9Provider) list(r *http.Request, resource, upstream string, extra ...string) (s5Object, *v1Page, error) {
	q, err := v1ParseQuery(r, extra...)
	if err != nil {
		return nil, nil, s5Bad("查询参数无效")
	}
	values := q.Values
	values.Del("cursor")
	filter := values.Encode()
	page := 1
	if q.Cursor != "" {
		var c s5Cursor
		if !p.verify(q.Cursor, &c) || c.Resource != resource || c.Query != filter || c.Hash != p.config.PVFSHA256 || c.Page < 1 || c.Page > 100000 {
			return nil, nil, s5Bad("分页游标已失效")
		}
		page = c.Page
	}
	values.Del("limit")
	values.Set("page", strconv.Itoa(page))
	values.Set("pageSize", strconv.Itoa(q.Limit))
	if resource == "items" {
		if kind := values.Get("kind"); kind == "all" {
			values.Del("kind")
		} else if kind == "equipment" {
			values.Set("kind", "e")
		} else if kind == "stackable" {
			values.Set("kind", "s")
		} else if kind != "" {
			return nil, nil, s5Bad("物品类型无效")
		}
	}
	v, _, err := p.call(r.Context(), "GET", upstream+"?"+values.Encode(), nil, "")
	if err != nil {
		return nil, nil, err
	}
	m, err := s5ReadPage(v)
	if err != nil {
		return nil, nil, err
	}
	out := &v1Page{Limit: q.Limit}
	if int64(page)*int64(q.Limit) < s5Int(m["total"]) {
		out.NextCursor = p.sign(s5Cursor{resource, filter, p.config.PVFSHA256, page + 1})
	}
	return m, out, nil
}

func (p *S5A9Provider) account(ctx context.Context, id string) (s5Object, error) {
	// Search is substring-based; never accept the first row as an exact target.
	for page := 1; page <= 100000; page++ {
		q := url.Values{"q": {id}, "page": {strconv.Itoa(page)}, "pageSize": {"100"}}
		v, _, err := p.call(ctx, "GET", "/api/admin/v1/accounts?"+q.Encode(), nil, "")
		if err != nil {
			return nil, err
		}
		m, err := s5ReadPage(v)
		if err != nil {
			return nil, err
		}
		rows := s5Rows(m["items"])
		for _, v := range rows {
			row := s5Map(v)
			if row["accountId"] == id {
				return row, nil
			}
		}
		if len(rows) == 0 || int64(page)*100 >= s5Int(m["total"]) {
			break
		}
	}
	return nil, &s5Error{404, "account_not_found", "账号不存在"}
}
func (p *S5A9Provider) character(ctx context.Context, id string) (s5Object, error) {
	if !s5Numeric(id) {
		return nil, s5Bad("角色编号无效")
	}
	for page := 1; page <= 100000; page++ {
		q := url.Values{"q": {id}, "page": {strconv.Itoa(page)}, "pageSize": {"100"}}
		v, _, err := p.call(ctx, "GET", "/api/admin/v1/characters?"+q.Encode(), nil, "")
		if err != nil {
			return nil, err
		}
		m, err := s5ReadPage(v)
		if err != nil {
			return nil, err
		}
		rows := s5Rows(m["items"])
		for _, v := range rows {
			row := s5Map(v)
			if s5String(row["id"]) == id {
				return row, nil
			}
		}
		if len(rows) == 0 || int64(page)*100 >= s5Int(m["total"]) {
			break
		}
	}
	return nil, &s5Error{404, "character_not_found", "角色不存在"}
}

func (p *S5A9Provider) read(r *http.Request, meta s5Object) (any, *v1Page, error) {
	parts := s5Parts(r.URL.EscapedPath())
	if len(parts) < 3 || parts[0] != "api" || parts[1] != "v1" {
		return nil, nil, s5Unsupported()
	}
	get := func(path string) (any, *v1Page, error) {
		v, _, e := p.call(r.Context(), "GET", path, nil, "")
		return v, nil, e
	}
	if len(parts) == 3 {
		switch parts[2] {
		case "capabilities":
			if r.URL.RawQuery != "" {
				return nil, nil, s5Bad("此接口不接受查询参数")
			}
			return p.capabilities(meta), nil, nil
		case "query-generation":
			return s5Object{"pvfChecksum": p.config.PVFSHA256}, nil, nil
		case "dashboard":
			v, _, e := get("/api/admin/v1/dashboard")
			if e != nil {
				return nil, nil, e
			}
			m := s5Map(v)
			if m == nil {
				return nil, nil, s5ReadFormat()
			}
			return s5Object{"observedAt": m["observedAt"], "timezone": "Asia/Shanghai", "metrics": s5Object{"accounts": m["totalAccounts"], "characters": m["totalCharacters"], "online": m["online"]}, "s5a9": m}, nil, nil
		case "presence":
			v, _, e := get("/api/online")
			if e != nil {
				return nil, nil, e
			}
			if _, ok := v.([]any); !ok {
				return nil, nil, &s5Error{502, "s5a9_response", "在线名单格式无效"}
			}
			ids := []string{}
			for _, row := range s5Rows(v) {
				id := s5String(s5Map(row)["characterId"])
				if !s5Numeric(id) {
					return nil, nil, &s5Error{502, "s5a9_response", "在线角色编号无效"}
				}
				ids = append(ids, id)
			}
			return s5Object{"characterIds": ids, "observedAt": time.Now().UTC(), "complete": true}, nil, nil
		case "accounts", "characters":
			m, page, e := p.list(r, parts[2], "/api/admin/v1/"+parts[2], "disabled", "accountId")
			if e != nil {
				return nil, nil, e
			}
			rows := []any{}
			for _, row := range s5Rows(m["items"]) {
				if parts[2] == "accounts" {
					rows = append(rows, s5Account(s5Map(row)))
				} else {
					rows = append(rows, s5Character(s5Map(row)))
				}
			}
			return rows, page, nil
		case "items", "quests":
			path := "/api/items/search"
			extra := []string{"kind"}
			if parts[2] == "quests" {
				path = "/api/admin/v1/quests"
				extra = []string{"category"}
			}
			m, page, e := p.list(r, parts[2], path, extra...)
			if e != nil {
				return nil, nil, e
			}
			rows := []any{}
			for _, v := range s5Rows(m["items"]) {
				row := s5Map(v)
				if parts[2] == "items" {
					row["itemId"] = s5String(row["id"])
					row["kind"] = "stackable"
					if row["equipment"] == true {
						row["kind"] = "equipment"
					}
					row["minimumLevel"] = row["minLevel"]
				} else {
					row["questId"] = s5String(row["id"])
					row["levelMin"] = row["minLevel"]
				}
				rows = append(rows, row)
			}
			return s5Object{parts[2]: rows, "total": m["total"], "pvfChecksum": p.config.PVFSHA256, "catalogAvailable": m["catalogAvailable"]}, page, nil
		case "audit":
			q, e := v1ParseQuery(r, "account", "action")
			if e != nil || q.Cursor != "" {
				return nil, nil, s5Bad("审计查询参数无效")
			}
			values := url.Values{"limit": {strconv.Itoa(q.Limit)}}
			for _, k := range []string{"account", "action"} {
				if v := q.Values.Get(k); v != "" {
					values.Set(k, v)
				}
			}
			v, _, e := get("/api/audit?" + values.Encode())
			if e != nil {
				return nil, nil, e
			}
			rows, e := s5ReadRows(v)
			return rows, nil, e
		}
	}
	if len(parts) == 4 && parts[2] == "accounts" {
		m, e := p.account(r.Context(), parts[3])
		if e != nil {
			return nil, nil, e
		}
		return s5Account(m), nil, nil
	}
	if len(parts) == 5 && parts[2] == "accounts" && parts[4] == "characters" {
		v, _, e := get("/api/accounts/" + url.PathEscape(parts[3]) + "/characters")
		if e != nil {
			return nil, nil, e
		}
		upstreamRows, e := s5ReadRows(v)
		if e != nil {
			return nil, nil, e
		}
		rows := []any{}
		for _, v := range upstreamRows {
			m := s5Map(v)
			m["accountId"] = parts[3]
			rows = append(rows, s5Character(m))
		}
		return rows, nil, nil
	}
	if len(parts) == 4 && parts[2] == "characters" {
		m, e := p.character(r.Context(), parts[3])
		if e != nil {
			return nil, nil, e
		}
		v, _, e := get("/api/characters/" + url.PathEscape(s5String(m["accountId"])) + "/" + url.PathEscape(s5String(m["name"])) + "/summary")
		if e != nil {
			return nil, nil, e
		}
		return s5Object{"character": s5Character(m), "online": "unknown", "summary": v}, nil, nil
	}
	if len(parts) == 4 && parts[2] == "items" && s5Numeric(parts[3]) {
		v, _, e := get("/api/items/" + parts[3])
		if e != nil {
			return nil, nil, e
		}
		m := s5Map(v)
		if m == nil {
			return nil, nil, s5ReadFormat()
		}
		m["itemId"] = parts[3]
		m["pvfChecksum"] = p.config.PVFSHA256
		return m, nil, nil
	}
	if len(parts) == 4 && parts[2] == "security" && parts[3] == "bans" {
		v, _, e := get("/api/security/bans")
		if e != nil {
			return nil, nil, e
		}
		m := s5Map(v)
		for _, key := range []string{"accounts", "ips", "cidrs"} {
			if _, e := s5ReadRows(m[key]); e != nil {
				return nil, nil, e
			}
		}
		return m, nil, nil
	}
	return nil, nil, s5Unsupported()
}
