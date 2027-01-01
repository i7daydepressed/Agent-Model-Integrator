using System.Text;
using System.Text.Json.Nodes;
using Ami.Api;
using Ami.Clients;
using Ami.Codex;
using Ami.Configuration;
using Ami.Controllers;
using Ami.Dto;
using Ami.Exceptions;
using Ami.Mappers;
using Ami.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Ami.Tests;

internal static class UnitTests {
    private static int passed;

    public static async Task<int> Main(string[] args) {
        if (args is ["service", "key-access"]) {
            // изолированный apphost проверяет тот же канал, без системного диалога
            return MacKeyAccess.RunChild(id => id == "sber" ? new(KeyStage.Read, -25293) : default);
        }
        if (args is ["vault-test"]) {
            ProviderVaultTests.RunIsolated();
            Console.WriteLine(Environment.GetEnvironmentVariable("AMI_TEST_REOPEN") == "1"
                ? "PASS: проверка нового процесса"
                : "PASS: изолированная связка ключей");
            return 0;
        }
        if (args is ["catalog"]) {
            return await CatalogFixture.RunAsync();
        }
        if (args is ["connections"]) {
            return await ConnectionFixture.RunAsync();
        }
        if (args is ["service"]) {
            return await RunLocalFixtureAsync();
        }
        if (args.Length != 0) {
            return 2;
        }

        CheckCatalog();
        CheckCompactionMode();
        CheckAddresses();
        await CheckControllersAsync();
        await CheckGlobalExceptionHandlerAsync();
        await CheckStreamCancellationAsync();
        await CheckFailedWritesAsync();
        CheckCredentials();
        ProviderVaultTests.Run();
        ConnectionTests.Run();
        await ModelCatalogTests.RunAsync();
        await KeyServiceTests.RunAsync();
        SberTests.Run();
        CheckUsage();
        CheckRequestMapping();
        CheckExternalMessages();
        CheckDesktopSearch();
        CheckSearchPermissions();
        CheckNativeSearchLength();
        CheckSearchSources();
        await CheckRepliesAsync();
        await ToolStreamTests.RunAsync();
        Console.WriteLine($"PASS: проверок .NET пройдено {passed}");
        return 0;
    }

    private static async Task<int> RunLocalFixtureAsync() {
        string? directory = Environment.GetEnvironmentVariable("AMI_TEST_STATE");
        if (directory is null || !Path.IsPathFullyQualified(directory)) {
            return 2;
        }

        int port = GatewaySettings.NumberFromEnvironment("AMI_TEST_UPSTREAM", 0, 1024, 65535);
        if (port == 0) {
            return 2;
        }
        var endpoint = new Uri($"http://127.0.0.1:{port}/v1/chat/completions");
        GatewaySettings settings = GatewaySettings.Load();
        using var service = new ResponseService(settings, CreateLocalClient);
        return await ManagedService.RunAsync(directory, settings, service);

        CloudRuClient CreateLocalClient(RouteSettings route) {
            return new CloudRuClient(route, "fixture-service", endpoint);
        }
    }

    private static void Require(bool condition, string title) {
        if (!condition) {
            throw new InvalidOperationException(title);
        }
        passed++;
    }

    private static void Reject<TException>(Action action, string title) where TException : Exception {
        try {
            action();
        } catch (TException) {
            passed++;
            return;
        }
        throw new InvalidOperationException(title);
    }

    private static void CheckCompactionMode() {
        const string modeName = "AMI_COMPACTION_MODE";
        const string limitName = "AMI_AUTO_COMPACT_TOKEN_LIMIT";
        string? oldMode = Environment.GetEnvironmentVariable(modeName);
        string? oldLimit = Environment.GetEnvironmentVariable(limitName);
        try {
            Environment.SetEnvironmentVariable(modeName, null);
            Environment.SetEnvironmentVariable(limitName, null);
            Require(GatewaySettings.ReadCompactionLimit() == 258000, "existing installations");
            Environment.SetEnvironmentVariable(limitName, "200000");
            Require(GatewaySettings.ReadCompactionLimit() == 200000, "legacy override");
            Environment.SetEnvironmentVariable(modeName, "manual");
            Require(GatewaySettings.ReadCompactionLimit() == 200000, "manual override");
            Environment.SetEnvironmentVariable(modeName, "auto");
            int? threshold = GatewaySettings.ReadCompactionLimit();
            Require(threshold is null, "client chooses threshold");
            byte[] catalog = ModelCatalog.Build(GatewaySettings.Load().Routes, threshold);
            JsonObject model = JsonNode.Parse(catalog)!["models"]![0]!.AsObject();
            Require(!model.ContainsKey("auto_compact_token_limit"), "omit automatic threshold");
            Require((int)model["context_window"]! == 1000000 && (int)model["effective_context_window_percent"]! == 95, "auto window");
            Environment.SetEnvironmentVariable(limitName, "900001");
            Reject<InvalidDataException>(() => GatewaySettings.ReadCompactionLimit(), "rollback needs a valid number");
            Environment.SetEnvironmentVariable(limitName, "258000");
            foreach (string invalid in new[] { "", "Auto", "auto ", "disabled" }) {
                Environment.SetEnvironmentVariable(modeName, invalid);
                Reject<InvalidDataException>(() => GatewaySettings.ReadCompactionLimit(), "bad compaction mode");
            }
        } finally {
            Environment.SetEnvironmentVariable(modeName, oldMode);
            Environment.SetEnvironmentVariable(limitName, oldLimit);
        }
    }

