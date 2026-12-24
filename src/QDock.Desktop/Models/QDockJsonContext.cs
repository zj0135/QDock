using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace QDock.Desktop.Models;

/// <summary>
/// 桌面端 REST / WebSocket 消息的系统文本 JSON 源生成上下文（NativeAOT 友好，避免运行时反射）。
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(HealthResponse))]
[JsonSerializable(typeof(DockerHealthInfo))]
[JsonSerializable(typeof(ImageTemplateDto))]
[JsonSerializable(typeof(List<ImageTemplateDto>))]
[JsonSerializable(typeof(TemplateStatusResponse))]
[JsonSerializable(typeof(TemplatePullAcceptedResponse))]
[JsonSerializable(typeof(InstanceDto))]
[JsonSerializable(typeof(List<InstanceDto>))]
[JsonSerializable(typeof(CreateInstanceRequest))]
[JsonSerializable(typeof(InstanceSnapshotDto))]
[JsonSerializable(typeof(List<InstanceSnapshotDto>))]
[JsonSerializable(typeof(CreateSnapshotRequest))]
[JsonSerializable(typeof(RollbackSnapshotResponse))]
[JsonSerializable(typeof(ResetInstanceResponse))]
[JsonSerializable(typeof(BuildJobDto))]
[JsonSerializable(typeof(List<BuildJobDto>))]
[JsonSerializable(typeof(CreateBuildJobRequest))]
[JsonSerializable(typeof(BuildLogsResponse))]
[JsonSerializable(typeof(ArtifactDto))]
[JsonSerializable(typeof(List<ArtifactDto>))]
[JsonSerializable(typeof(TerminalResizeMessage))]
internal sealed partial class QDockJsonContext : JsonSerializerContext;
