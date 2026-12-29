using System.Threading.RateLimiting;
using Ami.Dto;

namespace Ami.Clients;

internal sealed class SberAiStudioProvider : IModelProvider {
    internal const string Large = "GigaChat-4-708B-A41B";
    internal const string Small = "GigaChat-4-37B-A4B";
    private readonly ChatCompletionsProvider transport;

    public string Id => "sber";
    public string DisplayName => "Sber AI Studio";
    public ConcurrencyLimiter Places => transport.Places;
    public ChatProtocol Protocol { get; } = new(10_000_000, RequireCallContent: true,
        CheckResponseIdentity: true, SendParallelRestriction: true);

    public SberAiStudioProvider(ChatCompletionsProvider? client = null) {
        if (client is not null && client.Id != Id) {
            throw new InvalidDataException();
        }
        var endpoint = new Uri("https://api.aistudio.giga.chat/v1/");
        transport = client ?? new ChatCompletionsProvider(Id, DisplayName, endpoint, 1, 1);
    }

    public async Task<IReadOnlyList<ProviderModel>> ListModelsAsync(string key, CancellationToken cancellation) {
        IReadOnlyList<ProviderModel> models = await transport.ListModelsAsync(key, cancellation);
        return models.Select(Describe).ToArray();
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
