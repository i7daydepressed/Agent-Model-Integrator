using System.Net;
using System.Threading.RateLimiting;
using Ami.Dto;

namespace Ami.Clients;

// один получатель на весь срок жизни клиента
internal sealed class CustomModelProvider : IModelProvider {
    private readonly ChatCompletionsProvider transport;
    private readonly KeyProviderConfig config;
    public string Id => transport.Id;
    public string DisplayName => config.Name;
    public ConcurrencyLimiter Places => transport.Places;

    public CustomModelProvider(string id, KeyProviderConfig config, ChatCompletionsProvider? client = null) {
        if (!KeyProviderConfig.IsCustom(id) || !config.Valid() || client is not null && client.Id != id) {
            throw new InvalidDataException();
        }
        this.config = config;
        transport = client ?? new ChatCompletionsProvider(id, config.Name, new Uri(config.Address), 1, 4, custom: true);
    }

    public async Task<IReadOnlyList<ProviderModel>> ListModelsAsync(string key, CancellationToken cancellation) {
        try {
            IReadOnlyList<ProviderModel> list = await transport.ListModelsAsync(key, cancellation);
            if (list.Count > 0 || config.ManualModel is null) {
                return list;
            }
        } catch (HttpRequestException error) when (config.ManualModel is not null &&
            error.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented) {
            // ручной ID применяем только при отсутствии каталога
        }
        string id = config.ManualModel!;
        return [new ProviderModel(id, id, ["none"], null, CacheConvention.IncludedInInputAndTotal,
            false, "capabilities_unknown", CapabilitiesOmitted: true)];
    }

    public Task<HttpResponseMessage> SendAsync(string key, byte[] payload, CancellationToken cancellation) {
        return transport.SendAsync(key, payload, cancellation);
    }

    public void Dispose() => transport.Dispose();
}
