package gmtool

// The S5A9 adapter speaks only the private JSON contract. It never opens game
// databases or builds a second PVF index.
import (
	"bytes"
	"context"
	"crypto/hmac"
	"crypto/sha256"
	"crypto/tls"
	"encoding/base64"
	"encoding/json"
	"errors"
	"io"
	"net"
	"net/http"
	"net/url"
	"os"
	"regexp"
	"strconv"
	"strings"
	"time"

	"dnf90.local/gateway/internal/diagnostics"
	"dnf90.local/gateway/internal/servicehttp"
)

type S5A9Config struct {
	URL, Token, ServiceToken, PVFSHA256 string
}

func (c S5A9Config) resolvedToken() string {
	if v := os.Getenv("PURPLEMAGIC_S5A9_ADMIN_TOKEN"); v != "" {
		return v
	}
	return c.Token
}

func (c S5A9Config) Validate() error {
	u, err := url.Parse(c.URL)
	if err != nil || u.Host == "" || u.User != nil || u.RawQuery != "" || u.Fragment != "" || (u.Path != "" && u.Path != "/") {
		return errors.New("invalid S5A9 management URL")
	}
	ip := net.ParseIP(u.Hostname())
	if u.Scheme != "https" && !(u.Scheme == "http" && ip != nil && ip.IsLoopback()) {
		return errors.New("S5A9 management requires TLS or a loopback tunnel")
	}
	if len(c.resolvedToken()) < 32 || strings.ContainsAny(c.resolvedToken(), "\r\n") || len(c.ServiceToken) < 32 || !regexp.MustCompile(`^[a-f0-9]{64}$`).MatchString(c.PVFSHA256) {
		return errors.New("S5A9 requires separate management credentials and a pinned PVF SHA256")
	}
	return nil
}

type s5Object = map[string]any
type s5Error struct {
	status        int
	code, message string
}

func (e *s5Error) Error() string { return e.code }
func s5Bad(message string) error { return &s5Error{400, "invalid_request", message} }
func s5String(v any) string {
	switch x := v.(type) {
	case string:
		return x
	case json.Number:
		return string(x)
	}
	return ""
}
func s5Int(v any) int64    { n, _ := strconv.ParseInt(s5String(v), 10, 64); return n }
func s5Map(v any) s5Object { m, _ := v.(map[string]any); return m }
func s5Rows(v any) []any {
	rows, _ := v.([]any)
	if rows == nil {
		return []any{}
	}
	return rows
}
func s5Decode(raw []byte, out any) error {
	d := json.NewDecoder(bytes.NewReader(raw))
	d.UseNumber()
	if err := d.Decode(out); err != nil {
		return err
	}
	if d.Decode(new(any)) != io.EOF {
		return errors.New("extra JSON value")
	}
	return nil
}

type S5A9Provider struct {
	config S5A9Config
	client *http.Client
}

func NewS5A9Provider(ctx context.Context, c S5A9Config) (*S5A9Provider, error) {
	if err := c.Validate(); err != nil {
		return nil, err
	}
	c.Token = c.resolvedToken()
	c.URL = strings.TrimRight(c.URL, "/")
	tr := http.DefaultTransport.(*http.Transport).Clone()
	tr.Proxy = nil
	tr.TLSClientConfig = &tls.Config{MinVersion: tls.VersionTLS12}
	tr.MaxIdleConnsPerHost = 16
	tr.IdleConnTimeout = 20 * time.Second
	p := &S5A9Provider{c, &http.Client{Transport: tr, Timeout: 25 * time.Second, CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}}
	if _, err := p.meta(ctx); err != nil {
		tr.CloseIdleConnections()
		return nil, err
	}
	return p, nil
}

func (p *S5A9Provider) Close() { p.client.CloseIdleConnections() }

