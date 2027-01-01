namespace Ami.Dto;

// эти данные доступны только родительскому приложению
internal sealed record DashboardSnapshot(
    string Outcome,
    DashboardProvider[] Providers,
    bool SearchLinked) {
    public const int PageSize = 5;
    public const int MaxFrame = 1024 * 1024;

    public bool IsValid() {
        if (Outcome == "unavailable") {
            return Providers is { Length: 0 } && !SearchLinked;
        }
        return Outcome is ("ok" or "probe_failed" or "failed" or "stale" or "cancelled") &&
            Providers is { Length: > 0 and <= 16 } && Providers.All(provider =>
                provider is not null && !string.IsNullOrWhiteSpace(provider.Id) &&
                !string.IsNullOrWhiteSpace(provider.Name) && !string.IsNullOrWhiteSpace(provider.Status) &&
                provider.View is not null && provider.View.IsValid() && provider.Id == provider.View.ProviderId &&
                provider.Total >= provider.Matches && provider.Matches >= 0 &&
                provider.Pages == Math.Max(1, (provider.Matches + PageSize - 1) / PageSize) &&
                provider.View.Page < provider.Pages &&
                provider.Models is { Length: <= PageSize } &&
                provider.Models.Length == Math.Min(PageSize, provider.Matches - provider.View.Page * PageSize) &&
                provider.Models.All(model => model is not null && !string.IsNullOrWhiteSpace(model.Id) &&
                    !string.IsNullOrWhiteSpace(model.Name) && (model.Probe is null || model.Probe.IsValid()) &&
                    (model.Token is null || Guid.TryParseExact(model.Token, "N", out _))));
    }
}
