using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Ami.Desktop;

internal sealed class StatusWindow : Window {
    private static readonly IBrush Ink = Brush.Parse("#18273B");
    private static readonly IBrush Muted = Brush.Parse("#52647A");
    private readonly TextBlock status = new() {
        FontSize = 19,
        FontWeight = FontWeight.SemiBold,
        Foreground = Ink,
        TextWrapping = TextWrapping.Wrap
    };
    private readonly TextBlock detail = new() {
        Foreground = Muted,
        FontSize = 14,
        TextWrapping = TextWrapping.Wrap
    };
    private readonly Button refresh = new() { Content = "Проверить состояние", Padding = new Thickness(14, 8) };
    private readonly Button exit = new() { Content = "Выйти из AMI", Padding = new Thickness(14, 8) };

    private readonly ProfilePanel profiles;

    public bool AllowClose { get; set; }

    public StatusWindow(WindowIcon icon, Action check, Action quit, Func<ServiceStatus> current) {
        profiles = new ProfilePanel(current);
        Title = "Agent Model Integrator";
        Icon = icon;
        Width = 510;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        Background = Brush.Parse("#F1F4F8");
        refresh.Click += (_, _) => check();
        exit.Click += (_, _) => quit();
        Closing += (_, args) => {
            if (!AllowClose) {
                args.Cancel = true;
                profiles.Reset();
                Hide();
            }
        };

        Content = new StackPanel {
            Margin = new Thickness(22),
            Spacing = 14,
            Children = {
                new TextBlock { Text = "Agent Model Integrator", FontSize = 22, FontWeight = FontWeight.SemiBold, Foreground = Ink },
                new Border {
                    Background = Brushes.White,
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(14),
                    Child = new StackPanel { Spacing = 7, Children = { status, detail } }
                },
                new Border {
                    Background = Brushes.White,
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(14),
                    Child = profiles
                },
                new StackPanel {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Children = { refresh, exit }
                }
            }
        };
    }

    public void UpdateStatus(ServiceStatus current, bool hasSession) {
        status.Text = current.State switch {
            ServiceState.Starting => "Запуск службы",
            ServiceState.SlowStart => "Служба еще запускается",
            ServiceState.Ready => "Служба работает",
            ServiceState.Occupied => "Порт занят",
            ServiceState.AlreadyRunning => "Другой экземпляр AMI работает",
            ServiceState.Failed => "Не удалось запустить службу",
            ServiceState.StateError => "Не удалось узнать состояние службы",
            ServiceState.Unsupported => "Запуск недоступен на этой системе",
            ServiceState.Lost => "Связь со службой потеряна",
            ServiceState.Stopping => "Завершение службы",
            ServiceState.StopTimeout => "Остановка пока не подтверждена",
            _ => "Служба остановлена"
        };

        detail.Text = current.State switch {
            ServiceState.Ready => ReadyDetail(current),
            ServiceState.Starting => "Ожидается ответ от запущенного экземпляра.",
            ServiceState.SlowStart => "Подождите или проверьте состояние еще раз.",
            ServiceState.Occupied => "Освободите выбранный порт для повторного запуска.",
            ServiceState.AlreadyRunning => "Выберите «Выйти из AMI» в меню другого экземпляра.",
            ServiceState.Lost => "Состояние и версия службы неизвестны.",
            ServiceState.Stopping => "Ожидается фактическое завершение процесса.",
            ServiceState.StopTimeout => "Повторите выход. Пока процесс не завершится, AMI останется открытым.",
            _ => "Проверьте состояние перед новым запуском."
        };

        profiles.Update(current.State == ServiceState.Ready);
        refresh.IsEnabled = current.State is not (ServiceState.Stopping or ServiceState.StopTimeout);
        refresh.Content = hasSession ? "Проверить состояние" : "Повторить запуск";
        exit.IsEnabled = current.State != ServiceState.Stopping;
        exit.Content = current.State == ServiceState.StopTimeout ? "Повторить выход" : "Выйти из AMI";
    }

    private static string ReadyDetail(ServiceStatus current) {
        string version = current.Version?.Split('+', 2)[0] ?? "";
        if (version.Length > 24) {
            version = version[..21] + "…";
        }
        string message = $"Версия службы {version}.";
        if (current.Configured == false) {
            message += " Модель пока не подключена.";
        } else if (current.Verified) {
            message += " Получен ответ GigaChat 4 708B через Cloud.ru.";
        } else {
            message += " Подключение настроено. Ответ модели пока не подтверждён.";
        }
        return message;
    }
}
