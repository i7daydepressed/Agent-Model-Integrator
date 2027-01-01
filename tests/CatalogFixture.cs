using Ami.Clients;
using Ami.Configuration;
using Ami.Services;
using Ami.Dto;

namespace Ami.Tests;

internal static class CatalogFixture {
    public static Task<int> RunAsync() {
        string? directory = Environment.GetEnvironmentVariable("AMI_TEST_STATE");
        string? only = Environment.GetEnvironmentVariable("AMI_TEST_ONLY");
        int cloud = GatewaySettings.NumberFromEnvironment("AMI_TEST_CLOUD", 0, 1024, 65535);
        int sber = GatewaySettings.NumberFromEnvironment("AMI_TEST_SBER", 0, 1024, 65535);
        if (directory is null || !Path.IsPathFullyQualified(directory) || cloud == 0 || sber == 0 ||
            only is not (null or "cloudru" or "sber" or "none" or "studio" or "quota")) {
            return Task.FromResult(2);
        }

        bool quota = only == "quota";
        bool studio = only == "studio" || quota;
        var clock = new QuotaClock();
        if (studio) {
            only = null;
        }
        var settings = new GatewaySettings {
            Routes = GatewaySettings.Load().Routes,
            ActiveRequests = quota ? 1 : 4,
            MaxHandlers = 8,
            RequestTimeoutSeconds = 4
        };
        settings.Validate();
        ManagedConnection? connection = null;
        int attempts = 0;
        var vault = new MemoryVault();
        bool testAccess = Environment.GetEnvironmentVariable("AMI_TEST_KEY_ERROR") == "1";
        return ManagedService.RunAsync(directory, settings, null, Connect, HandleAsync, loadCatalog: true,
            confirmOwner: ConfirmTestOwner, restore: testAccess ? RestoreTestKey : null);

        Task<KeyProblem> RestoreTestKey(string provider, CancellationToken stop) {
            stop.ThrowIfCancellationRequested();
            if (provider != vault.DeniedProvider) {
                return Task.FromResult(new KeyProblem(KeyStage.Access));
            }
            vault.DeniedProvider = null;
            return Task.FromResult(default(KeyProblem));
        }

        async Task<bool> ConfirmTestOwner(CancellationToken cancellation) {
            // эта замена доступна только в тестовой сборке с MemoryVault
            int number = ++attempts;
            await Task.Delay(number == 2 ? 300 : 30, cancellation);
            if (testAccess && number == 3) {
                vault.DeniedProvider = "cloudru";
            }
            return number switch { 1 or 4 => false, _ => true };
        }

        // даже при ошибке адреса тестовый процесс ходит только к локальным имитаторам
        ChatCompletionsProvider LocalClient(string id, KeyProviderConfig config) {
            string variable = config.Address switch {
                "https://third.example/v1/" => "AMI_TEST_THIRD",
                "https://other.example/v1/" => "AMI_TEST_OTHER",
                _ => throw new InvalidDataException()
            };
            int port = GatewaySettings.NumberFromEnvironment(variable, 0, 1024, 65535);
            if (port == 0) {
                throw new InvalidDataException();
            }
            return new ChatCompletionsProvider(id, config.Name, new Uri($"http://127.0.0.1:{port}/v1/"), 1, 1);
        }

        ManagedConnection Connect() {
            var existing = new ConnectionSettingsStore(directory).Load();
            var cloudClient = new ChatCompletionsProvider("cloudru", "Cloud.ru", new Uri($"http://127.0.0.1:{cloud}/v1/"), 1, 1);
            var sberClient = new ChatCompletionsProvider("sber", "Sber AI Studio", new Uri($"http://127.0.0.1:{sber}/v1/"), 1, 1);
            IModelProvider[] clients = [cloudClient, sberClient];
            if (studio) {
                var ai = new SberAiStudioProvider(sberClient, clock, clock.WaitAsync);
                clients = [new CloudModelProvider(settings.Routes, cloudClient), ai];
                if (quota) {
                    // второе подключение того же пользователя уже знает свою модель
                    var transport = new ChatCompletionsProvider("peer", "Peer", new Uri($"http://127.0.0.1:{sber}/v1/"), 1, 1);
                    var model = new ProviderModel("third", "Third", ["none"], null, CacheConvention.Unconfirmed, true);
                    var peer = new FixtureProvider(transport, (_, _) => Task.FromResult<IReadOnlyList<ProviderModel>>([model])) {
                        Window = ai.Window
                    };
                    clients = [.. clients, peer];
                }
            }
            foreach (var client in clients) {
                if (existing.TryGetValue(client.Id, out var saved) && (only is null || only == client.Id)) {
                    vault.Write(client.Id, saved.Revision.ToString("N") + ".fixture-" + client.Id);
                }
            }

            var recipient = new Uri($"http://127.0.0.1:{cloud}/mcp");
            foreach ((string id, ProviderBinding saved) in existing.Where(item => item.Value.Custom is not null)) {
                vault.Write(id, saved.Prefix(id) + "fixture-custom-one");
            }
            connection = new ManagedConnection(directory, vault, settings, clients, recipient, LocalClient);
            foreach (var client in clients) {
                if (!existing.ContainsKey(client.Id) && (only is null || only == client.Id)) {
                    connection.Registry.ReplaceKey(client.Id, "fixture-" + client.Id);
                }
            }
            if (testAccess) {
                vault.NextWriteError = new(KeyStage.Update, -34018);
            }
            return connection;
        }

        async Task<bool> HandleAsync(string command, CancellationToken cancellation) {
            if (studio && await clock.HandleAsync(command, cancellation)) {
                return true;
            }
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
