namespace QDock.Core.Runtime;

/// <summary>
/// Normalizes architecture aliases (e.g. aarch64/arm64, x86_64/amd64) to Docker's platform names.
/// </summary>
public static class ArchitectureNormalizer
{
    public static string Normalize(string arch) => arch.Trim().ToLowerInvariant() switch
    {
        "aarch64" or "arm64" => "arm64",
        "x86_64" or "amd64" => "amd64",
        "riscv64" => "riscv64",
        "mips64le" or "mips64el" => "mips64le",
        "loong64" or "loongarch64" => "loong64",
        var other => other
    };
}
