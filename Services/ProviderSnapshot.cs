using Ami.Dto;

namespace Ami.Services;

internal sealed record ProviderSnapshot(
    Guid Revision,
    CatalogStatus Status,
    IReadOnlyDictionary<string, ProviderModel> Models,
    DateTimeOffset? RefreshedAt);
