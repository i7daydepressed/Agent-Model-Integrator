using Ami.Api;
using Ami.Codex;
using Ami.Configuration;
using Ami.Controllers;
using Ami.Services;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Ami;

internal static class Program {
    public static async Task<int> Main(string[] args) {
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
            await RunServerAsync(address, catalog, service, settings);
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

    private static async Task RunServerAsync(
        LocalAddress address,
        byte[] catalog,
        ResponseService service,
        GatewaySettings settings) {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => ConfigureServer(options, address.Port));

        await using WebApplication app = builder.Build();
        CancellationToken stopping = app.Lifetime.ApplicationStopping;
        var models = new ModelsController(catalog);
        using var responses = new ResponsesController(service, settings, stopping);
        using var searches = new SearchController(settings, stopping);
        var router = new LocalRouter(address, models, responses, searches);
        app.UseMiddleware<GlobalExceptionHandler>(stopping);
        app.Run(router.HandleAsync);
        app.Lifetime.ApplicationStarted.Register(ReportReady);
        await app.RunAsync();
    }

    private static void ConfigureServer(KestrelServerOptions options, int port) {
        options.AddServerHeader = false;
        options.ListenAnyIP(port, endpoint => endpoint.Protocols = HttpProtocols.Http1);
        options.Limits.MaxRequestBodySize = GatewaySettings.MaximumRequestBytes;
        options.Limits.MaxRequestLineSize = 4096;
        options.Limits.MaxRequestHeadersTotalSize = 32 * 1024;
        options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
        options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(30);
        options.Limits.MaxConcurrentConnections = 64;
    }

    private static void ReportReady() {
        Console.WriteLine("AMI: локальный шлюз готов.");
    }
}
