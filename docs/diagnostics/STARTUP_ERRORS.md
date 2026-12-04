# 启动失败与便携包恢复

客户端目录识别保持资源结构检查、最多 64 个直接子目录扫描及拒绝链接的边界。在更新或登录前验证实际写入/删除权限，并阻止只读 DNF.exe / Script.pvf。Windows 目录的 ReadOnly 属性也用于资源管理器配置，因此以实际临时文件写入结果判断目录权限；探针文件关闭即删除。

`Temp/Rar$*`、`Temp/7z*`、`Temp/Temp1_*` 属于压缩软件临时解压位置，提示完整解压并阻止启动。路径超过 180 字符、包含中文/特殊符号或位于 OneDrive 时显示迁移建议；这些风险提示不改变原有有效目录选择。

| 错误 | 提示重点 |
| --- | --- |
| DNF.exe / Script.pvf 为 0 字节 | 下载未完成或损坏，重新检查更新并核对隔离记录 |
| Win32 225 / 226 | 安全软件阻止 / 移除，查看保护历史并核对官方来源 |
| Win32 5 / 740 / 193 | 访问权限 / 管理员权限要求 / 程序格式或系统架构不兼容 |
| 0xC0000135 / 0xC000007B | 缺少 DLL / 程序或 DLL 位数不匹配 |
| 0xC0000005 / 0xC0000142 | 内存访问违规 / DLL 初始化失败 |
| Portable Win32 112 / 32 / 33 | 磁盘空间不足 / 文件持续占用 |

便携解包仍由 prepare 锁和 install 锁协调。发布完整 stage 的 Directory.Move 仅针对 Win32 32/33，在首次失败后按 100/200/400/800/1600 ms 最多重试五次；永久权限、磁盘满等错误立即返回。损坏或缺失 `.portable.json` 停止复用，保留用户配置、现有 app 和中断 stage，不重建未知元数据。

Portable 错误写入 `%LOCALAPPDATA%\DNF90Launcher\portable-last-error.log`，仅保存时间、异常类型、数值错误码和固定中文建议。原始异常消息、命令行、路径及凭据不进入该文件。记录失败不覆盖原错误。Bootstrap 标题统一为 PurpleMagic，区分 Win32 启动失败和恢复子进程非零退出码。

回归入口为 launcher/EngineTests（真实目录 ACL、只读文件、临时路径及中文映射）、launcher/PortableTests（真实 Windows 目录锁、重试上限、坏元数据保留及日志隐私）。C++ Bootstrap 使用 CMake / MSVC 构建。
