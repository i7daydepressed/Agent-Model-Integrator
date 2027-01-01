using Ami.Api;
using Ami.Codex;
using Ami.Dto;
using Ami.Configuration;
using Microsoft.AspNetCore.Connections;

namespace Ami.Services;

internal static class ManagedService {
    public static async Task<int> RunAsync() {
        try {
            string directory = ServiceLocation.DirectoryPath;
            GatewaySettings settings = GatewaySettings.Load();
            using var vault = new MacProviderVault();
            return await RunAsync(directory, settings, service: null,
                () => new ManagedConnection(directory, vault, settings),
                restore: MacProviderVault.UsesUserKeychain ? MacKeyAccess.RequestAsync : null);
        } catch (Exception) {
            return ServiceChannel.Fail("failed");
        }
    }

    internal static async Task<int> RunAsync(
        string directory,
        GatewaySettings settings,
        ResponseService? service,
        Func<ManagedConnection>? connect = null,
        Func<string, CancellationToken, Task<bool>>? command = null,
        bool loadCatalog = false,
        Func<CancellationToken, Task<bool>>? confirmOwner = null,
        Func<string, CancellationToken, Task<KeyProblem>>? restore = null) {
        if (!OperatingSystem.IsMacOS() || Environment.IsPrivilegedProcess ||
            !Console.IsInputRedirected || !Console.IsOutputRedirected) {
            return ServiceChannel.Fail("unsupported");
        }

        string failure = "failed";
        try {
            int port = GatewaySettings.Port;
            int? compactAt = GatewaySettings.ReadCompactionLimit();
            byte[] catalog = ModelCatalog.Build(settings.Routes, compactAt);
            ServiceChannel channel;
            failure = "state_error";
            using (ServiceLease? lease = ServiceLease.TryAcquire(directory)) {
                if (lease is null) {
                    return ServiceChannel.Fail("already_running");
                }

                string routeFile = Path.Combine(directory, "route");
                using ManagedConnection? connection = connect?.Invoke();
                if (connection is not null && loadCatalog) {
                    await connection.Catalog.RefreshAllAsync(default);
                }
                using ResponseService? managed = connection is null ? null : new ResponseService(settings, connection);
                WebSearchService? search = connection?.CreateSearchService();
                var firstModel = new Ami.Dto.ModelIdentity(ManagedConnection.Cloud, settings.Routes[0].ProviderModel);
                channel = new ServiceChannel(
                    () => connection?.Configured ?? service is not null,
                    () => connection?.Registry.AccessVerified(firstModel) == true,
                    HandleAsync, connection is null || managed is null ? null : new DashboardService(connection, managed));

                async Task<bool> HandleAsync(string name, CancellationToken cancellation) {
                    if (connection is not null && name == "refresh") {
                        await connection.Catalog.RefreshAllAsync(cancellation);
                        return true;
                    }
                    return command is not null && await command(name, cancellation);
                }

                await using var server = new GatewayServer(port, settings, catalog, managed ?? service,
                    localOnly: true, connection, search);
                await server.StartLocalAsync(port, routeFile);
                failure = "failed";
                using var owner = new MacKeyOwner();
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(server.Stopping);
                using var keys = KeyTransport.Receive();
                Task keyLoop = Task.CompletedTask;
                if (keys is not null && connection is not null) {
                    var editor = new KeyService(connection.Registry, confirmOwner ?? owner.ConfirmAsync,
                        TimeProvider.System, restore, connection.Catalog.RefreshAsync);
                    keyLoop = editor.RunAsync(keys, lifetime.Token);
                }
                try {
                    await channel.ServeAsync(server.Stopping);
                } finally {
                    await lifetime.CancelAsync();
                    await keyLoop;
                    await server.StopAsync();
                }
            }

            // подтверждаем выход только после освобождения порта и блокировки
            channel.Report("stopped");
            return 0;
        } catch (IOException error) when (error.InnerException is AddressInUseException) {
            return ServiceChannel.Fail("occupied");
        } catch (Exception) {
            return ServiceChannel.Fail(failure);
        }
    }
}
