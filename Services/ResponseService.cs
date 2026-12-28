using System.Net;
using System.Text.Json.Nodes;
using System.Threading.RateLimiting;
using Ami.Api;
using Ami.Clients;
using Ami.Configuration;
using Ami.Dto;
using Ami.Mappers;

namespace Ami.Services;

internal sealed class ResponseService : IDisposable {
    private readonly Dictionary<string, CloudRuClient> routes = new(StringComparer.Ordinal);
    private readonly ConcurrencyLimiter activeRequests;

    public ResponseService(GatewaySettings settings, string key)
        : this(settings, route => new CloudRuClient(route, key)) {
    }

    internal ResponseService(GatewaySettings settings, Func<RouteSettings, CloudRuClient> createClient) {
        activeRequests = RequestLimits.Create(settings.ActiveRequests);

        foreach (RouteSettings route in settings.Routes) {
            CloudRuClient provider = createClient(route);
            routes.Add(route.Alias, provider);
        }
    }

    public async Task<GatewayError?> RespondAsync(
        JsonObject request,
        HttpResponse response,
        CancellationToken cancellation,
        CancellationToken interrupted) {
        if (request["model"] is not JsonValue model || !model.TryGetValue(out string? alias) ||
            alias is null || !routes.TryGetValue(alias, out CloudRuClient? provider)) {
            return GatewayError.FromInput("unsupported_model");
        }

        // ожидание в очереди одного маршрута не расходует общие места для отправки
        // https://github.com/dotnet/runtime/blob/e90aefe1c96f1632dd6892fb72fc179ef60d64a6/src/libraries/System.Threading.RateLimiting/src/System/Threading/RateLimiting/ConcurrencyLimiter.cs#L115-L193
        using RateLimitLease local = await provider.Places.AcquireAsync(1, cancellation);
        if (!local.IsAcquired) {
            return GatewayError.Busy;
        }
        using RateLimitLease global = activeRequests.AttemptAcquire();
        if (!global.IsAcquired) {
            return GatewayError.Busy;
        }

        PreparedChatRequest prepared = ChatRequestMapper.Prepare(request, provider.Options, cancellation);
        if (prepared.WebSearchUnavailable) {
            response.Headers["X-AMI-Unavailable-Tools"] = "web_search";
        }
        using HttpResponseMessage upstream = await provider.SendAsync(prepared.Payload, cancellation);
        if (upstream.StatusCode != HttpStatusCode.OK) {
            return GatewayError.Provider((int)upstream.StatusCode);
        }

        string? mediaType = upstream.Content.Headers.ContentType?.MediaType;
        if (!string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase)) {
            return GatewayError.Provider(502);
        }
        await using Stream stream = await upstream.Content.ReadAsStreamAsync(cancellation);
        await ChatResponseMapper.WriteResponseAsync(stream, response, prepared, cancellation, interrupted);
        return null;
    }

    public void Dispose() {
        foreach (CloudRuClient route in routes.Values) {
            route.Dispose();
        }
        activeRequests.Dispose();
    }
}
