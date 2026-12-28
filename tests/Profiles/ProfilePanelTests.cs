using Ami.Configuration;
using Ami.Desktop;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Ami.Tests;

internal static class ProfilePanelTests {
    public static void Run() {
        if (!OperatingSystem.IsMacOS() || Environment.IsPrivilegedProcess) {
            throw new PlatformNotSupportedException();
        }
        string home = Environment.CurrentDirectory;
        string codex = Path.Combine(home, ".codex");
        if (Environment.GetEnvironmentVariable("HOME") != home ||
            Environment.GetEnvironmentVariable("CFFIXED_USER_HOME") != home ||
            Environment.GetEnvironmentVariable("CODEX_HOME") != codex ||
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) != home ||
            !Path.GetFileName(home).StartsWith("ami-panel-", StringComparison.Ordinal) ||
            Directory.Exists(codex) || Directory.Exists(ServiceLocation.DirectoryPath)) {
            throw new InvalidOperationException("Требуется отдельный временный профиль");
        }

        const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(ServiceLocation.DirectoryPath, owner);
        string file = Path.Combine(ServiceLocation.DirectoryPath, "route");
        LocalAddress original = LocalAddress.Load(4080, true, file);
        string profile = Path.Combine(codex, "ami.config.toml");
        AppBuilder.Configure<Application>().UsePlatformDetect().SetupWithoutStarting();
        var panel = new ProfilePanel(() => new ServiceStatus(ServiceState.Ready));
        var clients = (StackPanel)panel.Children[1];
        var info = (TextBlock)panel.Children[2];
        var confirmation = (StackPanel)panel.Children[3];
        Button cli = clients.Children.OfType<Button>().Single(button => (string?)button.Content == "Codex CLI");
        var apply = (Button)confirmation.Children[0];
        var cancel = (Button)confirmation.Children[1];
        Click(cli);
        Check(confirmation.IsVisible && info.Text!.Contains("ami.config.toml") && !info.Text.Contains(original.Prefix));
        Click(cancel);
        Check(!confirmation.IsVisible && !Directory.Exists(codex));
        Click(cli);
        panel.Update(false);
        Check(!confirmation.IsVisible && !Directory.Exists(codex));
        panel.Update(true);
        Click(cli);
        File.Delete(file);
        LocalAddress current = LocalAddress.Load(4080, true, file);
        Click(apply);
        Check(!confirmation.IsVisible && !Directory.Exists(codex));
        Click(cli);
        Click(apply);
        Check(!confirmation.IsVisible && File.ReadAllText(profile).Contains(current.BaseUrl));
        Check(!File.Exists(Path.Combine(codex, "config.toml")));
        Click(cli);
        Check(!confirmation.IsVisible && info.Text!.Contains("уже записано") && !info.Text.Contains(current.Prefix));
        Console.WriteLine("PASS  Кнопки Avalonia, отмена, потеря службы, смена адреса и повторное подключение CLI");
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Check(bool condition) {
        if (!condition) {
            throw new InvalidOperationException("Неожиданное состояние панели профилей");
        }
    }
}
