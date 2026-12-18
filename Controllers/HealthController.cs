namespace Ami.Controllers;

internal static class HealthController {
    public static Task GetAsync(HttpContext context) {
        return context.Response.WriteAsJsonAsync(new { ready = true }, context.RequestAborted);
    }
}
