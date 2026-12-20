# QDock

多架构跨平台仿真与交叉打包可视化平台。

QDock 面向“在单一架构开发机（如 x86_64 Windows / Linux）上构建与验证多目标架构（AMD64、ARM64、RISC-V64、MIPS64LE、LoongArch64）软件”的场景。它将 **用户级容器交叉打包** 与 **系统级 QEMU 完整桌面测试** 统一收敛到 Docker Engine 调度与同一个 Web 工作台：左侧选择目标架构、镜像与配额，右侧在浏览器内直连 `Xterm.js` 终端、`noVNC` 图形桌面与实时构建日志，完成“交叉打包 → 产物台账 → 一键挂载桌面验证 → 快照回滚/重置”的闭环。

> 适用定位：单机开发机或可信小团队共享工作台（默认仅监听回环地址，所有业务接口共用同一会话 Token，不包含多租户账号与权限隔离）。

---

## 目录

- [运行界面预览](#运行界面预览)
- [核心特性](#核心特性)
- [系统架构](#系统架构)
- [系统运行流程](#系统运行流程)
- [技术栈](#技术栈)
- [仓库结构](#仓库结构)
- [快速开始（开发模式）](#快速开始开发模式)
- [生产环境单服务部署](#生产环境单服务部署)
- [系统级镜像与多架构基础盘准备](#系统级镜像与多架构基础盘准备)
- [配置说明](#配置说明)
- [数据目录（DATA_ROOT）](#数据目录data_root)
- [接口与通信协议速查](#接口与通信协议速查)
- [安全设计](#安全设计)
- [常见问题排查](#常见问题排查)
- [实现说明与已知限制](#实现说明与已知限制)

---

## 运行界面预览

### 用户级交叉打包工作台与交互终端（ARM64）

![用户级交叉打包工作台与 ARM64 交互终端](assets/screenshots/workbench-terminal.png)

### 一键交叉打包与实时构建日志

![一键交叉打包与实时构建日志](assets/screenshots/build-logs.png)

### 产物台账与「在桌面中测试」联动

![产物台账与在桌面中测试联动](assets/screenshots/artifacts-ledger.png)

### 系统级桌面多架构模板配置（LoongArch64）

![系统级桌面多架构模板配置](assets/screenshots/system-desktop-mode.png)

---

## 核心特性

- **双轨异构运行**
  - **用户级交叉打包容器**：基于宿主机 `binfmt_misc` + `qemu-user` 按 `linux/{arch}` 启动容器，挂载源码目录（`/workspace/src`）、产物目录（`/workspace/dist`）与按架构隔离的持久化缓存卷（`qdock-cache-{arch}` → `/workspace/.cache`），并自动注入常见工具链缓存环境变量（`ccache`、`cargo`、`pip`、`npm`、`go`）。镜像拉取后额外打上 `qdock-local/{arch}/{image}` 隔离标签，避免多架构共用上游 Tag 互相覆盖。
  - **系统级 QEMU 桌面虚拟机**：以非特权的 `linux/amd64` 专用镜像 `qdock/qemu-runner` 在纯软件 TCG 模式下引导异构操作系统内核与桌面环境，无需 `/dev/kvm` 或宿主机安装 `qemu-img`。QCOW2 差分盘在容器内派生，VNC / SSH / QMP 统一通过 `127.0.0.1` 动态随机端口暴露。
- **多架构模板目录**：内置 **16 个预置模板**（12 个用户级交叉打包模板：AMD64 / ARM64 / RISC-V64 的 Debian、Ubuntu、Alpine；4 个系统级桌面模板：ARM64 / RISC-V64 / MIPS64LE / LoongArch64），标注 `glibc` / `musl` 版本并支持架构别名归一化（`aarch64`→`arm64`、`x86_64`→`amd64`、`mips64el`→`mips64le`、`loongarch64`→`loong64`）。
- **浏览器直连交互**
  - **终端（`/ws/tty/{instanceId}`）**：用户级实例直连 Docker Exec TTY；系统级实例经 `SSH.NET` 桥接虚拟机 `ShellStream`；前端集成 `Xterm.js`（自适应行列尺寸、WebLinks）。
  - **远程桌面（`/ws/vnc/{instanceId}`）**：内置纯 C# RFB 字节流代理（对接 `noVNC`），系统级实例在 `Starting` 引导期即可观看实时 UEFI / 内核开机画面并同步接收串口引导日志，`Running` 后解锁完整键鼠交互、`Ctrl+Alt+Del`、自适应缩放与全屏。
- **一键交叉打包与产物闭环**：支持提交一次性打包脚本，实时流式输出日志并落盘归档；任务成功后自动扫描产物、计算大小与 `SHA-256` 入库台账，支持按架构/任务筛选、流式下载以及一键「在桌面中测试」（只读挂载至容器 `/artifacts` → Guest `/mnt/artifacts`）。
- **快照、回滚与一键重置**：基于 QMP JSON-RPC 提供在线快照（`savevm`）与回滚（`loadvm`），并针对 UEFI `pflash` 等不支持在线快照的场景提供关机态重建干净差分盘的保底重置接口（`POST /api/instances/{id}/reset`）。
- **编排加固与宿主机监控**：统一状态机（乐观锁落库）、`HostQuotaGuard` 配额防超卖、启动对账（清理孤儿容器）、空闲自动回收、Docker 事件监听（`die` / `oom` / `destroy` 秒级同步），以及零第三方依赖的跨平台宿主机 CPU / 内存监控（每 3 秒经 SignalR 推送并在顶部状态栏实时展示）。
- **单服务生产部署**：`QDock.Api` 启动时自动检测 `wwwroot/index.html` 并托管前端静态产物与 SPA Fallback 路由，一个后端进程即可对外提供完整 Web 工作台与代理能力。

---

## 系统架构

```mermaid
flowchart LR
    subgraph FE["前端工作台 (Vue 3 + TypeScript + Tailwind CSS)"]
        UI["左侧面板: 实例 / 一键打包 / 产物台账"]
        TERM["交互终端 (Xterm.js)"]
        VNC["桌面画布 (noVNC)"]
        LOG["构建日志 / 串口日志"]
    end

    subgraph API["QDock.Api (ASP.NET Core / .NET 10)"]
        SEC["LocalSecurityMiddleware (Origin 白名单 + SessionToken)"]
        STATIC["静态文件托管与 SPA Fallback (wwwroot)"]
        REST["REST API (/api/*)"]
        HUB["SignalR Hub (/hubs/workspace)"]
        WSTTY["Raw WebSocket (/ws/tty/{id})"]
        WSVNC["Raw WebSocket (/ws/vnc/{id})"]
    end

    subgraph CORE["QDock.Core & QDock.Worker"]
        SM["InstanceStateMachine + HostQuotaGuard"]
        ART["WorkspaceArtifactService"]
        WORKERS["守护集群: 启动对账 / 就绪探测 / 空闲回收 / Docker 事件 / 宿主机监控"]
        DB[("SQLite (EF Core 10, WAL)")]
    end

    subgraph RT["QDock.Runtime"]
        USER["DockerUserModeProvider"]
        SYS["DockerQemuSystemProvider + Qcow2DiskService + QmpClient"]
    end

    DOCKER["Docker Engine (Windows npipe / Linux unix socket)"]
    UCTR["用户级目标架构容器"]
    SCTR["系统级 qdock/qemu-runner 容器"]

    UI --> REST
    UI <--> HUB
    LOG <--> HUB
    TERM <--> WSTTY
    VNC <--> WSVNC
    FE -.-> STATIC

    REST --> SEC --> SM
    SM --> DB
    WORKERS --> DB
    WORKERS --> HUB
    SM --> HUB
    REST --> ART
    WSTTY --> USER
    WSTTY --> SCTR
    WSVNC --> SCTR

    SM --> USER --> DOCKER --> UCTR
    SM --> SYS --> DOCKER --> SCTR
```

后端采用 4 层项目结构（`net10.0`），职责边界清晰：

| 项目 | 职责 |
| --- | --- |
| `src/QDock.Api` | REST 端点、SignalR `WorkspaceHub`、`/ws/tty` 与 `/ws/vnc` 原生 WebSocket 代理、本地安全中间件、`wwwroot` 静态托管与 SPA Fallback |
| `src/QDock.Core` | 领域实体与枚举、`QDockOptions`、EF Core SQLite `QDockDbContext` 与种子数据、`InstanceStateMachine`、`HostQuotaGuard`、`WorkspaceArtifactService`、核心抽象接口 |
| `src/QDock.Runtime` | `DockerClient` 跨平台工厂、`DockerUserModeProvider`、`DockerQemuSystemProvider`、`Qcow2DiskService`、`QmpClient` |
| `src/QDock.Worker` | `StartupReconciliationService`、`ReadinessProbeService`、`IdleReaperService`、`DockerEventListenerService`、`HostMetricsService` |

---

## 系统运行流程

### 1. 双轨运行与产物闭环

```mermaid
flowchart LR
    SRC["宿主机源码目录 (/workspace/src)"] --> BUILD["用户级交叉打包容器 (binfmt_misc + qemu-user)"]
    CACHE["持久化缓存卷 (qdock-cache-{arch})"] --> BUILD
    BUILD --> DIST["产物目录 (DATA_ROOT/artifacts/{jobId})"]
    DIST --> SCAN["自动扫描与 SHA-256 入库 (Artifacts 表)"]
    SCAN --> LEDGER["产物台账: 筛选 / 流式下载"]
    LEDGER -->|"在桌面中测试 (只读挂载)"| QEMU["系统级 QEMU 桌面 (virtio-9p -> /mnt/artifacts)"]
    BASE["只读基础盘 (DATA_ROOT/base-images/{arch}/*.qcow2)"] -->|"容器内 qemu-img 派生"| OV["差分盘 (DATA_ROOT/overlays/{id}.qcow2)"]
    OV --> QEMU
    QEMU --> SNAP["QMP 在线快照 / 回滚 或 关机态重置差分盘"]
```

### 2. 系统级桌面实例启动与连接时序

```mermaid
sequenceDiagram
    participant FE as 浏览器工作台 (noVNC / Xterm)
    participant API as QDock.Api
    participant Q as HostQuotaGuard & 状态机
    participant RT as Qcow2DiskService & SystemProvider
    participant CTR as qemu-runner 容器 (QEMU)
    participant WP as ReadinessProbeService

    FE->>API: POST /api/instances (templateId, artifactJobId?)
    API->>Q: 串行预扣配额并置为 Provisioning
    API->>RT: 容器内派生 QCOW2 差分盘并启动 qemu-runner
    RT->>CTR: 映射 127.0.0.1:0 -> 5900/22/4444，挂载 /base /overlays /artifacts
    API->>Q: 落库端口与容器 ID，状态进入 Starting
    API-->>FE: 201 Created (status = Starting)

    par 引导期预览
        FE->>API: 连接 /ws/vnc/{id}
        API->>CTR: TCP 透传 RFB 字节流 (观看 UEFI/内核开机画面)
    and 串口日志推送
        WP->>CTR: 流式读取 Docker Logs (-serial stdio)
        WP-->>FE: SignalR SerialLogReceived
    and 就绪探测 (每 2 秒)
        WP->>CTR: 探测 127.0.0.1:{SshHostPort} 的 SSH- Banner
    end

    WP->>Q: 探测通过 -> 状态流转为 Running
    WP-->>FE: SignalR InstanceStatusChanged (Running)
    FE->>API: 解锁桌面交互，按需连接 /ws/tty/{id} (SSH.NET)
```

### 3. 实例生命周期状态流转

```mermaid
stateDiagram-v2
    [*] --> Pending : 提交创建
    Pending --> Provisioning : 配额校验通过
    Pending --> Error : 配额拒绝
    Provisioning --> Starting : 环境与磁盘就绪
    Provisioning --> Error : 镜像拉取/派生失败
    Starting --> Running : 就绪探针通过
    Starting --> Error : 启动超时或容器崩溃
    Running --> Stopping : 用户停止 / 空闲回收
    Running --> Error : OOMKill 或异常退出
    Stopping --> Stopped : 优雅关机完成 (保留差分盘)
    Stopped --> Starting : 重新启动
    Starting --> Destroyed : 取消启动并销毁
    Running --> Destroyed : 强制销毁
    Stopped --> Destroyed : 销毁并清理差分盘
    Error --> Destroyed : 清理异常残留
    Destroyed --> [*]
```

---

## 技术栈

- **后端**：.NET 10（LTS，`net10.0`）、ASP.NET Core Minimal APIs、SignalR、Raw WebSocket、EF Core 10 + SQLite（WAL）、`Docker.DotNet.Enhanced` 4.6.0、`SSH.NET` 2026.0.1、`CliWrap` 3.12、Serilog
- **前端**：Vue 3、TypeScript、Vite 6、Tailwind CSS 4、`@xterm/xterm` 5.5（`fit` / `web-links`）、`@novnc/novnc` 1.7、`@microsoft/signalr`
- **系统级运行镜像**：`debian:trixie-slim`（`linux/amd64`），内置 `qemu-system-arm` / `qemu-system-mips` / `qemu-system-misc`、`qemu-utils` 与各架构 UEFI / OpenSBI / U-Boot 固件

---

## 仓库结构

```text
QDock/
├── QDock.slnx
├── README.md
├── docker/
│   └── qemu-runner/                    # 系统级多架构 QEMU 运行镜像（Dockerfile / entrypoint.sh）
├── src/
│   ├── QDock.Api/                      # Web API、SignalR Hub、/ws/tty & /ws/vnc 代理、安全中间件、单服务静态托管
│   │   ├── Endpoints/                  # Template / Instance / Build / Artifact / TtyWebSocket / VncWebSocket
│   │   ├── Hubs/                       # WorkspaceHub / WorkspaceEventPublisher
│   │   ├── Middleware/                 # LocalSecurityMiddleware
│   │   ├── Services/                   # TemplatePullService / BuildJobService
│   │   ├── Program.cs                  # 入口、Serilog、DI、静态资源与 SPA Fallback
│   │   └── appsettings.json
│   ├── QDock.Core/                     # 实体、枚举、QDockOptions、DbContext、种子数据、状态机、配额卫士、产物服务
│   ├── QDock.Runtime/                  # DockerUserModeProvider、DockerQemuSystemProvider、Qcow2DiskService、QmpClient
│   └── QDock.Worker/                   # 启动对账、就绪探测、空闲回收、Docker 事件监听、宿主机监控
└── web/                                # 前端工作台（Vue 3 + Vite + Xterm.js + noVNC + SignalR）
    ├── src/App.vue                     # 左右分栏工作台、顶部监控栏、单服务 Token 解锁弹窗
    ├── src/components/                 # TerminalPane / DesktopPane / BuildPanel / BuildLogPane / ArtifactPanel / ToastContainer
    ├── src/api.ts / realtime.ts / types.ts
    └── vite.config.ts                  # 开发代理（自动注入 session-token，target: es2022 适配 noVNC 1.7）
```

---

## 快速开始（开发模式）

### 环境要求

- [.NET SDK 10.0+](https://dotnet.microsoft.com/)
- [Node.js 20+](https://nodejs.org/)（含 npm）
- Docker：
  - Windows：Docker Desktop（WSL 2 后端）
  - Linux：Docker Engine，异构用户级容器需要 `binfmt_misc` 支持（后端会在缺失时尝试自动运行 `tonistiigi/binfmt --install {arch}`）
- 首次拉取用户级镜像需要联网（或配置 `QDock:RegistryMirror` / 代理）

### 1. 启动后端

```bash
dotnet restore QDock.slnx
dotnet run --project src/QDock.Api
```

默认仅监听 `http://127.0.0.1:5000`（可通过 `--urls` 或 `ASPNETCORE_URLS` 覆盖）。启动后可通过免鉴权健康检查接口验证：

```bash
curl http://127.0.0.1:5000/api/health
```

### 2. 启动前端（Vite 开发服务器）

```bash
cd web
npm install
npm run dev
```

浏览器打开 <http://127.0.0.1:5173> 即可使用。开发模式下 Vite 代理会自动读取 `DATA_ROOT/runtime/session-token` 并注入请求头，无需手动输入 Token（若后端设置了自定义 `QDock__DataRoot`，启动 `npm run dev` 时需传入相同的环境变量）。

---

## 生产环境单服务部署

将前端构建产物拷贝到 `src/QDock.Api/wwwroot` 后，仅运行一个 `QDock.Api` 进程即可同时提供前端页面、REST API、SignalR Hub 与 WebSocket 代理（无需 Node / Vite 常驻）。`src/QDock.Api/wwwroot/` 已加入 `.gitignore`。

### 1. 构建前端并拷贝到 `src/QDock.Api/wwwroot`

**Windows（PowerShell）**：

```powershell
cd web
npm ci
npm run build
cd ..
Remove-Item -Recurse -Force src\QDock.Api\wwwroot -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path src\QDock.Api\wwwroot | Out-Null
Copy-Item -Recurse -Force web\dist\* src\QDock.Api\wwwroot\
```

**Linux / macOS（bash）**：

```bash
cd web
npm ci
npm run build
cd ..
rm -rf src/QDock.Api/wwwroot
mkdir -p src/QDock.Api/wwwroot
cp -r web/dist/. src/QDock.Api/wwwroot/
```

### 2. 启动单服务后端

**方式 A：源码直接运行**

```bash
dotnet run --project src/QDock.Api
```

启动日志出现 `Serving frontend bundle from ...wwwroot (single-service mode).` 即表示已成功挂载前端。若 `wwwroot/index.html` 不存在，服务会自动以纯 API 模式启动。

**方式 B：发布为独立部署目录**

```bash
dotnet publish src/QDock.Api -c Release -o publish
cd publish
./QDock.Api   # Windows 下为 .\QDock.Api.exe
```

建议通过环境变量固定数据目录与会话 Token：

```bash
# 示例（Linux）
export QDock__DataRoot=/var/lib/qdock
export QDock__SessionToken=<替换为强随机串>
./QDock.Api
```

### 3. 浏览器访问与会话 Token 解锁

单服务模式默认仍强制启用 `Origin` 白名单与 `SessionToken` 校验：

- **方式一（推荐，可存为书签）**：打开 `http://127.0.0.1:5000/?token=<TOKEN>`，前端会自动写入当前标签页 `sessionStorage` 并移除地址栏中的 `?token=` 参数。
- **方式二**：直接打开 `http://127.0.0.1:5000/`，在弹出的「QDock 会话校验」窗口粘贴 `DATA_ROOT/runtime/session-token` 内容（或配置的 `QDock:SessionToken`）后点击「进入工作台」。

静态缓存与回退规则：
- `index.html` 返回 `Cache-Control: no-cache`，保证发版后浏览器及时获取新入口。
- `/assets/*` 返回 `Cache-Control: public, max-age=31536000, immutable`。
- 未匹配的 SPA 路径回退至 `index.html`；`/api/*`、`/ws/*`、`/hubs/*`、非 GET/HEAD 请求及带扩展名的缺失资源（如 `/assets/missing.js`）严格返回 `404`。

> 若需部署到内网服务器供少量可信成员共用，请显式配置 `ASPNETCORE_URLS`、顶层 `AllowedHosts`、`QDock:AllowedOrigins` 与固定 `QDock:SessionToken`，并建议前置 HTTPS 反向代理及内网访问控制。

---

## 系统级镜像与多架构基础盘准备

### 1. 构建 `qdock/qemu-runner:latest` 镜像

系统级桌面轨道依赖 `linux/amd64` 专用运行镜像（`docker/qemu-runner`），使用前需在本地构建（或通过 `QDock:QemuRunnerImage` 指向自定义镜像仓库）：

```bash
docker build --platform linux/amd64 -t qdock/qemu-runner:latest docker/qemu-runner
```

### 2. 预置系统级模板与基础盘/固件放置路径

`QDockDbSeeder` 启动时会自动建库并仅插入缺失的模板 ID（共 16 条，不会覆盖或破坏已有 `qdock.db`）。系统级桌面模板需提前将只读 QCOW2 基础盘放入 `DATA_ROOT/base-images/`（容器内只读挂载为 `/base`）：

| 模板 ID | 架构（支持别名） | 宿主机期望基础盘路径 | 默认配额 | `libc` | 镜像内置默认固件 | 可选覆盖固件 / 直启内核 |
| --- | --- | --- | --- | --- | --- | --- |
| `arm64-ubuntu-2404-desktop` | `arm64`（`aarch64`） | `DATA_ROOT/base-images/arm64/ubuntu-24.04-desktop.qcow2` | 4C / 4096 MB | glibc 2.39 | `/usr/share/qemu-efi-aarch64/QEMU_EFI.fd`（`-bios`） | `base-images/arm64/QEMU_EFI.fd` 或 `FIRMWARE_PATH` |
| `riscv64-ubuntu-2404-desktop` | `riscv64` | `DATA_ROOT/base-images/riscv64/ubuntu-24.04-desktop.qcow2` | 4C / 4096 MB | glibc 2.39 | `/usr/share/qemu-efi-riscv64/RISCV_VIRT_CODE.fd` + `RISCV_VIRT_VARS.fd`（`pflash`），回退 OpenSBI `fw_dynamic.bin` | `base-images/riscv64/QEMU_EFI.fd`、`RISCV_VIRT_CODE.fd`、`RISCV_VIRT_VARS.fd` 或 `FIRMWARE_PATH` / `FIRMWARE_VARS_PATH` |
| `mips64le-debian-12-desktop` | `mips64le`（`mips64el`） | `DATA_ROOT/base-images/mips64le/debian-12-desktop.qcow2` | 4C / 2048 MB | glibc 2.36 | `/usr/lib/u-boot/malta64el/u-boot.bin`（`malta` / `5KEc`） | `base-images/mips64le/QEMU_EFI.fd`、`u-boot.bin` 或 `KERNEL_PATH` / `INITRD_PATH` / `KERNEL_APPEND` |
| `loong64-debian-12-desktop` | `loong64`（`loongarch64`） | `DATA_ROOT/base-images/loong64/debian-12-desktop.qcow2` | 4C / 4096 MB | glibc 2.36 | `/usr/share/qemu-efi-loongarch64/QEMU_EFI.fd`（`virt` / `la464`） | `base-images/loong64/QEMU_EFI.fd` 或 `FIRMWARE_PATH` |

说明：
- 用户级交叉打包模板当前预置 `amd64`、`arm64`、`riscv64`；`mips64le` 与 `loong64` 仅预置系统级桌面模板，在左侧「用户级容器」页签选择这两个架构时会正常显示空态提示。
- 系统级镜像需内置并启用 `sshd`（默认登录凭据见 `SystemSshUsername` / `SystemSshPassword`），若需自动挂载构建产物可配置 Guest 内 `/etc/fstab` 将 `mount_tag=artifacts` 的 `9p` 文件系统挂载至 `/mnt/artifacts`。
- `GET /api/templates/{id}/status` 会复用 `DockerQemuSystemProvider.IsArchitectureSupported` 与 `Qcow2DiskService.ResolveBaseImage` 校验架构与路径安全性；基础盘缺失时返回 `ready: false` 及 `detail` 期望路径。

---

## 配置说明

配置文件位于 [src/QDock.Api/appsettings.json](src/QDock.Api/appsettings.json)（`QDock` 节），均可用环境变量覆盖（如 `QDock__DataRoot`、`QDock__RegistryMirror`）：

| 配置项 | 默认值 | 说明 |
| --- | --- | --- |
| `DataRoot` | 空（系统 `LocalApplicationData/QDock`） | 持久化根目录（Windows 下为 `%LOCALAPPDATA%\QDock`） |
| `DockerEndpoint` | 空（自动探测） | Windows 默认 `npipe://./pipe/docker_engine`，Linux 默认 `unix:///var/run/docker.sock` |
| `RegistryMirror` | 空 | Docker Hub 镜像加速地址，自动改写官方与社区镜像引用 |
| `QemuRunnerImage` | `qdock/qemu-runner:latest` | 系统级 QEMU 运行镜像（本地缺失时会尝试拉取） |
| `QmpTimeoutSeconds` | `5` | QMP 常规指令连接/读写超时（秒） |
| `SystemSshUsername` / `SystemSshPassword` | `qdock` / `qdock` | 系统级虚拟机 SSH 桥接凭据（生产环境请修改，日志不输出密码） |
| `SystemSshConnectTimeoutSeconds` | `10` | 系统级 SSH 连接与 Shell 创建超时（秒） |
| `SystemStartupTimeoutSeconds` | `300` | 系统级启动就绪探测超时（秒），超时标记 `Error` 并强制停止容器 |
| `UseSystemProxy` | `true` | 自动探测系统代理并注入构建容器（回环代理自动改写为 `host.docker.internal`） |
| `HttpProxy` / `HttpsProxy` / `NoProxy` | 空 / 空 / `localhost,127.0.0.1,host.docker.internal` | 手动指定容器代理 |
| `MaxMemoryRatio` | `0.75` | 宿主机内存配额比例上限 |
| `MaxSystemInstances` | `2` | 系统级实例并发上限 |
| `UserInstanceIdleMinutes` | `30` | 用户级实例空闲回收阈值（分钟） |
| `SystemInstanceIdleMinutes` | `120` | 系统级实例空闲回收阈值（分钟） |
| `AllowedOrigins` | `http://localhost:5173`, `http://127.0.0.1:5173` | 跨源 Origin 白名单（回环同源默认可信） |
| `AllowedHosts`（顶层） | `localhost;127.0.0.1;[::1]` | ASP.NET Core Host 过滤白名单 |
| `SessionToken` | 空（启动生成随机 Token） | 会话 Token，始终写入 `DATA_ROOT/runtime/session-token` |

Serilog 按天滚动写入 `DATA_ROOT/logs/qdock-YYYYMMDD.log`，默认保留最近 14 天。

---

## 数据目录（DATA_ROOT）

后端启动时自动创建 7 个子目录：

| 目录 | 用途 |
| --- | --- |
| `db/` | SQLite 数据库 `qdock.db`（WAL 模式） |
| `base-images/` | 系统级只读基础盘与可选覆盖固件（只读挂载到容器 `/base`） |
| `overlays/` | 系统级实例 QCOW2 差分盘（`{instanceId}.qcow2`，随实例销毁删除） |
| `artifacts/` | 交互实例与构建任务产物目录（bind mount 到容器 `/workspace/dist` 或 `/artifacts`） |
| `runtime/` | 运行期临时文件与 `session-token` |
| `logs/` | Serilog 滚动日志与构建任务日志 |
| `caches/` | 宿主机缓存目录（当前用户级容器使用 Docker 命名卷 `qdock-cache-{arch}`） |

---

## 接口与通信协议速查

### REST API

除 `GET /api/health` 外，其余接口均需携带 `X-QDock-Token` 请求头（或 `?token=` / `?access_token=` / `Authorization: Bearer`）。

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| `GET` | `/api/health` | 健康检查（数据/日志目录与 Docker 连接状态） |
| `GET` | `/api/templates?arch=&mode=` | 模板列表（支持别名归一化与运行模式过滤） |
| `GET` | `/api/templates/{id}/status` | 镜像/基础盘就绪检测与拉取状态快照 |
| `POST` | `/api/templates/{id}/pull` | 触发用户级模板镜像后台拉取 |
| `GET` | `/api/instances` | 查询未销毁实例列表 |
| `POST` | `/api/instances` | 创建并启动实例（系统级可选传 `artifactJobId` 只读挂载产物） |
| `POST` | `/api/instances/{id}/start` | 启动已停止的实例（系统级自动刷新动态端口并进入 `Starting`） |
| `POST` | `/api/instances/{id}/stop?force=` | 停止实例（系统级优先 QMP `system_powerdown`，超时降级 Docker stop/kill） |
| `DELETE` | `/api/instances/{id}` | 销毁实例并清理容器与差分盘（保留 `artifacts/` 产物，支持取消 `Starting`） |
| `GET` / `POST` | `/api/instances/{id}/snapshots` | 查询 / 创建系统级实例在线快照（QMP HMP `savevm`） |
| `POST` | `/api/instances/{id}/snapshots/{name}/rollback` | 回滚系统级实例至指定快照（QMP HMP `loadvm`） |
| `POST` | `/api/instances/{id}/reset` | 关机态（`Stopped` / `Error`）重建干净差分盘并清空失效快照记录 |
| `POST` / `GET` | `/api/builds`、`/api/builds/{id}`、`/api/builds/{id}/logs`、`POST /api/builds/{id}/cancel` | 一键交叉打包任务提交、查询、历史日志与取消 |
| `GET` | `/api/artifacts`、`/api/artifacts/{id}/download` | 产物台账筛选查询与流式下载 |

### Raw WebSocket

- **`/ws/tty/{instanceId}`**（仅 `Running` 状态）：用户级桥接 Docker Exec TTY，系统级通过 `SSH.NET` 桥接 `ShellStream`。Binary 帧透传原始字节，Text 帧传输 JSON 控制指令（`{"type":"resize","cols":120,"rows":36}`、`{"type":"ping"}` → `{"type":"pong"}`）。
- **`/ws/vnc/{instanceId}`**（仅系统级 `Starting` / `Running`）：后端 `TcpClient` 连接 `127.0.0.1:{VncHostPort}`，双向透传 RFB 二进制帧（内置 websockify）。

### SignalR Hub (`/hubs/workspace`)

| 事件名 | 负载字段（camelCase） | 说明 |
| --- | --- | --- |
| `InstanceStatusChanged` | `instanceId`, `status`, `message` | 实例状态变更 |
| `TemplatePullProgress` | `templateId`, `status`, `progress`, `message` | 镜像拉取进度 |
| `BuildLogReceived` | `jobId`, `line` | 一键打包实时日志 |
| `BuildJobStatusChanged` | `jobId`, `status`, `exitCode`, `artifactCount`, `message` | 打包任务终态/状态变更 |
| `SerialLogReceived` | `instanceId`, `line` | 系统级 `Starting` 阶段串口引导日志（仅实时推送） |
| `HostMetricsUpdated` | `cpuUsage`, `memUsedMb`, `memTotalMb` | 宿主机 CPU（0–100）与内存用量/总量（MB），每 3 秒推送 |

---

## 安全设计

- **回环绑定**：后端默认仅监听 `127.0.0.1:5000`；容器映射端口（VNC / SSH / QMP）统一仅绑定宿主机 `127.0.0.1:0` 动态端口；`/ws/tty` 与 `/ws/vnc` 仅连实例记录的回环端口，拒绝客户端指定目标地址。
- **防跨站劫持（CSWSH）与越权访问**：`LocalSecurityMiddleware` 统一对 `/api`、`/ws`、`/hubs` 校验 `Origin` 白名单（仅回环 Host 信任同源）和 `SessionToken`（固定时间比较）。未配置 `QDock:SessionToken` 时启动自动生成随机 Token 写入 `DATA_ROOT/runtime/session-token`（Linux 权限 `0600`），日志不输出 Token 与 SSH 密码。
- **容器隔离与可追踪标签**：所有运行容器均非特权启动（仅 Linux 下注册 `binfmt_misc` 使用一次性特权容器 `tonistiigi/binfmt`，结束后即刻清理），统一携带标签 `managed-by=qdock` 与 `instance-id`（及 `mode` / `arch` / `purpose`）。

---

## 常见问题排查

1. **`Docker 未连接` 或容器操作报错**
   - Windows：确认 Docker Desktop 已启动并启用 WSL 2 后端（`npipe://./pipe/docker_engine`）。
   - Linux：确认 `dockerd` 已运行且当前用户具备 `/var/run/docker.sock` 读写权限（或通过 `QDock__DockerEndpoint` 指定端点）。
   - 可访问免鉴权的 `http://127.0.0.1:5000/api/health` 查看 `docker.endpoint` 与具体错误。
2. **打开 `http://127.0.0.1:5000/` 提示「QDock 会话校验」或接口返回 `401`**
   - 读取当前进程写入的 `DATA_ROOT/runtime/session-token` 输入解锁，或用 `http://127.0.0.1:5000/?token=<TOKEN>` 打开；未配置固定 `QDock:SessionToken` 时重启后端会生成新 Token。
   - 开发模式下若后端自定义了 `QDock__DataRoot`，启动 `npm run dev` 时需同步传入相同的 `QDock__DataRoot`。
3. **返回 `403 Origin not allowed` 或拒绝非回环 Host**
   - 默认仅信任回环地址同源请求；如需通过其他主机名访问，请显式配置 `QDock:AllowedOrigins` 与顶层 `AllowedHosts`。
4. **用户级镜像拉取慢/失败，或启动异构容器报 `exec format error`**
   - 配置 `QDock:RegistryMirror` 或确认系统代理可用（`UseSystemProxy=true`）。
   - Linux 宿主机需启用带 `F`（fix-binary）标志的 `binfmt_misc` 注册项；Windows 依赖 Docker Desktop 内置 `binfmt`。
5. **系统级桌面提示「基础盘缺失」或找不到 `qdock/qemu-runner:latest`**
   - 按上文表格将 `.qcow2` 基础盘放到 `GET /api/templates/{id}/status` 返回的 `detail` 路径下，并确保本地已构建 `qdock/qemu-runner:latest`。
6. **系统级实例停留在 `Starting` 或超时变为 `Error`**
   - 切换至「桌面」标签查看 `noVNC` 引导画面与串口日志。就绪探测以检测到 `SSH-` Banner 为准，请确认基础镜像已启用 `sshd`；纯软件 TCG 引导桌面通常需 1–3 分钟，硬件较慢时可调大 `QDock:SystemStartupTimeoutSeconds`。
7. **在线快照/回滚返回 `422`**
   - RISC-V64 等使用可写 `pflash`（`RISCV_VIRT_VARS.fd`）的架构在 QEMU 中可能不支持在线 `savevm` / `loadvm`；请先停止实例，点击「重置差分盘」（`POST /api/instances/{id}/reset`）恢复干净初始态。
8. **数据库缺列或 `dotnet build` 文件被占用**
   - 当前使用 `EnsureCreated` 建库（无 EF Core 迁移）；从早期版本升级若缺少列，请备份后删除 `DATA_ROOT/db/qdock.db`（及 `-wal` / `-shm`）重建。
   - 若编译提示 `QDock.Api.exe` 被占用，请先停止运行中的后端进程或使用 `-c Release` 验证。

---

## 实现说明与已知限制

- **Docker 客户端采用 `Docker.DotNet.Enhanced` 4.6.0**：修复了上游 `Docker.DotNet` 3.125.15 在 Windows Docker Desktop npipe 下 exec hijack 握手丢失导致终端无法输入的问题（API 兼容 `net10.0`）。
- **多人同时连接与页面刷新行为**：
  - `ActiveSessionTracker` 按活跃连接数引用计数，多人同时连着同一实例时不会误触发空闲回收。
  - 每次连接 `/ws/tty/{id}` 会创建独立的 Docker `exec` 或 SSH `ShellStream`（各自命令行独立，但共享容器文件系统）；`/ws/vnc/{id}` 以 `{ shared: true }` 共享同一桌面画面与键鼠输入。
  - 刷新页面不会中断后台打包任务或虚拟机启动，重新进入后列表与状态自动同步，但需手动重新点击任务/实例（构建任务会加载历史日志，交互终端为新建 Shell，串口日志仅实时推送无历史回放）。
- **无内置账号与权限隔离**：适合个人本机或可信小团队内网使用，不支持多租户资源隔离。
- **重置差分盘与状态机**：`Stopped` 实例重置差分盘后可直接重启；`Error` 实例重置后清理 `LastError` 与快照记录但保持 `Error` 状态（如需重新运行请销毁后重建）。
- **noVNC 1.7.0 兼容性**：该版本默认 `wsProtocols` 为空数组，可直接对接 `/ws/vnc`；由于其使用了顶层 `await`，`web/vite.config.ts` 已将目标设为 `es2022`。
- **销毁保留产物**：销毁实例仅移除容器与系统级差分盘，不会删除 `DATA_ROOT/artifacts/` 下已产出的文件。

---

## 开发约定

- 后端遵循 4 层结构，跨平台路径统一使用 `Path.Combine`。
- 修改代码后请运行 `dotnet build QDock.slnx` 与 `cd web && npm run build`，确保零错误。
