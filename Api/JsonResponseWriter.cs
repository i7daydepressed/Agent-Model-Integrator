namespace Ami.Api;

internal static class JsonResponseWriter {
    public static async Task WriteAsync(HttpContext context, byte[] data, CancellationToken cancellation) {
        HttpResponse response = context.Response;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength = data.Length;
        try {
            await response.Body.WriteAsync(data.AsMemory(), cancellation);
        } catch (Exception) {
            // даже до обновления HasStarted часть ответа могла уйти клиенту
            context.Abort();
        }
    }
}
