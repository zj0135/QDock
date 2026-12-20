#!/usr/bin/env bash
set -euo pipefail

# ==============================================================================
# QDock qemu-runner Entrypoint
# Launches multi-architecture QEMU system emulators or executes utility commands
# (e.g. `docker run --rm qdock/qemu-runner:latest qemu-img ...`).
# ==============================================================================

log() {
    echo "[QDock][qemu-runner] $*"
}

die() {
    echo "[QDock][qemu-runner] ERROR: $*" >&2
    exit 1
}

# Allow direct utility invocation such as:
#   docker run --rm qdock/qemu-runner:latest qemu-img create ...
#   docker run --rm qdock/qemu-runner:latest qemu-system-aarch64 --version
if [[ $# -gt 0 ]]; then
    exec "$@"
fi

# ------------------------------------------------------------------------------
# 1. Read & validate environment variables
# ------------------------------------------------------------------------------
RAW_ARCH="${TARGET_ARCH:-arm64}"
case "${RAW_ARCH,,}" in
    arm64|aarch64)
        ARCH="arm64"
        ;;
    riscv64)
        ARCH="riscv64"
        ;;
    mips64le|mips64el)
        ARCH="mips64le"
        ;;
    loong64|loongarch64)
        ARCH="loong64"
        ;;
    *)
        die "Unsupported TARGET_ARCH='${RAW_ARCH}'. Expected one of: arm64 (aarch64), riscv64, mips64le (mips64el), loong64 (loongarch64)."
        ;;
esac

CPU_CORES="${CPU_CORES:-2}"
if ! [[ "$CPU_CORES" =~ ^[1-9][0-9]*$ ]]; then
    die "Invalid CPU_CORES='${CPU_CORES}'. Must be a positive integer."
fi

MEMORY_MB="${MEMORY_MB:-2048}"
if ! [[ "$MEMORY_MB" =~ ^[1-9][0-9]*$ ]]; then
    die "Invalid MEMORY_MB='${MEMORY_MB}'. Must be a positive integer."
fi

DISPLAY_RES="${DISPLAY_RES:-1280x800}"
if ! [[ "$DISPLAY_RES" =~ ^([1-9][0-9]*)x([1-9][0-9]*)$ ]]; then
    die "Invalid DISPLAY_RES='${DISPLAY_RES}'. Expected <width>x<height>, e.g. 1280x800."
fi
DISP_W="${BASH_REMATCH[1]}"
DISP_H="${BASH_REMATCH[2]}"

BASE_IMAGE_PATH="${BASE_IMAGE_PATH:-}"
DISK_PATH="${DISK_PATH:-/overlays/disk.qcow2}"
FIRMWARE_PATH="${FIRMWARE_PATH:-}"
FIRMWARE_VARS_PATH="${FIRMWARE_VARS_PATH:-}"

VNC_DISPLAY="${VNC_DISPLAY:-:0}"
if [[ "$VNC_DISPLAY" == :* ]]; then
    VNC_LISTEN="0.0.0.0${VNC_DISPLAY}"
else
    VNC_LISTEN="$VNC_DISPLAY"
fi

SSH_HOSTFWD_PORT="${SSH_HOSTFWD_PORT:-22}"
if ! [[ "$SSH_HOSTFWD_PORT" =~ ^[1-9][0-9]*$ ]]; then
    die "Invalid SSH_HOSTFWD_PORT='${SSH_HOSTFWD_PORT}'. Must be a valid TCP port."
fi

QMP_PORT="${QMP_PORT:-4444}"
if ! [[ "$QMP_PORT" =~ ^[1-9][0-9]*$ ]]; then
    die "Invalid QMP_PORT='${QMP_PORT}'. Must be a valid TCP port."
fi

ARTIFACT_DIR="${ARTIFACT_DIR:-/artifacts}"
ARTIFACT_SHARE_MODE="${ARTIFACT_SHARE_MODE:-9p}"
ARTIFACT_SHARE_MODE="${ARTIFACT_SHARE_MODE,,}"
case "$ARTIFACT_SHARE_MODE" in
    9p|vvfat|none) ;;
    *)
        die "Invalid ARTIFACT_SHARE_MODE='${ARTIFACT_SHARE_MODE}'. Expected one of: 9p, vvfat, none."
        ;;
esac

# Optional direct kernel boot parameters (useful for MIPS64LE or custom kernels)
KERNEL_PATH="${KERNEL_PATH:-}"
INITRD_PATH="${INITRD_PATH:-}"
KERNEL_APPEND="${KERNEL_APPEND:-}"
EXTRA_QEMU_ARGS="${EXTRA_QEMU_ARGS:-}"

