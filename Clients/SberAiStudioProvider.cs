using System.Threading.RateLimiting;
using Ami.Dto;
using Ami.Exceptions;

namespace Ami.Clients;

internal sealed class SberAiStudioProvider : IModelProvider {
    internal const string Large = "GigaChat-4-708B-A41B";
    internal const string Small = "GigaChat-4-37B-A4B";
    internal const string Omni = "GigaChat-3.5-Omni-435B-A28B";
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
        // рабочие значения для клиента, явное ограничение каталога имеет приоритет
        bool omitted = model.CapabilitiesOmitted && model.UnavailableReason == "capabilities_unknown";
        if (model.Id is Large or Small && (omitted || model.UnavailableReason is null)) {
            string label = model.Id == Large ? "GigaChat 4 708B" : "GigaChat 4 37B";
            int window = model.ContextWindow ?? 1_000_000;
            return model with {
                DisplayName = omitted ? label : model.DisplayName,
                CacheConvention = cache,
                ContextWindow = window,
                CompactAt = ModelSettings.Effective(window) >= 258_000 ? 258_000 : null,
                UnavailableReason = null,
                SupportsTools = omitted || model.SupportsTools
            };
        }
        if (model.Id == Omni && omitted) {
            return new ProviderModel(model.Id, "GigaChat 3.5 Omni", ["none"], model.ContextWindow ?? 131_072,
                cache, false, TextOnly: true);
        }
        return model with { CacheConvention = cache };
    }

    public Task<HttpResponseMessage> SendAsync(string key, byte[] payload, CancellationToken cancellation) {
        return transport.SendAsync(key, payload, cancellation);
    }

    public void Dispose() => transport.Dispose();
}