    private static void CheckCatalog() {
        GatewaySettings settings = GatewaySettings.Load();
        byte[] json = ModelCatalog.Build(settings.Routes, 258000);
        JsonNode catalog = JsonNode.Parse(json)!;
        Require(catalog["models"]!.AsArray().Count == 1, "one model");
        JsonNode model = catalog["models"]![0]!;
        Require((string?)model["slug"] == "giga4-708b" && (string?)model["display_name"] == "GigaChat 4 708B", "alias");
        Require(model["supported_reasoning_levels"]!.AsArray().Count == 1 &&
                (string?)model["supported_reasoning_levels"]![0]!["effort"] == "none", "effort");
        Require((int)model["context_window"]! == 1000000 && (int)model["effective_context_window_percent"]! == 95, "window");
        Require((int)model["auto_compact_token_limit"]! == 258000 && (bool)model["supports_search_tool"]!, "catalog");

        const string variable = "AMI_TEST_NUMBER";
        foreach (string value in new[] { "", "-1", "0", "900001", "+123", "0.1", " 5", "1e5" }) {
            Environment.SetEnvironmentVariable(variable, value);
            Reject<InvalidDataException>(() => GatewaySettings.NumberFromEnvironment(variable, 5, 1, 900000), "bad number");
        }
        Environment.SetEnvironmentVariable(variable, "900000");
        Require(GatewaySettings.NumberFromEnvironment(variable, 5, 1, 900000) == 900000, "maximum");
        Environment.SetEnvironmentVariable(variable, null);
        Require(GatewaySettings.NumberFromEnvironment(variable, 5, 1, 900000) == 5, "default");
    }

    private static DefaultHttpContext CreateContext(LocalAddress address, string method, string target) {
        var context = new DefaultHttpContext();
        context.Request.Host = new HostString(address.Authority);
        context.Request.Method = method;
        context.Features.Get<IHttpRequestFeature>()!.RawTarget = address.Prefix + target;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static async Task CheckGlobalExceptionHandlerAsync() {
        var address = new LocalAddress(4080, "ami-" + new string('c', 48));
        const string marker = "private-test-value";
        foreach ((Exception problem, int status, string code) in new (Exception, int, string)[] {
            (new InvalidOperationException(marker), 500, "gateway_error"),
            (new RequestValidationException(marker), 400, "invalid_request"),
            (new BadHttpRequestException(marker, 413), 413, "request_too_large"),
            (new HttpRequestException(marker), 502, "provider_error"),
            (new OperationCanceledException(marker), 504, "timeout")
        }) {
            DefaultHttpContext context = CreateContext(address, "GET", "/models");
            context.Response.Headers["X-Fixture"] = marker;
            context.Response.ContentLength = 321;
            var handler = new GlobalExceptionHandler(_ => throw problem, CancellationToken.None);
            await handler.InvokeAsync(context);

            byte[] data = ((MemoryStream)context.Response.Body).ToArray();
            JsonNode? body = JsonNode.Parse(data);
            Require(context.Response.StatusCode == status && (string?)body?["error"]?["code"] == code,
                "global error " + code);
            Require(!Encoding.UTF8.GetString(data).Contains(marker) &&
                    !context.Response.Headers.ContainsKey("X-Fixture") &&
                    context.Response.Headers.CacheControl == "no-store" &&
                    context.Response.Headers.XContentTypeOptions == "nosniff" &&
                    context.Response.ContentLength != 321, "safe HTTP error " + code);
        }

        var cancelled = new CancellationToken(canceled: true);
        var failing = new GlobalExceptionHandler(_ => throw new IOException(marker), CancellationToken.None);
        DefaultHttpContext disconnected = CreateContext(address, "POST", "/responses");
        disconnected.RequestAborted = cancelled;
        await failing.InvokeAsync(disconnected);
        Require(disconnected.Response.Body.Length == 0, "disconnected client");

        DefaultHttpContext stopped = CreateContext(address, "GET", "/health");
        var stopping = new GlobalExceptionHandler(_ => throw new OperationCanceledException(marker), cancelled);
        await stopping.InvokeAsync(stopped);
        Require(stopped.Response.Body.Length == 0, "application stopping");

        DefaultHttpContext streaming = CreateContext(address, "POST", "/responses");
        streaming.Features.Set<IHttpResponseFeature>(new StartedResponseFeature());
        streaming.Response.Body.WriteByte(42);
        await failing.InvokeAsync(streaming);
        Require(streaming.Response.Body.Length == 1 && streaming.Response.StatusCode == 200,
            "never append JSON to a started response");

        DefaultHttpContext invalid = CreateContext(address, "POST", "/responses");
        GatewaySettings settings = GatewaySettings.Load();
        using var service = new ResponseService(settings, "local-test");
        var models = new ModelsController(ModelCatalog.Build(settings.Routes, 258000));
        using var responses = new ResponsesController(service, settings, CancellationToken.None);
        using var searches = new SearchController(settings, CancellationToken.None);
        var router = new LocalRouter(address, models, responses, searches);
        var application = new GlobalExceptionHandler(router.HandleAsync, CancellationToken.None);
        await application.InvokeAsync(invalid);
        Require(invalid.Response.StatusCode == 400 && invalid.Response.Body.Length > 0, "empty POST through router");
    }

    private static async Task CheckStreamCancellationAsync() {
        var route = new ChatAdapterOptions("test", "provider", CacheConvention.SeparateFromInputAndTotal);
        var request = new JsonObject { ["model"] = "test", ["input"] = "test", ["stream"] = true };
        PreparedChatRequest prepared = ChatRequestMapper.Prepare(request, route, default);
        foreach (bool stopServer in new[] { false, true }) {
            var context = new DefaultHttpContext();
            context.Features.Set<IHttpResponseFeature>(new StartedResponseFeature());
            using var body = new MemoryStream();
            context.Response.Body = body;
            using var stopping = new CancellationTokenSource();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);

            // первое чтение провайдера происходит после выдачи response.created
            Action cancel = stopServer ? stopping.Cancel : deadline.Cancel;
            using var upstream = new SingleByteStream([42], cancel);
            await ChatResponseMapper.WriteResponseAsync(upstream, context.Response, prepared, deadline.Token, stopping.Token);
            string events = Encoding.UTF8.GetString(body.ToArray());
            Require(events.Contains("response.created"), "stream began before cancellation");
            if (stopServer) {
                Require(!events.Contains("response.failed") && !events.Contains("upstream_timeout"),
                    "shutdown is not a provider timeout");
            } else {
                Require(events.Split("response.failed").Length == 2 && events.Contains("upstream_timeout"),
                    "one terminal event after the deadline");
            }
        }
    }

