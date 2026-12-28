using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Ami.Services;

internal sealed class ServiceChannel(bool configured) {
    private readonly Guid instance = Guid.NewGuid();
    private static readonly string Version = typeof(ServiceChannel).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    public async Task ServeAsync(CancellationToken stopping) {
        Report("ready");
        using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8, false, 128);
        try {
            // закрытие родительского канала завершает службу так же, как явная команда выхода
            while (!stopping.IsCancellationRequested) {
                string? command = await input.ReadLineAsync(stopping);
                if (command is null or "quit") {
                    return;
                }
                Report(command == "status" ? "ready" : "invalid_command");
            }
        } catch (OperationCanceledException) when (stopping.IsCancellationRequested) {
            return;
        }
    }

    public void Report(string state) {
        var status = new { state, version = Version, pid = Environment.ProcessId, instance, configured };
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
