using Ami.Clients;
using Ami.Configuration;
using Ami.Services;

namespace Ami.Tests;

internal static class CatalogFixture {
    public static Task<int> RunAsync() {
        string? directory = Environment.GetEnvironmentVariable("AMI_TEST_STATE");
        string? only = Environment.GetEnvironmentVariable("AMI_TEST_ONLY");
        int cloud = GatewaySettings.NumberFromEnvironment("AMI_TEST_CLOUD", 0, 1024, 65535);
        int sber = GatewaySettings.NumberFromEnvironment("AMI_TEST_SBER", 0, 1024, 65535);
        if (directory is null || !Path.IsPathFullyQualified(directory) || cloud == 0 || sber == 0 ||
            only is not (null or "cloudru" or "sber" or "none" or "studio")) {
            return Task.FromResult(2);
        }

        bool studio = only == "studio";
        if (studio) {
            only = null;
        }
        var settings = new GatewaySettings {
            Routes = GatewaySettings.Load().Routes,
            ActiveRequests = 4,
            MaxHandlers = 8,
            RequestTimeoutSeconds = 4
        };
        settings.Validate();
        ManagedConnection? connection = null;
        return ManagedService.RunAsync(directory, settings, null, Connect, HandleAsync, loadCatalog: true);

        ManagedConnection Connect() {
            var vault = new MemoryVault();
            var existing = new ConnectionSettingsStore(directory).Load();
            var cloudClient = new ChatCompletionsProvider("cloudru", "Cloud.ru", new Uri($"http://127.0.0.1:{cloud}/v1/"), 1, 1);
            var sberClient = new ChatCompletionsProvider("sber", "Sber AI Studio", new Uri($"http://127.0.0.1:{sber}/v1/"), 1, 1);
            IModelProvider[] clients = studio
                ? [new CloudModelProvider(settings.Routes, cloudClient), new SberAiStudioProvider(sberClient)]
                : [cloudClient, sberClient];
            foreach (var client in clients) {
                if (existing.TryGetValue(client.Id, out var saved) && (only is null || only == client.Id)) {
                    vault.Write(client.Id, saved.Revision.ToString("N") + ".fixture-" + client.Id);
                }
            }

            var recipient = new Uri($"http://127.0.0.1:{cloud}/mcp");
            connection = new ManagedConnection(directory, vault, settings, clients, recipient);
            foreach (var client in clients) {
                if (!existing.ContainsKey(client.Id) && (only is null || only == client.Id)) {
                    connection.Registry.ReplaceKey(client.Id, "fixture-" + client.Id);
                }
            }
            return connection;
        }

        async Task<bool> HandleAsync(string command, CancellationToken cancellation) {
            if (connection is null || command.Split('-') is not [string action, "cloudru" or "sber"]) {
                return false;
            }
            string id = command[(action.Length + 1)..];
            switch (action) {
                case "refresh":
                    await connection.Catalog.RefreshAsync(id, cancellation);
                    break;
                case "rotate":
                    connection.Registry.ReplaceKey(id, "fixture-" + id + "-rotated");
                    break;
                case "remove":
                    connection.Registry.RemoveKey(id);
                    break;
                default:
                    return false;
            }
            return true;
        }
    }
}