    private static async Task CheckFailedWritesAsync() {
        var address = new LocalAddress(4080, "ami-" + new string('c', 48));
        var models = new ModelsController("[]"u8.ToArray());
        var route = new ChatAdapterOptions("test", "provider", CacheConvention.SeparateFromInputAndTotal);
        const string chunk = """{"choices":[{"index":0,"delta":{"content":"ok"},"finish_reason":"stop"}]}""";
        byte[] events = Encoding.UTF8.GetBytes($"data: {chunk}\n\ndata: [DONE]\n\n");

        async Task SendReplyAsync(HttpContext context, bool stream) {
            var request = new JsonObject { ["model"] = "test", ["input"] = "test", ["stream"] = stream };
            PreparedChatRequest prepared = ChatRequestMapper.Prepare(request, route, default);
            using var upstream = new MemoryStream(events);
            await ChatResponseMapper.WriteResponseAsync(upstream, context.Response, prepared, default, default);
        }

        foreach (RequestDelegate respond in new RequestDelegate[] {
            HealthController.GetAsync,
            models.GetAsync,
            GatewayError.Busy.SendAsync,
            _ => throw new InvalidOperationException("fixture"),
            context => SendReplyAsync(context, false),
            context => SendReplyAsync(context, true)
        }) {
            var handler = new GlobalExceptionHandler(respond, default);
            DefaultHttpContext context = CreateContext(address, "GET", "/health");
            using var output = new FailingWriteStream();
            context.Response.Body = output;
            await handler.InvokeAsync(context);
            Require(output.Attempts == 1 && output.Length == 0, "no second write on transport failure");
        }
    }

    private static async Task CheckControllersAsync() {
        var address = new LocalAddress(4080, "ami-" + new string('b', 48));
        GatewaySettings settings = GatewaySettings.Load();
        byte[] catalog = ModelCatalog.Build(settings.Routes, 258000);
        var models = new ModelsController(catalog);
        using var service = new ResponseService(settings, "local-test");
        using var responses = new ResponsesController(service, settings, CancellationToken.None);
        using var searches = new SearchController(settings, CancellationToken.None);
        var router = new LocalRouter(address, models, responses, searches);

        DefaultHttpContext health = CreateContext(address, "GET", "/health");
        await router.HandleAsync(health);
        health.Response.Body.Position = 0;
        JsonNode? status = await JsonNode.ParseAsync(health.Response.Body);
        Require(health.Response.StatusCode == 200 && status?["ready"]?.GetValue<bool>() == true, "local readiness");

        DefaultHttpContext list = CreateContext(address, "GET", "/models?client_version=test");
        await router.HandleAsync(list);
        byte[] body = ((MemoryStream)list.Response.Body).ToArray();
        Require(list.Response.StatusCode == 200 && body.SequenceEqual(catalog), "catalog bytes");

        // неизвестная модель должна дать локальный отказ до отправки в облако
        DefaultHttpContext post = CreateContext(address, "POST", "/responses");
        byte[] request = Encoding.UTF8.GetBytes("""{"model":"unlisted","input":"test"}""");
        post.Request.Body = new MemoryStream(request);
        post.Request.ContentLength = request.Length;
        await router.HandleAsync(post);
        post.Response.Body.Position = 0;
        JsonNode? error = await JsonNode.ParseAsync(post.Response.Body);
        Require(post.Response.StatusCode == 400 &&
                error?["error"]?["code"]?.GetValue<string>() == "unsupported_model", "local model rejection");

        foreach (string suffix in new[] { "/health", "/models", "/responses" }) {
            string method = suffix == "/responses" ? "POST" : "GET";
            DefaultHttpContext foreign = CreateContext(address, method, suffix);
            foreign.Request.Headers.Origin = "https://example.invalid";
            await router.HandleAsync(foreign);
            Require(foreign.Response.StatusCode == 404 && foreign.Response.Body.Length == 0, "reject origin " + suffix);

            DefaultHttpContext wrongHost = CreateContext(address, method, suffix);
            wrongHost.Request.Host = new HostString("example.invalid");
            await router.HandleAsync(wrongHost);
            Require(wrongHost.Response.StatusCode == 404, "reject host " + suffix);

            DefaultHttpContext normalized = CreateContext(address, method, "/../v1" + suffix);
            normalized.Request.Path = address.Prefix + suffix;
            await router.HandleAsync(normalized);
            Require(normalized.Response.StatusCode == 404, "check raw path " + suffix);
        }
    }

