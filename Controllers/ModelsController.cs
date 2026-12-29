using System.Text.Json;
using Ami.Api;
using Ami.Dto;

namespace Ami.Controllers;

internal sealed class ModelsController(
    Func<byte[]> catalog,
    Func<IReadOnlyList<ProviderCatalog>>? providers = null) {
    public ModelsController(byte[] catalog) : this(() => catalog) {
    }

    public Task GetAsync(HttpContext context) {
        return JsonResponseWriter.WriteAsync(context, catalog(), context.RequestAborted);
    }

    // публикуем только данные выбора, без клиентов, адресов и учетных записей
    public Task GetCatalogAsync(HttpContext context) {
        if (providers is null) {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }
        var entries = providers().Select(provider => new {
            provider_id = provider.ProviderId,
            display_name = provider.ProviderName,
            status = JsonNamingPolicy.SnakeCaseLower.ConvertName(provider.Status.ToString()),
            refresh_deferred = provider.RefreshDeferred,
            models = provider.Models.Select(row => new {
                id = row.Model.Id,
                display_name = row.Model.DisplayName,
                efforts = row.Model.Efforts,
                context_window = row.Model.ContextWindow,
                supports_tools = row.Model.SupportsTools,
                unavailable_reason = row.UnavailableReason,
                verified = row.Verified
            })
        });
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new { providers = entries });
        return JsonResponseWriter.WriteAsync(context, body, context.RequestAborted);
    }
}
