using System.Threading.RateLimiting;
using Ami.Dto;
using Ami.Exceptions;

namespace Ami.Clients;

internal sealed class SberAiStudioProvider : IModelProvider {
    internal const string Large = "GigaChat-4-708B-A41B";
    internal const string Small = "GigaChat-4-37B-A4B";
    private readonly ChatCompletionsProvider transport;
    private readonly SemaphoreSlim catalog = new(1, 1);

    public string Id => "sber";
    public string DisplayName => "Sber AI Studio";
    public RequestWindow Window { get; }
    public ConcurrencyLimiter Places => transport.Places;
    public ChatProtocol Protocol { get; } = new(10_000_000, RequireCallContent: true,
        CheckResponseIdentity: true, SendParallelRestriction: true);

    public SberAiStudioProvider(
        ChatCompletionsProvider? client = null,
        TimeProvider? time = null,
        Func<TimeSpan, CancellationToken, Task>? wait = null) {
        if (client is not null && client.Id != Id) {
            throw new InvalidDataException();
        }
        Window = new RequestWindow(25, TimeSpan.FromMinutes(1), time, wait);
        var endpoint = new Uri("https://api.aistudio.giga.chat/v1/");
        transport = client ?? new ChatCompletionsProvider(Id, DisplayName, endpoint, 1, 1);
    }

    public async Task<IReadOnlyList<ProviderModel>> ListModelsAsync(string key, CancellationToken cancellation) {
        // при повторном обновлении даем отмененному GET освободить место, занятый чат не прерываем
        await catalog.WaitAsync(cancellation);
        try {
            using RateLimitLease local = Places.AttemptAcquire();
            if (!local.IsAcquired) {
                throw new CatalogBusyException();
            }
            IReadOnlyList<ProviderModel> models = await transport.ListModelsAsync(key, Window, cancellation);
            return models.Select(Describe).ToArray();
        } finally {
            catalog.Release();
        }
    }

    internal static ProviderModel Describe(ProviderModel model) {
        // в справке AI Studio правило ненулевого кеша указано только для 708B
        CacheConvention cache = model.Id == Large
            ? CacheConvention.SeparateFromInputAndTotal
            : CacheConvention.Unconfirmed;
        if (model.Id is Large or Small && model.CapabilitiesOmitted && model.UnavailableReason == "capabilities_unknown") {
            string label = model.Id == Large ? "GigaChat 4 708B" : "GigaChat 4 37B";
            return new ProviderModel(model.Id, label, ["none"], model.ContextWindow, cache, true);
        }
        return model with { CacheConvention = cache };
    }

    public Task<HttpResponseMessage> SendAsync(string key, byte[] payload, CancellationToken cancellation) {
        return transport.SendAsync(key, payload, cancellation);
    }

    public void Dispose() => transport.Dispose();
}