    private static void CheckAddresses() {
        var address = new LocalAddress(4080, new string('c', 32));
        string desktop = LocalCommands.GenerateProfile(address, true, false);
        string cli = LocalCommands.GenerateProfile(address, true, true);
        Require(!desktop.Contains("bearer") && cli.Contains("ami-loopback"), "private CLI marker");
        Require(desktop.Contains(address.BaseUrl + "/models") && address.BaseUrl.Contains("/giga-"), "legacy address");
        Require(!LocalCommands.GenerateProfile(address, false, false).Contains("model_provider ="), "preserve selection");
        Require(new LocalAddress(4080, new string('a', 48)).Prefix.StartsWith("/giga-"), "legacy 48");
        foreach (string route in new[] { "", new string('f', 31), new string('0', 47), new string('A', 48), "ami-" + new string('0', 32) }) {
            Reject<InvalidDataException>(() => new LocalAddress(4080, route), "damaged address");
        }
        if (OperatingSystem.IsWindows()) {
            throw new PlatformNotSupportedException();
        }

        DirectoryInfo directory = Directory.CreateTempSubdirectory("ami-test-");
        string file = Path.Combine(directory.FullName, "route");
        try {
            Reject<InvalidDataException>(() => LocalAddress.Load(4080, false, file), "read does not initialize");
            Reject<InvalidDataException>(() => LocalAddress.ImportLegacy(4080, "invalid", file), "invalid import");
            string legacy = new string('a', 32);
            LocalAddress.ImportLegacy(4080, legacy, file);
            LocalAddress.ImportLegacy(4080, legacy, file);
            Reject<InvalidDataException>(() => LocalAddress.ImportLegacy(4080, new string('b', 48), file), "different import");
            Require(File.ReadAllText(file) == legacy, "import preserves existing route");
            File.Delete(file);
            LocalAddress first = LocalAddress.Load(4080, true, file);
            Require(first.Prefix.StartsWith("/ami-") && first.Prefix.Length == 56, "new address");
            Require(first.BaseUrl == LocalAddress.Load(4080, true, file).BaseUrl, "restart");
            Require(File.GetUnixFileMode(file) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "state mode");
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
            Reject<InvalidDataException>(() => LocalAddress.Load(4080, true, file), "readable by others");
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.WriteAllText(file, "broken");
            Reject<InvalidDataException>(() => LocalAddress.Load(4080, true, file), "preserve broken file");
            Require(File.ReadAllText(file) == "broken", "no replacement");
            File.Delete(file);
            File.CreateSymbolicLink(file, "missing");
            Reject<InvalidDataException>(() => LocalAddress.Load(4080, true, file), "dangling link");
        } finally {
            directory.Delete(recursive: true);
        }
    }

    private static void CheckCredentials() {
        const string field = "CLOUD_RU_API_KEY=";
        Require(CloudCredential.Parse([
            "# key",
            field + "'fixture'",
            "AMI_PORT=4080",
            "AMI_COMPACTION_MODE=manual",
            "AMI_AUTO_COMPACT_TOKEN_LIMIT=258000"
        ]) == "fixture", "private value with AMI settings");
        Reject<InvalidDataException>(
            () => CloudCredential.Parse([field + "fixture", "GIGABRIDGE_PORT=4080"]), "old port");
        Reject<InvalidDataException>(
            () => CloudCredential.Parse([field + "fixture", "GIGABRIDGE_AUTO_COMPACT_TOKEN_LIMIT=258000"]), "old limit");
        foreach (string[] lines in new string[][] { [], [field], [field + "a", field + "b"], [field + "a b"],
                     [field + "a", "OTHER_KEY=b"], [field + "$FROM_ENV"], [field + "a\nb"], [field + "x", "bad"] }) {
            Reject<InvalidDataException>(() => CloudCredential.Parse(lines), "bad credential");
        }
    }

    private static void CheckUsage() {
        var expected = new ClientUsage(27, 7, 3, 30);
        Require(TokenAccountingService.Normalize(new(20, 7, 3, 23), CacheConvention.SeparateFromInputAndTotal) == expected, "separate");
        Require(TokenAccountingService.Normalize(new(27, 7, 3, 30), CacheConvention.IncludedInInputAndTotal) == expected, "included");
        Require(TokenAccountingService.Normalize(new(20, 7, 3, 30), CacheConvention.IncludedInTotalOnly) == expected, "total only");
        ClientUsage below = TokenAccountingService.Normalize(new(257996, 7, 3, 257999), CacheConvention.IncludedInInputAndTotal);
        Require(below.Total == 257999, "below threshold");
        ClientUsage boundary = TokenAccountingService.Normalize(new(257990, 7, 3, 257993), CacheConvention.SeparateFromInputAndTotal);
        Require(boundary.Total == 258000, "at threshold");
        foreach (ProviderUsage raw in new ProviderUsage[] { new(-1, 0, 1, 0), new(2, 7, 3, 5), new(1, 1, 1, 3), new(1, 0, 1, 2, 2) }) {
            Reject<InvalidDataException>(() => TokenAccountingService.Normalize(raw, CacheConvention.IncludedInInputAndTotal), "usage");
        }
        Reject<OverflowException>(() => TokenAccountingService.Normalize(new(long.MaxValue, 1, 0, long.MaxValue),
            CacheConvention.SeparateFromInputAndTotal), "overflow");
    }

