namespace Ami.Dto;

internal sealed record CatalogModel(
    ModelIdentity Identity,
    string ProviderName,
    ProviderModel Model,
    string? UnavailableReason,
    bool Verified,
    string MenuName = "",
    bool ShowProvider = true);
