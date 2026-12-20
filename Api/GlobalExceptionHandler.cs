namespace Ami.Api;

internal sealed class GlobalExceptionHandler {
    private readonly RequestDelegate next;
    private readonly CancellationToken stopping;

    public GlobalExceptionHandler(RequestDelegate next, CancellationToken stopping) {
        this.next = next;
        this.stopping = stopping;
    }

    public async Task InvokeAsync(HttpContext context) {
        try {
            await next(context);
        } catch (Exception exception) {
            // дописывать JSON после начала потока нельзя, его завершением управляет ChatResponseMapper
            if (context.Response.HasStarted || context.RequestAborted.IsCancellationRequested ||
                stopping.IsCancellationRequested) {
                context.Abort();
                return;
            }

            // заголовки незавершенного ответа и исходный текст ошибки не должны попасть к клиенту
            context.Response.Clear();
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            GatewayError error = GatewayError.FromException(exception);
            await error.SendAsync(context);
        }
    }
}