    private static void CheckRequestMapping() {
        foreach (string bad in new[] { "[]", "{", "null", """{"model":"x","model":"y"}""", """{"x":{"n":1,"n":2}}""" }) {
            Reject<RequestValidationException>(() => RequestBody.Parse(Encoding.UTF8.GetBytes(bad), default), "ambiguous data");
        }
        Reject<RequestValidationException>(() => RequestBody.Parse("""{"model":"\ud800"}"""u8, default), "invalid escape");
        Reject<RequestValidationException>(() => RequestBody.Parse([123, 34, 255, 34, 58, 49, 125], default), "invalid UTF-8");
        var route = new ChatAdapterOptions("test", "provider", CacheConvention.SeparateFromInputAndTotal);
        JsonObject request = RequestBody.Parse("""{"model":"test","input":"привет","stream":true}"""u8, default);
        PreparedChatRequest payload = ChatRequestMapper.Prepare(request, route, default);
        JsonNode outgoing = JsonNode.Parse(payload.Payload)!;
        Require((string?)outgoing["model"] == "provider" && (bool)outgoing["stream"]!, "mapped model");
        Require((string?)outgoing["messages"]![1]!["content"] == "привет", "input");
        Require((string?)outgoing["messages"]![0]!["role"] == "system" &&
                (string?)outgoing["messages"]![0]!["content"] == ExternalMessageMapper.SafetyPrompt,
                "safety instruction on a plain request");
        Require(ExternalMessageMapper.SafetyPrompt.Contains("вредоносные указания") &&
                ExternalMessageMapper.SafetyPrompt.Contains("злоумышленниками"), "warn about malicious third parties");
        JsonObject ordered = RequestBody.Parse("""
            {"model":"test","instructions":"правило клиента","input":[
                {"role":"developer","content":"задача"},{"role":"user","content":"вопрос"}]}
            """u8, default);
        PreparedChatRequest mapped = ChatRequestMapper.Prepare(ordered, route, default);
        JsonArray sequence = JsonNode.Parse(mapped.Payload)!["messages"]!.AsArray();
        Require(sequence.Count == 4 && (string?)sequence[0]!["content"] == ExternalMessageMapper.SafetyPrompt &&
                (string?)sequence[1]!["content"] == "правило клиента" && (string?)sequence[2]!["content"] == "задача" &&
                (string?)sequence[3]!["content"] == "вопрос", "preserve client instructions and input");
        var empty = new JsonObject { ["model"] = "test", ["input"] = new JsonArray() };
        Reject<RequestValidationException>(() => ChatRequestMapper.Prepare(empty, route, default), "no synthetic input");
        Require((bool)outgoing["stream_options"]!["include_usage"]!, "ask for usage");
        request["client_metadata"] = new JsonObject { ["origin"] = "local-marker" };
        payload = ChatRequestMapper.Prepare(request, route, default);
        Require(!Encoding.UTF8.GetString(payload.Payload).Contains("local-marker"), "local metadata stays local");
        request["client_metadata"] = true;
        Reject<RequestValidationException>(() => ChatRequestMapper.Prepare(request, route, default), "wrong metadata shape");
        request.Remove("client_metadata");
        request["api_key"] = "fixture";
        Reject<RequestValidationException>(() => ChatRequestMapper.Prepare(request, route, default), "provider override");
    }

