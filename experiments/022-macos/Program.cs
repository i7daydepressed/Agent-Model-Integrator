using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using Ami.Api;
using Ami.Configuration;
using Microsoft.AspNetCore.Connections;

namespace Ami.Probe;

internal static class Program {
    private static readonly Guid Instance = Guid.NewGuid();
    private static readonly string? Version = typeof(Program).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0];
    private static string last = "idle";

    public static async Task<int> Main(string[] args) {
        try {
            if (!OperatingSystem.IsMacOS() || Environment.IsPrivilegedProcess ||
                args.Length != 2 || !int.TryParse(args[0], out int port) || port is < 1024 or > 65535 ||
                !int.TryParse(args[1], out int mock) || mock is < 1024 or > 65535 || mock == port) {
                return 2;
            }

            return await RunAsync(port, mock);
        } catch (IOException error) when (error.InnerException is AddressInUseException) {
            Report("occupied");
            return 3;
        } catch (Exception) {
            Report("failed");
            return 1;
        }
    }

    private static async Task<int> RunAsync(int port, int mock) {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 2048;
            options.Listen(IPAddress.Loopback, port);
        });

        await using var app = builder.Build();
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
        using var provider = new HttpClient(handler) {
            BaseAddress = new Uri($"http://127.0.0.1:{mock}/"),
            Timeout = TimeSpan.FromSeconds(3)
        };
        var stopping = app.Lifetime.ApplicationStopping;
        app.UseMiddleware<GlobalExceptionHandler>(stopping);
        LocalAddress? address = null;
        app.Run(context => HandleAsync(context, Volatile.Read(ref address), provider, stopping));
        await app.StartAsync();

        try {
            if (ProbeVault.Create() != 0) {
                Report("storage");
                return 4;
            }

            // адрес публикуется только после успешной привязки
            var local = LocalAddress.Load(port, allowCreation: true, file: "route");
            Volatile.Write(ref address, local);
            Report("ready");
            while (Console.ReadLine() is string command && command != "quit") {
                switch (command) {
                    case "status":
                        Report("ready");
                        break;
                    case "replace":
                    case "lock":
                        Report(ProbeVault.Change(command == "replace") ? "changed" : "storage");
                        break;
                    default:
                        Report("unknown");
                        break;
                }
            }
        } finally {
            try {
                await app.StopAsync(TimeSpan.FromSeconds(5));
            } finally {
                if (ProbeVault.Delete() != 0) {
                    throw new InvalidOperationException();
                }
            }
        }
        return 0;
    }

    private static void Report(string state) {
        Console.WriteLine(JsonSerializer.Serialize(new {
            state, version = Version, instance = Instance, pid = Environment.ProcessId,
            last = Volatile.Read(ref last), models = ProbeCatalog.ForCodex()
        }));
    }

    private static async Task HandleAsync(
        HttpContext context,
        LocalAddress? address,
        HttpClient provider,
        CancellationToken stopping) {
        HttpRequest request = context.Request;
        context.Response.Headers.CacheControl = "no-store";
        if (address is null || request.Host.Value != address.Authority ||
            request.Headers.ContainsKey("Origin") || !HttpMethods.IsPost(request.Method) ||
            request.Path.Value != address.Prefix + "/responses" || request.QueryString.HasValue) {
            context.Response.StatusCode = 404;
            return;
        }

        using var active = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
        var token = active.Token;
        int slot;
        bool stream = false;
        try {
            using var input = await JsonDocument.ParseAsync(request.Body, cancellationToken: token);
            JsonElement root = input.RootElement;
            string? model = root.GetProperty("model").GetString();
            string? effort = root.GetProperty("effort").GetString();
            slot = ProbeCatalog.Resolve(model, effort);
            stream = root.TryGetProperty("stream", out JsonElement value) && value.GetBoolean();
            if (root.GetProperty("input").GetString() != "17+26") {
                slot = 0;
            }
        } catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException) {
            slot = 0;
        }
        if (slot == 0) {
            context.Response.StatusCode = 400;
            return;
        }

        string? key = ProbeVault.ReadFixture(slot);
        if (key is null) {
            Volatile.Write(ref last, "key_unavailable");
            context.Response.StatusCode = 503;
            return;
        }

        if (stream) {
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync("data: start\n\n", token);
            await context.Response.Body.FlushAsync(token);
        }

        using var question = new HttpRequestMessage(HttpMethod.Post, $"fixture/{slot}");
        question.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        question.Content = new StringContent("17+26");
        Volatile.Write(ref last, "unavailable");
        using HttpResponseMessage response = await provider.SendAsync(question, token);
        if (response.StatusCode != HttpStatusCode.OK || await response.Content.ReadAsStringAsync(token) != "43") {
            if (stream) {
                context.Abort();
                return;
            }
            context.Response.StatusCode = 502;
            return;
        }
        Volatile.Write(ref last, "answered");
        if (stream) {
            await context.Response.WriteAsync("data: completed 43\n\n", token);
            return;
        }
        await context.Response.WriteAsJsonAsync(new { answer = 43, instance = Instance }, token);
    }
}
