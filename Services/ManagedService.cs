using Ami.Api;
using Ami.Codex;
using Ami.Configuration;
using Microsoft.AspNetCore.Connections;

namespace Ami.Services;

internal static class ManagedService {
    public static Task<int> RunAsync() {
        try {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!Path.IsPathFullyQualified(home)) {
                return Task.FromResult(ServiceChannel.Fail("state_error"));
            }
            string directory = Path.Combine(home, "Library", "Application Support", "Agent Model Integrator");
            GatewaySettings settings = GatewaySettings.Load();
            return RunAsync(directory, settings, service: null);
        } catch (Exception) {
            return Task.FromResult(ServiceChannel.Fail("failed"));
        }
    }

    internal static async Task<int> RunAsync(
        string directory,
        GatewaySettings settings,
        ResponseService? service) {
        if (!OperatingSystem.IsMacOS() || Environment.IsPrivilegedProcess ||
            !Console.IsInputRedirected || !Console.IsOutputRedirected) {
            return ServiceChannel.Fail("unsupported");
        }

        string failure = "failed";
        try {
            int port = GatewaySettings.Port;
            int? compactAt = GatewaySettings.ReadCompactionLimit();
            RouteSettings[] routes = service is null ? [] : settings.Routes;
            byte[] catalog = ModelCatalog.Build(routes, compactAt);
            var channel = new ServiceChannel(service is not null);
            failure = "state_error";
            using (ServiceLease? lease = ServiceLease.TryAcquire(directory)) {
                if (lease is null) {
                    return ServiceChannel.Fail("already_running");
                }

                string routeFile = Path.Combine(directory, "route");
                await using var server = new GatewayServer(port, settings, catalog, service, localOnly: true);
                await server.StartLocalAsync(port, routeFile);
                failure = "failed";
                try {
                    await channel.ServeAsync(server.Stopping);
                } finally {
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