# ------------------------------------------------------------------------------
# 2. Ensure QCOW2 overlay disk exists (auto-derive from BASE_IMAGE_PATH if needed)
# ------------------------------------------------------------------------------
if [[ ! -f "$DISK_PATH" ]]; then
    if [[ -n "$BASE_IMAGE_PATH" ]]; then
        [[ -f "$BASE_IMAGE_PATH" ]] || die "BASE_IMAGE_PATH '${BASE_IMAGE_PATH}' does not exist."
        mkdir -p "$(dirname "$DISK_PATH")"
        log "Overlay disk '${DISK_PATH}' not found; creating QCOW2 overlay backed by '${BASE_IMAGE_PATH}'..."
        qemu-img create -f qcow2 -F qcow2 -b "$BASE_IMAGE_PATH" "$DISK_PATH"
    else
        die "DISK_PATH '${DISK_PATH}' does not exist and BASE_IMAGE_PATH is not specified."
    fi
fi

# ------------------------------------------------------------------------------
# 3. Firmware discovery helper (never writes to read-only firmware paths)
# ------------------------------------------------------------------------------
find_first_existing() {
    local candidate
    for candidate in "$@"; do
        if [[ -n "$candidate" && -f "$candidate" ]]; then
            echo "$candidate"
            return 0
        fi
    done
    return 1
}

prepare_writable_nvram() {
    local vars_template="$1"
    local arch_tag="$2"
    local nvram_dir="/tmp/qdock-nvram"
    mkdir -p "$nvram_dir"
    local vars_copy="${nvram_dir}/${arch_tag}-vars.fd"
    cp -f "$vars_template" "$vars_copy"
    chmod u+w "$vars_copy"
    echo "$vars_copy"
}

RESOLVED_FIRMWARE=""
RESOLVED_VARS=""
QEMU_CMD=()
DISK_DEVICE="virtio-blk-pci"
ARTIFACT_ATTACHED="none"

