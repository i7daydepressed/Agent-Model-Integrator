using System.Net;
using System.Text.Json.Nodes;
using System.Threading.RateLimiting;
using Ami.Api;
using Ami.Configuration;
using Ami.Protocol;

namespace Ami.Services;

internal sealed class Gateway : IDisposable
{
    private readonly Dictionary<string, CloudRoute> routes = new(StringComparer.Ordinal);
    private readonly ConcurrencyLimiter handlers;
    private readonly ConcurrencyLimiter activeRequests;
    private readonly TimeSpan timeout;

    public Gateway(GatewaySettings settings, string key)
    {
        timeout = TimeSpan.FromSeconds(settings.RequestTimeoutSeconds);
        handlers = CloudRoute.CreateLimit(settings.MaxHandlers);
        activeRequests = CloudRoute.CreateLimit(settings.ActiveRequests);

        foreach (RouteSettings route in settings.Routes)
        {
            var provider = new CloudRoute(route, key);
            routes.Add(route.Alias, provider);
        }
    }

    public async Task RespondAsync(HttpContext context, CancellationToken stopping)
    {
        // ограничиваем память еще до чтения тела и выделения объектов истории
        using RateLimitLease handler = handlers.AttemptAcquire();
        if (!handler.IsAcquired)
        {
            await GatewayError.Busy.SendAsync(context);
            return;
        }

        CancellationToken disconnected = context.RequestAborted;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(disconnected, stopping);
        deadline.CancelAfter(timeout);
        GatewayError? error;
        try
        {
            error = await ProcessAsync(context, deadline.Token);
        }
        catch (Exception) when (disconnected.IsCancellationRequested || stopping.IsCancellationRequested)
        {
            context.Abort();
            return;
        }
        catch (Exception exception)
        {
            // исключение транспорта может содержать адрес, заголовки или фрагмент тела
            error = GatewayError.FromException(exception);
        }
        if (error is not null)
        {
            await error.SendAsync(context);
        }
    }

    private async Task<GatewayError?> ProcessAsync(HttpContext context, CancellationToken cancellation)
    {
        JsonObject request = await RequestBody.ReadAsync(context.Request, cancellation);
        if (request["model"] is not JsonValue model || !model.TryGetValue(out string? alias) ||
            alias is null || !routes.TryGetValue(alias, out CloudRoute? provider))
        {
            return GatewayError.FromInput("unsupported_model");
        }

        // ожидание в очереди одного маршрута не расходует общие места для отправки
        // https://github.com/dotnet/runtime/blob/e90aefe1c96f1632dd6892fb72fc179ef60d64a6/src/libraries/System.Threading.RateLimiting/src/System/Threading/RateLimiting/ConcurrencyLimiter.cs#L115-L193
        using RateLimitLease local = await provider.Places.AcquireAsync(1, cancellation);
        if (!local.IsAcquired)
        {
            return GatewayError.Busy;
        }
        using RateLimitLease global = activeRequests.AttemptAcquire();
        if (!global.IsAcquired)
        {
            return GatewayError.Busy;
        }

        PreparedChatRequest prepared = ChatAdapter.Prepare(request, provider.Options, cancellation);
        if (prepared.WebSearchUnavailable)
        {
            context.Response.Headers["X-AMI-Unavailable-Tools"] = "web_search";
        }
        using HttpResponseMessage upstream = await provider.SendAsync(prepared.Payload, cancellation);
        if (upstream.StatusCode != HttpStatusCode.OK)
        {
            return GatewayError.Provider((int)upstream.StatusCode);
        }

        string? mediaType = upstream.Content.Headers.ContentType?.MediaType;
        if (!string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            return GatewayError.Provider(502);
        }
        await using Stream stream = await upstream.Content.ReadAsStreamAsync(cancellation);
        await ChatAdapter.WriteResponseAsync(stream, context.Response, prepared, cancellation, context.RequestAborted);
        return null;
    }

    public void Dispose()
    {
        foreach (CloudRoute route in routes.Values)
        {
            route.Dispose();
        }
        activeRequests.Dispose();
        handlers.Dispose();
    }
}
