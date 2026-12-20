using Ami.Api;

namespace Ami.Controllers;

internal static class HealthController {
    private static readonly byte[] Ready = """{"ready":true}"""u8.ToArray();

    public static Task GetAsync(HttpContext context) {
        return JsonResponseWriter.WriteAsync(context, Ready, context.RequestAborted);
    }
}
