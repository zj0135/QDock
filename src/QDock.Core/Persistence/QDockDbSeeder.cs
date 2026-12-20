using Microsoft.EntityFrameworkCore;
using QDock.Core.Domain;

namespace QDock.Core.Persistence;

public static class QDockDbSeeder
{
    public static async Task InitializeAsync(QDockDbContext db, CancellationToken ct = default)
    {
        await db.Database.EnsureCreatedAsync(ct);

        // WAL is persisted in the database file; synchronous=NORMAL is applied per connection
        // by SqliteConnectionPragmaInterceptor. Both PRAGMAs are harmless to repeat here.
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);
        await db.Database.ExecuteSqlRawAsync("PRAGMA synchronous=NORMAL;", ct);

        var existingIds = await db.ImageTemplates
            .AsNoTracking()
            .Select(x => x.Id)
            .ToHashSetAsync(ct);

        var missing = DefaultTemplates
            .Where(t => !existingIds.Contains(t.Id))
            .ToList();

        if (missing.Count > 0)
        {
            db.ImageTemplates.AddRange(missing);
            await db.SaveChangesAsync(ct);
        }
    }

    private static ImageTemplate[] DefaultTemplates =>
    [
        new()
        {
            Id = "amd64-debian-11",
            Name = "Debian 11 (AMD64 · glibc 2.31)",
            Arch = "amd64",
            OsName = "Debian",
            OsVersion = "11",
            LibcType = "glibc",
            LibcVersion = "2.31",
            Mode = RuntimeMode.UserModeBuild,
            ImageRef = "debian:11-slim",
            ShellPath = "/bin/bash",
            SupportsGui = false,
            DefaultCpu = 2,
            DefaultMemoryMb = 2048
        },
        new()
        {
            Id = "amd64-ubuntu-2004",
            Name = "Ubuntu 20.04 LTS (AMD64 · glibc 2.31)",
            Arch = "amd64",
            OsName = "Ubuntu",
            OsVersion = "20.04",
            LibcType = "glibc",
            LibcVersion = "2.31",
            Mode = RuntimeMode.UserModeBuild,
            ImageRef = "ubuntu:20.04",
            ShellPath = "/bin/bash",
            SupportsGui = false,
            DefaultCpu = 2,
            DefaultMemoryMb = 2048
        },
        new()
        {
            Id = "amd64-ubuntu-2204",
            Name = "Ubuntu 22.04 LTS (AMD64 · glibc 2.35)",
            Arch = "amd64",
            OsName = "Ubuntu",
            OsVersion = "22.04",
            LibcType = "glibc",
            LibcVersion = "2.35",
            Mode = RuntimeMode.UserModeBuild,
            ImageRef = "ubuntu:22.04",
            ShellPath = "/bin/bash",
            SupportsGui = false,
            DefaultCpu = 2,
            DefaultMemoryMb = 2048
        },
        new()
        {
            Id = "amd64-ubuntu-2404",
            Name = "Ubuntu 24.04 LTS (AMD64 · glibc 2.39)",
            Arch = "amd64",
            OsName = "Ubuntu",
            OsVersion = "24.04",
            LibcType = "glibc",
            LibcVersion = "2.39",
            Mode = RuntimeMode.UserModeBuild,
            ImageRef = "ubuntu:24.04",
            ShellPath = "/bin/bash",
            SupportsGui = false,
            DefaultCpu = 2,
            DefaultMemoryMb = 2048
        },
        new()
        {
            Id = "amd64-alpine-320",
            Name = "Alpine 3.20 (AMD64 · musl 1.2.5)",
            Arch = "amd64",
            OsName = "Alpine",
            OsVersion = "3.20",
            LibcType = "musl",
            LibcVersion = "1.2.5",
            Mode = RuntimeMode.UserModeBuild,
            ImageRef = "alpine:3.20",
            ShellPath = "/bin/sh",
            SupportsGui = false,
            DefaultCpu = 2,
            DefaultMemoryMb = 1024
        },
        new()
        {
            Id = "arm64-debian-11",
            Name = "Debian 11 (ARM64 · glibc 2.31)",
            Arch = "arm64",
            OsName = "Debian",
            OsVersion = "11",
            LibcType = "glibc",
            LibcVersion = "2.31",
            Mode = RuntimeMode.UserModeBuild,
            ImageRef = "debian:11-slim",
            ShellPath = "/bin/bash",
            SupportsGui = false,
            DefaultCpu = 2,
            DefaultMemoryMb = 2048
        },
        new()
        {
            Id = "arm64-ubuntu-2004",
            Name = "Ubuntu 20.04 LTS (ARM64 · glibc 2.31)",
            Arch = "arm64",
            OsName = "Ubuntu",
            OsVersion = "20.04",
            LibcType = "glibc",
            LibcVersion = "2.31",
            Mode = RuntimeMode.UserModeBuild,
            ImageRef = "ubuntu:20.04",
            ShellPath = "/bin/bash",
            SupportsGui = false,
            DefaultCpu = 2,
            DefaultMemoryMb = 2048
        },
        new()
        {
            Id = "arm64-ubuntu-2204",
            Name = "Ubuntu 22.04 LTS (ARM64 · glibc 2.35)",
            Arch = "arm64",
            OsName = "Ubuntu",
            OsVersion = "22.04",
            LibcType = "glibc",
            LibcVersion = "2.35",
            Mode = RuntimeMode.UserModeBuild,
            ImageRef = "ubuntu:22.04",
            ShellPath = "/bin/bash",
            SupportsGui = false,
            DefaultCpu = 2,
            DefaultMemoryMb = 2048
        },
        new()
        {
            Id = "arm64-ubuntu-2404",
            Name = "Ubuntu 24.04 LTS (ARM64 · glibc 2.39)",
            Arch = "arm64",
            OsName = "Ubuntu",
            OsVersion = "24.04",
            LibcType = "glibc",
            LibcVersion = "2.39",
            Mode = RuntimeMode.UserModeBuild,
            ImageRef = "ubuntu:24.04",
            ShellPath = "/bin/bash",
            SupportsGui = false,
            DefaultCpu = 2,
            DefaultMemoryMb = 2048
        },
        new()
        {
            Id = "arm64-alpine-320",
            Name = "Alpine 3.20 (ARM64 · musl 1.2.5)",
            Arch = "arm64",
            OsName = "Alpine",
            OsVersion = "3.20",
            LibcType = "musl",
            LibcVersion = "1.2.5",
            Mode = RuntimeMode.UserModeBuild,
            ImageRef = "alpine:3.20",
            ShellPath = "/bin/sh",
            SupportsGui = false,
            DefaultCpu = 2,
            DefaultMemoryMb = 1024
        },
        new()
        {
            Id = "riscv64-alpine-320",
            Name = "Alpine 3.20 (RISC-V64 · musl 1.2.5)",
            Arch = "riscv64",
            OsName = "Alpine",
            OsVersion = "3.20",
            LibcType = "musl",
            LibcVersion = "1.2.5",
            Mode = RuntimeMode.UserModeBuild,
            ImageRef = "alpine:3.20",
            ShellPath = "/bin/sh",
            SupportsGui = false,
            DefaultCpu = 2,
            DefaultMemoryMb = 1024
        },
        new()
        {
            Id = "riscv64-ubuntu-2404",
            Name = "Ubuntu 24.04 LTS (RISC-V64 · glibc 2.39)",
            Arch = "riscv64",
            OsName = "Ubuntu",
            OsVersion = "24.04",
            LibcType = "glibc",
            LibcVersion = "2.39",
            Mode = RuntimeMode.UserModeBuild,
            ImageRef = "ubuntu:24.04",
            ShellPath = "/bin/bash",
            SupportsGui = false,
            DefaultCpu = 2,
            DefaultMemoryMb = 2048
        },
        new()
        {
            Id = "arm64-ubuntu-2404-desktop",
            Name = "Ubuntu 24.04 Desktop (ARM64 · glibc 2.39)",
            Arch = "arm64",
            OsName = "Ubuntu Desktop",
            OsVersion = "24.04",
            LibcType = "glibc",
            LibcVersion = "2.39",
            Mode = RuntimeMode.SystemModeDesktop,
            ImageRef = "arm64/ubuntu-24.04-desktop.qcow2",
            ShellPath = "/bin/bash",
            SupportsGui = true,
            DefaultCpu = 4,
            DefaultMemoryMb = 4096
        },
        new()
        {
            Id = "riscv64-ubuntu-2404-desktop",
            Name = "Ubuntu 24.04 Desktop (RISC-V64 · glibc 2.39)",
            Arch = "riscv64",
            OsName = "Ubuntu Desktop",
            OsVersion = "24.04",
            LibcType = "glibc",
            LibcVersion = "2.39",
            Mode = RuntimeMode.SystemModeDesktop,
            ImageRef = "riscv64/ubuntu-24.04-desktop.qcow2",
            ShellPath = "/bin/bash",
            SupportsGui = true,
            DefaultCpu = 4,
            DefaultMemoryMb = 4096
        },
        new()
        {
            Id = "mips64le-debian-12-desktop",
            Name = "Debian 12 Desktop (MIPS64LE · glibc 2.36)",
            Arch = "mips64le",
            OsName = "Debian Desktop",
            OsVersion = "12",
            LibcType = "glibc",
            LibcVersion = "2.36",
            Mode = RuntimeMode.SystemModeDesktop,
            ImageRef = "mips64le/debian-12-desktop.qcow2",
            ShellPath = "/bin/bash",
            SupportsGui = true,
            DefaultCpu = 4,
            DefaultMemoryMb = 2048
        },
        new()
        {
            Id = "loong64-debian-12-desktop",
            Name = "Debian 12 Desktop (LoongArch64 · glibc 2.36)",
            Arch = "loong64",
            OsName = "Debian Desktop",
            OsVersion = "12",
            LibcType = "glibc",
            LibcVersion = "2.36",
            Mode = RuntimeMode.SystemModeDesktop,
            ImageRef = "loong64/debian-12-desktop.qcow2",
            ShellPath = "/bin/bash",
            SupportsGui = true,
            DefaultCpu = 4,
            DefaultMemoryMb = 4096
        }
    ];
}
