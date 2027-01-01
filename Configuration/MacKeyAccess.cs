using System.Diagnostics;
using System.Runtime.InteropServices;
using Ami.Dto;

namespace Ami.Configuration;

// системный диалог разрешен только в отдельной копии службы на время одного чтения
internal static class MacKeyAccess {
    public static async Task<KeyProblem> RequestAsync(string providerId, CancellationToken cancellation) {
        MacProviderVault.ValidateProvider(providerId);
        cancellation.ThrowIfCancellationRequested();
        string executable = Environment.ProcessPath ?? throw new IOException();
        var info = new ProcessStartInfo(executable) {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        info.ArgumentList.Add("service");
        info.ArgumentList.Add("key-access");

        using Process child = KeyTransport.Start(info, out var channel);
        using var stream = channel ?? throw new IOException();
        try {
            byte[] command = providerId switch {
                "cloudru" => [(byte)KeyAction.RestoreCloud],
                "sber" => [(byte)KeyAction.RestoreSber],
                _ => [(byte)KeyAction.RestoreProvider, .. Guid.ParseExact(providerId[5..], "N").ToByteArray()]
            };
            await stream.WriteAsync(command, cancellation);
            byte[] result = new byte[KeyProblem.Size];
            await stream.ReadExactlyAsync(result, cancellation);
            await child.WaitForExitAsync(cancellation);
            return child.ExitCode == 0 ? KeyProblem.Read(result) : new(KeyStage.Access);
        } finally {
            if (!child.HasExited) {
                child.Kill();
                await child.WaitForExitAsync();
            }
        }
    }

    private static string ReadCustom(Stream stream) {
        Span<byte> bytes = stackalloc byte[16];
        stream.ReadExactly(bytes);
        return "user-" + new Guid(bytes).ToString("N");
    }

    // от запуска из терминала защищают проверка родителя и закрытый канал KeyTransport
    internal static int RunChild(Func<string, KeyProblem> request) {
        try {
            if (!OperatingSystem.IsMacOS() || Environment.IsPrivilegedProcess) {
                return 1;
            }
            using Process parent = Process.GetProcessById(getppid());
            if (Environment.ProcessPath is not string executable || parent.MainModule?.FileName != executable) {
                return 1;
            }
            using var stream = KeyTransport.Receive();
            if (stream is null) {
                return 1;
            }
            stream.ReadTimeout = 5000;
            string? provider = stream.ReadByte() switch {
                (int)KeyAction.RestoreCloud => "cloudru",
                (int)KeyAction.RestoreSber => "sber",
                (int)KeyAction.RestoreProvider => ReadCustom(stream),
                _ => null
            };
            if (provider is null) {
                return 1;
            }
            MacProviderVault.ValidateProvider(provider);
            if (parent.HasExited) {
                return 1;
            }
            // при аварийной остановке службы не оставляем окно разрешения без владельца
            Task<int> disconnected = stream.ReadAsync(new byte[1]).AsTask();
            Task<KeyProblem> pending = Task.Run(() => request(provider));
            if (Task.WaitAny([pending, disconnected], TimeSpan.FromSeconds(60)) != 0) {
                return 1;
            }
            KeyProblem problem = pending.GetAwaiter().GetResult();
            Span<byte> result = stackalloc byte[KeyProblem.Size];
            problem.Write(result);
            stream.Write(result);
            return 0;
        } catch (Exception) {
            return 1;
        }
    }

    [DllImport("libSystem")]
    private static extern int getppid();
}
