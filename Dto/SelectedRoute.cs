using Ami.Clients;

namespace Ami.Dto;

// снимок выбора не содержит ключа, перед отправкой сверяется редакция подключения
internal sealed record SelectedRoute(
    ModelSelection Selection,
    ProviderModel Model,
    IModelProvider Provider,
    Guid Revision,
    string? ApplicationId = null);
