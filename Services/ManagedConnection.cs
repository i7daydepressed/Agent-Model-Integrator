using Ami.Clients;
using Ami.Configuration;

namespace Ami.Services;

internal sealed class ManagedConnection {
    private readonly Uri? modelEndpoint;
    private readonly Uri? searchEndpoint;
    public const string Cloud = "cloudru";
    public ConnectionRegistry Registry { get; }
    public SearchBindings Searches { get; }
    public bool Configured => Registry.Configured(Cloud);

    public ManagedConnection(
        string directory,
        IProviderVault vault,
        GatewaySettings settings,
        Uri? modelEndpoint = null,
        Uri? searchEndpoint = null) {
        this.modelEndpoint = modelEndpoint;
        this.searchEndpoint = searchEndpoint;
        var store = new ConnectionSettingsStore(directory);
        Registry = new ConnectionRegistry(vault, store);
        var confirmed = settings.Routes.Select(route => route.ProviderModel).ToHashSet(StringComparer.Ordinal);
        Registry.Reconcile(Cloud, confirmed, "exa");
        Searches = new SearchBindings(Registry, TimeProvider.System);
    }

    public ResponseService CreateResponseService(GatewaySettings settings) {
        return new ResponseService(settings, CreateClient, this);
    }

    private CloudRuClient CreateClient(RouteSettings route) {
        return new CloudRuClient(route, null, modelEndpoint);
    }

    public WebSearchService CreateSearchService() {
        var client = searchEndpoint is null ? new ExaSearchClient() : new ExaSearchClient(searchEndpoint);
        return new WebSearchService(Searches, client);
    }
}
