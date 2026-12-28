using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace Ami.Desktop;

internal sealed class DesktopApplication : Application {
    public override void Initialize() {
        RequestedThemeVariant = ThemeVariant.Light;
        Styles.Add(new FluentTheme());
    }

    public override void OnFrameworkInitializationCompleted() {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) {
            var shell = new DesktopShell(this, desktop);
            shell.Start();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
