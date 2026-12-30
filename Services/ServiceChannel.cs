using Ami.Dto;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Ami.Services;

internal sealed class ServiceChannel(
    Func<bool> isConfigured,
    Func<bool> verified,
    Func<string, CancellationToken, Task<bool>> handle,
    DashboardService? dashboard = null) {
    private readonly Guid instance = Guid.NewGuid();
    private static readonly string Version = typeof(ServiceChannel).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    public async Task ServeAsync(CancellationToken stopping) {
        Report("ready");
        using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8, false, 128);
        try {
            var queue = new Queue<string>();
            Task<string?> next = input.ReadLineAsync(stopping).AsTask();
            while (!stopping.IsCancellationRequested) {
                if (queue.Count == 0) {
                    string? line = await next;
                    if (line is null or "quit") {
                        return;
                    }
                    next = input.ReadLineAsync(stopping).AsTask();
                    queue.Enqueue(line);
                }

                string command = queue.Dequeue();
                if (command.StartsWith("cancel-", StringComparison.Ordinal)) {
                    continue;
                }
                using var operation = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                Task result = ExecuteAsync(command, operation.Token);
                // выход не должен ждать длинной загрузки, даже если перед ним запросили статус
                while (!result.IsCompleted && await Task.WhenAny(next, result) == next) {
                    string? incoming = await next;
                    if (incoming is null or "quit") {
                        await operation.CancelAsync();
                        await result;
                        return;
                    }
                    next = input.ReadLineAsync(stopping).AsTask();
                    if (command.Length > 33 && command[32] == ':' &&
                        Cancellable(command[33..]) && incoming == "cancel-" + command[..32]) {
                        await operation.CancelAsync();
                    } else {
                        queue.Enqueue(incoming);
                        if (queue.Count == 16) {
                            await operation.CancelAsync();
                            break;
                        }
                    }
                }
                await result;
            }
        } catch (OperationCanceledException) when (stopping.IsCancellationRequested) {
            return;
        }
    }

    private static bool Cancellable(string command) {
        return command == "reload" || command.StartsWith("probe-", StringComparison.Ordinal);
    }

    private async Task ExecuteAsync(string command, CancellationToken cancellation) {
        string? requestId = null;
        if (command.Length > 33 && command[32] == ':' && Guid.TryParseExact(command[..32], "N", out _)) {
            requestId = command[..32];
            command = command[33..];
        }

        try {
            if (dashboard is not null && DashboardService.Recognizes(command)) {
                DashboardSnapshot snapshot = await dashboard.RunAsync(command, cancellation);
                ReportDashboard(requestId, snapshot);
            } else if (command == "dashboard" && requestId is not null) {
                ReportDashboard(requestId, new DashboardSnapshot("unavailable", [], 0, 1, false));
            } else if (command == "access") {
                var access = new {
                    state = "ready",
                    version = Version,
                    pid = Environment.ProcessId,
                    instance,
                    configured = isConfigured(),
                    verified = verified()
                };
                Console.WriteLine(JsonSerializer.Serialize(access));
            } else if (command == "status") {
                Report("ready");
            } else {
                Report(await handle(command, cancellation) ? "ready" : "invalid_command");
            }
        } catch (OperationCanceledException) when (cancellation.IsCancellationRequested) {
            if (dashboard is not null && Cancellable(command)) {
                DashboardSnapshot snapshot = await dashboard.RunAsync("dashboard", CancellationToken.None);
                ReportDashboard(requestId, snapshot with { Outcome = "cancelled" });
            }
        }
    }

    private void ReportDashboard(string? requestId, DashboardSnapshot snapshot) {
        var frame = new {
            state = "ready",
            version = Version,
            pid = Environment.ProcessId,
            instance,
            configured = isConfigured(),
            requestId,
            dashboard = snapshot
        };
        Console.WriteLine(JsonSerializer.Serialize(frame, JsonSerializerOptions.Web));
    }

    public void Report(string state) {
        var status = new { state, version = Version, pid = Environment.ProcessId, instance, configured = isConfigured() };
        Console.WriteLine(JsonSerializer.Serialize(status));
    }

    public static int Fail(string state) {
        try {
            Console.WriteLine(JsonSerializer.Serialize(new { state }));
        } catch (IOException) {
            // родитель мог завершиться раньше службы
        }
        return 1;
    }
}
