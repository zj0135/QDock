# QDock

多架构跨平台仿真与交叉打包可视化平台。

QDock 面向“在单一架构开发机（如 x86_64 Windows / Linux）上开发多目标架构（ARM64、RISC-V、MIPS、LoongArch）软件”的场景：左侧选择目标架构与系统镜像，后端通过 Docker 拉起目标架构容器，右侧在浏览器里用 Xterm.js 直连容器终端，源码目录与产物目录分别挂载到容器的 `/workspace/src` 与 `/workspace/dist`，打包产物直接落盘宿主机。后续阶段规划了基于 QEMU 的系统级完整桌面测试（noVNC + 快照/回滚）。

> **当前进度：第一、二、三阶段（T1.1–T3.5）及第四阶段 T4.1、T4.2 已完成。**
> 第四阶段 T4.3（单服务部署）**尚未实现**，详见[当前进度与未完成项](#当前进度与未完成项)。

---

## 目录

- [核心特性（已实现）](#核心特性已实现)
- [当前进度与未完成项](#当前进度与未完成项)
- [系统架构](#系统架构)
- [技术栈](#技术栈)
- [仓库结构](#仓库结构)
- [快速开始](#快速开始)
- [配置说明](#配置说明)
- [数据目录（DATA_ROOT）](#数据目录data_root)
- [API 与 WebSocket 协议](#api-与-websocket-协议)
- [安全设计](#安全设计)
- [已知问题与实现说明](#已知问题与实现说明)

---

## 核心特性（已实现）

- **多架构模板目录**：内置 16 个镜像模板（12 个用户级交叉打包模板：amd64 / arm64 / riscv64 的 Debian、Ubuntu、Alpine；4 个系统级桌面预置模板：arm64 / riscv64 / mips64le / loong64），标注 `glibc` / `musl` 版本；支持 `aarch64`/`arm64`、`x86_64`/`amd64`、`mips64el`/`mips64le`、`loongarch64`/`loong64` 别名归一化。
- **宿主机资源监控（T4.2）**：`HostMetricsService` 零第三方依赖每 3 秒跨平台采集 CPU 使用率（Windows `GetSystemTimes` / Linux `/proc/stat` 计数器差分）与内存用量/总量（复用 `HostQuotaGuard`，Windows `GlobalMemoryStatusEx` / Linux `/proc/meminfo` + cgroup 感知，异常回退 `GC.GetGCMemoryInfo()`），通过 `IHostMetricsNotifier` 经 SignalR `HostMetricsUpdated` 广播，前端顶部状态栏实时展示 CPU、内存余量与活跃实例数。
- **用户级交叉打包容器**：按 `--platform linux/{arch}` 拉取并启动目标架构容器，挂载产物目录（`/workspace/dist`）、可选源码目录（`/workspace/src`）与按架构隔离的持久化缓存卷（`qdock-cache-{arch}` → `/workspace/.cache`，并注入 `XDG_CACHE_HOME` / `CCACHE_DIR` / `CARGO_HOME` / `PIP_CACHE_DIR` / `NPM_CONFIG_CACHE` / `GOCACHE` / `GOMODCACHE`），启用 `Init=true`（tini 接管 PID 1，优雅停止毫秒级完成），注入 CPU / 内存硬限额与统一标签（`managed-by=qdock`、`instance-id`、`mode=user-build`、`arch`）。拉取后镜像会额外打上架构隔离标签 `qdock-local/{arch}/{image}`，避免多架构模板共用上游 Tag 时互相覆盖。
- **`binfmt_misc` 自动准备**：Linux 下校验目标架构的 `qemu-user` 注册项必须为 `enabled` 且带 `F`（fix-binary）标志，缺失时加锁并自动拉起一次性特权容器 `tonistiigi/binfmt --install {arch}`（检查退出码、显式清理并带 `managed-by=qdock` 标签）；Windows Docker Desktop 依赖其内置的 binfmt 支持。
- **浏览器直连终端**：`/ws/tty/{instanceId}` Raw WebSocket 双向桥接终端：用户级实例桥接 Docker exec TTY，系统级实例通过 `SSH.NET` 连接 `127.0.0.1:{SshHostPort}` 并桥接 `ShellStream`；Binary 帧透传终端字节，Text 帧处理 `resize` / `ping` 控制指令；前端集成 Xterm.js（自适应尺寸带防抖与尺寸去重、WebLinks）。
- **VNC 字节流代理（T3.3）**：`/ws/vnc/{instanceId}` Raw WebSocket 面向系统级 `Starting`/`Running` 实例，后端以 `TcpClient` 连接 `127.0.0.1:{VncHostPort}`，使用 `ArrayPool<byte>.Shared` 双向透传 RFB 二进制帧（内置 websockify 能力，可直接对接 noVNC），复用 Origin/Token 校验、活跃会话统计与 `LastActiveAt` 节流刷新。
- **实时事件与后台守护（T2.1 / T2.3）**：SignalR Hub `/hubs/workspace` 推送 `InstanceStatusChanged`、`BuildLogReceived`、`SerialLogReceived` 与镜像拉取进度；`InstanceStateMachine` 统一状态机与乐观锁；`HostQuotaGuard` 资源配额；`StartupReconciliationService`（启动对账清理残留一次性/孤儿容器）、`IdleReaperService`（空闲回收）、`DockerEventListenerService`（die / oom / destroy 事件秒级同步）、`ReadinessProbeService`（`Starting` 实例异步就绪探测与串口日志泵）。
- **一键交叉打包与产物台账（T2.2 / T2.4）**：`POST /api/builds` 后台执行打包并实时流式输出日志，退出码为 0 后自动扫描产物并计算大小与 SHA-256，写入 `Artifacts` 台账，支持 `GET /api/builds`、`GET /api/builds/{id}/logs`、`POST /api/builds/{id}/cancel`、`GET /api/artifacts` 与 `GET /api/artifacts/{id}/download`；前端已接入 SignalR、一键打包表单、产物台账与构建日志标签页。
- **系统级 QEMU 桌面轨道（T3.1 / T3.2）**：内置 `docker/qemu-runner` 镜像定义（`linux/amd64`，含 `qemu-system-arm/mips/misc`、`qemu-utils` 与 UEFI 固件），`entrypoint.sh` 支持直接透传 `qemu-img` 等命令；`Qcow2DiskService` 通过一次性容器在容器内基于只读 `/base` 基础盘派生 QCOW2 差分盘（宿主机零 `qemu-img` 依赖）；`DockerQemuSystemProvider` 以非特权方式拉起 `qdock/qemu-runner:latest`，动态映射 `127.0.0.1:0` 到容器 `5900/22/4444`（VNC / SSH 转发 / QMP）并 `Inspect` 反查实际端口，`QmpClient` 通过 `127.0.0.1:{QmpHostPort}` 完成 QMP 握手与 `system_powerdown`（超时降级 Docker stop / kill），销毁实例时清理对应差分盘。创建系统级实例前需自行准备 `DATA_ROOT/base-images/{arch}/...qcow2` 基础盘（`/api/templates/{id}/status` 可查看期望路径）。
- **异步就绪探测与串口引导日志（T3.4）**：系统级实例创建/重启后先停留 `Starting` 并落库容器 ID、端口、差分盘路径与实际挂载产物目录，`ReadinessProbeService` 每 2 秒轮询：确认容器存活，读取 `127.0.0.1:{SshHostPort}` 的 SSH 协议 Banner（必须以 `SSH-` 开头，避免 QEMU SLIRP 仅 TCP 握手造成误判），就绪后经状态机切为 `Running` 并推送 `InstanceStatusChanged`；超过 `SystemStartupTimeoutSeconds`（默认 300 秒）标记 `Error` 并强制停止容器。启动期间为每个系统级实例维护唯一 Docker Logs 串口日志泵（`-serial stdio`），按行经 SignalR `SerialLogReceived` 推送；`DELETE /api/instances/{id}` 支持直接销毁 `Starting` 实例以取消启动。
- **QMP 在线快照、回滚与一键重置差分盘（T4.1）**：`QmpClient` 扩展 `HumanMonitorCommandAsync`（独立 120 秒超时并识别 HMP `{"return": "..."}` 文本错误）；`DockerQemuSystemProvider` 实现 `ISnapshotCapableProvider`（快照名 `[A-Za-z0-9][A-Za-z0-9._-]{0,63}` 防注入校验、VM 状态检查、UEFI `pflash` 兼容性提示）；提供 `GET/POST /api/instances/{id}/snapshots`、`POST /api/instances/{id}/snapshots/{name}/rollback` 与关机态无状态保底 `POST /api/instances/{id}/reset`（按实例串行化，不改动 `base-images/` 与 `artifacts/`，重置后清空失效快照记录）；`DesktopPane.vue` 集成创建快照、快照列表/二次确认回滚与重置差分盘工具栏控制。
- **实例生命周期**：创建（系统级停留 `Starting` 待 SSH 就绪，用户级直接进入 `Running`）、停止（优雅 / 强制，校验当前状态）、重新启动已停止容器（系统级重启后同样停留 `Starting` 并刷新动态端口）、销毁（支持取消 `Starting` 实例）；实例列表与终端工作台实时展示状态，并显示宿主机产物目录与失败原因。
- **本地安全校验**：`/api`、`/ws` 统一做 Origin 白名单校验（同源仅在 Host 为回环地址时可信，防 DNS Rebinding），`AllowedHosts` 仅允许回环主机；Session Token 始终启用（未配置时启动生成随机运行期 Token），前端与 Vite 开发代理自动携带。
- **结构化日志**：Serilog 控制台 + 文件双写，按天滚动写入 `DATA_ROOT/logs/qdock-YYYYMMDD.log`，保留最近 14 天。
- **健康检查**：`GET /api/health` 返回数据目录、日志目录与 Docker 引擎版本 / 连接状态。

## 当前进度与未完成项

以设计文档与分步任务清单为准，当前状态如下：

### 第一阶段（MVP）：用户级交叉打包与终端直连闭环

| 任务 | 状态 | 说明 |
| --- | --- | --- |
| T1.1 后端解决方案与基础设施配置 | ✅ 已完成 | 4 层项目（`net10.0`）、`QDockOptions`、跨平台 `DockerClient` 工厂、7 个数据子目录自动初始化、`/api/health` |
| T1.2 核心领域模型与 SQLite 持久化 | ✅ 已完成 | 3 个枚举 + 5 张实体表 + `EnsureCreated` + 预置种子模板（T1.2 初始 13 条，T4.2 补齐至 16 条，仅插入缺失 ID；使用 `EnsureCreated`，尚无 EF Core 迁移） |
| T1.3 运行时抽象与 `DockerUserModeProvider` | ✅ 已完成 | 镜像拉取与架构隔离标签、容器创建/停止/重启/销毁、就绪探测、REST 接口 |
| T1.4 `/ws/tty/{instanceId}` 终端直通代理 | ✅ 已完成 | 建链前置校验、分片消息处理、发送串行化、Resize 容错、优雅关闭与超时保护（T3.3 已扩展系统级 SSH 桥接） |
| T1.5 前端 MVP 工作台与 Xterm.js 联调 | ✅ 已完成 | 左右分栏、模板选择、镜像状态/拉取、配额校验、实例列表、产物目录展示、Xterm 终端 |

### 第二阶段：编排加固、一键交叉打包与后台守护（✅ 已完成）

| 任务 | 状态 | 说明 |
| --- | --- | --- |
| T2.1 状态机、配额卫士、SignalR Hub 与后台镜像拉取 | ✅ 已完成 | `InstanceStateMachine` 乐观锁状态机、`HostQuotaGuard` 配额校验、`WorkspaceHub` 实时事件、后台镜像拉取任务 |
| T2.2 一键自动化打包、产物台账与流式下载 | ✅ 已完成 | `POST/GET /api/builds`、构建日志与取消接口、`WorkspaceArtifactService` 产物扫描与 SHA-256、`GET /api/artifacts` 与流式下载 |
| T2.3 后台守护服务集群 | ✅ 已完成 | `StartupReconciliationService`、`IdleReaperService`、`DockerEventListenerService` |
| T2.4 前端 SignalR 实时闭环、打包表单、产物台账与构建日志 | ✅ 已完成 | 实例状态徽章实时刷新、一键打包表单、产物台账筛选/下载、构建日志标签页 |

### 第三阶段：系统级 QEMU 桌面测试与产物联动（✅ 已完成）

| 任务 | 状态 | 说明 |
| --- | --- | --- |
| T3.1 构建多架构专用系统级镜像（`docker/qemu-runner`） | ✅ 已完成 | `docker/qemu-runner` 已实现并可在本地构建 `qdock/qemu-runner:latest`（`linux/amd64`）；`entrypoint.sh` 支持按 `TARGET_ARCH` 组装 QEMU 命令及直接透传 `qemu-img` 等工具命令 |
| T3.2 `DockerQemuSystemProvider` 与 QCOW2 差分盘管理 | ✅ 已完成 | `Qcow2DiskService`（一次性 `purpose=disk-provisioning` 容器内派生差分盘）、`QmpClient`（`qmp_capabilities` 握手、`system_powerdown`、`query-status`）、`DockerQemuSystemProvider`（非特权 `linux/amd64` 容器、`127.0.0.1:0` 动态三端口、`Inspect` 反查端口、优雅关机降级、销毁清理差分盘）；创建系统级实例前需准备 `base-images/{arch}/...qcow2` 基础盘 |
| T3.3 `/ws/vnc/{instanceId}` 纯 C# VNC 代理与 SSH 桥接 | ✅ 已完成 | `/ws/vnc/{instanceId}` 允许 `Starting`/`Running` 系统级实例连接，双向透传 RFB 二进制帧（内置 websockify）；`/ws/tty/{instanceId}` 对系统级 `Running` 实例通过 `SSH.NET` 连接 `127.0.0.1:{SshHostPort}` 桥接 `ShellStream`（支持 `resize`/`ping`），用户级 Docker exec 路径保持不变 |
| T3.4 `ReadinessProbeService` 与串口引导日志推送 | ✅ 已完成 | 系统级实例创建/重启后停留 `Starting` 并落库容器 ID/端口/OverlayPath；`ReadinessProbeService` 每 2 秒校验容器存活并读取 `127.0.0.1:{SshHostPort}` 的 SSH Banner（`SSH-` 前缀），就绪后切 `Running`，超时（`SystemStartupTimeoutSeconds`，默认 300 秒）标记 `Error` 并强制停止容器；`Starting` 期间经 Docker Logs 流式采集串口输出并以 SignalR `SerialLogReceived` 按行推送；支持 `DELETE` 取消 `Starting` 实例 |
| T3.5 前端 `noVNC` 桌面视图与产物联动 | ✅ 已完成 | 后端新增 `CreateInstanceRequest.ArtifactJobId` 与 `Instance.ArtifactHostPath`（防穿越校验、仅系统级允许且校验任务与目录存在、只读挂载 `/artifacts`）；前端集成 `@novnc/novnc` 1.7.0（`DesktopPane.vue` 支持 `Starting` 预览/自动退避重试、串口引导日志面板、自适应缩放、全屏、`Ctrl+Alt+Del`），左侧新增系统级模式切换/基础盘状态校验与产物台账「在桌面中测试」联动 |

### 第四阶段：快照回滚、多架构扩展与生产加固（进行中）

| 任务 | 状态 | 说明 |
| --- | --- | --- |
| T4.1 QMP 在线快照、回滚与一键重置差分盘 | ✅ 已完成 | `QmpClient.HumanMonitorCommandAsync`（独立 120s 超时 + HMP 文本错误识别）、`DockerQemuSystemProvider` 实现 `ISnapshotCapableProvider`、`GET/POST /api/instances/{id}/snapshots`、`POST /api/instances/{id}/snapshots/{name}/rollback`、`POST /api/instances/{id}/reset`（复用 `InstanceSnapshots` 表与 `Qcow2DiskService.RecreateOverlayAsync`，按实例串行化）、`DesktopPane.vue` 工具栏集成 |
| T4.2 宿主机资源监控与多架构模板完善 | ✅ 已完成 | 新增 `IHostMetricsNotifier` 与 `HostMetricsService`（零第三方依赖每 3 秒采集跨平台 CPU/内存，经 SignalR `HostMetricsUpdated` 广播）；扩展 `HostQuotaGuard.DetectHostMemoryUsage()`（Linux `/proc/meminfo` + cgroup 感知、Windows `GlobalMemoryStatusEx`、GC 兜底）；`QDockDbSeeder` 补齐 `riscv64` / `mips64le` / `loong64` 系统级预置模板（共 16 条）；`/api/templates/{id}/status` 复用 `DockerQemuSystemProvider.IsArchitectureSupported` 与 `Qcow2DiskService.ResolveBaseImage` 校验；`DockerUserModeProvider` 增加不支持架构明确报错；前端顶部状态栏实时展示 CPU、内存余量与活跃实例数 |
| T4.3 生产环境单服务打包与部署文档 | ❌ 未实现 | `QDock.Api` 尚未托管 `web/dist` 静态文件与 SPA Fallback，暂不支持“单后端进程”部署；暂无 `docker/` 打包与生产部署脚本 |

### 其他已知缺口

- 没有 Swagger / OpenAPI UI，接口调试请使用 curl 或前端。
- 销毁实例只删除容器（系统级实例同时清理对应 `overlays/{instanceId}.qcow2` 差分盘），不会清理 `DATA_ROOT/artifacts/{instanceId}` 下已产生的文件。
- 实例创建为同步流程（镜像未就绪时会先拉取镜像，耗时较长）；用户级实例启动后经 `ProbeReadyAsync` 直接进入 `Running`，系统级实例在容器启动后停留 `Starting`，由 `ReadinessProbeService` 探测 SSH Banner 后切为 `Running`（超时标记 `Error`）。
- 设计文档与分步任务清单保存在本地 `docs/` 目录（按仓库约定未纳入版本库）。

---

## 系统架构

```mermaid
flowchart LR
    subgraph FE["前端（Vue 3 + TypeScript + Tailwind CSS）"]
        UI["左侧控制面板<br/>模板 / 配额 / 实例列表"]
        TERM["右侧终端工作区<br/>Xterm.js"]
    end

    subgraph API["QDock.Api（ASP.NET Core）"]
        REST["REST API<br/>/api/health · /api/templates · /api/instances"]
        SEC["LocalSecurityMiddleware<br/>Origin 白名单 · SessionToken"]
        WS["/ws/tty/{instanceId} · /ws/vnc/{instanceId}<br/>Raw WebSocket 终端 / VNC 代理"]
    end

    subgraph CORE["QDock.Core"]
        DB[("SQLite + EF Core 10")]
        OPT["QDockOptions"]
    end

    subgraph RT["QDock.Runtime"]
        PROVIDER["DockerUserModeProvider / DockerQemuSystemProvider"]
    end

    DK["Docker Engine API<br/>Windows npipe / Linux unix socket"]
    CTR["目标架构容器<br/>/workspace/src · /workspace/dist · /workspace/.cache"]

    UI --> REST
    TERM <-->|"Binary 字节 / Text 控制帧"| WS
    REST --> SEC --> PROVIDER
    WS --> PROVIDER
    PROVIDER --> DK --> CTR
    REST --> DB
    WS --> DB
```

- **用户级轨道（已实现）**：借助宿主机 Linux 内核（Windows 下为 WSL 2 内核）的 `binfmt_misc` + `qemu-user` 透明翻译异构 ELF，直接拉起目标架构容器，秒级启动。
- **系统级轨道（T3.1–T3.5 已完成）**：由 `linux/amd64` 的 `qdock/qemu-runner` 容器内 `qemu-system-*` 加载 QCOW2 差分盘与 UEFI 固件，通过 `127.0.0.1` 回环端口暴露 VNC / SSH / QMP；后端实现差分盘派生、容器生命周期、QMP 关机、`/ws/vnc` RFB 字节流代理、`/ws/tty` SSH 终端桥接、`Starting` 就绪探测、串口引导日志 SignalR 推送与 `artifactJobId` 只读产物绑定；前端集成 `noVNC` 桌面画布、启动引导日志与产物台账「在桌面中测试」联动。

## 技术栈

**后端**
- .NET 10（LTS，`net10.0`）/ ASP.NET Core，4 层项目结构
- EF Core 10 + SQLite
- [`Docker.DotNet.Enhanced`](https://github.com/testcontainers/Docker.DotNet) 4.6.0（Docker Engine API 客户端，见[已知问题](#已知问题与实现说明)）
- CliWrap 3.12（外部进程封装，预留）、SSH.NET 2026.0.1（系统级 SSH 终端桥接）
- Serilog + `Serilog.Sinks.File`（控制台 + 按天滚动文件日志）

**前端**
- Vue 3 + TypeScript + Vite 6 + Tailwind CSS 4
- `@xterm/xterm` 5.5 + `@xterm/addon-fit` + `@xterm/addon-web-links`
- `@novnc/novnc` 1.7（RFB 远程桌面画布，`web/src/novnc.d.ts` 提供本地最小类型声明）
- 原生 `WebSocket` + `@microsoft/signalr`

## 仓库结构

```text
QDock/
├── QDock.slnx
├── README.md
├── src/
│   ├── QDock.Api/                     # Web API、Raw WebSocket 代理、本地安全中间件
│   │   ├── Endpoints/                 # TemplateEndpoints / InstanceEndpoints / TtyWebSocketEndpoint / VncWebSocketEndpoint / WebSocketProxyHelpers
│   │   ├── Middleware/                # LocalSecurityMiddleware（Origin 白名单 + Token）
│   │   ├── Program.cs                 # 入口：Serilog、DI、健康检查、路由映射
│   │   └── appsettings.json
│   ├── QDock.Core/                    # 领域实体、枚举、QDockOptions、EF Core DbContext、种子数据、IRuntimeProvider
│   ├── QDock.Runtime/                 # DockerServiceCollectionExtensions、DockerUserModeProvider、DockerQemuSystemProvider、Qcow2DiskService、QmpClient
│   └── QDock.Worker/                  # 后台守护服务（StartupReconciliationService / ReadinessProbeService / IdleReaperService / DockerEventListenerService / HostMetricsService）
└── web/                               # 前端工作台（Vue 3 + Vite + Xterm.js + noVNC + SignalR）
    ├── src/App.vue                    # 左右分栏工作台
    ├── src/components/                # TerminalPane、DesktopPane、BuildPanel、BuildLogPane、ArtifactPanel、ToastContainer
    ├── src/api.ts / types.ts / novnc.d.ts
    └── vite.config.ts                 # 开发代理 /api、/ws、/hubs → 后端（target: es2022 适配 noVNC 1.7）
docker/
└── qemu-runner/                       # 系统级 QEMU 运行镜像（Dockerfile / entrypoint.sh）
```

## 快速开始

### 环境要求

- [.NET SDK 10.0+](https://dotnet.microsoft.com/)
- [Node.js 20+](https://nodejs.org/)（含 npm）
- Docker：
  - Windows：Docker Desktop（WSL 2 后端）
  - Linux：Docker Engine，非本机架构需能通过 `binfmt_misc` 注册 `qemu-user`（后端会尝试自动执行 `tonistiigi/binfmt`）
- 首次使用某架构模板时需要联网拉取镜像（或配置镜像加速地址 `RegistryMirror`）

### 1. 启动后端

```bash
dotnet restore QDock.slnx
dotnet run --project src/QDock.Api
```

> 默认监听 `http://127.0.0.1:5000`（`launchSettings.json` 与代码兜底一致，且仅绑定回环地址）；也可用 `--urls` 或 `ASPNETCORE_URLS` 显式覆盖。

启动后可验证（`/api/health` 免 Token；其余 `/api`、`/ws` 需要会话 Token）：

```bash
curl http://127.0.0.1:5000/api/health
```

> **会话 Token**：未配置 `QDock:SessionToken` 时，后端每次启动会生成一个随机运行期 Token，并写入 `DATA_ROOT/runtime/session-token`（同时写入启动日志）。开发模式下 Vite 代理会自动读取该文件并注入 `X-QDock-Token`，浏览器端无需感知；直接调用 API 时请读取该文件并通过 `X-QDock-Token` 请求头或 `?token=` 传递。

### 2. 启动前端（开发模式）

```bash
cd web
npm install
npm run dev
```

浏览器打开 <http://127.0.0.1:5173>：
- **用户级交叉打包**：左侧「实例 → 用户级容器」选择架构与模板、设置 CPU/内存（可选填写宿主机源码路径），点击“启动交叉打包终端”，右侧即可获得容器交互终端。在终端中写入 `/workspace/dist` 的文件会出现在宿主机 `DATA_ROOT/artifacts/{instanceId}/` 下。
- **系统级桌面测试与产物联动**：提前将 QCOW2 基础盘放入 `DATA_ROOT/base-images/{arch}/...qcow2`；可在左侧「实例 → 系统级桌面」直接启动，或在「产物台账」点击某构建产物的「在桌面中测试」自动预填对应架构的系统级模板并绑定该任务的产物目录（只读挂载到容器 `/artifacts` → Guest `/mnt/artifacts`）。确认配置后点击“启动桌面实例”，右侧自动切到「桌面」标签，`Starting` 阶段即可通过 `noVNC` 观看实时开机画面与串口引导日志，`Running` 后自动解锁键盘鼠标交互、`Ctrl+Alt+Del` 与 SSH 终端。

前端构建：

```bash
cd web
npm run build
```

### 3. 常用 API 调试示例

```bash
# 读取运行期会话 Token（Windows 下为 %LOCALAPPDATA%\QDock\runtime\session-token）
TOKEN=$(cat "$LOCALAPPDATA/QDock/runtime/session-token")

# 查看模板（arch 过滤不区分大小写，aarch64/arm64、x86_64/amd64、mips64el/mips64le、loongarch64/loong64 会自动归一化）
curl -H "X-QDock-Token: $TOKEN" http://127.0.0.1:5000/api/templates

# 检查模板镜像是否就绪 / 触发拉取
curl -H "X-QDock-Token: $TOKEN" http://127.0.0.1:5000/api/templates/arm64-alpine-320/status
curl -X POST -H "X-QDock-Token: $TOKEN" http://127.0.0.1:5000/api/templates/arm64-alpine-320/pull

# 创建实例（CpuCores 1–64 / MemoryMb 256–1048576 可选；SourceHostPath 可选且会前置校验）
curl -X POST http://127.0.0.1:5000/api/instances \
  -H "Content-Type: application/json" \
  -H "X-QDock-Token: $TOKEN" \
  -d '{"templateId":"arm64-alpine-320","cpuCores":2,"memoryMb":1024}'

# 停止（force=true 为强杀）/ 重新启动 / 销毁
curl -X POST -H "X-QDock-Token: $TOKEN" "http://127.0.0.1:5000/api/instances/{id}/stop?force=false"
curl -X POST -H "X-QDock-Token: $TOKEN" "http://127.0.0.1:5000/api/instances/{id}/start"
curl -X DELETE -H "X-QDock-Token: $TOKEN" http://127.0.0.1:5000/api/instances/{id}

# 系统级实例快照 / 列表 / 回滚 / 关机态重置差分盘
curl -X POST http://127.0.0.1:5000/api/instances/{id}/snapshots \
  -H "Content-Type: application/json" \
  -H "X-QDock-Token: $TOKEN" \
  -d '{"snapshotName":"clean","description":"initial state"}'
curl -H "X-QDock-Token: $TOKEN" http://127.0.0.1:5000/api/instances/{id}/snapshots
curl -X POST -H "X-QDock-Token: $TOKEN" http://127.0.0.1:5000/api/instances/{id}/snapshots/clean/rollback
curl -X POST -H "X-QDock-Token: $TOKEN" http://127.0.0.1:5000/api/instances/{id}/reset
```

## 配置说明

配置文件：`src/QDock.Api/appsettings.json`，节 `QDock`（也可用环境变量覆盖，如 `QDock__DataRoot`、`QDock__DockerEndpoint`）：

| 配置项 | 默认值 | 说明 |
| --- | --- | --- |
| `DataRoot` | 空（自动取系统 `LocalApplicationData/QDock`） | 持久化根目录，Windows 下为 `%LOCALAPPDATA%\QDock` |
| `DockerEndpoint` | 空（Windows：`npipe://./pipe/docker_engine`；Linux：`unix:///var/run/docker.sock`） | Docker Engine 端点覆盖 |
| `RegistryMirror` | 空 | Docker Hub 镜像加速地址，拉取/解析镜像名时自动改写 |
| `QemuRunnerImage` | `qdock/qemu-runner:latest` | 系统级 QEMU 桌面轨道使用的 `linux/amd64` 运行镜像（缺失时会尝试拉取） |
| `QmpTimeoutSeconds` | `5` | QMP 连接/读写超时（秒） |
| `SystemSshUsername` | `qdock` | 系统级实例 SSH 终端桥接登录用户名（需与 Guest 镜像内账户一致） |
| `SystemSshPassword` | `qdock` | 系统级实例 SSH 终端桥接登录密码（请勿在生产环境保留默认值，日志不输出） |
| `SystemSshConnectTimeoutSeconds` | `10` | 系统级实例 SSH 连接与 Shell 创建超时（秒） |
| `SystemStartupTimeoutSeconds` | `300` | 系统级实例启动就绪探测超时（秒），超时后标记 `Error` 并强制停止容器 |
| `UseSystemProxy` | `true` | 自动探测宿主机系统代理并注入构建容器环境变量 |
| `HttpProxy` / `HttpsProxy` / `NoProxy` | 空 / 空 / `localhost,127.0.0.1,host.docker.internal` | 手动指定注入容器的代理；容器内 `127.0.0.1` / `localhost` 代理地址会自动改写为 `host.docker.internal` |
| `MaxMemoryRatio` | `0.75` | 宿主机内存配额比例上限 |
| `MaxSystemInstances` | `2` | 系统级实例并发上限 |
| `UserInstanceIdleMinutes` | `30` | 用户级实例空闲回收阈值（分钟） |
| `SystemInstanceIdleMinutes` | `120` | 系统级实例空闲回收阈值（分钟） |
| `AllowedOrigins` | `http://localhost:5173`、`http://127.0.0.1:5173` | 允许的跨源 Origin 白名单 |
| `AllowedHosts`（顶层） | `localhost;127.0.0.1;[::1]` | ASP.NET Core 主机过滤白名单，仅接受回环 Host |
| `SessionToken` | 空（启动时生成随机运行期 Token） | `/api`、`/ws` 需携带 `X-QDock-Token` 请求头或 `?token=` 查询参数（`/api/health` 除外）；生效 Token 始终写入 `DATA_ROOT/runtime/session-token`，前端支持 URL `?token=`、`VITE_QDOCK_TOKEN` 与开发代理自动注入 |

Serilog 配置位于 `appsettings.json` 的 `Serilog` 节（默认 `Information`，`Microsoft.AspNetCore` 与 `Microsoft.EntityFrameworkCore` 降为 `Warning`）。日志文件路径固定为 `DATA_ROOT/logs/qdock-.log`，按天滚动（`qdock-YYYYMMDD.log`），保留 14 个文件。

## 数据目录（DATA_ROOT）

启动时由 `QDockOptions.EnsureDirectoriesCreated()` 自动创建 7 个子目录：

| 目录 | 用途 | 当前状态 |
| --- | --- | --- |
| `db/` | SQLite 数据库 `qdock.db`（含 `-wal` / `-shm` 文件） | ✅ 使用中：模板与实例数据 |
| `artifacts/` | 打包产物仓库，按 `{instanceId}` 隔离，bind mount 到容器 `/workspace/dist` | ✅ 使用中 |
| `logs/` | Serilog 按天滚动日志 `qdock-YYYYMMDD.log` | ✅ 使用中 |
| `base-images/` | 系统级只读基础盘与固件（如 `arm64/ubuntu-24.04-desktop.qcow2`），只读挂载到容器 `/base` | ✅ 使用中（需自行准备基础盘） |
| `overlays/` | 系统级实例 QCOW2 差分盘（`{instanceId}.qcow2`），读写挂载到容器 `/overlays` | ✅ 使用中（T3.2） |
| `runtime/` | 运行时临时文件与当前会话 Token `session-token` | ✅ 使用中 |
| `caches/` | 宿主机侧按架构编译缓存 | 预留（当前用户级容器使用 Docker 命名卷 `qdock-cache-{arch}`） |

### 系统级多架构模板、基础盘与固件放置说明

`QDockDbSeeder` 启动时仅插入缺失的模板 ID，不会破坏已有 `qdock.db`。当前预置的 4 个系统级桌面模板如下（`DATA_ROOT/base-images/` 在容器内只读挂载为 `/base`）：

| 模板 ID | 架构（支持别名） | 基础盘相对路径（`ImageRef`） | 宿主机期望路径 | 默认配额 | `libc` | 默认内置固件（`qdock/qemu-runner`） | 可选覆盖固件 / 直启内核 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `arm64-ubuntu-2404-desktop` | `arm64`（`aarch64`） | `arm64/ubuntu-24.04-desktop.qcow2` | `DATA_ROOT/base-images/arm64/ubuntu-24.04-desktop.qcow2` | 4C / 4096 MB | glibc 2.39 | `/usr/share/qemu-efi-aarch64/QEMU_EFI.fd`（`-bios`） | `base-images/arm64/QEMU_EFI.fd` 或 `FIRMWARE_PATH` |
| `riscv64-ubuntu-2404-desktop` | `riscv64` | `riscv64/ubuntu-24.04-desktop.qcow2` | `DATA_ROOT/base-images/riscv64/ubuntu-24.04-desktop.qcow2` | 4C / 4096 MB | glibc 2.39 | `/usr/share/qemu-efi-riscv64/RISCV_VIRT_CODE.fd` + `RISCV_VIRT_VARS.fd`（`pflash`），回退 OpenSBI `fw_dynamic.bin` | `base-images/riscv64/QEMU_EFI.fd`、`RISCV_VIRT_CODE.fd`、`RISCV_VIRT_VARS.fd` 或 `FIRMWARE_PATH` / `FIRMWARE_VARS_PATH` |
| `mips64le-debian-12-desktop` | `mips64le`（`mips64el`） | `mips64le/debian-12-desktop.qcow2` | `DATA_ROOT/base-images/mips64le/debian-12-desktop.qcow2` | 4C / 2048 MB | glibc 2.36 | `/usr/lib/u-boot/malta64el/u-boot.bin`（`malta` / `5KEc`） | `base-images/mips64le/QEMU_EFI.fd`、`u-boot.bin`，或通过 `KERNEL_PATH` / `INITRD_PATH` / `KERNEL_APPEND` 直接引导内核 |
| `loong64-debian-12-desktop` | `loong64`（`loongarch64`） | `loong64/debian-12-desktop.qcow2` | `DATA_ROOT/base-images/loong64/debian-12-desktop.qcow2` | 4C / 4096 MB | glibc 2.36 | `/usr/share/qemu-efi-loongarch64/QEMU_EFI.fd`（`virt` / `la464`） | `base-images/loong64/QEMU_EFI.fd` 或 `FIRMWARE_PATH` |

**校验说明**：
- `GET /api/templates?arch=&mode=` 会先通过 `ArchitectureNormalizer` 将 `aarch64`→`arm64`、`x86_64`→`amd64`、`mips64el`→`mips64le`、`loongarch64`→`loong64` 归一化后再过滤。
- `GET /api/templates/{id}/status`（系统级）复用 `DockerQemuSystemProvider.IsArchitectureSupported` 与 `Qcow2DiskService.ResolveBaseImage`：校验架构支持性与路径防穿越；基础盘缺失时返回 `ready: false` 与宿主机期望路径 `detail`（放置对应 `.qcow2` 后返回 `ready: true`）。
- 若模板使用当前不支持的架构，用户级 `DockerUserModeProvider` 与系统级 `DockerQemuSystemProvider` 均会返回明确的不支持架构错误信息，而非异常崩溃。
- `mips64le` / `loong64` 当前仅预置系统级桌面模板，在左侧切换「用户级容器」时选择这两个架构会正常展示空态提示。

## API 与 WebSocket 协议

### REST API（已实现）

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| `GET` | `/api/health` | 健康检查；返回 `status`（`healthy`/`degraded`）、`dataRoot`、`logsDir` 与 `docker` 连接信息 |
| `GET` | `/api/templates?arch=&mode=` | 模板列表（支持按架构、运行模式过滤；`arch` 自动归一化别名与大小写） |
| `GET` | `/api/templates/{id}/status` | 模板就绪状态：用户级按目标架构校验镜像（架构隔离标签或匹配 `Architecture`）；系统级按 POSIX 相对路径检查 `base-images/{ImageRef}` |
| `POST` | `/api/templates/{id}/pull` | 拉取用户级模板对应的 Docker 镜像并打架构隔离标签（同步执行，仅用户级模板） |
| `GET` | `/api/instances` | 实例列表（排除已销毁，返回 DTO，含 `template` 与 `artifactHostPath`） |
| `POST` | `/api/instances` | 创建并启动实例；请求体：`templateId`（必填）、`name`、`cpuCores`（1–64）、`memoryMb`（256–1048576）、`sourceHostPath`（前置校验目录存在）、`entryCommand`、`artifactJobId`（可选，仅系统级模板允许：经 `WorkspaceArtifactService.GetJobArtifactDir` 防穿越校验并确认 `BuildJobs` 记录及产物目录存在，只读挂载至 `/artifacts`，非法返回 `400`、不存在返回 `404`；未传时回退 `DATA_ROOT/artifacts/{instanceId}`）；系统级模板需 `base-images/{ImageRef}` 基础盘存在，启动时自动派生差分盘，容器确认运行后保持 `Starting` 并落库容器 ID/端口/差分盘路径/`ArtifactHostPath`，返回 201 `status=Starting`，由 `ReadinessProbeService` 探测 SSH 就绪后切为 `Running`；用户级实例仍直接进入 `Running`；启动失败自动回滚容器 |
| `POST` | `/api/instances/{id}/start` | 重新启动已停止的实例容器（校验状态，`Destroyed` / 运行中返回 409）；系统级实例重启后刷新动态端口并保持 `Starting` 等待就绪探测，用户级仍直接进入 `Running` |
| `POST` | `/api/instances/{id}/stop?force=` | 停止实例（校验状态，`Destroyed` / `Stopped` / `Starting` 返回 409）；`force=true` 直接 kill，否则优雅停止（系统级先 QMP `system_powerdown` 等待 30 秒，再降级 Docker stop / kill；用户级等待 10 秒） |
| `DELETE` | `/api/instances/{id}` | 销毁实例并强制移除容器（系统级同时 best-effort 清理差分盘；不清理 `artifacts/` 下的文件）；支持直接销毁 `Starting` 实例以取消启动并立即停止其串口日志泵 |
| `GET` | `/api/instances/{id}/snapshots` | 查询系统级实例快照列表（按 `CreatedAt` 倒序，非系统级返回 `400`） |
| `POST` | `/api/instances/{id}/snapshots` | 为 `Running` 系统级实例创建在线快照（QMP HMP `savevm`）；快照名须匹配 `^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$`（非法 `400`），重名或状态不符返回 `409`；UEFI `pflash` 不支持时返回 `422` 且不落库脏记录；成功后写入 `InstanceSnapshots` 并返回 `201` |
| `POST` | `/api/instances/{id}/snapshots/{name}/rollback` | 将 `Running` 系统级实例回滚至指定快照（QMP HMP `loadvm`）；与创建/重置按实例串行化；快照不存在返回 `404`，状态不符返回 `409`，回滚后检查 `query-status` 并返回 `{ instance, snapshot, vmStatus, paused, message }` |
| `POST` | `/api/instances/{id}/reset` | 关机态（`Stopped` / `Error`）一键重置差分盘：校验容器未运行后调用 `Qcow2DiskService.RecreateOverlayAsync` 重建干净差分盘（不改动 `base-images/` 与 `artifacts/`），清空该实例 `InstanceSnapshots` 记录，刷新 `LastActiveAt` 并清理 `LastError`，返回 `{ instance, clearedSnapshots, canRestart, message }`（`Error` 状态保持不变） |
| `POST` / `GET` | `/api/builds`、`/api/builds/{id}`、`/api/builds/{id}/logs`、`POST /api/builds/{id}/cancel` | 一键交叉打包任务提交、查询、日志与取消 |
| `GET` | `/api/artifacts`、`/api/artifacts/{id}/download` | 产物台账查询与流式下载 |

### Raw WebSocket

- `/ws/tty/{instanceId}`（仅实例状态为 `Running`；建链前完成容器 exec / SSH 连接，失败返回 409/503 JSON 错误）
  - 用户级（`UserModeBuild`）：桥接 Docker exec TTY；系统级（`SystemModeDesktop`）：通过 `SSH.NET` 连接 `127.0.0.1:{SshHostPort}` 并桥接 `ShellStream`（用户名/密码由 `SystemSshUsername` / `SystemSshPassword` 配置）。
  - 客户端 → 服务端 **Binary 帧**：原始终端输入字节（分片按到达顺序透传）。
  - 客户端 → 服务端 **Text 帧**：JSON 控制指令
    - `{"type":"resize","cols":120,"rows":36}` → 用户级调用 `ResizeExecTtyAsync`，系统级调用 `ShellStream.ChangeWindowSize`（`cols` 1–1000，`rows` 1–500）
    - `{"type":"ping"}` → 服务端回复 `{"type":"pong"}`
  - 服务端 → 客户端 **Binary 帧**：终端输出字节。
  - 控制帧上限 64 KB；每次收发会节流刷新 `Instances.LastActiveAt`。
- `/ws/vnc/{instanceId}`（仅系统级 `Starting` / `Running` 实例；复用 Origin 与 Session Token 校验）
  - 后端 `TcpClient` 连接 `127.0.0.1:{VncHostPort}`，双向透传 RFB 二进制帧（WebSocket Binary 帧，内置 websockify 能力，不解析/改写 RFB，可直接对接 noVNC）；Text 帧忽略。
  - 非系统级实例、状态不符或无 VNC 端口返回 `409`；后端连接失败/超时返回 `503`；会话期间节流刷新 `Instances.LastActiveAt` 并计入活跃会话。

### SignalR Hub

`/hubs/workspace`（需携带 Session Token，浏览器端使用 `access_token` 查询参数）当前推送事件（单对象 camelCase JSON）：

| 事件 | 负载字段 | 说明 |
| --- | --- | --- |
| `InstanceStatusChanged` | `instanceId`, `status`, `message` | 状态机落库后广播（含 `Starting` / `Running` / `Error` 等） |
| `TemplatePullProgress` | `templateId`, `status`, `progress`, `message` | 后台镜像拉取进度 |
| `BuildLogReceived` | `jobId`, `line` | 一键打包实时日志行 |
| `BuildJobStatusChanged` | `jobId`, `status`, `exitCode`, `artifactCount`, `message` | 打包任务状态变更 |
| `SerialLogReceived` | `instanceId`, `line` | 系统级实例 `Starting` 引导期间 `-serial stdio` 串口日志行（仅实时推送，无历史回放与持久化） |
| `HostMetricsUpdated` | `cpuUsage`, `memUsedMb`, `memTotalMb` | 宿主机 CPU 使用率（0–100，保留 1 位小数）与内存已用/总量（MB），由 `HostMetricsService` 每 3 秒推送一次 |

## 安全设计

- 后端默认仅监听回环地址（`Program.cs` 在未显式配置 URL 时回退 `http://127.0.0.1:5000`），`AllowedHosts` 仅允许 `localhost;127.0.0.1;[::1]`。
- 容器内应用端口一律不暴露；系统级 VNC / SSH 转发 / QMP 端口仅绑定 `127.0.0.1` 动态随机端口（T3.2 已实现）。
- `/ws/tty` 与 `/ws/vnc` 代理仅连接实例记录对应的 `127.0.0.1` 上游端口，不接受客户端指定目标地址；SSH 密码与 Session Token 不写入日志。
- 所有 QDock 创建的容器（含 `tonistiigi/binfmt` 一次性注册容器）携带标签：`managed-by=qdock`、`instance-id`（及 `mode` / `arch` / `purpose`）。
- `LocalSecurityMiddleware` 对 `/api` 与 `/ws` 生效：
  - 请求带 `Origin` 时校验同源或命中 `AllowedOrigins`，否则 `403`；同源仅在 `Host` 为回环地址（`localhost` / `127.0.0.0/8` / `::1`）时才可信，防止 DNS Rebinding 绕过；
  - 会话 Token 始终启用（未配置 `QDock:SessionToken` 时启动生成随机运行期 Token 并写入 `DATA_ROOT/runtime/session-token`），校验 `X-QDock-Token` 请求头或 `token` 查询参数（固定时间比较），否则 `401`（`/api/health` 除外）。
- 容器不启用特权模式（`tonistiigi/binfmt` 注册容器为一次性特权容器，仅在 Linux 需要时拉起，结束后显式移除）。

## 已知问题与实现说明

- **Docker 客户端库使用 `Docker.DotNet.Enhanced` 4.6.0**：上游 `Docker.DotNet` 最新正式版停留在 2023 年的 `3.125.15`，其 exec hijack 请求不发送 `Connection: Upgrade` / `Upgrade: tcp` 且不接受 `101 Switching Protocols`。在 Windows Docker Desktop 的 npipe 代理下会导致终端可显示提示符但键入内容无法到达容器 stdin（上游 issue #618、#664）。`Docker.DotNet.Enhanced` 由 Testcontainers 团队维护，已修复该握手并持续跟进 Docker Engine API（4.6.0 对应 API v29.8.0，兼容 `net10.0`）。
- **数据库初始化使用 `EnsureCreated`，并启用 WAL**：启动时执行 `PRAGMA journal_mode=WAL`，每个连接通过拦截器应用 `PRAGMA synchronous=NORMAL`；尚未引入 EF Core Migrations。T3.5 在 `Instances` 表新增了可空 `ArtifactHostPath` 列，升级后需要删除旧的 `DATA_ROOT/db/qdock.db` 重建（旧库直接打开会因缺少列报错）。
- **多架构镜像隔离标签**：拉取后镜像会打上 `qdock-local/{arch}/{image}` 本地标签并以该标签创建容器；Docker Desktop 的 containerd 镜像存储下 `inspect.Architecture` 对多架构索引返回默认平台，因此模板就绪以架构隔离标签是否存在为准（手动拉取的单架构镜像仍校验 `Architecture` 与 `Os`）。
- **Windows 下不自动注册 binfmt**：`EnsureEnvironmentAsync` 仅在 Linux 上检测并注册 `binfmt_misc`，Windows 依赖 Docker Desktop（WSL 2）自带的多架构支持。
- **系统级模板需自备基础盘**：`arm64-ubuntu-2404-desktop`、`riscv64-ubuntu-2404-desktop`、`mips64le-debian-12-desktop`、`loong64-debian-12-desktop` 均已接入系统级轨道，需先将对应 QCOW2 基础盘放到 `DATA_ROOT/base-images/{arch}/...qcow2`（详见上方表格）；`qdock/qemu-runner:latest` 镜像需本地构建（`docker build --platform linux/amd64 -t qdock/qemu-runner:latest docker/qemu-runner`）或配置 `QDock:QemuRunnerImage`。
- **noVNC 1.7.0 兼容性说明**：`@novnc/novnc` 1.7.0 默认 `wsProtocols` 为空数组（不在握手时发送 `Sec-WebSocket-Protocol: binary`），因此 `/ws/vnc` 保持默认握手即可直接互通；另外该版本在 `core/util/browser.js` 中使用了顶层 `await`，`web/vite.config.ts` 已将 `build.target` 与 `optimizeDeps.esbuildOptions.target` 设为 `es2022`。
- **系统级 SSH 终端仅支持密码认证**：凭据来自 `SystemSshUsername` / `SystemSshPassword`（默认 `qdock`/`qdock`），需与所使用基础镜像内 Guest 账户保持一致；尚未支持私钥认证与主机指纹持久化（仅连接 `127.0.0.1` 动态回环端口）。
- **系统级启动状态与重启对账**：系统级实例创建/重启后停留在 `Starting`，由 `ReadinessProbeService` 每 2 秒探测 SSH Banner，默认 300 秒超时（`SystemStartupTimeoutSeconds`）后标记 `Error` 并强制停止容器；后端重启时启动对账沿用既有策略，将中断的 `Starting` 实例收敛为 `Error` 并清理容器，不跨重启恢复探测。
- **VNC 连接时机**：`/ws/vnc` 在系统级实例 `Starting` 阶段即允许连接，但若 QEMU 尚未监听 VNC 端口可能返回 `503` 或立即关闭；前端 `DesktopPane.vue` 在 `Starting` 阶段会自动退避重试（最多 60 次），切换至 `Running`/`Error` 或卸载时停止重试。
- **串口引导日志仅实时推送**：`SerialLogReceived` 不写入数据库、不缓存历史行，后连接的客户端只能收到订阅之后的日志；前端需在实例进入 `Starting` 后尽早订阅 `/hubs/workspace`。
- **一次性差分盘容器带 `purpose=disk-provisioning` 标签**：`Qcow2DiskService` 通过一次性 `qdock/qemu-runner` 容器执行 `qemu-img`，启动对账会强制清理残留的 provisioning 容器，Docker 事件监听也会忽略其事件。
- **UEFI `pflash` 在线快照兼容性说明**：ARM64（`entrypoint.sh` 使用 `-bios QEMU_EFI.fd`）支持 QMP HMP `savevm` / `loadvm`；但 RISC-V64 等使用可写 `pflash`（`RISCV_VIRT_VARS.fd`）的架构在 QEMU 执行 `savevm` / `loadvm` 时会返回 `Error: Device 'pflash1' is writable but does not support snapshots`（QMP 顶层仍为 `{"return": "..."}`）。`QmpClient.HumanMonitorCommandAsync` 会识别此类 HMP 错误文本，API 返回 `422` 并提示使用关机态无状态保底方案 `POST /api/instances/{id}/reset`（重建干净差分盘）。
- **重置差分盘与状态机约束**：`POST /api/instances/{id}/reset` 遵循现有 `InstanceStateMachine` 约束（仅允许 `Error -> Destroyed`，不破坏既有状态图）。`Stopped` 实例重置后可立即调用 `POST /api/instances/{id}/start` 干净启动；`Error` 实例重置后清理 `LastError` 与历史快照记录，但状态保持 `Error`（如需运行请销毁后重建）。

---

## 开发约定

- 后端遵循 4 层结构（`QDock.Api` / `QDock.Core` / `QDock.Runtime` / `QDock.Worker`），跨平台路径统一使用 `Path.Combine`，避免硬编码分隔符。
- 每次改动后请执行 `dotnet build QDock.slnx` 与 `cd web && npm run build`，确保零错误。
- 详细设计文档与分步任务清单见本地 `docs/`（未纳入版本库）。
