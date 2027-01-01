using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ami.Clients;
using Ami.Codex;
using Ami.Configuration;
using Ami.Dto;
using Ami.Services;

namespace Ami.Tests;

internal static class ModelCatalogTests {
    private static int passed;

    public static async Task RunAsync() {
        if (OperatingSystem.IsWindows()) {
            return;
        }
        DirectoryInfo folder = Directory.CreateTempSubdirectory("ami-catalog-");
        try {
            await CheckAddressChangeAsync(folder.FullName);
            await CheckAsync(folder.FullName);
            Console.WriteLine($"PASS: общий каталог, проверок {passed}");
        } finally {
            folder.Delete(recursive: true);
        }
    }

    // пока прежний адрес не ответил, смена получателя отменяет его загрузку
    private static async Task CheckAddressChangeAsync(string directory) {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var registry = new ConnectionRegistry(new MemoryVault(), new ConnectionSettingsStore(directory));
        using var catalog = new ModelCatalogService(registry, [], (id, config) =>
            new ChatCompletionsProvider(id, config.Name, new Uri($"http://127.0.0.1:{port}/v1/"), 1, 1));
        var initial = new KeyProviderConfig("Test", "https://third.example/v1/", null);
        Require(registry.EditProvider(new(null, null, initial), "fixture-first", false, out string id) == KeyOutcome.Saved);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task pending = catalog.RefreshAsync(id, deadline.Token);
        using var socket = await listener.AcceptTcpClientAsync(deadline.Token);
        using var reader = new StreamReader(socket.GetStream());
        Require(await reader.ReadLineAsync(deadline.Token) == "GET /v1/models HTTP/1.1");
        var next = initial with { Address = "https://other.example/v1/", ManualModel = "manual" };
        var edit = new KeyProviderEdit(id, registry.Revision(id), next);
        Require(registry.EditProvider(edit, "fixture-second", false, out _) == KeyOutcome.Saved);
        await pending.WaitAsync(deadline.Token);
        Require(catalog.ListProviders().Single().Status == CatalogStatus.NotLoaded && !listener.Pending());

        Task reload = catalog.RefreshAsync(id, deadline.Token);
        using var current = await listener.AcceptTcpClientAsync(deadline.Token);
        using var headers = new StreamReader(current.GetStream());
        bool authorized = false;
        while (await headers.ReadLineAsync(deadline.Token) is { Length: > 0 } header) {
            authorized |= header == "Authorization: Bearer fixture-second";
        }
        Require(authorized);
        await current.GetStream().WriteAsync("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), deadline.Token);
        await reload;
        var selection = new ModelSelection(id, "manual", "none");
        Require(catalog.Resolve(selection).Route is null);
        Require(catalog.Configure(new ModelIdentity(id, "manual"), new ModelSettings(null, null, "text")));
        Require(catalog.Resolve(selection).Route?.Model.TextOnly == true);
        var identity = new ModelIdentity(id, "manual");
        const string second = "test-client";
        const string codex = DashboardApplication.Codex;
        Require(catalog.ListFor(codex).Count == 1 && catalog.ListFor(second).Count == 0);
        var preferences = new ModelSettings(8192, 6000, "text", true, [second], "только для владельца");
        Require(catalog.Configure(identity, preferences));
        Require(catalog.ListFor(codex).Count == 0 && catalog.ResolveFor(selection, codex).Route is null);
        Require(catalog.ListFor(second).Single().Identity == identity &&
            catalog.ResolveFor(selection, second).Route?.ApplicationId == second);
        Require(catalog.Configure(identity, preferences with { Enabled = false }));
        Require(catalog.ResolveFor(selection, second).Route is null && registry.Settings(identity)!.Includes(second));
        Require(catalog.Configure(identity, preferences with { Applications = [codex, second] }));
        Require(catalog.ListFor(codex).Count == 1 && catalog.ListFor(second).Count == 1);
        Require(!catalog.Configure(identity, preferences with { Note = new string('a', ModelSettings.MaxNote + 1) }));
        Require(!catalog.Configure(identity, preferences with { Applications = [second, second] }));

        Require(registry.EditProvider(new(id, registry.Revision(id), null), "", true, out _) == KeyOutcome.Saved);
        Require(!catalog.Configured && catalog.ListProviders().Count == 0);
    }

    private static async Task CheckAsync(string directory) {
        var vault = new MemoryVault();
        GatewaySettings settings = GatewaySettings.Load();
        CheckCloudDescription(settings.Routes);
        string id = settings.Routes[0].ProviderModel;
        var first = new ModelIdentity("cloudru", id);
        var extra = new ModelIdentity("example", id);
        var model = new ProviderModel(id, "708B", ["none", "high"], 8192,
            CacheConvention.IncludedInInputAndTotal, true);
        var selection = new ModelSelection("example", id, "high");
        ProviderModel[] many = Enumerable.Range(1, 12).Select(n => model with { Id = $"extra-{n}" }).ToArray();
        var reply = Task.FromResult<IReadOnlyList<ProviderModel>>([model]);
        CancellationToken pending = default;
        var clients = new[] {
            Provider("cloudru", (_, _) => Task.FromResult<IReadOnlyList<ProviderModel>>([model])),
            Provider("sber", (_, _) => Task.FromResult<IReadOnlyList<ProviderModel>>([model])),
            Provider("example", (key, cancellation) => {
                pending = cancellation;
                return key.StartsWith("fixture-example", StringComparison.Ordinal)
                    ? reply : throw new InvalidDataException();
            })
        };

        using var connection = new ManagedConnection(directory, vault, settings, clients);
        ConnectionRegistry registry = connection.Registry;
        ModelCatalogService catalog = connection.Catalog;
        var adapter = new CodexModelCatalogAdapter(settings.Routes);
        string alias = adapter.Alias(extra);
        var request = new JsonObject { ["reasoning"] = new JsonObject { ["effort"] = "high" } };
        ProviderCatalog Extra() => catalog.ListProviders().Single(provider => provider.ProviderId == "example");
        Task Refresh() => catalog.RefreshAsync("example", default);
        void Next(params ProviderModel[] rows) => reply = Task.FromResult<IReadOnlyList<ProviderModel>>(rows);

        await catalog.RefreshAllAsync(default);
        Require(!connection.Configured && catalog.ListProviders().All(row => row.Status == CatalogStatus.NoKey));
        foreach (var client in clients) {
            registry.ReplaceKey(client.Id, "fixture-" + client.Id);
        }
        Require(Extra().Status == CatalogStatus.NotLoaded && catalog.ListModels().Count == 0);
        Next([model, .. many, model with { Efforts = ["high", "none", "none"] }]);
        await catalog.RefreshAllAsync(default);
        Require(Extra().Models.Count == 13 && catalog.ListModels().Count == 15);
        Require(catalog.ListModels().All(row => !row.Verified && row.Model.DisplayName == "708B"));
        Require(catalog.ListModels().Select(row => adapter.Alias(row.Identity)).Distinct().Count() == 15);
        Require(adapter.Alias(first) == settings.Routes[0].Alias);
        Require(catalog.Resolve(selection).Route?.Selection == selection);
        Require(connection.Select(request, alias).Route?.Selection == selection);
        Require(catalog.Resolve(selection with { Effort = "medium" }).Error == SelectionError.UnsupportedEffort);
        Require(catalog.Resolve(selection with { ProviderId = "other" }).Error == SelectionError.UnknownModel);
        Require(catalog.Resolve(selection with { ModelId = "" }).Error == SelectionError.UnknownModel);
        Require(catalog.Resolve(selection with { ProviderId = "sber" }).Route?.Provider == clients[1]);
        registry.SetSearch(extra, true);
        Guid grant = registry.SearchGrant(extra)!.Value;
        Guid revision = registry.Revision("example")!.Value;
        Require(registry.RecordProbe(extra, revision, true));
        Require(catalog.ListModels().Single(row => row.Verified).Identity == extra && registry.SearchGrant(first) is null);
        Next(model with { DisplayName = "Renamed" });
        await Refresh();
        Require(connection.Select(request, alias).Route?.Model.DisplayName == "Renamed");
        Require(registry.SearchGrant(extra) == grant && registry.AccessVerified(extra));

        // отказ записи не публикует неполное обновление и приостанавливает доступ
        string file = Path.Combine(directory, "connections.json");
        Require(!File.ReadAllText(file).Contains("fixture-", StringComparison.Ordinal));
        File.Move(file, file + ".saved");
        Directory.CreateDirectory(file);
        Next();
        await Refresh();
        Require(Extra().Status == CatalogStatus.Stale && Extra().Models.Count == 1);
        Require(registry.SearchGrant(extra) is null && !registry.AccessVerified(extra));
        Require(connection.Select(request, alias).Error == SelectionError.Unavailable);
        Directory.Delete(file);
        File.Move(file + ".saved", file);
        await Refresh();
        Require(Extra().Status == CatalogStatus.Empty && Extra().Models.Count == 0);
        Require(connection.Select(request, alias).Error == SelectionError.UnknownModel);
        reply = Task.FromException<IReadOnlyList<ProviderModel>>(new IOException());
        await Refresh();
        Require(Extra().Status == CatalogStatus.Failed && Extra().Models.Count == 0);
        Next(model, model with { Efforts = ["none"] });
        await Refresh();
        Require(Extra().Models.Single().UnavailableReason == "ambiguous_model");
        Require(connection.Select(request, alias).Error == SelectionError.AmbiguousModel);
        Next(model with { UnavailableReason = "capabilities_unknown" });
        await Refresh();
        Require(catalog.Resolve(selection).Error == SelectionError.UnsupportedCapability);
        Next(model);
        await Refresh();
        Require(registry.SearchGrant(extra) is null);
        reply = Task.FromException<IReadOnlyList<ProviderModel>>(new HttpRequestException(null, null, HttpStatusCode.Forbidden));
        await Refresh();
        Require(Extra().Status == CatalogStatus.AccessDenied && !Extra().Models.Single().Verified);
        Require(connection.Select(request, alias).Error == SelectionError.AccessDenied);
        Require(catalog.Resolve(selection with { ProviderId = "cloudru" }).Route is not null);

        // запоздавшая страница не может затереть более свежий ответ
        var late = new TaskCompletionSource<IReadOnlyList<ProviderModel>>(TaskCreationOptions.RunContinuationsAsynchronously);
        reply = late.Task;
        Task older = Refresh();
        CancellationToken oldRequest = pending;
        Next(model);
        await Refresh();
        Require(oldRequest.IsCancellationRequested);
        late.SetResult([]);
        await older;
        Require(Extra().Status == CatalogStatus.Ready && Extra().Models.Count == 1);
        SelectedRoute previous = connection.Select(request, alias).Route!;
        registry.SetSearch(extra, true);
        Require(registry.RecordProbe(extra, revision, true));

        var delayed = new TaskCompletionSource<IReadOnlyList<ProviderModel>>(TaskCreationOptions.RunContinuationsAsynchronously);
        reply = delayed.Task;
        Task rotating = Refresh();
        registry.ReplaceKey("example", "fixture-example-new");
        Require(pending.IsCancellationRequested);
        delayed.SetResult([model]);
        await rotating;
        Require(Extra().Status == CatalogStatus.NotLoaded && Extra().Models.Count == 0);
        Require(!registry.AccessVerified(extra) && registry.SearchGrant(extra) is null);
        Next(model);
        await Refresh();
        Require(connection.Send(previous, [], default) is null);
        Require(connection.Select(request, alias).Route is SelectedRoute next && next.Revision != previous.Revision);
        Require(!registry.RecordProbe(extra, revision, true));
        await CheckChangedKeyAsync(connection, settings, clients[2], extra);
        registry.RemoveKey("example");
        Require(Extra().Status == CatalogStatus.NoKey && connection.Select(request, alias).Route is null);
        Require(catalog.ListModels().Count == 2 && connection.Configured);
    }

    // старый ответ 401 не должен пометить новый ключ как отклоненный
    private static async Task CheckChangedKeyAsync(
        ManagedConnection connection, GatewaySettings settings, FixtureProvider provider, ModelIdentity identity) {
        using var responses = new ResponseService(settings, connection);
        var dashboard = new DashboardService(connection, responses);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Reply = cancellation => {
            sent.SetResult();
            return pending.Task.WaitAsync(cancellation);
        };
        DashboardSnapshot initial = await dashboard.RunAsync("dashboard", default);
        DashboardProvider row = initial.Providers.Single(item => item.Id == identity.ProviderId);
        string? token = row.Models.Single(item => item.Id == identity.ModelId).Token;
        Task<DashboardSnapshot> active = dashboard.RunAsync("probe-" + token, default);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(3));
        connection.Registry.ReplaceKey(identity.ProviderId, "fixture-example-replaced");
        await connection.Catalog.RefreshAsync(identity.ProviderId, default);
        pending.SetResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        Require((await active).Outcome == "stale");
        Require(!connection.Registry.KeyRejected(identity.ProviderId) && connection.Registry.LastActivity(identity) is null);
        Require((await dashboard.RunAsync("probe-" + token, default)).Outcome == "stale");
    }

