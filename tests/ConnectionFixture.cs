using Ami.Configuration;
using Ami.Dto;
using Ami.Services;

namespace Ami.Tests;

internal static class ConnectionFixture {
    public static Task<int> RunAsync() {
        string? directory = Environment.GetEnvironmentVariable("AMI_TEST_STATE");
        if (directory is null || !Path.IsPathFullyQualified(directory)) {
            return Task.FromResult(2);
        }
        int model = GatewaySettings.NumberFromEnvironment("AMI_TEST_UPSTREAM", 0, 1024, 65535);
        int search = GatewaySettings.NumberFromEnvironment("AMI_TEST_SEARCH", 0, 1024, 65535);
        if (model == 0 || search == 0) {
            return Task.FromResult(2);
        }
        var endpoint = new Uri($"http://127.0.0.1:{model}/v1/chat/completions");
        var recipient = new Uri($"http://127.0.0.1:{search}/mcp");
        GatewaySettings defaults = GatewaySettings.Load();
        RouteSettings first = defaults.Routes[0];
        var second = new RouteSettings {
            Alias = "fixture-second",
            ProviderModel = "Fixture/Second",
            DisplayName = "Second",
            CacheConvention = first.CacheConvention,
            ParallelRequests = 2,
            QueueLength = 1
        };
        var settings = new GatewaySettings {
            Routes = [first, second],
            ActiveRequests = defaults.ActiveRequests,
            MaxHandlers = defaults.MaxHandlers,
            RequestTimeoutSeconds = defaults.RequestTimeoutSeconds
        };
        settings.Validate();
        const string cloud = ManagedConnection.Cloud;
        ConnectionRegistry? registry = null;
        return ManagedService.RunAsync(directory, settings, null, Connect, Handle);

        ManagedConnection Connect() {
            var vault = new MemoryVault();
            var existing = new ConnectionSettingsStore(directory).Load();
            if (existing.TryGetValue(cloud, out var saved)) {
                // при перезапуске воспроизводим запись учебного хранилища в памяти
                vault.Write(cloud, saved.Revision.ToString("N") + ".fixture-service");
            }
            var connection = new ManagedConnection(directory, vault, settings, endpoint, recipient);
            registry = connection.Registry;
            if (!existing.ContainsKey(cloud)) {
                registry.ReplaceKey(cloud, "fixture-service");
            }
            connection.Searches.BindClient("fixture-response-a", "fixture-mcp-a");
            connection.Searches.BindClient("fixture-response-b", "fixture-mcp-b");
            return connection;
        }

        bool Handle(string command) {
            if (registry is null) {
                return false;
            }
            switch (command) {
                case "allow" or "deny":
                    registry.SetSearch(new ModelIdentity(cloud, first.ProviderModel), command == "allow");
                    break;
                case "allow-second" or "deny-second":
                    registry.SetSearch(new ModelIdentity(cloud, second.ProviderModel), command == "allow-second");
                    break;
                case "rotate":
                    registry.ReplaceKey(cloud, "fixture-rotated");
                    break;
                case "remove":
                    registry.RemoveKey(cloud);
                    break;
                default:
                    return false;
            }
            return true;
        }
    }
}
