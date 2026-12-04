# OpenList 云下载与旧登录器升级桥

登录器 1.2.0 起发送 `X-DNF90-Cloud-Transport: tianyi-v2`。网关根据已登记的 SHA256 与长度返回短期 HTTPS 307；客户端下载完成后继续验证长度、SHA256、签名以及解压后的摘要。OpenList 独立维护云盘会话，网关只经回环地址访问其 API，远程部署使用受限隧道。

## 受签云域名

内置天翼域为 `cloudcube.wuxi.cn` 和 `*.mini189.cn`。客户端还保留已有百度域。额外域名需要同时存在于网关解析配置和 RSA-PSS 签名的 `profile.AllowedCloudDownloadHosts`；客户端取本地根配置与最新受签配置的并集。Check、自动更新和资源更新在下载前刷新、验签 metadata，APP 与资源下载器均使用这份并集。旧客户端忽略新增 JSON 字段，仍验证原始 payload 的签名。

每份列表最多 32 项，规范化为小写、去重、排序。仅允许 ASCII/Punycode DNS 精确主机或 `*.example.com`；通配符匹配一级及多级子域，不匹配基域。拒绝空项、空白、IP、数字顶级域、尾点、本地及保留后缀、裸顶级域通配和常见公共后缀通配（如 `*.com.cn`、`*.co.uk`）。直链必须为 HTTPS 默认端口或 443，无 userinfo、fragment。客户端还拒绝跳回账号网关自身主机，即使该主机误入受签列表。

非百度提供方的下载请求使用 `User-Agent: PurpleMagic`；百度域使用 `pan.baidu.com`。管理凭据、账号凭据与协商头不会跟随跳转。`cloud-only` 客户端在原网关返回 200/206 时，于打开响应流前拒收。

Hub 配置示例（私有双通道部署须配置两份相同的域名与桥参数）：

```json
{
  "openlist_delivery": {
    "endpoint": "http://127.0.0.1:29449",
    "token_file": "/private/openlist/api-token",
    "artifacts_file": "/private/openlist/artifacts.json",
    "allowed_download_hosts": ["*.future.example.com"]
  },
  "legacy_bundle_bridge": {
    "enabled": true,
    "max_concurrent": 3,
    "rate_bytes_per_sec": 196608,
    "max_waiters": 16,
    "wait_timeout_seconds": 12,
    "retry_after_seconds": 5
  }
}
```

映射为 `{"<64位SHA256>":{"path":"/mount/project/<64位SHA256>.zip","size":123}}`；资源可用 `.blob`。对象须先上传并完整回读校验，映射在启动时加载，新增时保留旧条目。OpenList 凭据、私有映射与下载链接不进入源码或日志。

## Day-2 增加域名

1. 先核实新下载域名，再将完整批准列表写入 Hub 的 `openlist_delivery.allowed_download_hosts`，重启网关。
2. 从 primary 私有管理监听读取 `GET /admin/api/state` 的 `cloudHostsRevision`。
3. 使用现有 Admin Bearer Token，或管理员 Session + CSRF，调用 `PUT /admin/api/cloud-hosts`。`If-Match` 必须是带双引号的当前 revision；正文为 `{"allowedCloudDownloadHosts":["*.future.example.com"]}`，表示替换完整列表。
4. 回读签名 bootstrap，确认列表和递增的 sequence。私有双 Hub 通过 `syncSharedGame` 同步至 protected；protected 不接受直接签发。客户端下一次刷新 metadata 后生效。

缺少 If-Match 返回 428，过期/重复值返回 409，非法输入返回 400。持久化失败恢复原内存状态；相同列表不递增序列。发布后续 APP 保留现有受签列表，当前为空时才继承 profile 初始配置。动态域尚未签发时，v2 返回 503，避免提前给客户端发出无法接受的跳转。

增加域名属于 APP 发行前的独立操作。发行计划必须与双通道当前受签列表相同；普通 APP 回滚不撤销此前的域名签发。

## 协商与限流桥

天翼能力头必须恰有一个值；缺失、未知、重复或逗号列表均不协商。启用 OpenList 后不以百度或本地字节掩盖其故障。

| 请求 | 协商与目标 | 结果 |
|---|---|---|
| 当前 APP、已发布资源 | v2 + 内置或已签发动态域 | 307，零文件字节 |
| 当前 APP、已发布资源 | v1 + cloudcube.wuxi.cn | 307，零文件字节 |
| 当前 APP | v1 + 已批准非 cloudcube 域，桥启用 | 限流 200/206，支持 Range |
| 当前 APP | 上一条件但槽位满且队列满/超时 | 503，Retry-After: 5 |
| 资源 `/blobs/` | v1 + 非 cloudcube 域 | 503，Retry-After: 3 |
| 当前 APP、资源 | 无头、未知、多头、解析失败 | 503，Retry-After: 3 |
| 未发布、未冻结的 APP | 任意 | 404 |
| 私有仓已验签冻结 APP | 可协商的合法云域 | 307；从不进入桥或本地回源 |
| 已知 APP、资源的 HEAD | 任意 | 长度、ETag，零响应体 |

桥只用于精确 v1 的当前 APP，且必须先成功解析出合法但旧客户端不支持的云域。桥缺省关闭。`/blobs/` 永不进入桥。私有双 Hub 强制共用 primary 的同一并发计数、FIFO 队列和令牌桶，冲突的 protected 配置会阻止启动。

配置上限为 3 并发、196608 B/s（192 KiB/s，约 1.57 Mbps）、16 等待者、12 秒等待；Retry-After 固定为 5。实现的突发额度和单次写入均为 16 KiB，不暴露 ReaderFrom/Unwrap，文件服务和 ArtifactStore 流量都经过限速器。排队、限速等待支持取消。共享速率为 3 Mbps 链路留出常态余量，瞬时最多多发送一个突发额度。

响应使用 `Cache-Control: private, no-store`，Vary 覆盖天翼、百度协商及刷新头。日志仅记录 `legacy-bundle-bridge action=serve|busy`。监测旧版桥使用量归零后，将双 Hub 的 `enabled` 改为 false 并重启即可退场。

## 私有候选探针与验收

`GET /admin/api/state` 同时提供 `cloudDeliveryV2: true` 运行时能力标志，供发行器判断候选探针与 v2 交付支持；该标志不属于受签 APP 身份。

B2 通过 primary 私有管理监听的 `POST /admin/api/cloud-probe` 检查尚未发布的候选 APP。它复用现有鉴权和 Session CSRF，输入为 `{"sha256":"<64位摘要>","size":123}`，size 限制为 1..300 MiB。仅已登记且长度相符、满足 v2 域名规则的对象返回零字节 307；其余返回 400/503。探针不修改发布状态，不开放公开未发布 bundle，也不将管理凭据传至 OpenList 或下载提供方。调用方禁止携带 Admin Token 跟随 Location。

链接缓存、并发合并与失败冷却继续由 resolver 管理；客户端重试携带 `X-DNF90-Refresh-Link: 1`。上线验收需分别验证旧下载器经桥取得 APP、新下载器的 307/提供方 Range 206、APP 和全部资源的完整下载摘要，以及第二次资源规划为零。本地回归通过不代表线上下载或玩家实机验收完成。
