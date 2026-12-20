# QDock Multi-Architecture System-Mode QEMU Runner (linux/amd64)
# Runs full-system QEMU emulators (ARM64, RISC-V64, MIPS64LE, LoongArch64)
# in unprivileged TCG mode without host binfmt_misc, /dev/kvm, or host qemu-img.

FROM debian:trixie-slim

LABEL org.opencontainers.image.title="QDock QEMU Runner" \
      org.opencontainers.image.description="Multi-architecture system-mode QEMU runner (aarch64, riscv64, mips64el, loongarch64) for QDock" \
      org.opencontainers.image.vendor="QDock"

ENV DEBIAN_FRONTEND=noninteractive

RUN apt-get update \
    && apt-get install -y --no-install-recommends \
        bash \
        ca-certificates \
        tini \
        qemu-system-arm \
        qemu-system-mips \
        qemu-system-misc \
        qemu-utils \
        qemu-efi-aarch64 \
        qemu-efi-riscv64 \
        qemu-efi-loongarch64 \
        opensbi \
        seabios \
        u-boot-qemu \
        ipxe-qemu \
    && rm -rf /var/lib/apt/lists/* \
    && for bin in qemu-img qemu-system-aarch64 qemu-system-riscv64 qemu-system-mips64el qemu-system-loongarch64; do \
         command -v "$bin" >/dev/null 2>&1 || { echo "Missing required binary: $bin" >&2; exit 1; }; \
       done \
    && for fw in \
         /usr/share/qemu-efi-aarch64/QEMU_EFI.fd \
         /usr/share/qemu-efi-riscv64/RISCV_VIRT_CODE.fd \
         /usr/share/qemu-efi-riscv64/RISCV_VIRT_VARS.fd \
         /usr/share/qemu-efi-loongarch64/QEMU_EFI.fd \
         /usr/lib/riscv64-linux-gnu/opensbi/generic/fw_dynamic.bin \
         /usr/lib/u-boot/malta64el/u-boot.bin; do \
         test -f "$fw" || { echo "Missing required firmware: $fw" >&2; exit 1; }; \
       done \
    && mkdir -p /base /overlays /tmp/qdock-nvram

COPY entrypoint.sh /usr/local/bin/entrypoint.sh

# Normalize line endings to LF (Windows build safety) and set executable permission
RUN sed -i 's/\r$//' /usr/local/bin/entrypoint.sh \
    && chmod +x /usr/local/bin/entrypoint.sh

# 5900: VNC (RFB) | 22: SLIRP hostfwd to Guest SSH | 4444: QMP JSON-RPC TCP
EXPOSE 5900 22 4444

ENTRYPOINT ["/usr/bin/tini", "--", "/usr/local/bin/entrypoint.sh"]
