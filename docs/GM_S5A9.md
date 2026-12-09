# S5A9 GM backend / 95 级管理后端

PlayerGateway can use the S5A9 private JSON management contract while GMService continues to own browser sessions and static console hosting. The default backend is S5A3. No S5A9 database connection, local PVF archive or Go PVF index is required.

`management.backend` 可省略或为 `s5a3`，继续使用原部署。设为 `s5a9` 时，管理链为浏览器 → GMService → PlayerGateway → 游戏管理 API；玩家监听与凭据保持独立。

## 配置

在 PlayerGateway 原配置中设置以下 management 片段；保留现有 TLS 证书和玩家端设置。占位值由部署者替换，所有令牌保存在受保护配置或服务环境中。

```json
{
  "management": {
    "backend": "s5a9",
    "listen": "127.0.0.1:48080",
    "s5a9AdminUrl": "http://127.0.0.1:48082",
    "serviceToken": "<independent-service-token-at-least-32-characters>",
    "pvfSha256": "<64-lowercase-hex-from-admin-meta>"
  }
}
```

游戏管理令牌使用 `PURPLEMAGIC_S5A9_ADMIN_TOKEN` 环境变量，或 management 内的 `s5a9AdminToken`；环境变量优先。它与 GMService 的 `gateway.token` / PlayerGateway 的 `serviceToken` 分别配置，均至少 32 字符。非回环的上游必须使用 HTTPS；HTTP 仅用于回环端口或隧道。禁止重定向和环境代理，令牌不进入浏览器。

GMService 选择远端词典模式：

```json
{
  "catalogMode": "remote",
  "listen": "127.0.0.1:48081",
  "publicOrigin": "https://gm.example.invalid",
  "loginKeySha256": "<sha256-of-browser-login-key>",
  "sessionStorePath": "runtime/gm-sessions.json",
  "webRoot": "gm-console/dist",
  "gateway": {
    "url": "https://gateway.example.invalid",
    "token": "<same-service-token-as-playergateway>",
    "pvfSha256": "<same-64-lowercase-hex>"
  }
}
```

remote 模式必须配置 `sessionStorePath`，用于默认的 30 天登录记忆。`gateway.caFile` / `serverName` 可沿用服务间 TLS 配置。浏览器入口仍通过配置的 HTTPS origin 反代。remote 模式不启动 catalog listener、物品索引、邮件后台队列或福利扫描；`scanEnabled=true` 会被拒绝。S5A9 模式的 `--init-management-schema` 明确拒绝执行。

游戏契约需要 `contractVersion=s5a9-admin-v1`、`gameLine=s5a9`、`maxLevel=95`，并支持单目标 bans/mutate、expectedCharacterId 发放和全局 quests。两服务固定相同的完整 PVF 摘要，启动及上游请求核对 meta；资源换代时同步更新两端配置并重启。词典缓存按此代次隔离，保留手动刷新及浏览器持久缓存。

## 本期操作范围

| 控制台入口 | 行为 |
| --- | --- |
| 仪表盘 | 账号、角色、在线数量及滚动 24 小时指标；禁用账号与运行态封禁规则分别展示 |
| 账号与角色 | 搜索、分页、角色详情、账号角色展开、在线快照；字符串账号名原样保留，在线筛选暂不开放 |
| 邮件 | 远端物品搜索，当前所选单角色发放；物品邮件、金币邮件或直接入包 |
| 任务 | 无角色依赖的全局任务词典；本期不编辑角色任务状态 |
| GM | 账号改密、断开连接、小退到选角、单目标账号/IP/网段封禁与解封、最近操作审计 |
| 游戏公告与广播 | 系统公告、弹窗、聊天与 GM 喇叭广播 |

发放预览保存签名的账号、名字、角色 ID、物品参数和 PVF 代次，提交携带 `expectedCharacterId`，并核对实际回执 `characterId`。目标身份变化返回 409，需重新预览。每次确认一个角色和一个项目；物品与金币分封。物品邮件发送者和正文由游戏生成，金币邮件可填文字。没有自定义标题输入；不把不支持的字段静默丢弃。直接入包的“先小退”由操作者明确勾选，空间、堆叠、装备和金币规则由游戏检查。

新人工操作创建独立 Idempotency-Key；重试本次确认保留原键和相同请求。单目标封禁调用 mutate，省略 expectedRevision，其他目标不会被覆盖。传输未知、500 idempotency_outcome_unknown 或回执身份不符时，显示待核实结果；操作者可以核对审计和资产后结束本次确认并新建操作。服务不会自动以新键重发。上游幂等记录仅存于当前实例，完成后保留 15 分钟，不提供跨重启/实例去重；不要把重试当作永久回执。全部本次确认均在创建 15 分钟后停止重试；核对结果后可立即结束确认并新建操作。发放签名同样有 15 分钟有效期。

未完成的确认保存在当前标签页会话中，改密请求仅留在内存；退出登录会清除本地待确认记录。高级背包编辑、成长/契约/额度、自动福利、活动及本地 PVF 设置本期关闭。S5A3 的原有页面、批量邮件和永久回执流程保持原样。登录响应与 capabilities 都可携带可选 gameLine/maxLevel，旧服务回退 s5a3/90。

## HTTP 与验证入口

现有 `/api/v1/capabilities`、`dashboard`、`presence`、`accounts`、`characters`、`items`、`quests` 使用统一信封。新增 MVP 路由包括 `GET /api/v1/audit`、`GET/POST /api/v1/security/bans`、`POST /api/v1/accounts/{account}/password|disconnect|kick`、`POST /api/v1/grants/preview`、`POST /api/v1/grants`、`POST /api/v1/notice|broadcast`。预览无副作用；写请求受浏览器会话、Origin、CSRF 和私有服务身份保护。上游写入带 X-GM-Token、X-GM-Request: 1 和 Idempotency-Key。

`gateway/internal/services/gmtool/s5a9_test.go` 提供合成 HTTP 测试；`s5a9_browser_test.go` 提供可选的完整浏览器链路 fixture。后者设置 `PURPLEMAGIC_S5A9_BROWSER_FIXTURE` 为仓库外结果文件路径、`PURPLEMAGIC_CONSOLE_DIST` 为构建后的静态目录，再执行 `go test -buildvcs=false -timeout 25m -run TestS5A9BrowserFixture -v ./internal/services/gmtool`。结果文件给出本次回环地址与合成登录口令，创建同名 `.stop` 文件关闭 fixture；20 分钟自动退出。fixture 不使用数据库、PVF 或真实账号。合成验证与真实游戏/PVF 验收分别记录。
