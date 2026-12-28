using Ami.Api;

namespace Ami.Controllers;

internal sealed class ModelsController(Func<byte[]> catalog) {
    public ModelsController(byte[] catalog) : this(() => catalog) {
    }

    public Task GetAsync(HttpContext context) {
        return JsonResponseWriter.WriteAsync(context, catalog(), context.RequestAborted);
    }
}
