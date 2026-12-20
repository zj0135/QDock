# QDock Multi-Architecture QEMU Runner (`qdock/qemu-runner`)

QDock 系统级桌面测试轨道（`SystemModeDesktop`）专用的 `linux/amd64` 非特权容器镜像。容器内置多架构全系统 QEMU 模拟器（TCG 纯软件翻译）、`qemu-img` 以及各架构 UEFI / OpenSBI / U-Boot 引导固件，无需宿主机安装 `qemu-img`、`binfmt_misc` 或 `/dev/kvm`。

## 1. 构建镜像

在仓库根目录执行：

```bash
docker build --platform linux/amd64 -t qdock/qemu-runner:latest docker/qemu-runner
```

镜像基于 `debian:trixie-slim`（QEMU 10.x），内置以下核心工具：

- `qemu-img`
- `qemu-system-aarch64`（ARM64）
- `qemu-system-riscv64`（RISC-V64）
- `qemu-system-mips64el`（MIPS64LE）
- `qemu-system-loongarch64`（LoongArch64）
- `tini`（PID 1 信号转发与僵尸进程回收）

## 2. 目录挂载约定

| 容器路径 | 推荐权限 | 说明 |
| :--- | :--- | :--- |
| `/base` | 只读（`:ro`） | 挂载宿主机 `DATA_ROOT/base-images`，存放只读基础 QCOW2 盘与可选自定义固件（如 `arm64/ubuntu-24.04-desktop.qcow2`）。 |
| `/overlays` | 读写（`:rw`） | 挂载宿主机 `DATA_ROOT/overlays`，存放各实例独立的写时复制 QCOW2 差分盘。 |
| `/artifacts` | 只读（`:ro`，可选） | 挂载待测试的构建产物目录，通过 `virtio-9p`（默认，`mount_tag=artifacts`）或 `vvfat` 透传给 Guest OS（推荐挂载至 `/mnt/artifacts`）。 |

## 3. 端口与安全隔离约定

容器内 QEMU 服务均绑定在容器网络命名空间的 `0.0.0.0` 上，由 QDock 后端通过 Docker 端口映射严格限制仅暴露到宿主机回环地址 `127.0.0.1`：

| 容器端口 | 用途 | 推荐宿主机映射 |
| :--- | :--- | :--- |
| `5900/tcp` | VNC（RFB 图形输出，默认 `:0`） | `-p 127.0.0.1:0:5900` |
| `22/tcp` | SLIRP `hostfwd` 转发至 Guest OS `22` 端口（SSH） | `-p 127.0.0.1:0:22` |
| `4444/tcp` | QMP JSON-RPC TCP 控制接口 | `-p 127.0.0.1:0:4444` |

容器标准输出（stdout）直接承接 QEMU `-serial stdio` 串口引导日志，供 `QDock.Worker` 通过 Docker Logs 流式采集推送。

## 4. 支持的环境变量

| 环境变量 | 默认值 | 说明 |
| :--- | :--- | :--- |
| `TARGET_ARCH` | `arm64` | 目标架构，支持别名归一化：`arm64`/`aarch64`、`riscv64`、`mips64le`/`mips64el`、`loong64`/`loongarch64`。 |
| `CPU_CORES` | `2` | 分配给虚拟机的 vCPU 核心数（正整数）。 |
| `MEMORY_MB` | `2048` | 分配给虚拟机的内存大小，单位 MB（正整数）。 |
| `DISPLAY_RES` | `1280x800` | Virtio GPU 显示分辨率（`<宽>x<高>`，适用于支持 `virtio-gpu-pci` 的架构）。 |
| `BASE_IMAGE_PATH` | *(空)* | 只读基础 QCOW2 盘路径（如 `/base/arm64/ubuntu-24.04-desktop.qcow2`）。当 `DISK_PATH` 不存在时自动在容器内执行 `qemu-img create -f qcow2 -F qcow2 -b "$BASE_IMAGE_PATH" "$DISK_PATH"` 派生差分盘。 |
| `DISK_PATH` | `/overlays/disk.qcow2` | 虚拟机启动挂载的 QCOW2 差分盘路径。 |
| `FIRMWARE_PATH` | *(自动探测)* | 显式指定固件路径；未设置时按架构优先级自动探测。 |
| `FIRMWARE_VARS_PATH` | *(自动探测)* | 可选的 UEFI NVRAM 变量模板路径（仅需可写 `pflash` vars 时生效，运行时自动复制到 `/tmp/qdock-nvram/`，绝不写入只读固件目录）。 |
| `VNC_DISPLAY` | `:0` | VNC 显示号或监听地址；以 `:` 开头时自动补全为 `0.0.0.0:<N>`。 |
| `SSH_HOSTFWD_PORT` | `22` | 容器内 SLIRP 监听端口，转发到 Guest OS 的 TCP `22` 端口。 |
| `QMP_PORT` | `4444` | 容器内 QMP JSON-RPC TCP 监听端口。 |
| `ARTIFACT_DIR` | `/artifacts` | 容器内产物共享目录路径；仅当该目录存在且 `ARTIFACT_SHARE_MODE != none` 时附加共享设备。 |
| `ARTIFACT_SHARE_MODE` | `9p` | 产物共享方式：`9p`（`virtio-9p-pci`, `mount_tag=artifacts`, `readonly=on`）、`vvfat`（`fat:ro:<dir>` 降级只读虚拟盘）或 `none`。 |
| `KERNEL_PATH` | *(空)* | 可选直接引导内核路径（`-kernel`，常用于 MIPS64LE 或自定义内核）。 |
| `INITRD_PATH` | *(空)* | 可选 initrd 路径（`-initrd`）。 |
| `KERNEL_APPEND` | *(空)* | 可选内核启动参数（`-append`）。 |
| `EXTRA_QEMU_ARGS` | *(空)* | 附加给 QEMU 的额外命令行参数（空格分隔）。 |

