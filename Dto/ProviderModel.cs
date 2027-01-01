namespace Ami.Dto;

internal sealed record ProviderModel(
    string Id,
    string DisplayName,
    IReadOnlyList<string> Efforts,
    int? ContextWindow,
    CacheConvention CacheConvention,
    bool SupportsTools,
    string? UnavailableReason = null,
    bool CapabilitiesOmitted = false,
    int? CompactAt = null,
    bool TextOnly = false,
    bool CustomSettings = false,
    bool ToolsOmitted = false,
    bool SharedName = false) {
    public bool MayEnableTools => SupportsTools || CapabilitiesOmitted || ToolsOmitted;
}
