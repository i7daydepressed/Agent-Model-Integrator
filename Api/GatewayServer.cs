using System.Net;
using Ami.Configuration;
using Ami.Controllers;
using Ami.Services;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Ami.Api;

internal sealed class GatewayServer : IAsyncDisposable {
    private readonly WebApplication app;
    private readonly ModelsController models;
    private readonly ResponsesController? responses;
    private readonly SearchController? searches;
    private volatile LocalRouter? router;

    public GatewayServer(
        int port,
        GatewaySettings settings,
        byte[] catalog,
        ResponseService? service,
        bool localOnly,
        ManagedConnection? connection = null,
        WebSearchService? search = null) {
        WebApplicationBuilder builder = localOnly ? LocalBuilder() : WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => ConfigureServer(options, port, localOnly));
        app = builder.Build();
        CancellationToken stopping = app.Lifetime.ApplicationStopping;
        if (connection is null) {
            models = new ModelsController(catalog);
        } else {
            byte[] empty = Ami.Codex.ModelCatalog.Build([], null);
            models = new ModelsController(() => connection.Configured ? catalog : empty);
        }
        if (service is not null) {
            responses = new ResponsesController(service, settings, stopping);
        }
        if (!localOnly || search is not null) {
            searches = new SearchController(settings, stopping, search);
        }
        app.UseMiddleware<GlobalExceptionHandler>(stopping);
        app.Run(HandleAsync);
    }

    public CancellationToken Stopping => app.Lifetime.ApplicationStopping;

    public async Task RunContainerAsync(LocalAddress address) {
        router = new LocalRouter(address, models, responses, searches);
        app.Lifetime.ApplicationStarted.Register(ReportReady);
        await app.StartAsync();
        await app.WaitForShutdownAsync();
    }

    public async Task StartLocalAsync(int port, string routeFile) {
        await app.StartAsync();
        try {
            // на занятом порту адрес не создаем и чужую службу не опрашиваем
            LocalAddress address = LocalAddress.Load(port, allowCreation: true, file: routeFile);
            router = new LocalRouter(address, models, responses, searches, nativeEnabled: false);
        } catch {
            await StopAsync();
            throw;
        }
    }

    public Task StopAsync() {
        return app.StopAsync(TimeSpan.FromSeconds(5));
    }

    private Task HandleAsync(HttpContext context) {
        LocalRouter? active = router;
        if (active is null) {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return Task.CompletedTask;
        }
        return active.HandleAsync(context);
    }

    private static WebApplicationBuilder LocalBuilder() {
        var options = new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory };
        // исключаем дополнительные адреса из переменных окружения и конфигурации рабочего каталога
        // https://github.com/dotnet/aspnetcore/blob/d34d7e49dbcc1f8318db7182819f0fe88b9ca7d2/src/DefaultBuilder/src/WebApplication.cs#L149-L150
        WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(options);
        // https://github.com/dotnet/aspnetcore/blob/d34d7e49dbcc1f8318db7182819f0fe88b9ca7d2/src/Servers/Kestrel/Kestrel/src/WebHostBuilderKestrelExtensions.cs#L79-L98
        builder.WebHost.UseKestrelCore();
        return builder;
    }

    private static void ConfigureServer(KestrelServerOptions options, int port, bool localOnly) {
        options.AddServerHeader = false;
        if (localOnly) {
            options.Listen(IPAddress.Loopback, port, endpoint => endpoint.Protocols = HttpProtocols.Http1);
        } else {
            options.ListenAnyIP(port, endpoint => endpoint.Protocols = HttpProtocols.Http1);
        }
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

    public async ValueTask DisposeAsync() {
        await app.DisposeAsync();
        responses?.Dispose();
        searches?.Dispose();
    }
}
