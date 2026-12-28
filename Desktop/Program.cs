using Avalonia;
using Avalonia.Controls;

namespace Ami.Desktop;

internal static class Program {
    [STAThread]
    public static int Main(string[] args) {
        if (args.Length != 0 && args is not ["--check"]) {
            Console.Error.WriteLine("Ожидается --check или запуск без аргументов.");
            return 2;
        }

        var builder = AppBuilder.Configure<DesktopApplication>();
        builder.UsePlatformDetect();
        builder.With(new MacOSPlatformOptions { ShowInDock = false });
        return builder.StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
    }
}
