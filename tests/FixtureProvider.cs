using System.Threading.RateLimiting;
using Ami.Clients;
using Ami.Dto;

namespace Ami.Tests;

internal sealed class FixtureProvider(
    IModelProvider transport,
    Func<string, CancellationToken, Task<IReadOnlyList<ProviderModel>>> load) : IModelProvider {
    public string Id => transport.Id;
    public string DisplayName => transport.DisplayName;
    public Func<CancellationToken, Task<HttpResponseMessage>>? Reply { get; set; }
    public RequestWindow? Window { get; init; }
    public ConcurrencyLimiter Places => transport.Places;

    public Task<IReadOnlyList<ProviderModel>> ListModelsAsync(string key, CancellationToken cancellation) {
        return load(key, cancellation);
    }

    public Task<HttpResponseMessage> SendAsync(string key, byte[] payload, CancellationToken cancellation) {
        return Reply?.Invoke(cancellation) ?? transport.SendAsync(key, payload, cancellation);
    }

    public void Dispose() => transport.Dispose();
}
