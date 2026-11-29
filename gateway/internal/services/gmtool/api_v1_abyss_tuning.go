package gmtool

import (
	"net/http"

	"dnf90.local/gateway/internal/modules/dnf/adminapi"
)

// v1AbyssTuning 读写深渊爆率调参：GET 返回当前值，POST 提交改动。
// 文件由游戏侧的 abyss_tuning 动作原子写入并在消费点热读，这里只做转发。
func (s *Server) v1AbyssTuning(w http.ResponseWriter, r *http.Request) {
	if s.deps.Runtime == nil {
		v1Fail(w, r, 503, "runtime_unavailable", "游戏运行接口未配置，无法调整深渊设置", false)
		return
	}
	request := adminapi.Request{Version: adminapi.Version, Action: "abyss_tuning"}
	if r.Method == http.MethodPost {
		var in struct {
			Scale  *int    `json:"scale"`
			Rarity *string `json:"rarity"`
			Window *string `json:"window"`
		}
		if !v1Decode(w, r, &in) {
			return
		}
		if in.Scale == nil && in.Rarity == nil && in.Window == nil {
			v1Fail(w, r, 400, "invalid_abyss_tuning", "请至少修改一项：爆率倍率 / 稀有度档位 / 史诗窗口", false)
			return
		}
		request.AbyssTuning = &adminapi.AbyssTuning{Scale: in.Scale, Rarity: in.Rarity, Window: in.Window}
	}
	response, err := s.deps.Runtime.Call(r.Context(), request)
	if err != nil {
		s.v1Unavailable(w, r, err)
		return
	}
	if !response.OK || response.AbyssTuning == nil {
		code := response.ErrorCode
		if code == "" {
			code = "abyss_tuning_failed"
		}
		message := response.Error
		if message == "" {
			message = "深渊设置未保存"
		}
		v1Fail(w, r, 400, code, message, false)
		return
	}
	v1Reply(w, r, 200, v1Envelope{Data: response.AbyssTuning})
}
