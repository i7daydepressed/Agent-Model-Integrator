namespace Ami.Dto;

internal sealed record ChatAdapterOptions(
    string Alias,
    string ProviderModel,
    CacheConvention CacheConvention,
    string Effort = "none",
    bool SupportsTools = true,
    ChatProtocol? Protocol = null,
    bool TextOnly = false);