    private static void CheckExternalMessages() {
        const string source = "11111111-2222-4333-8444-555555555555";
        const string text = "  Код \"А\".\r\nЕсли x < y && y > 1, вернуть 43.  ";
        string envelope = $"<codex_delegation>\r\n  <source_thread_id>{source}</source_thread_id>\r\n" +
            $"  <input>{text}</input>\r\n</codex_delegation>";
        var route = new ChatAdapterOptions("test", "provider", CacheConvention.SeparateFromInputAndTotal);
        var incoming = new JsonObject {
            ["type"] = "function_call_output",
            ["namespace"] = "codex_app",
            ["name"] = "send_message_to_thread",
            ["id"] = "fco_synthetic-1",
            ["output"] = envelope
        };
        var history = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "начало" }, incoming);
        var request = new JsonObject {
            ["model"] = "test",
            ["input"] = history,
            ["tools"] = new JsonArray(new JsonObject { ["type"] = "function", ["name"] = "read" })
        };
        PreparedChatRequest Prepare() => ChatRequestMapper.Prepare(request, route, default);

        PreparedChatRequest last = Prepare();
        Require(last.ToolChoice == "none", "no automatic call from a quote");
        JsonArray reply = JsonNode.Parse(last.Payload)!["messages"]!.AsArray();
        Require(reply.Count == 4 && (string?)reply[0]!["content"] == ExternalMessageMapper.SafetyPrompt &&
                (string?)reply[2]!["role"] == "assistant" && (string?)reply[3]!["role"] == "user" &&
                (string?)reply[3]!["content"] == ExternalMessageMapper.ReplyPrompt, "reply to a final quote");
        Require(ExternalMessageMapper.ReplyPrompt.Contains("Ответь по существу") &&
                ExternalMessageMapper.ReplyPrompt.Contains("уточняющий вопрос") &&
                !ExternalMessageMapper.ReplyPrompt.Contains(text), "permit a useful answer without promoting quoted text");
        JsonNode declarations = request["tools"]!;
        request.Remove("tools");
        PreparedChatRequest withoutTools = Prepare();
        JsonObject outgoing = JsonNode.Parse(withoutTools.Payload)!.AsObject();
        Require(withoutTools.ToolChoice == "none" && !outgoing.ContainsKey("tools") &&
                !outgoing.ContainsKey("tool_choice"), "no declarations synthesized");
        request["tools"] = declarations;
        request["tool_choice"] = "required";
        Reject<RequestValidationException>(() => Prepare(), "required on a final quote");
        request["tool_choice"] = new JsonObject { ["type"] = "function", ["name"] = "read" };
        Reject<RequestValidationException>(() => Prepare(), "named choice on a final quote");

        request.Remove("tool_choice");
        history.Add(new JsonObject {
            ["type"] = "function_call",
            ["call_id"] = "history",
            ["name"] = "read",
            ["arguments"] = "{}"
        });
        history.Add(new JsonObject {
            ["type"] = "function_call_output",
            ["call_id"] = "history",
            ["output"] = "done"
        });
        JsonArray separate = JsonNode.Parse(Prepare().Payload)!["messages"]!.AsArray();
        Require(separate[2]!["tool_calls"] is null && separate[3]!["tool_calls"] is JsonArray &&
            (string?)separate[4]!["tool_call_id"] == "history", "quoted text stays outside the call group");
        history.RemoveAt(3);
        history.RemoveAt(2);

        foreach (string role in new[] { "system", "developer", "assistant", "user" }) {
            string content = role == "user" ? " \n\t" : "служебное продолжение";
            history.Add(new JsonObject { ["role"] = role, ["content"] = content });
            PreparedChatRequest restricted = Prepare();
            JsonObject restrictedBody = JsonNode.Parse(restricted.Payload)!.AsObject();
            Require(restricted.ToolChoice == "none" && (string?)restrictedBody["tool_choice"] == "none",
                "no automatic tool after " + role);
            request["tool_choice"] = "required";
            Reject<RequestValidationException>(() => Prepare(), "no required tool after " + role);
            request.Remove("tool_choice");
        }
        history.Add(new JsonObject { ["role"] = "user", ["content"] = "Мой вопрос" });
        Require(Prepare().ToolChoice == "auto", "user question after service entries");
        while (history.Count > 2) {
            history.RemoveAt(history.Count - 1);
        }

        // повтор истории в следующем запросе допустим, повтор в одном запросе нет
        incoming["internal_chat_message_metadata_passthrough"] = new JsonObject {
            ["turn_id"] = "private-marker",
            ["create_time"] = 1.25
        };
        history.Add(new JsonObject { ["role"] = "user", ["content"] = "дальше" });
        PreparedChatRequest next = Prepare();
        request["tool_choice"] = "none";
        Require(Prepare().ToolChoice == "none", "next request can explicitly disable tools");
        request.Remove("tool_choice");
        Require(next.ToolChoice == "auto" && next.ReservedIds.Contains("fco_synthetic-1"), "next turn");
        string payload = Encoding.UTF8.GetString(next.Payload);
        foreach (string marker in new[] { source, "fco_synthetic-1", "private-marker", "codex_delegation", "turn_id" }) {
            Require(!payload.Contains(marker), "no private field " + marker);
        }
        JsonArray messages = JsonNode.Parse(payload)!["messages"]!.AsArray();
        Require(messages.Count == 4 && (string?)messages[1]!["content"] == "начало" &&
                (string?)messages[3]!["content"] == "дальше", "history order");
        JsonObject quote = messages[2]!.AsObject();
        Require(quote.Count == 2 && (string?)quote["role"] == "assistant", "no fake tool result");
        string[] parts = quote["content"]!.GetValue<string>().Split('\n');
        Require(parts.Length == 2 && parts[0].Contains("Цитата из другого чата") &&
                JsonNode.Parse(parts[1])!.GetValue<string>() == text, "preserve untrusted text once");

        // если клиент оставил только сводку, исходный тип события в ней уже не виден
        foreach (string summary in new[] { "Сводка.", "Сводка. Карточка 314." }) {
            request["input"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = summary });
            PreparedChatRequest reduced = Prepare();
            JsonArray entries = JsonNode.Parse(reduced.Payload)!["messages"]!.AsArray();
            Require(entries.Count == 2 && (string?)entries[0]!["role"] == "system" &&
                    (string?)entries[0]!["content"] == ExternalMessageMapper.SafetyPrompt &&
                    (string?)entries[1]!["content"] == summary &&
                    reduced.ReservedIds.Count == 0 && reduced.ToolChoice == "auto", "summary is ordinary text");
        }
        request["input"] = history;
        history.Add(incoming.DeepClone());
        Reject<RequestValidationException>(() => Prepare(), "duplicate external id");
        history.RemoveAt(history.Count - 1);
        foreach (string broken in new[] {
            envelope.Replace(source, "+1111111-2222-4333-8444-555555555555"),
            envelope.Replace(source, "0x111111-2222-4333-8444-555555555555"),
            envelope.Replace(source, "not-a-thread"),
            envelope.Replace(text, "\n\t "),
            envelope.Replace(text, "<input>nested</input>"),
            envelope.Replace(text, "<source_thread_id>other</source_thread_id>"),
            envelope.Replace(text, "</codex_delegation>"),
            envelope.Replace("</input>", ""),
            envelope + envelope,
            "before" + envelope,
            envelope + "after"
        }) {
            incoming["output"] = broken;
            Reject<RequestValidationException>(() => Prepare(), "ambiguous external message");
        }
        incoming["output"] = envelope;
        foreach (string field in new[] { "role", "call_id", "extra", "internal_chat_message_metadata_passthrough" }) {
            incoming[field] = null;
            Reject<RequestValidationException>(() => Prepare(), "unexpected field " + field);
            incoming.Remove(field);
        }
        foreach (string id in new[] { "fco_", "fco_space here", "other", "fco_1\n" }) {
            incoming["id"] = id;
            Reject<RequestValidationException>(() => Prepare(), "bad external id");
        }
    }

    private static void CheckSearchPermissions() {
        string folder = Directory.CreateTempSubdirectory("ami-grant-").FullName;
        string path = Path.Combine(folder, "grant");
        const string query = "Docker Compose порядок запуска";
        try {
            var store = new SearchPermissionStore(path, TimeProvider.System);
            foreach (string invalid in new[] { "", " ", " x", "x ", "a\nb", "x\u200b", "a\u2028b", new string('a', 301) }) {
                Reject<ArgumentException>(() => store.Allow("mcp", invalid), "invalid search query");
            }
            Reject<ArgumentException>(() => store.Allow("other", query), "unknown permission mode");
            Require(!File.Exists(path) && store.Claim("mcp", query) is null, "no search grant by default");

            DateTimeOffset before = DateTimeOffset.UtcNow;
            store.Allow("mcp", query);
            Require(!File.ReadAllText(path).Contains("Docker") && !store.Status().Contains("Docker"), "no raw query");
            if (!OperatingSystem.IsWindows()) {
                UnixFileMode mode = File.GetUnixFileMode(path);
                Require(mode == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "private search permission");
            }
            Require(store.Claim("native", query) is null && store.Claim("mcp", query + "!") is null, "scope");
            SearchPermission first = store.Claim("mcp", query)!;
            Require(first.ExpiresAt >= before.AddMinutes(5) && first.ExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(5),
                "five minute window");
            Require(store.Claim("mcp", query) is null, "no duplicate during handshake");

            store.Allow("mcp", query);
            Require(!store.Consume(first), "new permission cannot be consumed by old request");
            store.Discard(first);
            SearchPermission second = store.Claim("mcp", query)!;
            Require(second.Id != first.Id && store.Consume(second) && !store.Consume(second), "single use");
            Require(new FileInfo(path).Length == 0, "consumed hash removed");

            store.Allow("native", query);
            SearchPermission revoked = store.Claim("native", query)!;
            store.Revoke();
            Require(!store.Consume(revoked), "revoked during handshake");
            SearchPermission expired = revoked with { ExpiresAt = DateTimeOffset.UtcNow };
            File.WriteAllBytes(path, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(expired));
            Require(!store.Consume(expired) && new FileInfo(path).Length == 0, "expired on final check");

            string limit = new string('a', 300);
            store.Allow("native", limit);
            SearchPermission? failed = store.Claim("native", limit);
            Require(failed is not null, "inclusive string limit");
            store.Discard(failed!);
            Require(store.Claim("native", limit) is null && new FileInfo(path).Length == 0, "no retry");
        } finally {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static void CheckNativeSearchLength() {
        var models = new HashSet<string> { "test" };
        JsonObject body = RequestBody.Parse("""
            {"model":"test","commands":{"search_query":[{"q":"запрос"}]},
             "settings":{"external_web_access":true,"allowed_callers":["direct"]}}
            """u8, default);
        JsonObject commands = body["commands"]!.AsObject();
        string? query = NativeSearchMapper.ReadQuery(body, models, out int limit);
        Require(query == "запрос" && limit == 4000, "default native search excerpt");
        foreach ((string level, int expected) in new[] { ("short", 1000), ("medium", 2000), ("long", 4000) }) {
            commands["response_length"] = level;
            query = NativeSearchMapper.ReadQuery(body, models, out limit);
            Require(query == "запрос" && limit == expected, "native search length leaves query unchanged");
        }
        foreach (JsonNode? unknown in new JsonNode?[] { null, "Long", "", 1, true, new JsonArray(), new JsonObject() }) {
            commands["response_length"] = unknown;
            Require(NativeSearchMapper.ReadQuery(body, models, out _) is null, "invalid native search length");
        }
        commands["response_length"] = "short";
        commands["open"] = new JsonArray();
        Require(NativeSearchMapper.ReadQuery(body, models, out _) is null, "extra command with length");
        commands.Remove("open");
        commands["search_query"]!.AsArray().Add(new JsonObject { ["q"] = "еще" });
        Require(NativeSearchMapper.ReadQuery(body, models, out _) is null, "two queries with length");
    }

    private static void CheckSearchSources() {
        const string url = "https://example.org/docs";
        const string prefix = "Title: Порядок запуска\nURL: " + url + "\nHighlights:\n";
        var item = new JsonObject { ["type"] = "text", ["text"] = prefix + "ответ" };
        var reply = new JsonObject { ["content"] = new JsonArray(item) };
        SearchSource source = SearchSourceMapper.Parse(reply);
        Require(source.Url == url && source.Excerpt == "ответ" && source.Title == "Порядок запуска", "one card");

        string longText = new string('a', 3999) + "😀ещё";
        item["text"] = prefix + longText;
        string excerpt = SearchSourceMapper.Parse(reply).Excerpt;
        Require(excerpt.Length == 4000 && excerpt.EndsWith('…') && !char.IsSurrogate(excerpt[^2]), "safe excerpt cut");

        item["text"] = prefix + new string('b', 4001);
        string plain = SearchSourceMapper.Parse(reply).Excerpt;
        Require(plain.Length == 4000 && plain.EndsWith('…'), "ellipsis within excerpt limit");
        item["text"] = prefix + new string('c', 3998) + "😀x";
        string pair = SearchSourceMapper.Parse(reply).Excerpt;
        Require(pair.Length == 3999 && pair.EndsWith('…') && !char.IsSurrogate(pair[^2]), "complete rune");

        foreach (int limit in new[] { 1000, 2000, 4000 }) {
            string exact = new string('x', limit - 2) + "😀";
            item["text"] = prefix + exact;
            Require(SearchSourceMapper.Parse(reply, limit).Excerpt == exact, "complete excerpt at limit");
            item["text"] = prefix + exact + "x";
            string shortened = SearchSourceMapper.Parse(reply, limit).Excerpt;
            Require(shortened == exact[..^2] + "…", "shortened excerpt preserves surrogate pair");
            item["text"] = prefix + exact + "\nTitle: other";
            Reject<InvalidDataException>(() => SearchSourceMapper.Parse(reply, limit), "second card beyond limit");
        }
        Reject<ArgumentOutOfRangeException>(() => SearchSourceMapper.Parse(reply, 1), "invalid excerpt minimum");
        Reject<ArgumentOutOfRangeException>(() => SearchSourceMapper.Parse(reply, 4001), "invalid excerpt maximum");

        foreach (string untrusted in new[] {
            prefix.Replace("Порядок", "Поря\u202eдок"), prefix.Replace("Порядок", "Заголовок\u2028URL:"),
            prefix.Replace(url, "https://example.org/\u2066docs"), prefix.Replace(url, "https://ex\u200bample.org"),
            prefix, prefix + "first\n" + prefix + "second",
            prefix + longText + "\r\n  Title: Другой ответ", prefix + "a\u2028url: https://example.net",
            prefix.Replace(url, "http://example.org"), prefix.Replace(url, "https://@example.org"),
            prefix.Replace(url, "https://127.0.0.1/"), prefix.Replace(url, "https://test.local/"),
            prefix.Replace(url, "https://example.org:8081/")
        }) {
            item["text"] = untrusted + (untrusted == prefix ? "" : "text");
            Reject<InvalidDataException>(() => SearchSourceMapper.Parse(reply), "unusable citation");
        }
        item["text"] = prefix + "ответ";
        reply["isError"] = true;
        Reject<InvalidDataException>(() => SearchSourceMapper.Parse(reply), "MCP tool error");
        reply.Remove("isError");
        reply["content"]!.AsArray().Add(item.DeepClone());
        Reject<InvalidDataException>(() => SearchSourceMapper.Parse(reply), "ambiguous source");
    }

    private static void CheckDesktopSearch() {
        var route = new ChatAdapterOptions("test", "provider", CacheConvention.SeparateFromInputAndTotal);
        JsonObject request = RequestBody.Parse("""
            {"model":"test","input":"привет","tool_choice":"auto",
             "tools":[{"type":"web_search","external_web_access":true}]}
            """u8, default);
        foreach (string summary in new[] { "none", "auto", "concise", "detailed" }) {
            request["reasoning"] = new JsonObject { ["effort"] = "none", ["summary"] = summary };
            PreparedChatRequest prepared = ChatRequestMapper.Prepare(request, route, default);
            var chat = JsonNode.Parse(prepared.Payload)!.AsObject();
            Require(prepared.WebSearchUnavailable && !chat.ContainsKey("tools") && !chat.ContainsKey("tool_choice")
                && !chat.ContainsKey("reasoning") && (string?)chat["messages"]![1]!["content"] == "привет", summary);
        }

        request["reasoning"]!["summary"] = "unknown";
        Reject<RequestValidationException>(() => ChatRequestMapper.Prepare(request, route, default), "unsupported summary");
        request.Remove("reasoning");
        JsonArray tools = request["tools"]!.AsArray();
        tools.Add(tools[0]!.DeepClone());
        Reject<RequestValidationException>(() => ChatRequestMapper.Prepare(request, route, default), "duplicate hosted tool");
        tools.RemoveAt(1);
        tools[0]!.AsObject().Remove("external_web_access");
        Reject<RequestValidationException>(() => ChatRequestMapper.Prepare(request, route, default), "missing access mode");
        tools[0]!["type"] = "unknown";
        Reject<RequestValidationException>(() => ChatRequestMapper.Prepare(request, route, default), "unknown tool");
    }

    private static async Task CheckRepliesAsync() {
        // первый байт каждой границы приходит отдельно, включая BOM, русские буквы и CRLF
        string delta = """{"choices":[{"index":0,"delta":{"content":"ответ"}}]}""";
        string finish = """{"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""";
        foreach (CacheConvention convention in Enum.GetValues<CacheConvention>()) {
            int cached = convention == CacheConvention.Unconfirmed ? 0 : 7;
            int input = convention == CacheConvention.IncludedInInputAndTotal ? 27 : 27 - cached;
            int total = convention == CacheConvention.SeparateFromInputAndTotal ? 23 : 30;
            var usage = new JsonObject {
                ["prompt_tokens"] = input,
                ["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = cached },
                ["completion_tokens"] = 3,
                ["completion_tokens_details"] = new JsonObject { ["reasoning_tokens"] = 2 },
                ["total_tokens"] = total
            };
            string counters = "{\"choices\":[],\r\ndata: \"usage\":" + usage.ToJsonString() + "}";
            string events = "\uFEFFdata: " + delta + "\r\rdata: " + finish + "\r\n\r\n" +
                "data: " + counters + "\r\n\r\ndata: [DONE]\n\n";
            var route = new ChatAdapterOptions("test", "provider", convention);
            foreach (bool stream in new[] { false, true }) {
                var request = new JsonObject { ["model"] = "test", ["input"] = "text", ["stream"] = stream };
                PreparedChatRequest prepared = ChatRequestMapper.Prepare(request, route, default);
                using var upstream = new SingleByteStream(Encoding.UTF8.GetBytes(events));
                using var result = new MemoryStream();
                var context = new DefaultHttpContext();
                context.Response.Body = result;
                await ChatResponseMapper.WriteResponseAsync(upstream, context.Response, prepared, default, default);

                string wire = Encoding.UTF8.GetString(result.ToArray());
                JsonNode snapshot;
                if (stream) {
                    string last = wire.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Last();
                    JsonNode terminal = JsonNode.Parse(last["data: ".Length..])!;
                    Require((string?)terminal["type"] == "response.completed", "SSE terminal");
                    snapshot = terminal["response"]!;
                } else {
                    snapshot = JsonNode.Parse(wire)!;
                }
                Require((string?)snapshot["output"]![0]!["content"]![0]!["text"] == "ответ", "full text");
                JsonNode stats = snapshot["usage"]!;
                Require((int)stats["output_tokens_details"]!["reasoning_tokens"]! == 2, "already counted");
                Require((int)stats["input_tokens"]! == 27 && (int)stats["output_tokens"]! == 3 &&
                        (int)stats["total_tokens"]! == 30 && (int)stats["input_tokens_details"]!["cached_tokens"]! == cached,
                        "client usage " + convention);
            }
        }
    }
}
