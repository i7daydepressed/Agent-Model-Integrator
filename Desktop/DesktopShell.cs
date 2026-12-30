using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;

namespace Ami.Desktop;

internal sealed class DesktopShell {
    private readonly IClassicDesktopStyleApplicationLifetime desktop;
    private readonly ServiceClient service = new();
    private readonly CheckReporter reporter;
    private readonly StatusWindow window;
    private readonly NativeMenuItem openItem;
    private readonly NativeMenuItem quitItem;
    private readonly TrayIcon tray;
    private readonly DispatcherTimer updates = new() { Interval = TimeSpan.FromSeconds(4) };
    private bool exiting;
    private bool allowShutdown;

    public DesktopShell(Application app, IClassicDesktopStyleApplicationLifetime desktop) {
        this.desktop = desktop;
        bool check = desktop.Args is ["--check"];
        reporter = new CheckReporter(check);

        string iconPath = Path.Combine(DesktopPaths.ResourcesDirectory, "AMI.png");
        var icon = new WindowIcon(iconPath);
        window = new StatusWindow(icon, service, Refresh, RequestExit);
        updates.Tick += (_, _) => {
            if (!exiting && window.IsVisible && service.Status.State == ServiceState.Ready) {
                _ = service.RequestAsync("dashboard", background: true);
            }
        };
        window.Opened += (_, _) => updates.Start();
        window.Closed += (_, _) => updates.Stop();
        openItem = new NativeMenuItem("Открыть AMI") { Command = new MenuCommand(OpenWindow) };
        quitItem = new NativeMenuItem("Выйти из AMI") { Command = new MenuCommand(RequestExit) };
        var menu = new NativeMenu();
        menu.Items.Add(openItem);
        var keys = new NativeMenuItem("Ключи") {
            Command = new MenuCommand(() => {
                OpenWindow();
                window.OpenKeys();
            })
        };
        menu.Items.Add(keys);
        menu.Items.Add(quitItem);
        tray = new TrayIcon { Icon = icon, ToolTipText = "Agent Model Integrator", Menu = menu, IsVisible = true };
        MacOSProperties.SetIsTemplateIcon(tray, true);
        TrayIcon.SetIcons(app, new TrayIcons { tray });

        desktop.MainWindow = window;
        desktop.ShutdownRequested += (_, args) => {
            if (!allowShutdown) {
                args.Cancel = true;
                RequestExit();
            }
        };
        desktop.Exit += (_, _) => {
            updates.Stop();
            service.Dispose();
            tray.Dispose();
        };

        service.Changed += changed => {
            if (changed.Dashboard is null) {
                reporter.Write(changed.CheckName);
            }
            Dispatcher.UIThread.Post(UpdateWindow);
            if (changed is { State: ServiceState.Ready, Dashboard: null }) {
                _ = service.RequestAsync("dashboard", background: true);
            }
        };
        service.SessionEnded += () => Dispatcher.UIThread.Post(UpdateWindow);

        if (check) {
            bool started = false;
            window.Opened += (_, _) => {
                if (started) {
                    return;
                }

                started = true;
                Dispatcher.UIThread.Post(() => _ = RunCheckAsync(), DispatcherPriority.Background);
            };
        }
        UpdateWindow();
    }

    public void Start() {
        Refresh();
    }

    private void Refresh() {
        if (!exiting) {
            window.RefreshProfiles();
            _ = service.StartOrStatusAsync();
        }
    }

    private void UpdateWindow() {
        ServiceStatus current = service.Status;
        window.UpdateStatus(current, service.HasSession);
        quitItem.IsEnabled = current.State != ServiceState.Stopping;
        quitItem.Header = current.State == ServiceState.StopTimeout ? "Повторить выход из AMI" : "Выйти из AMI";
    }

    private void OpenWindow() {
        if (!window.IsVisible) {
            window.Show();
        }

        window.Activate();
        if (service.HasSession && !exiting && service.Status.State is not (ServiceState.Stopping or ServiceState.StopTimeout)) {
            Refresh();
        }
    }

    private void RequestExit() {
        if (!exiting) {
            _ = ExitAsync();
        }
    }

    private async Task ExitAsync() {
        exiting = true;
        window.LockKeys();
        UpdateWindow();
        bool stopped = await service.StopAsync();
        if (stopped) {
            allowShutdown = true;
            window.AllowClose = true;
            desktop.Shutdown();
        } else {
            exiting = false;
            OpenWindow();
            UpdateWindow();
            if (quitItem.IsEnabled) {
                reporter.Write("exit_retry_ready");
            }
        }
    }

    private static void Execute(NativeMenuItem item) {
        if (item.IsEnabled && item.Command?.CanExecute(item.CommandParameter) == true) {
            item.Command.Execute(item.CommandParameter);
        }
    }

    // проверка использует жизненный цикл окна и команды установленных пунктов меню
    private async Task RunCheckAsync() {
        try {
            window.Close();
            if (window.IsVisible) {
                reporter.Write("check_error");
                RequestExit();
                return;
            }

            reporter.Write("window_closed");
            if (await Task.Run(Console.ReadLine) != "reopen") {
                reporter.Write("check_error");
                RequestExit();
                return;
            }

            Execute(openItem);
            if (!window.IsVisible) {
                reporter.Write("check_error");
                RequestExit();
                return;
            }

            reporter.Write("window_reopened");
            while (await Task.Run(Console.ReadLine) is string command) {
                if (command != "quit") {
                    reporter.Write("check_error");
                    RequestExit();
                    return;
                }

                Execute(quitItem);
            }
        } catch (IOException) {
            reporter.Write("check_error");
        }

        RequestExit();
    }
}
