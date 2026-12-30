namespace Ami.Dto;

// эти данные доступны только родительскому приложению
internal sealed record DashboardSnapshot(
    string Outcome,
    DashboardProvider[] Providers,
    int Page,
    int Pages,
    bool SearchLinked) {
    public const int PageSize = 12;
    public const int MaxFrame = 128 * 1024;

    public bool IsValid() {
        if (Outcome == "unavailable") {
            return Providers is { Length: 0 } && Page == 0 && Pages == 1 && !SearchLinked;
        }
        return Outcome is ("ok" or "probe_failed" or "failed" or "stale" or "cancelled") && Page >= 0 && Page < Pages &&
            Providers is { Length: > 0 and <= 16 } && Providers.All(provider =>
                provider is not null && !string.IsNullOrWhiteSpace(provider.Id) &&
                !string.IsNullOrWhiteSpace(provider.Name) && !string.IsNullOrWhiteSpace(provider.Status) &&
                provider.Models is { Length: <= PageSize } && provider.Total >= provider.Models.Length &&
                provider.Models.All(model => model is not null && !string.IsNullOrWhiteSpace(model.Id) &&
                    !string.IsNullOrWhiteSpace(model.Name) &&
                    (model.Token is null || Guid.TryParseExact(model.Token, "N", out _))));
    }
}
