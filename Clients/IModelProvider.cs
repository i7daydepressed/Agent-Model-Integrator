using System.Threading.RateLimiting;
using Ami.Dto;

namespace Ami.Clients;

internal interface IModelProvider : IDisposable {
    string Id { get; }
    string DisplayName { get; }
    ChatProtocol Protocol => ChatProtocol.Default;
    RequestWindow? Window => null;
    ConcurrencyLimiter Places { get; }
    Task<IReadOnlyList<ProviderModel>> ListModelsAsync(string key, CancellationToken cancellation);
    Task<HttpResponseMessage> SendAsync(string key, byte[] payload, CancellationToken cancellation);
}
