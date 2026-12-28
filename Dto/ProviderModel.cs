namespace Ami.Dto;

internal sealed record ProviderModel(
    string Id,
    string DisplayName,
    IReadOnlyList<string> Efforts,
    int? ContextWindow,
    CacheConvention CacheConvention,
    bool SupportsTools,
    string? UnavailableReason = null,
    bool CapabilitiesOmitted = false);