// No automatic retries: the caller owns one stable key and exact request body
// for a transmission, and must explicitly confirm a new operation after an
// uncertain outcome. Never expose transport errors containing URLs or secrets.
func (p *S5A9Provider) call(ctx context.Context, method, path string, body any, key string) (any, http.Header, error) {
	var raw []byte
	var err error
	if body != nil {
		raw, err = json.Marshal(body)
		if err != nil {
			return nil, nil, s5Bad("请求无法编码")
		}
	}
	if len(raw) > 128<<10 {
		return nil, nil, &s5Error{413, "body_too_large", "请求内容过大"}
	}
	if !strings.HasPrefix(path, "/api/") || strings.ContainsAny(path, "\r\n#") {
		return nil, nil, s5Bad("接口路径无效")
	}
	r, err := http.NewRequestWithContext(ctx, method, p.config.URL+path, bytes.NewReader(raw))
	if err != nil {
		return nil, nil, s5Bad("接口路径无效")
	}
	r.Header.Set("X-GM-Token", p.config.Token)
	r.Header.Set("X-GM-Request", "1")
	if method != http.MethodGet {
		r.Header.Set("Content-Type", "application/json")
		r.Header.Set("Idempotency-Key", key)
	}
	res, err := p.client.Do(r)
	if err != nil {
		if method != http.MethodGet {
			return nil, nil, &s5Error{500, "idempotency_outcome_unknown", "操作结果尚未确认，请核对邮件、资产或审计后再决定新操作"}
		}
		return nil, nil, &s5Error{503, "s5a9_unavailable", "游戏管理服务暂不可用"}
	}
	defer res.Body.Close()
	raw, err = io.ReadAll(io.LimitReader(res.Body, (1<<20)+1))
	if err != nil || len(raw) > 1<<20 {
		if method != http.MethodGet {
			return nil, res.Header, &s5Error{500, "idempotency_outcome_unknown", "回执未完整取得，请先核对操作结果"}
		}
		return nil, res.Header, &s5Error{502, "s5a9_response", "游戏管理响应不完整"}
	}
	var value any
	if s5Decode(raw, &value) != nil {
		if method != http.MethodGet {
			return nil, res.Header, &s5Error{500, "idempotency_outcome_unknown", "回执格式无效，请先核对操作结果"}
		}
		return nil, res.Header, &s5Error{502, "s5a9_response", "游戏管理响应格式无效"}
	}
	m := s5Map(value)
	if res.StatusCode < 200 || res.StatusCode >= 300 || m["ok"] == false {
		code := s5String(m["code"])
		if code == "" {
			code = "s5a9_rejected"
		}
		message := s5String(m["error"])
		if message == "" || len(message) > 2000 || strings.Contains(message, p.config.Token) {
			message = "游戏管理服务拒绝了本次请求"
		}
		status := res.StatusCode
		if status < 400 || status > 599 {
			status = 502
		}
		return nil, res.Header, &s5Error{status, code, message}
	}
	if data, ok := m["data"]; ok {
		value = data
	}
	return value, res.Header, nil
}

func (p *S5A9Provider) meta(ctx context.Context) (s5Object, error) {
	v, _, err := p.call(ctx, "GET", "/api/admin/v1/meta", nil, "")
	if err != nil {
		return nil, err
	}
	m := s5Map(v)
	if m["contractVersion"] != "s5a9-admin-v1" || m["gameLine"] != "s5a9" || s5Int(m["maxLevel"]) != 95 || m["pvfChecksum"] != p.config.PVFSHA256 {
		return nil, &s5Error{503, "s5a9_generation_mismatch", "管理契约或 PVF 代次已变化，请同步两端配置"}
	}
	return m, nil
}

func (p *S5A9Provider) sign(value any) string {
	raw, _ := json.Marshal(value)
	m := hmac.New(sha256.New, []byte(p.config.ServiceToken))
	m.Write(raw)
	return base64.RawURLEncoding.EncodeToString(raw) + "." + base64.RawURLEncoding.EncodeToString(m.Sum(nil))
}
func (p *S5A9Provider) verify(token string, out any) bool {
	parts := strings.Split(token, ".")
	if len(parts) != 2 || len(token) > 16384 {
		return false
	}
	raw, e := base64.RawURLEncoding.DecodeString(parts[0])
	if e != nil {
		return false
	}
	sig, e := base64.RawURLEncoding.DecodeString(parts[1])
	if e != nil {
		return false
	}
	m := hmac.New(sha256.New, []byte(p.config.ServiceToken))
	m.Write(raw)
	return hmac.Equal(sig, m.Sum(nil)) && s5Decode(raw, out) == nil
}

func (p *S5A9Provider) Handler() http.Handler {
	return diagnostics.Wrap("s5a9-provider", nil, servicehttp.Protect(p.config.ServiceToken, p.config.PVFSHA256, gatewayGzipMiddleware(http.HandlerFunc(p.serve))))
}
func (p *S5A9Provider) serve(w http.ResponseWriter, r *http.Request) {
	ctx, cancel := context.WithTimeout(r.Context(), 30*time.Second)
	defer cancel()
	r = r.WithContext(ctx)
	w.Header().Set("X-Content-Type-Options", "nosniff")
	meta, err := p.meta(r.Context())
	var data any
	var page *v1Page
	if err == nil {
		switch r.Method {
		case http.MethodGet:
			data, page, err = p.read(r, meta)
		case http.MethodPost:
			data, err = p.write(w, r, meta)
		default:
			err = &s5Error{405, "method_not_allowed", "此接口不支持该请求方法"}
		}
	}
	if err != nil {
		var e *s5Error
		if !errors.As(err, &e) {
			e = &s5Error{502, "s5a9_response", "游戏管理响应格式无效"}
		}
		v1Fail(w, r, e.status, e.code, e.message, false)
		return
	}
	v1Reply(w, r, 200, v1Envelope{Data: data, Page: page})
}
