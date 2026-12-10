<div align="center">

<img src="gm-console/public/brand/witch.png" alt="PurpleMagic witch" width="144" height="144">

# PurpleMagic

![React](https://img.shields.io/badge/GM-React%20%2B%20TypeScript-61DAFB?style=flat-square)
![Flutter](https://img.shields.io/badge/Launcher-Flutter-02569B?style=flat-square)
![Go](https://img.shields.io/badge/Services-Go-00ADD8?style=flat-square)
![.NET 8](https://img.shields.io/badge/Engine-.NET%208-512BD4?style=flat-square)
![MariaDB](https://img.shields.io/badge/Storage-MariaDB-003545?style=flat-square)
[![License: GPL v3](https://img.shields.io/badge/License-GPL%20v3-A855F7?style=flat-square)](LICENSE)
[![Stars](https://img.shields.io/github/stars/Cec1c/PurpleMagic?style=flat-square)](https://github.com/Cec1c/PurpleMagic/stargazers)

**面向 DNF90 的 Windows 玩家登录器、更新网关与 GM 管理工具链。**

统一维护源码，分别构建组件；从玩家登录、资源更新到背包、邮件与福利管理。

[English](README.md) ｜ [大肥鱼使用指南](docs/BIG_FISH_GUIDE.zh-CN.md) ｜ [部署](docs/DEPLOYMENT.zh-CN.md) ｜ [生成登录器](docs/LAUNCHER_INPUTS.md) ｜ [福利规则](#福利规则一次配置持续发放) ｜ [网络与接口](docs/architecture/NETWORK_AND_CONTRACTS_20261019.md) ｜ [功能台账](docs/FEATURE_LEDGER.md) ｜ [开发文档](#开发文档)

</div>

可选的 [S5A9 GM 后端](docs/GM_S5A9.md) 通过 PlayerGateway 对接游戏私有 JSON 管理接口，提供 Lv95 元数据、远端物品/任务词典与 GM 基础操作；默认 S5A3 后端保持原有行为。

> [!TIP]
> **第一次使用？从《[大肥鱼也能看懂的使用指南](docs/BIG_FISH_GUIDE.zh-CN.md)》开始。** 单机、局域网和公网联机共用一套服务，至少准备一套 Docker 环境。指南从地址和证书讲起，带你完成启动、Token 登录、生成登录器、发道具与配置自动福利。

GM 查询先展示基础数据，再有限并发补齐；切页取消读取，超时与部分失败可重试。仪表盘提供 PVF 物品库快捷入口，任务库可选择多个角色，设置支持将批准 PVF 直接载入内存。详见 [查询与 PVF 数据模式](docs/GM_QUERY_PERFORMANCE.md)。[游戏活动管理](docs/GM_ACTIVITY_MANAGEMENT.md) 使用独立侧栏，支持搜索、状态筛选及一次确认批量启停；保存配置在游戏服务下次重启时生效，页面分别显示配置与实际状态。

登录器通过顶部页签提供开始游戏、账号注册、修改密码与可选的 QQ 绑定。GM **反作弊 → 账号与 QQ 号** 管理允许群、绑定关系，以及关闭、自愿、必须绑定三种方式。自愿绑定允许玩家主动绑定，也允许未绑定直接登录；玩家使用一次性绑定码，每个 QQ 只能绑定一个账号。连续三次账号验证失败后，服务端执行一分钟冷却。详见[安装、使用和账号接口契约](docs/QQ_ACCOUNT_BINDING.md)。

> [!NOTE]
> **仓库默认编译关闭 QQ 绑定功能**：[profile.example.json](launcher/profile.example.json) 中 `EnableQQBinding` 和 `RequireQQBinding` 均为 `false`，普通账号登录与修改密码无需 QQ 机器人。服主需要时再以 `EnableQQBinding=true` 编译；自愿绑定保持 `RequireQQBinding=false`，并在 GM 选择 **自愿绑定**。服务器配置不能开启编译时关闭的绑定功能。

## 能做什么

GM 诊断可关联跨服务请求，并记录账号查询、福利详情和发放事务的阶段耗时。详见 [日志规范与排查方法](docs/GM_DIAGNOSTICS.md)。

| 场景 | 当前能力 |
| --- | --- |
| 玩家登录 | Windows 注册、登录、客户端目录发现、频道检查与游戏启动；登录器源码版本 1.0.0 |
| 资源更新 | 配置更新源，校验签名清单和文件摘要，处理下载进度、暂停、安装与回退；登录器程序与游戏内容独立更新 |
| 仪表盘 | 账号/角色总数、在线、注册、活跃、通关与已记录疲劳、注册热力图和最新公告；公开网关内置缓存聚合，旧部署缺少的指标自动隐藏。见[接入说明](docs/GM_DASHBOARD.md) |
| 账号与角色 | 搜索、游标分页、在线筛选、完整账号角色展开，以及批量勾选和收件去重 |
| 物品管理 | 物品栏、穿戴栏、宠物栏、仓库、账号仓库、宠物、时装、徽章八区；查看实例，调整已支持属性、替换同类物品及批量删除 |
| 成长与资产 | 按根职业选择转职／觉醒阶段，并调整等级、SP/TP、金币和点券；预览后执行事务并保存永久回执 |
| 游戏任务 | 查询角色任务与定义；管理 API 支持接取、放弃、标记可交、无奖励完成及重置，当前工作台提供完成与重置操作 |
| 邮件与福利 | 物品选项显示 ID 与期限；选择账号覆盖其全部现有角色；最终名单确认一次后进入持久队列；福利创建并启用后自动发放 |
| 公告与下载 | 工作台通过 Hub 管理公告、更新源和签名游戏连接配置 |
| GM 工作台 | 兰紫毛玻璃深浅主题、悬浮导航、过渡动画、固定位置加载圈，以及居中 Token 入口和可选的 30 天会话记忆 |

[真实接口接入说明](docs/GM_CONSOLE_INTEGRATION_20261019.md)列出各页面与 Go API 的对应关系。宠物成长编辑、完整时装属性、徽章镶嵌、装备附魔和代币券仍待补齐本服写契约。[功能台账](docs/FEATURE_LEDGER.md)继续跟踪封禁治理、通关采集及公开快照等后续工作。

## 界面预览

### PurpleMagic 登录器

![PurpleMagic Windows 登录器：账号登录、公告与资源更新](docs/images/launcher.webp)

### 背包与物品工作区

游戏提供编辑租约接口时，库存确认框可勾选「强制执行」：断开该账号、等待存档、执行已确认的修改，随后恢复登录。详见[库存编辑机制](docs/GM_INVENTORY_EDIT.md)。

![兰紫 GM 工作台：八类容器、物品属性与批量选择](docs/images/inventory.webp)

截图中的账号、角色标识及本机路径已脱敏。

## 福利规则：一次配置，持续发放

福利规则是 PurpleMagic 的核心设计之一。管理员定义奖励并启用后，后台按规则自动向符合条件的角色发放；勾选“包含未来新建角色”，后来创建的角色也会进入同一套规则，无需再次整理名单或手工发邮件。

![自动福利规则：未来角色、永久领取记录与暂停恢复](docs/images/benefits.webp)

例如“冒险启程福利”给每个角色 2,000,000 金币：启用时覆盖已有角色，后续持续覆盖新角色；已经领过的角色由永久回执去重。关闭网页、重启服务、暂停后恢复，都继续使用原规则和领取记录。

- **明确受众**：首次自动启用时固定现有角色截止时间，未来角色由独立选项控制。
- **永久去重**：邮件、附件和领取回执同事务提交；重复扫描、响应丢失与重试沿用原记录。
- **后台推进**：外部调度分批调用游戏网关，页面负责配置和查看结果。
- **可暂停、可追溯**：恢复保留原规则 ID、截止时间和回执；删除邮件不重置领取资格。

当前金币快捷表单按每角色一次发放；领域 API 同时支持每账号一次。每条规则支持金币、账号点券或一种物品。独立福利页提供“补发未收到”，后台检查原规则范围并跳过已发回执。新账号创建首个角色后领取符合条件的福利，后续新角色继续按规则的账号/角色次数去重。后台每三小时校验遗漏，启用规则立即安排扫描；发放详情自动连续查询，默认只显示未发放对象，成功记录折叠收起。PVF 更新后，物品定义与发放参数完全一致的规则自动续接，保留原领取记录。当前没有每日重置/周期领取。完整机制、适用场景及代码入口见[福利规则说明](docs/BENEFIT_RULES.md)和[发放详情与定时校验](docs/GM_BENEFIT_DELIVERY.md)。

## 服务分工

外部 GMService 承担管理会话、PVF 定义与检索、持久邮件队列和福利调度；游戏侧 PlayerGateway 承担数据库事务、游戏准入检查和永久回执。公开玩家流量与私有管理流量使用独立监听和凭据。

| 组件 | 目录 | 交付形式 |
| --- | --- | --- |
| 玩家登录器 | `launcher/` | Flutter Windows 界面、C# 引擎、便携安装包和自更新组件 |
| 游戏接口网关与 Hub | `gateway/` | `PlayerGateway`：玩家 API、签名发布与私有管理事务 |
| 外部 GM 与 PVF | `gateway/` | `GMService`、离线 `GMIndex`；完整 PVF 索引放在游戏服务外部 |
| GM Console | `gm-console/` | React/TypeScript 静态网页，由 `/console/` 提供 |
| 离线工具与迁移来源 | `gm/` | 原 GM 工具、PVF 工具及兼容契约 |

[网络与接口方案](docs/architecture/NETWORK_AND_CONTRACTS_20261019.md)分别说明游戏 TCP、账号 HTTPS、管理隧道和下载源，并区分现有接口与调度核心、发布器、登录器构建 Worker 的下一版规划。下载仓库后，可在浏览器打开[离线阅读页](docs/architecture/overview-20261019.html)、[网络拓扑图](docs/architecture/network-20261019.html)和[模块分工图](docs/architecture/modules-20261019.html)。

### 读取、修改与恢复

账号、背包、邮箱和任务按页面、容器、游标读取。PVF 以完整 SHA256 标识代次，文件改变后重建并校验索引；游戏网关按需向外部服务请求有界定义。

管理写入使用版本校验、幂等键和永久回执。角色专属修改检查目标角色离线状态，共享资产继续采用账号保护。邮件确认后关闭网页仍继续发放，服务重启后恢复；福利在重试与索引换代时保留已有投递记录。

## 部署与网关接入

仓库提供 [Linux Docker Compose 部署包](deploy/selfhost/compose.yaml)、多阶段镜像和私有配置准备工具。准备已有游戏服务/MariaDB、批准 PVF、玩家 profile 与证书后，从配置模板生成服务文件、构建六类索引、初始化管理附加表，再启动 PlayerGateway、GMService 和 HTTPS 入口。

```text
python3 deploy/selfhost/prepare.py --settings runtime/selfhost-settings.json --output runtime/selfhost
docker compose --env-file runtime/selfhost/compose.env -f deploy/selfhost/compose.yaml build
```

[完整部署步骤](docs/DEPLOYMENT.zh-CN.md)包含输入清单、索引/建表/启动命令、端口、验收与持久数据；[网关接入办法](docs/GATEWAY_INTEGRATION.md)说明游戏账号 API、代理凭据、私有运行态协议、存档映射和双向 SSH 隧道。

> [!IMPORTANT]
> 当前适配器对应 DNF90/ServerS5A3 的游戏登录协议与 MySQL 存档结构。接入其他服务端时实现对应 API 与仓储映射。公开配置使用示例值，真实地址、数据库连接、Token 和签名私钥放在被忽略的 `runtime/` 或仓库外。

## 根据游戏服务生成登录器

已有命令行生成工具，输入服务连接配置、批准客户端、TLS 证书与 RSA 公钥即可准备 profile，再构建 Windows 登录器：

```text
python scripts/prepare_launcher_profile.py --connection runtime/launcher-input/server.json --client D:/GameClient --certificate runtime/launcher-input/player-fullchain.pem --public-key runtime/launcher-input/update-public.pem --output runtime/launcher-input/profile.json
BUILD_FLUTTER.bat --flutter D:/SDKs/flutter --dotnet dotnet --profile-dir runtime/launcher-input --output dist/PurpleMagic-1.0.0
BUILD_PORTABLE.bat --bundle dist/PurpleMagic-1.0.0.zip --output dist/PurpleMagic-1.0.0.exe --dotnet dotnet
```

配置工具计算 EXE/PVF 和证书摘要，保留指定频道契约。玩家账号 `ApiUrl`、游戏直连 `GameHost:BootstrapPort` 和更新下载源分别配置。Windows 名称为 PurpleMagic，客户端目录使用系统文件夹选择器。

[生成与发布说明](docs/LAUNCHER_INPUTS.md)解释每个字段、首次签名密钥、构建环境、美术输入、频道探测和 Hub 发布。网页式生成器/Windows 构建队列属于后续计划。

## 快速预览

使用 Node.js 24 和 npm：

```text
cd gm-console
npm ci
npm run dev
```

打开 [http://127.0.0.1:8778/?demo=1](http://127.0.0.1:8778/?demo=1)，查看使用示例数据的独立视觉预览。生产构建使用真实 API 适配器。本地一次性数据库联调见 [GM Console 接入说明](docs/GM_CONSOLE_INTEGRATION_20261019.md)，服务配置见[外部 GM 运行说明](docs/GM_EXTERNAL_SERVICES.md)。

> [!NOTE]
> `gm-console/` 是当前前端与唯一设计基准。第一版 `gm-web/` 已封存为 `FROZEN_DO_NOT_REFERENCE`，正式打包使用 `gm-console/dist/`。

## 构建与检查

工具链：Node.js 24、Go 1.26.5、Python 3、.NET 8、Flutter Windows；登录器发行构建使用 Visual Studio C++ 与 NativeAOT。

安装前端依赖后，从仓库根目录运行：

```text
npm --prefix gm-console test
npm --prefix gm-console run build
python scripts/package_gm_web.py
python scripts/check_boundaries.py
python scripts/build_gateway.py linux amd64
```

网页包位于 `dist/gm-console/PurpleMagic-GM-Console.zip`。`PlayerGateway`、`GMService`、`GMIndex` 位于 `dist/gateway/linux-amd64/`；将 `linux` 换为 `windows` 可构建 Windows 版本。原 GM 工具使用 `python gm/scripts/build.py linux amd64` 构建。

```text
python scripts/verify_component.py gateway
python scripts/verify_component.py gm
python scripts/verify_component.py launcher --dotnet <dotnet8>
python scripts/verify_component.py flutter --flutter <flutter>
python gateway/scripts/test_mysql.py
python gm/scripts/test_mysql.py
```

数据库检查创建一次性 MariaDB 容器，需要 Docker。登录器使用 `BUILD_FLUTTER.bat --flutter <flutter> --dotnet <dotnet8> --profile-dir <profile-directory> --output <new-output-directory>` 构建；提供[签名 profile 与美术输入](docs/LAUNCHER_INPUTS.md)后，再以 `BUILD_PORTABLE.bat` 包装完整 ZIP。

> [!IMPORTANT]
> 运行配置、签名材料、游戏资源和玩家数据由部署环境提供。发布时核对玩家、游戏服务与 GM 的 EXE/PVF/profile 组合，并按[发行顺序](docs/REPOSITORY_BOUNDARIES.md)完成已发布文件读回。

## 开发文档

| 要了解什么 | 文档 |
| --- | --- |
| 网络、接口与后续模块 | [拓扑与契约](docs/architecture/NETWORK_AND_CONTRACTS_20261019.md) · [架构说明](docs/ARCHITECTURE.md) |
| 新版工作台与设计基准 | [真实接口接入](docs/GM_CONSOLE_INTEGRATION_20261019.md) · [兰紫设计归档](docs/design/purplemagic-orchid-20261019/README.md) |
| 功能与事务 | [功能台账](docs/FEATURE_LEDGER.md) · [基础设施](docs/FOUNDATIONS.md) |
| 管理服务 | [外部 GM/PVF](docs/GM_EXTERNAL_SERVICES.md) · [当前路由](docs/API_CATALOG.md) · [邮件与福利](docs/GM_OPERATIONS_V1.md) |
| 物品与角色数据 | [PVF 物品详情](docs/GM_ITEM_DETAILS.md) · [角色资源](docs/GM_CHARACTER_RESOURCES.md) |
| 公告与公开查询 | [登录器公告](docs/LAUNCHER_ANNOUNCEMENTS.md) · [公开快照设计](docs/PUBLIC_PLAYER_SNAPSHOTS.md) |
| 变更与源码版本 | [更新记录](changlog.md) · [来源](docs/PROVENANCE.md) · [登录器 0.2.16 导入清单](docs/launcher-0.2.16-import.json) |

## 来源与许可

PurpleMagic 项目代码采用 **GNU GPL v3（GPL-3.0-only）**，完整条款见 [LICENSE](LICENSE)。分发受 GPL 覆盖的程序及修改版时，保留许可和版权声明，并按 GPLv3 提供对应源码。

导入代码、第三方依赖与素材保留原有声明及许可范围，详见[许可说明](docs/LICENSING.md)、[源码来源](docs/PROVENANCE.md)、[GM 声明](gm/NOTICE.md)、[新版前端声明](gm-console/THIRD_PARTY_NOTICES.md)和[历史前端声明](gm-web/THIRD_PARTY_NOTICES.md)。
