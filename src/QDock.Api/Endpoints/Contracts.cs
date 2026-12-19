using QDock.Core.Configuration;
using QDock.Core.Domain;

namespace QDock.Api.Endpoints;

public sealed record TemplateResponse(
    string Id,
    string Name,
    string Arch,
    string OsName,
    string OsVersion,
    string? LibcType,
    string? LibcVersion,
    RuntimeMode Mode,
    string ImageRef,
    string ShellPath,
    bool SupportsGui,
    int DefaultCpu,
    long DefaultMemoryMb,
    string? DefaultEntryCmd,
    bool IsEnabled)
{
    public static TemplateResponse From(ImageTemplate template) => new(
        template.Id,
        template.Name,
        template.Arch,
        template.OsName,
        template.OsVersion,
        template.LibcType,
        template.LibcVersion,
        template.Mode,
        template.ImageRef,
        template.ShellPath,
        template.SupportsGui,
        template.DefaultCpu,
        template.DefaultMemoryMb,
        template.DefaultEntryCmd,
        template.IsEnabled);
}

public sealed record TemplatePullAcceptedResponse(
    string TemplateId,
    string ImageRef,
    string Status,
    double Progress,
    string? Message,
    string? Error);

public sealed record InstanceResponse(
    string Id,
    string Name,
    string TemplateId,
    RuntimeMode Mode,
    string Arch,
    InstanceStatus Status,
    string? ContainerId,
    int? SshHostPort,
    int? VncHostPort,
    int? QmpHostPort,
    int CpuCores,
    long MemoryMb,
    DateTimeOffset LastActiveAt,
    string? LastError,
    DateTimeOffset CreatedAt,
    string ArtifactHostPath,
    TemplateResponse? Template)
{
    public static InstanceResponse From(Instance instance, QDockOptions options, ImageTemplate? template = null)
    {
        var resolvedTemplate = template ?? instance.Template;
        return new(
            instance.Id,
            instance.Name,
            instance.TemplateId,
            instance.Mode,
            instance.Arch,
            instance.Status,
            instance.ContainerId,
            instance.SshHostPort,
            instance.VncHostPort,
            instance.QmpHostPort,
            instance.CpuCores,
            instance.MemoryMb,
            instance.LastActiveAt,
            instance.LastError,
            instance.CreatedAt,
            Path.Combine(options.ArtifactsDir, instance.Id),
            resolvedTemplate is null ? null : TemplateResponse.From(resolvedTemplate));
    }
}