# ------------------------------------------------------------------------------
# 4. Assemble architecture-specific QEMU command
# ------------------------------------------------------------------------------
case "$ARCH" in
    arm64)
        QEMU_CMD=(
            qemu-system-aarch64
            -machine "virt,gic-version=max"
            -cpu max
            -smp "$CPU_CORES"
            -m "$MEMORY_MB"
        )

        if [[ -n "$FIRMWARE_PATH" ]]; then
            [[ -f "$FIRMWARE_PATH" ]] || die "Specified FIRMWARE_PATH '${FIRMWARE_PATH}' does not exist."
            RESOLVED_FIRMWARE="$FIRMWARE_PATH"
        else
            RESOLVED_FIRMWARE="$(find_first_existing \
                "/base/arm64/QEMU_EFI.fd" \
                "/usr/share/qemu-efi-aarch64/QEMU_EFI.fd" \
                "/usr/share/AAVMF/AAVMF_CODE.fd" || true)"
        fi
        [[ -n "$RESOLVED_FIRMWARE" ]] || die "No ARM64 UEFI firmware found. Set FIRMWARE_PATH or mount /base/arm64/QEMU_EFI.fd."

        # Use -bios so the read-only firmware image is never modified and works with any valid .fd size.
        QEMU_CMD+=(-bios "$RESOLVED_FIRMWARE")

        QEMU_CMD+=(
            -device "virtio-gpu-pci,xres=${DISP_W},yres=${DISP_H}"
            -device qemu-xhci
            -device usb-kbd
            -device usb-tablet
            -device virtio-rng-pci
            -drive "id=rootdisk,file=${DISK_PATH},format=qcow2,if=none"
            -device virtio-blk-pci,drive=rootdisk
            -netdev "user,id=net0,hostfwd=tcp:0.0.0.0:${SSH_HOSTFWD_PORT}-:22"
            -device virtio-net-pci,netdev=net0
        )
        ;;

    riscv64)
        QEMU_CMD=(
            qemu-system-riscv64
            -machine virt
            -smp "$CPU_CORES"
            -m "$MEMORY_MB"
        )

        if [[ -n "$FIRMWARE_PATH" ]]; then
            [[ -f "$FIRMWARE_PATH" ]] || die "Specified FIRMWARE_PATH '${FIRMWARE_PATH}' does not exist."
            RESOLVED_FIRMWARE="$FIRMWARE_PATH"
        else
            RESOLVED_FIRMWARE="$(find_first_existing \
                "/base/riscv64/QEMU_EFI.fd" \
                "/base/riscv64/RISCV_VIRT_CODE.fd" \
                "/usr/share/qemu-efi-riscv64/RISCV_VIRT_CODE.fd" \
                "/usr/lib/riscv64-linux-gnu/opensbi/generic/fw_dynamic.bin" \
                "/usr/share/qemu/opensbi-riscv64-generic-fw_dynamic.bin" || true)"
        fi

        if [[ -n "$RESOLVED_FIRMWARE" ]]; then
            if [[ "$RESOLVED_FIRMWARE" == *RISCV_VIRT_CODE.fd ]]; then
                # EDK2 RISC-V UEFI uses pflash (unit=0 readonly CODE, unit=1 writable VARS copy)
                # while QEMU's built-in OpenSBI boots automatically as stage-1 firmware.
                VARS_TEMPLATE="$(find_first_existing \
                    "$FIRMWARE_VARS_PATH" \
                    "/base/riscv64/RISCV_VIRT_VARS.fd" \
                    "/usr/share/qemu-efi-riscv64/RISCV_VIRT_VARS.fd" || true)"
                QEMU_CMD+=(-drive "if=pflash,format=raw,unit=0,readonly=on,file=${RESOLVED_FIRMWARE}")
                if [[ -n "$VARS_TEMPLATE" ]]; then
                    RESOLVED_VARS="$(prepare_writable_nvram "$VARS_TEMPLATE" "riscv64")"
                    QEMU_CMD+=(-drive "if=pflash,format=raw,unit=1,file=${RESOLVED_VARS}")
                fi
            else
                QEMU_CMD+=(-bios "$RESOLVED_FIRMWARE")
            fi
        fi

        QEMU_CMD+=(
            -device "virtio-gpu-pci,xres=${DISP_W},yres=${DISP_H}"
            -device qemu-xhci
            -device usb-kbd
            -device usb-tablet
            -device virtio-rng-pci
            -drive "id=rootdisk,file=${DISK_PATH},format=qcow2,if=none"
            -device virtio-blk-pci,drive=rootdisk
            -netdev "user,id=net0,hostfwd=tcp:0.0.0.0:${SSH_HOSTFWD_PORT}-:22"
            -device virtio-net-pci,netdev=net0
        )
        ;;

    mips64le)
        QEMU_CMD=(
            qemu-system-mips64el
            -machine malta
            -cpu 5KEc
            -smp "$CPU_CORES"
            -m "$MEMORY_MB"
        )

        # MIPS64LE Malta commonly boots with KERNEL_PATH (+ optional INITRD_PATH / KERNEL_APPEND),
        # or via U-Boot / BIOS firmware if FIRMWARE_PATH or /base/mips64le/QEMU_EFI.fd is provided.
        if [[ -n "$FIRMWARE_PATH" ]]; then
            [[ -f "$FIRMWARE_PATH" ]] || die "Specified FIRMWARE_PATH '${FIRMWARE_PATH}' does not exist."
            RESOLVED_FIRMWARE="$FIRMWARE_PATH"
        else
            RESOLVED_FIRMWARE="$(find_first_existing \
                "/base/mips64le/QEMU_EFI.fd" \
                "/base/mips64le/u-boot.bin" \
                "/usr/lib/u-boot/malta64el/u-boot.bin" || true)"
        fi
        if [[ -n "$RESOLVED_FIRMWARE" ]]; then
            QEMU_CMD+=(-bios "$RESOLVED_FIRMWARE")
        fi

        QEMU_CMD+=(
            -vga std
            -device qemu-xhci
            -device usb-kbd
            -device usb-tablet
            -drive "id=rootdisk,file=${DISK_PATH},format=qcow2,if=none"
            -device virtio-blk-pci,drive=rootdisk
            -netdev "user,id=net0,hostfwd=tcp:0.0.0.0:${SSH_HOSTFWD_PORT}-:22"
            -device virtio-net-pci,netdev=net0
        )
        ;;

    loong64)
        QEMU_CMD=(
            qemu-system-loongarch64
            -machine virt
            -cpu la464
            -smp "$CPU_CORES"
            -m "$MEMORY_MB"
        )

        if [[ -n "$FIRMWARE_PATH" ]]; then
            [[ -f "$FIRMWARE_PATH" ]] || die "Specified FIRMWARE_PATH '${FIRMWARE_PATH}' does not exist."
            RESOLVED_FIRMWARE="$FIRMWARE_PATH"
        else
            RESOLVED_FIRMWARE="$(find_first_existing \
                "/base/loong64/QEMU_EFI.fd" \
                "/usr/share/qemu-efi-loongarch64/QEMU_EFI.fd" || true)"
        fi
        [[ -n "$RESOLVED_FIRMWARE" ]] || die "No LoongArch64 UEFI firmware found. Set FIRMWARE_PATH or mount /base/loong64/QEMU_EFI.fd."

        QEMU_CMD+=(-bios "$RESOLVED_FIRMWARE")

        QEMU_CMD+=(
            -device "virtio-gpu-pci,xres=${DISP_W},yres=${DISP_H}"
            -device qemu-xhci
            -device usb-kbd
            -device usb-tablet
            -device virtio-rng-pci
            -drive "id=rootdisk,file=${DISK_PATH},format=qcow2,if=none"
            -device virtio-blk-pci,drive=rootdisk
            -netdev "user,id=net0,hostfwd=tcp:0.0.0.0:${SSH_HOSTFWD_PORT}-:22"
            -device virtio-net-pci,netdev=net0
        )
        ;;
