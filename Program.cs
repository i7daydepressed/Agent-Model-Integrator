using Ami.Api;
using Ami.Codex;
using Ami.Configuration;
using Ami.Services;

namespace Ami;

internal static class Program {
    public static async Task<int> Main(string[] args) {
        if (args is ["service", "key-access"] && MacProviderVault.UsesUserKeychain) {
            return MacKeyAccess.RunChild(MacProviderVault.RequestInChild);
        }

        if (args is ["service"]) {
            return await ManagedService.RunAsync();
        }

        if (args is ["catalog", ..] or ["ask", ..]) {
            return await ModelCommands.RunAsync(args);
        }

        string stage = "port";
        try {
            if (OperatingSystem.IsLinux() && Environment.IsPrivilegedProcess) {
                Console.Error.WriteLine("AMI: [user] запустите службу от непривилегированного пользователя.");
                return 1;
            }

            bool serve = args is [] or ["serve"];
            int port = GatewaySettings.Port;
            stage = "address";
            if (args is ["import-route"]) {
                // при разных владельцах файлов переносим только значение старого адреса из закрытого канала
                char[] buffer = new char[49];
                int count = Console.In.ReadBlock(buffer, 0, buffer.Length);
                LocalAddress.ImportLegacy(port, new string(buffer, 0, count));
                return 0;
            }
            if (!serve) {
                LocalAddress existing = LocalAddress.Load(port, allowCreation: false);
                stage = "command";
                return await LocalCommands.RunAsync(existing, args);
            }

            stage = "settings";
            GatewaySettings settings = GatewaySettings.Load();
            int? compactAt = GatewaySettings.ReadCompactionLimit();

            stage = "credential";
            string key = CloudCredential.Load();
            stage = "address";
            LocalAddress address = LocalAddress.Load(port, allowCreation: true);

            stage = "catalog";
            byte[] catalog = ModelCatalog.Build(settings.Routes, compactAt);
            stage = "server";
            using var service = new ResponseService(settings, key);
            await using var server = new GatewayServer(port, settings, catalog, service, localOnly: false);
            await server.RunContainerAsync(address);
            return 0;
        } catch (Exception error) {
            // сообщаем только фиксированные коды, текст исключения может содержать ключ или приватный путь
            string reason = error switch {
                UnauthorizedAccessException => "permission",
                FileNotFoundException or DirectoryNotFoundException => "missing",
                InvalidDataException or System.Text.Json.JsonException => "format",
                IOException => "io",
                _ => "failure"
            };
            Console.Error.WriteLine($"AMI: [{stage}] [{reason}] проверьте .env, том адреса, настройки и порт.");
            return 1;
        }
    }
}