## 5. 各架构固件探测顺序

| 架构 | 模拟器与主板 | 固件自动探测优先级 |
| :--- | :--- | :--- |
| `arm64` | `qemu-system-aarch64` (`-M virt,gic-version=max`, `-cpu max`) | 1. `FIRMWARE_PATH`<br>2. `/base/arm64/QEMU_EFI.fd`<br>3. `/usr/share/qemu-efi-aarch64/QEMU_EFI.fd`<br>4. `/usr/share/AAVMF/AAVMF_CODE.fd` |
| `riscv64` | `qemu-system-riscv64` (`-M virt`) | 1. `FIRMWARE_PATH`<br>2. `/base/riscv64/QEMU_EFI.fd`<br>3. `/base/riscv64/RISCV_VIRT_CODE.fd`<br>4. `/usr/share/qemu-efi-riscv64/RISCV_VIRT_CODE.fd`（搭配复制到 `/tmp/qdock-nvram/` 的 `RISCV_VIRT_VARS.fd` 与内置 OpenSBI）<br>5. `/usr/lib/riscv64-linux-gnu/opensbi/generic/fw_dynamic.bin`<br>6. `/usr/share/qemu/opensbi-riscv64-generic-fw_dynamic.bin` |
| `mips64le` | `qemu-system-mips64el` (`-M malta`, `-cpu 5KEc`) | 1. `FIRMWARE_PATH`<br>2. `/base/mips64le/QEMU_EFI.fd`<br>3. `/base/mips64le/u-boot.bin`<br>4. `/usr/lib/u-boot/malta64el/u-boot.bin`（可配合 `KERNEL_PATH`/`INITRD_PATH`/`KERNEL_APPEND` 直接引导内核） |
| `loong64` | `qemu-system-loongarch64` (`-M virt`, `-cpu la464`) | 1. `FIRMWARE_PATH`<br>2. `/base/loong64/QEMU_EFI.fd`<br>3. `/usr/share/qemu-efi-loongarch64/QEMU_EFI.fd` |

## 6. 常用命令示例

### 6.1 直接调用 `qemu-img` 派生或检查差分盘（供 `Qcow2DiskService` 复用）

当 `docker run` 传入命令参数时，入口脚本会直接透传执行（`exec "$@"`）：

```bash
# 创建基础盘（仅测试用）
docker run --rm --platform linux/amd64 \
  -v /path/to/base-images:/base \
  qdock/qemu-runner:latest \
  qemu-img create -f qcow2 /base/arm64/test-base.qcow2 1G

# 派生差分盘
docker run --rm --platform linux/amd64 \
  -v /path/to/base-images:/base:ro \
  -v /path/to/overlays:/overlays \
  qdock/qemu-runner:latest \
  qemu-img create -f qcow2 -F qcow2 -b /base/arm64/test-base.qcow2 /overlays/inst-01.qcow2

# 查看差分盘 backing file 信息
docker run --rm --platform linux/amd64 \
  -v /path/to/overlays:/overlays:ro \
  qdock/qemu-runner:latest \
  qemu-img info /overlays/inst-01.qcow2
```

### 6.2 启动 ARM64 系统级容器并测试 VNC / QMP / SSH

```bash
docker run -d --name qdock-arm64-smoke \
  --platform linux/amd64 \
  --label managed-by=qdock \
  --label instance-id=smoke-arm64 \
  -p 127.0.0.1:0:5900 \
  -p 127.0.0.1:0:22 \
  -p 127.0.0.1:0:4444 \
  -v /path/to/base-images:/base:ro \
  -v /path/to/overlays:/overlays \
  -v /path/to/artifacts:/artifacts:ro \
  -e TARGET_ARCH=arm64 \
  -e CPU_CORES=2 \
  -e MEMORY_MB=2048 \
  -e BASE_IMAGE_PATH=/base/arm64/ubuntu-24.04-desktop.qcow2 \
  -e DISK_PATH=/overlays/smoke-arm64.qcow2 \
  qdock/qemu-runner:latest

# 查看宿主机动态分配的回环端口
docker port qdock-arm64-smoke

# 查看配置摘要与实时 UEFI/内核串口日志
docker logs -f qdock-arm64-smoke
```

### 6.3 QMP / VNC 连通性验证

- **VNC**：连接 `127.0.0.1:<VncHostPort>`，应立即收到 `RFB 003.008` 握手头。
- **QMP**：连接 `127.0.0.1:<QmpHostPort>`，应立即收到 `{"QMP": ...}` 问候 JSON；依次发送：
  ```json
  {"execute":"qmp_capabilities"}
  {"execute":"query-status"}
  {"execute":"quit"}
  ```
  `query-status` 返回 `{"return": {"running": true, ...}}`，发送 `quit` 后 QEMU 优雅退出。
- **SSH**：Guest OS 引导完成后，通过 `ssh -p <SshHostPort> <user>@127.0.0.1` 连接。
