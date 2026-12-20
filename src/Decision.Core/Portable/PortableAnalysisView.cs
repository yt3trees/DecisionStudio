using System.Text.Json.Serialization;

namespace Decision.Core.Portable;

/// <summary>
/// Wire shape of a portable export analysis, shared by the REST API (<c>/api/pipelines/portable/analyze</c>) and the
/// MCP tool <c>preview_pipeline_export</c>. Property names are fixed with attributes so every serializer emits camelCase.
/// </summary>
public sealed class PortableAnalysisView
{
    [JsonPropertyName("pipelineKey")] public string PipelineKey { get; init; } = string.Empty;
    [JsonPropertyName("pipelineName")] public string PipelineName { get; init; } = string.Empty;
    [JsonPropertyName("description")] public string Description { get; init; } = string.Empty;
    [JsonPropertyName("profiles")] public List<ProfileView> Profiles { get; init; } = [];
    [JsonPropertyName("files")] public List<FileView> Files { get; init; } = [];
    [JsonPropertyName("warnings")] public List<PortableWarning> Warnings { get; init; } = [];
    [JsonPropertyName("approvalActions")] public List<PortableApprovalAction> ApprovalActions { get; init; } = [];
    [JsonPropertyName("aiSteps")] public List<PortableAiStep> AiSteps { get; init; } = [];
    [JsonPropertyName("requirements")] public PortableRequirements Requirements { get; init; } = new();
    [JsonPropertyName("runtime")] public PortableRuntimeInfo Runtime { get; init; } = new();
    [JsonPropertyName("defaultOutputDirectory")] public string DefaultOutputDirectory { get; init; } = string.Empty;

    public sealed class ProfileView
    {
        [JsonPropertyName("key")] public string Key { get; init; } = string.Empty;
        [JsonPropertyName("hasTests")] public bool HasTests { get; init; }
    }

    public sealed class FileView
    {
        [JsonPropertyName("source")] public string Source { get; init; } = string.Empty;
        [JsonPropertyName("destination")] public string Destination { get; init; } = string.Empty;
    }

    public static PortableAnalysisView From(PortableExportPlan plan) => new()
    {
        PipelineKey = plan.PipelineKey,
        PipelineName = plan.PipelineName,
        Description = plan.Description,
        Profiles = plan.Profiles.Select(p => new ProfileView { Key = p.Key, HasTests = p.HasTests }).ToList(),
        Files = plan.Files.Select(f => new FileView { Source = f.Source, Destination = f.RelativeDest }).ToList(),
        Warnings = plan.Warnings,
        ApprovalActions = plan.ApprovalActions,
        AiSteps = plan.AiSteps,
        Requirements = plan.Requirements,
        Runtime = plan.Runtime,
        DefaultOutputDirectory = plan.OutputDirectory
    };
}
