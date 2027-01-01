namespace Ami.Dto;

internal sealed record DashboardSettings(
    ModelSettings Current,
    int? Maximum,
    bool Custom,
    bool NeedsMode,
    bool CanUseTools,
    bool TextOnly);
