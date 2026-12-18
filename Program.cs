using Ami.Api;
using Ami.Codex;
using Ami.Configuration;
using Ami.Services;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Ami;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        try
        {
            bool serve = args is [] or ["serve"];
            int port = GatewaySettings.Port;
            if (!serve)
            {
                LocalAddress existing = LocalAddress.Load(port, allowCreation: false);
                return await LocalCommands.RunAsync(existing, args);
            }

            GatewaySettings settings = GatewaySettings.Load();
            int compactAt = GatewaySettings.CompactAt;
            string key = CloudCredential.Load();
            LocalAddress address = LocalAddress.Load(port, allowCreation: true);
            byte[] catalog = ModelCatalog.Build(settings.Routes, compactAt);
            using var gateway = new Gateway(settings, key);
            await RunServerAsync(address, catalog, gateway);
            return 0;
        }
        catch (Exception)
        {
            // исключения парсера и транспорта могут содержать ключ или приватный путь
            Console.Error.WriteLine("AMI: проверьте .env, права на файл и том, настройки маршрута и доступность порта.");
            return 1;
        }
    }

    private static async Task RunServerAsync(LocalAddress address, byte[] catalog, Gateway gateway)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => ConfigureServer(options, address.Port));

        await using WebApplication app = builder.Build();
        CancellationToken stopping = app.Lifetime.ApplicationStopping;
        var endpoints = new LocalEndpoints(address, catalog, gateway, stopping);
        app.Run(endpoints.HandleAsync);
        app.Lifetime.ApplicationStarted.Register(ReportReady);
        await app.RunAsync();
    }

    private static void ConfigureServer(KestrelServerOptions options, int port)
    {
        options.AddServerHeader = false;
        options.ListenAnyIP(port, endpoint => endpoint.Protocols = HttpProtocols.Http1);
        options.Limits.MaxRequestBodySize = GatewaySettings.MaximumRequestBytes;
        options.Limits.MaxRequestLineSize = 4096;
        options.Limits.MaxRequestHeadersTotalSize = 32 * 1024;
        options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
        options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(30);
        options.Limits.MaxConcurrentConnections = 64;
    }

    private static void ReportReady()
    {
        Console.WriteLine("AMI: локальный шлюз готов.");
    }
}
