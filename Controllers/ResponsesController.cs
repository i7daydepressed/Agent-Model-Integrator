using System.Text.Json.Nodes;
using System.Threading.RateLimiting;
using Ami.Api;
using Ami.Configuration;
using Ami.Services;

namespace Ami.Controllers;

internal sealed class ResponsesController : IDisposable {
    private readonly ResponseService service;
    private readonly ConcurrencyLimiter handlers;
    private readonly TimeSpan timeout;
    private readonly CancellationToken stopping;

    public ResponsesController(
        ResponseService service,
        GatewaySettings settings,
        CancellationToken stopping) {
        this.service = service;
        this.stopping = stopping;
        handlers = RequestLimits.Create(settings.MaxHandlers);
        timeout = TimeSpan.FromSeconds(settings.RequestTimeoutSeconds);
    }

    public async Task PostAsync(HttpContext context) {
        // ограничиваем память еще до чтения тела и выделения объектов истории
        using RateLimitLease handler = handlers.AttemptAcquire();
        if (!handler.IsAcquired) {
            await GatewayError.Busy.SendAsync(context);
            return;
        }

        CancellationToken disconnected = context.RequestAborted;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(disconnected, stopping);
        deadline.CancelAfter(timeout);
        GatewayError? error;
        try {
            JsonObject request = await RequestBody.ReadAsync(context.Request, deadline.Token);
            error = await service.RespondAsync(request, context.Response, deadline.Token, disconnected);
        } catch (Exception) when (disconnected.IsCancellationRequested || stopping.IsCancellationRequested) {
            context.Abort();
            return;
        } catch (Exception exception) {
            // исключение транспорта может содержать адрес, заголовки или фрагмент тела
            error = GatewayError.FromException(exception);
        }
        if (error is not null) {
            await error.SendAsync(context);
        }
    }

    public void Dispose() {
        handlers.Dispose();
    }
}
