using Avalonia;

namespace Ami.Preview;

internal static class Program {
    [STAThread]
    public static int Main(string[] args) {
        if (args.Length != 0 && args is not ["--capture", _]) {
            Console.Error.WriteLine("Ожидается --capture <новый каталог>");
            return 2;
        }

        var builder = AppBuilder.Configure<PreviewApplication>();
        builder.UsePlatformDetect();
        return builder.StartWithClassicDesktopLifetime(args);
    }
}
