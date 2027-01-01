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
        var fields = (StackPanel)panel.Children[3];
        var confirmation = (StackPanel)panel.Children[4];
        Button cli = clients.Children.OfType<Button>().Single(button => (string?)button.Content == "Codex CLI");
        var apply = (Button)confirmation.Children[0];
        var cancel = (Button)confirmation.Children[1];
        Click(cli);
        Check(confirmation.IsVisible && info.Text!.Contains("ami.config.toml") && !info.Text.Contains(original.Prefix));
        var path = fields.Children.OfType<SelectableTextBlock>().Single();
        Check(path.Text == profile);
        path.SelectAll();
        Check(path.SelectedText == profile);
        string preview = string.Join(" ", fields.Children.OfType<Grid>().SelectMany(row =>
            row.Children.OfType<TextBlock>().Select(cell => cell.Text)));
        Check(preview.Contains("model_providers.ami.model_catalog_url") &&
            preview.Contains("model_reasoning_effort") && preview.Contains("127.0.0.1:4080") &&
            !preview.Contains("ami-loopback") && !preview.Contains(original.Prefix));
        Click(cancel);
        Check(fields.Children.Count == 0);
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
        string unmanaged = $"model_provider = \"gigachat-4-708b\"\n[model_providers.gigachat-4-708b]\n" +
            $"base_url = \"{current.BaseUrl}\"\nexperimental_bearer_token = \"private-fixture\"\n";
        File.WriteAllText(profile, unmanaged);
        Click(cli);
        var summary = new StackPanel();
        panel.Describe(summary);
        string labels = string.Join(" ", summary.Children.OfType<TextBlock>().Select(cell => cell.Text));
        Check(summary.Children.OfType<SelectableTextBlock>().Any(cell => cell.Text == profile));
        Check(!confirmation.IsVisible && labels.Contains("gigachat-4-708b") && labels.Contains("127.0.0.1:4080") &&
            labels.Contains("нет управляемого раздела") && !labels.Contains(current.Prefix) &&
            !labels.Contains("private-fixture") && File.ReadAllText(profile) == unmanaged);
        string common = Path.Combine(codex, "config.toml");
        File.WriteAllText(common, "model_catalog_json = \"private-fixture\"\n");
        File.SetUnixFileMode(common, UnixFileMode.UserWrite | UnixFileMode.UserRead);
        Click(cli);
        panel.Describe(summary);
        Check(!confirmation.IsVisible && info.Text!.Contains("model_catalog_json") && !info.Text.Contains("private-fixture") &&
            summary.Children.OfType<SelectableTextBlock>().Last().Text == common);
        Console.WriteLine("PASS  Кнопки Avalonia, отмена, потеря службы, смена адреса и повторное подключение CLI");
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Check(bool condition) {
        if (!condition) {
            throw new InvalidOperationException("Неожиданное состояние панели профилей");
        }
    }
}
