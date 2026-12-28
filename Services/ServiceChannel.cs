using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Ami.Services;

internal sealed class ServiceChannel(
    Func<bool> isConfigured,
    Func<bool> verified,
    Func<string, CancellationToken, Task<bool>> handle) {
    private readonly Guid instance = Guid.NewGuid();
    private static readonly string Version = typeof(ServiceChannel).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    public async Task ServeAsync(CancellationToken stopping) {
        Report("ready");
        using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8, false, 128);
        try {
            // закрытие родительского канала завершает службу так же, как явная команда выхода
            Task<string?> next = input.ReadLineAsync(stopping).AsTask();
            while (!stopping.IsCancellationRequested) {
                string? command = await next;
                if (command is null or "quit") {
                    return;
                }
                next = input.ReadLineAsync(stopping).AsTask();
                if (command == "access") {
                    var access = new {
                        state = "ready",
                        version = Version,
                        pid = Environment.ProcessId,
                        instance,
                        configured = isConfigured(),
                        verified = verified()
                    };
                    Console.WriteLine(JsonSerializer.Serialize(access));
                    continue;
                }
                if (command == "status") {
                    Report("ready");
                    continue;
                }
                using var operation = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                Task<bool> result = handle(command, operation.Token);
                // при выходе из приложения не ждем таймаута поставщика
                if (!result.IsCompleted && await Task.WhenAny(next, result) == next && await next is null or "quit") {
                    await operation.CancelAsync();
                    try {
                        await result;
                    } catch (OperationCanceledException) when (operation.IsCancellationRequested) {
                        // завершаем обработку после остановки запроса
                    }
                    return;
                }
                Report(await result ? "ready" : "invalid_command");
            }
        } catch (OperationCanceledException) when (stopping.IsCancellationRequested) {
            return;
        }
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
