# Launcher Doctor

主界面右上角「遇到问题？点我错误诊断」、报错旁「一键诊断原因 →」、设置中的「错误诊断与日志中心」以及使用帮助旁的快捷链接均打开体检中心。失败入口传入受限的阶段和错误码，对应项目在同级严重度内优先展示。

体检检查路径、核心文件大小与历史校验、杀软记录、防火墙、32 位运行库、进程与磁盘、配置、HTTPS 与时钟、频道 TCP、网卡与代理、UDP 和最近失败。红、黄、灰卡先显示，绿卡默认折叠。快速检查不读取整个 PVF；「深度校验并修复」复用签名更新流程。

每次扫描最多一项同类系统工作。安全软件与防火墙的等待预算为 1.5 秒，其他检查不超过 1.95 秒；超时、拒访和不可用显示跳过。同步 Windows 查询通过固定脚本、JSON 标准输入和可结束的子进程运行，不接收脚本文本。重复扫描不会累积同一项未结束的系统任务。

PowerShell 子进程只保留系统模块搜索目录，脚本先关闭模块自动加载，再从系统绝对路径导入所需模块及依赖，调用时限定模块名。读取、提权修复与撤销共用这一执行边界。

## 修复操作

- 防火墙修复通过 Windows UAC 请求授权。辅助进程双向校验管道对端、同用户、同会话、同可执行路径及父进程创建时间，接收有效期不超过 60 秒的一次性计划。执行时重新验签 bootstrap，并持有拒绝写入与删除的 DNF.exe 句柄校验真实路径及完整摘要。
- 每条放行规则有独立 ID、归属标签和完整策略指纹。原始回执保存在受管理员 ACL 保护的目录；非自建 Block 或 GPO 阻止自动修复。撤销前逐项比较策略，Allow 改成 Block、远端范围、端口、接口或其他字段变化均停止删除。部分创建中断可以根据已持久化的四条创建意图补全。
- 关闭进程先列出精确 PID 与创建时间。确认后发送 WM_CLOSE 并等待五秒；仍未退出时另发一次性强制确认。执行点校验进程对象、用户、会话、路径和更新锁。短暂无响应不会触发自动结束。
- 清理先取得客户端 update.lock、当前安装的 install 锁和适用的精确 payload prepare 锁，然后调用既有恢复流程。损坏的便携元数据保持原样，较新的 app 不会由种子覆盖。孤儿 stage 经有界、无链接遍历及独占引用检查后重命名隔离；保留其文件用于人工回退。Windows 重命名通过已打开的根目录句柄完成，支持长路径。
- DNF.cfg 重置保留原始备份；客户端修复复用 PlanContent / InstallContent 的签名与摘要校验。

安全中心跳转只有固定 `windowsdefender://threat`。Explorer 定位仅接受本次由原生另存为选择的、已存在且规范化的诊断 ZIP 或所在目录，拒绝重解析点和任意命令。系统代理、杀软配置、路由和第三方程序均由玩家或管理员自行处理。

## 报告与日志

导出沿用 schema 6 ZIP，增加可选 `doctor-report.json`，上限 128 KiB，最多十二张卡片和十二条修复回执。摘要使用北京时间并脱敏；一次性确认 ID、UDP grant 和 MAC key 不进入诊断包。已有日志保留其完整度与游戏证据；仅体检的包明确标记 `game_session_not_collected`，不生成游戏退出或完整会话证据。

高级排查保留轻量后台日志及最近五次启动日志。后续启动的深度抓栈默认关闭，明确同意后才保存该选项；已运行游戏沿用会话权限按钮。

UDP 严格使用 PMU1 32 字节请求与响应、三包间隔 500 毫秒、请求 8 字节和响应 16 字节 HMAC、已发序号与 nonce、防重放和源端点验证。目标只取批准 profile 的 GameHost。HTTP-only 结果不会声称已经比对局内 TCP；404 / 501 / 429 / 503 和未启用均显示跳过。

## 本地验证入口

```powershell
python scripts/verify_component.py launcher --dotnet <dotnet8>
<dotnet8> build launcher/EngineTests -c Release -p:AntiCheat=true
launcher/EngineTests/bin-anticheat/Release/net8.0/Launcher.EngineTests.exe
python scripts/verify_component.py flutter --flutter <flutter.bat>
python scripts/test_diagnostics_analysis.py
python scripts/test_doctor_host.py --exe <NativeAOT-Host> --profile <loopback-profile.json> --output <new-output-directory>
```

Doctor 的 110 条聚焦断言也可由 EngineTests 的 `--doctor-check <new-directory>` 正常入口执行。它们覆盖十二项检查、单飞超时、持锁文件身份、链接替换拒绝、UAC 取消、策略漂移拒绝、锁占用、缓存保留与长路径隔离、真实 Windows 进程身份门禁、双向 UDP 向量与回环、报告脱敏，以及临时假模块的正向对照和正式入口隔离。模块回归执行真实系统只读查询并核对命令来源；策略修改使用防火墙替身，不写本机防火墙。交审另附标准版、AC、Flutter、Windows Release、NativeAOT 和实际 RPC 的日志及产物摘要。真实 UAC 同意/取消、真实防火墙增删和游戏服探针联调属于实机验收。
