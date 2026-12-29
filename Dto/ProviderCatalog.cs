namespace Ami.Dto;

internal sealed record ProviderCatalog(
    string ProviderId,
    string ProviderName,
    CatalogStatus Status,
    IReadOnlyList<CatalogModel> Models,
    bool RefreshDeferred = false);