esac

# Optional direct kernel boot parameters
if [[ -n "$KERNEL_PATH" ]]; then
    [[ -f "$KERNEL_PATH" ]] || die "Specified KERNEL_PATH '${KERNEL_PATH}' does not exist."
    QEMU_CMD+=(-kernel "$KERNEL_PATH")
fi
if [[ -n "$INITRD_PATH" ]]; then
    [[ -f "$INITRD_PATH" ]] || die "Specified INITRD_PATH '${INITRD_PATH}' does not exist."
    QEMU_CMD+=(-initrd "$INITRD_PATH")
fi
if [[ -n "$KERNEL_APPEND" ]]; then
    QEMU_CMD+=(-append "$KERNEL_APPEND")
fi

# ------------------------------------------------------------------------------
# 5. Optional read-only artifact sharing (/artifacts -> Guest /mnt/artifacts)
# ------------------------------------------------------------------------------
if [[ "$ARTIFACT_SHARE_MODE" != "none" && -d "$ARTIFACT_DIR" ]]; then
    case "$ARTIFACT_SHARE_MODE" in
        9p)
            QEMU_CMD+=(
                -fsdev "local,id=artifacts,path=${ARTIFACT_DIR},security_model=none,readonly=on"
                -device "virtio-9p-pci,fsdev=artifacts,mount_tag=artifacts"
            )
            ARTIFACT_ATTACHED="9p (${ARTIFACT_DIR} -> mount_tag=artifacts)"
            ;;
        vvfat)
            QEMU_CMD+=(
                -drive "id=artifacts_vvfat,file=fat:ro:${ARTIFACT_DIR},format=raw,if=none,readonly=on"
                -device "${DISK_DEVICE},drive=artifacts_vvfat"
            )
            ARTIFACT_ATTACHED="vvfat (fat:ro:${ARTIFACT_DIR})"
            ;;
    esac
fi

# ------------------------------------------------------------------------------
# 6. Common VNC, QMP TCP, and serial console arguments
# ------------------------------------------------------------------------------
QEMU_CMD+=(
    -vnc "$VNC_LISTEN"
    -qmp "tcp:0.0.0.0:${QMP_PORT},server=on,wait=off"
    -serial stdio
    -monitor none
)

# Optional extra QEMU arguments (whitespace-delimited)
if [[ -n "$EXTRA_QEMU_ARGS" ]]; then
    # shellcheck disable=SC2206
    EXTRA_ARGS_ARR=($EXTRA_QEMU_ARGS)
    QEMU_CMD+=("${EXTRA_ARGS_ARR[@]}")
fi

# ------------------------------------------------------------------------------
# 7. Print startup summary and exec QEMU
# ------------------------------------------------------------------------------
log "============================================================"
log "Target Arch   : ${ARCH} (raw: ${RAW_ARCH})"
log "Resources     : ${CPU_CORES} vCPU / ${MEMORY_MB} MB RAM / Display ${DISPLAY_RES}"
log "Disk Path     : ${DISK_PATH}"
if [[ -n "$BASE_IMAGE_PATH" ]]; then
    log "Base Image    : ${BASE_IMAGE_PATH}"
fi
log "Firmware      : ${RESOLVED_FIRMWARE:-<none>}"
if [[ -n "$RESOLVED_VARS" ]]; then
    log "NVRAM Vars    : ${RESOLVED_VARS} (writable copy)"
fi
log "Endpoints     : VNC=${VNC_LISTEN} | SSH_HOSTFWD=0.0.0.0:${SSH_HOSTFWD_PORT}->22 | QMP=0.0.0.0:${QMP_PORT}"
log "Artifacts     : ${ARTIFACT_ATTACHED}"
log "============================================================"
log "Exec command  : ${QEMU_CMD[*]}"

exec "${QEMU_CMD[@]}"
