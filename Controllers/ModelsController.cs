using Ami.Api;

namespace Ami.Controllers;

internal sealed class ModelsController(byte[] catalog) {
    public Task GetAsync(HttpContext context) {
        return JsonResponseWriter.WriteAsync(context, catalog, context.RequestAborted);
    }
}
