using System.Threading.RateLimiting;
using Ami.Configuration;
using Ami.Dto;

namespace Ami.Clients;

internal sealed class CloudModelProvider : IModelProvider {
    private readonly IModelProvider transport;
    private readonly Dictionary<string, RouteSettings> known;

    public string Id => "cloudru";
    public string DisplayName => "Cloud.ru";
    public ConcurrencyLimiter Places => transport.Places;

    public CloudModelProvider(IReadOnlyList<RouteSettings> routes, ChatCompletionsProvider? client = null) {
        if (client is not null && client.Id != Id) {
            throw new InvalidDataException();
        }
        known = routes.ToDictionary(route => route.ProviderModel, StringComparer.Ordinal);
        var endpoint = new Uri("https://foundation-models.api.cloud.ru/v1/");
        transport = client ?? new ChatCompletionsProvider(Id, DisplayName, endpoint,
            routes[0].ParallelRequests, routes[0].QueueLength);
    }

    public async Task<IReadOnlyList<ProviderModel>> ListModelsAsync(string key, CancellationToken cancellation) {
        // список определяет наличие модели, описание проверенного маршрута дополняет ее возможности
        IReadOnlyList<ProviderModel> found = await transport.ListModelsAsync(key, cancellation);
        return found.Select(Describe).ToArray();
    }

    internal ProviderModel Describe(ProviderModel model) {
        if (!known.TryGetValue(model.Id, out RouteSettings? route)) {
            return model;
        }
        // не заменяем явный отказ или объявленные ограничения данными из настроек
        if (model.UnavailableReason == "capabilities_unknown" && model.CapabilitiesOmitted) {
            return new ProviderModel(model.Id, route.DisplayName, ["none"], model.ContextWindow ?? 1000000,
                route.CacheConvention, true);
        }
        return model with {
            CacheConvention = route.CacheConvention,
            ContextWindow = model.UnavailableReason is null ? model.ContextWindow ?? 1_000_000 : model.ContextWindow
        };
    }

    public Task<HttpResponseMessage> SendAsync(string key, byte[] payload, CancellationToken cancellation) {
        return transport.SendAsync(key, payload, cancellation);
    }

    public void Dispose() => transport.Dispose();
}
