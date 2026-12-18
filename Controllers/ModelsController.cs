namespace Ami.Controllers;

internal sealed class ModelsController(byte[] catalog) {
    public async Task GetAsync(HttpContext context) {
        context.Response.ContentType = "application/json";
        context.Response.ContentLength = catalog.Length;
        await context.Response.Body.WriteAsync(catalog, context.RequestAborted);
    }
}
