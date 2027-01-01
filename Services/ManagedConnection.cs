using System.Text.Json.Nodes;
using Ami.Clients;
using Ami.Codex;
using Ami.Configuration;
using Ami.Dto;

namespace Ami.Services;

internal sealed class ManagedConnection : IDisposable {
    private readonly CodexModelCatalogAdapter adapter;
    private readonly Uri? searchEndpoint;
    private readonly int? compactAt;
    public const string Cloud = "cloudru";
    public ConnectionRegistry Registry { get; }
    public ModelCatalogService Catalog { get; }
    public SearchBindings Searches { get; }
    private readonly CodexModelSelection selection;
    public bool Configured => Catalog.Configured;

    public ManagedConnection(
        string directory,
        IProviderVault vault,
        GatewaySettings settings,
        IEnumerable<IModelProvider>? providers = null,
        Uri? searchEndpoint = null,
        Func<string, KeyProviderConfig, ChatCompletionsProvider>? testClient = null) {
        this.searchEndpoint = searchEndpoint;
        IModelProvider[]? clients = providers?.ToArray();
        var store = new ConnectionSettingsStore(directory, clients?.Select(client => client.Id));
        Registry = new ConnectionRegistry(vault, store);
        adapter = new CodexModelCatalogAdapter(settings.Routes);
        selection = new CodexModelSelection(adapter);
        compactAt = GatewaySettings.ReadCompactionLimit();
        clients ??= [new CloudModelProvider(settings.Routes), new SberAiStudioProvider()];
        Catalog = new ModelCatalogService(Registry, clients, testClient);
        Searches = new SearchBindings(Registry, TimeProvider.System);
    }

    public byte[] CodexCatalog() => adapter.Build(Catalog.ListFor(DashboardApplication.Codex), compactAt);

    internal DashboardSettings? DescribeSettings(CatalogModel entry) {
        int? threshold = adapter.Threshold(entry, compactAt);
        return Catalog.DescribeSettings(entry, threshold);
    }

    public SelectionResult Select(JsonObject request, string alias) {
        lock (Registry.Gate) {
            if (!Configured) {
                return SelectionResult.Reject(SelectionError.NotConfigured);
            }
            return selection.Resolve(request, alias, Catalog.Version,
                () => Catalog.ListFor(DashboardApplication.Codex),
                model => Catalog.ResolveFor(model, DashboardApplication.Codex));
        }
    }

    // очередь не дает права использовать удаленную модель или новую редакцию ключа
    public Task<HttpResponseMessage>? Send(
        SelectedRoute route,
        byte[] payload,
        CancellationToken cancellation) {
        lock (Registry.Gate) {
            SelectedRoute? current = route.ApplicationId is string client
                ? Catalog.ResolveFor(route.Selection, client).Route
                : Catalog.Resolve(route.Selection).Route;
            if (current is null || current.Revision != route.Revision ||
                current.Model.CacheConvention != route.Model.CacheConvention ||
                current.Model.SupportsTools != route.Model.SupportsTools || current.Model.TextOnly != route.Model.TextOnly) {
                return null;
            }
            string? key = Registry.ReadKey(route.Selection.ProviderId, route.Revision);
            cancellation.ThrowIfCancellationRequested();
            return key is null ? null : route.Provider.SendAsync(key, payload, cancellation);
        }
    }

    public WebSearchService CreateSearchService() {
        var client = searchEndpoint is null ? new ExaSearchClient() : new ExaSearchClient(searchEndpoint);
        return new WebSearchService(Searches, client);
    }

    public void Dispose() => Catalog.Dispose();
}