    private static void CheckCloudDescription(RouteSettings[] routes) {
        string id = routes[0].ProviderModel;
        using var cloud = new CloudModelProvider(routes);
        ProviderModel Describe(object fields) {
            byte[] page = JsonSerializer.SerializeToUtf8Bytes(new { data = new[] { fields } });
            var rows = new List<ProviderModel>();
            ProviderCatalogReader.AppendPage(page, rows, "fixture-credential", default);
            return cloud.Describe(rows.Single());
        }

        ProviderModel known = Describe(new { id });
        Require(known.UnavailableReason is null && known.SupportsTools && known.Efforts.Single() == "none");
        Require(known.CacheConvention == routes[0].CacheConvention && known.ContextWindow == 1000000);
        Require(Describe(new { id, available = false }).UnavailableReason == "access_denied");
        Require(Describe(new { id, efforts = new[] { "other" } }).UnavailableReason == "unsupported_effort");
        Require(Describe(new { id = "other" }).UnavailableReason == "capabilities_unknown");
        Require(Describe(new { id, supports_tools = false }).UnavailableReason == "capabilities_unknown");
        ProviderModel limited = Describe(new { id, supports_tools = false, efforts = new[] { "high" } });
        Require(!limited.SupportsTools && limited.Efforts.Single() == "high" && limited.UnavailableReason is null);
    }

    private static FixtureProvider Provider(
        string id,
        Func<string, CancellationToken, Task<IReadOnlyList<ProviderModel>>> load) {
        var transport = new ChatCompletionsProvider(id, id, new Uri("http://127.0.0.1:1/v1/"), 1, 1);
        return new FixtureProvider(transport, load);
    }

    private static void Require(bool success) {
        if (!success) {
            throw new InvalidOperationException($"Проверка каталога {passed + 1}");
        }
        passed++;
    }
}
