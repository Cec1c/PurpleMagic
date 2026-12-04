# 登录器双轨诊断日志

当前源码使用 Doctor ZIP（外层 schema 6、记录 v4）。设置 → 诊断日志显示最近五次启动，每次启动单独导出 `PurpleMagic-Doctor-<时间>.zip`。运行中也可导出；取消原生另存为不写文件。

基础日志默认开启，闪退深度抓栈默认关闭。用户已保存的关闭选择保持关闭。旧版 consentVersion 1/2 的开启偏好仍需重新同意；版本 0 的基础日志不需要角色上下文同意，重启后保持。角色名、频道、副本等服务器上下文需要同意版本 3。单实例深度抓栈按钮另行请求 Windows UAC，只作用于选定 PID 和创建时间对应的游戏。

## 内容与预算

- `summary.txt`：北京时间 `+08:00`、会话、关键退出、完整性及损失计数；角色名供私下支持排查。
- `manifest.json` / `integrity.json`：会话与启动身份、PID/创建时间、生成序号范围、时间覆盖、完整度、排队丢弃、中段淘汰、关键事件丢失、折叠、截断及磁盘失败计数。
- `events.jsonl`：512 KiB，硬隔离为 64 KiB 启动锚定、320 KiB 中段滚窗、128 KiB 退出/崩溃/业务断线。中段预算内预留缺口行，发生丢失时生成 `trace_gap`。同类错误/相同 socket 元组在五秒内折叠，记录次数、首末时间和末序号。
- `telemetry.jsonl`：128 KiB 环形，仅 `cpu_pct/ws_mb/private_mb/vm_mb/sys_commit_pct/hung`。常态十秒，hung=1 或 vm_mb>3200 后两秒采样，健康样本恢复后最多持续十五秒。
- 可选 `crash-evidence.json`：原生异常证据，语义见 [原生证据](diagnostics/NATIVE_EVIDENCE_V4.md)。

三区互不挤占。终态区自身满额会淘汰最旧终态，明确增加 `critical_events_lost`；最新退出证据与缺口同时报告。`complete` 只表示采集期间结束且未观察到损失；磁盘失败为 `degraded_disk_error`，溢出为 `degraded_overflow`，运行中为 `incomplete_active`。排队计数含采集器范围损失，不能解释为精确每会话丢失量。

## 采集与隐私

常驻监测只用 `PROCESS_QUERY_LIMITED_INFORMATION`，读取 OS 性能与 socket 差分，不读游戏内存。静态 PE 架构/LAA 每会话记录一次。已移除 AT-5T、键鼠输入、手工进图/可见性台账及相关 IPC。可选原生抓栈通过独立观察器读取异常所需寄存器/内存，保留默认关闭和同用户管道身份检查。

上下文 HTTP 请求携带 `X-PM-Diagnostics-Capabilities: context-v2`，容忍 15/18/25 字段与最多 64 个有界扩展字段。敏感键整帧拒收为 `rejected_sensitive_key`。进入内存、落盘、导出前只允许显式声明且通过类型校验的上下文字段；未知值丢弃，只计 `unknown_field_count`。用户主目录折叠为 `%USERPROFILE%`，凭据形态字符串脱敏。异常仅保留类型、码与栈信息，不保存原消息、参数或请求正文。

## 存储与失败处理

每会话一个 GUID 命名 ZIP，按启动时间保留五份；旧 `.log` 与历史台账文件不删除、不迁移。采集、后台写盘、UI 通知分开，命令/快照/终态重试邮箱都有上限。慢盘不阻塞采集，磁盘失败按 1/5/30 秒重试；关闭最多等待工作线程与写盘线程各一秒。退出前仍写不下时，既有包保持最后一次快照，其状态仍可能为运行中；不能把未持久化的最终事件视为已保存。

导出重新校验会话、序号、分区预算、JSON 敏感键，重新构建 ZIP，以原子替换写入用户路径。磁盘持续不可写时无法保证最终落盘，分析以完整性状态和实际保留记录为准。

## 验证入口

```powershell
python scripts/verify_component.py launcher --dotnet <dotnet8.exe>
python scripts/verify_component.py flutter --flutter <flutter.bat>
python scripts/test_diagnostics_analysis.py
python scripts/test_native_diagnostics.py --dotnet <dotnet8.exe> --output <隔离目录>
python scripts/analyze_diagnostics.py <Doctor.zip>
```

分析器继续读取历史 `.log` 和 Contract v1 ZIP。实际游戏长时性能、反调试兼容、UAC 与原生另存为的人工验收单独记录；测试使用隔离进程和合成数据。
