using Ami.Codex;
using Ami.Configuration;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static Ami.Desktop.DashboardStyle;

namespace Ami.Desktop;

internal sealed class ProfilePanel : StackPanel {
    private const string Hint = "Выберите клиент, чтобы проверить профиль и увидеть изменения до записи.";
    private readonly Button desktop = new() { Content = "Codex Desktop" };
    private readonly Button cli = new() { Content = "Codex CLI" };
    private readonly Button apply = new() { Content = "Применить" };
    private readonly Button cancel = new() { Content = "Отмена" };
    private readonly StackPanel confirmation = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly TextBlock description = new() { Text = Hint, FontSize = 14, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel fields = new() { Spacing = 7 };
    private readonly Func<ServiceStatus> status;
    private CodexProfileAdapter? adapter;
    private CodexProfileKind selected;
    private string? plan;
    private string? address;

    public event Action? ProfilesChanged;

    public void Describe(StackPanel summary) {
        summary.Children.Clear();
        LocalAddress? current = CurrentAddress();
        if (current is null) {
            summary.Children.Add(Label("Проверка профилей доступна после запуска службы.", 14, Muted));
            return;
        }
        string home = CodexClientInstallation.HomeDirectory();
        var inspector = new CodexProfileAdapter(current, home);
        foreach (CodexProfileKind kind in new[] { CodexProfileKind.Desktop, CodexProfileKind.Cli }) {
            CodexProfileResult result = inspector.Status(kind);
            string label = kind == CodexProfileKind.Desktop ? "Codex Desktop" : "Codex CLI";
            string state = result.Code switch {
                "connected" => "Профиль настроен",
                "not_connected" => "Не подключён",
                "update_required" => "Нужно обновить адрес",
                "client_missing" => "Клиент не найден",
                "conflict" => "Конфликт настроек",
                "unsafe_path" => "Нет безопасного доступа к файлу",
                "invalid_profile" => "Проверьте формат TOML",
                _ => "Не удалось проверить профиль"
            };
            if (kind == CodexProfileKind.Cli) {
                summary.Children.Add(new Border { Height = 1, Background = Line, Margin = new Thickness(0, 5) });
            }
            summary.Children.Add(Pair(Label(label, 16, Ink, true),
                Label(state, 13, result.Code == "connected" ? Accent : Warning, true)));
            summary.Children.Add(FilePath(home, kind));
            if (result.Common) {
                summary.Children.Add(Label("Причина в общем файле Codex", 12, Muted));
                summary.Children.Add(FilePath(home, CodexProfileKind.Desktop));
            }
            if (result.Connection is string connection) {
                summary.Children.Add(Label(connection, 13, Muted));
            }
            if (result.Reason is string reason) {
                summary.Children.Add(Label(reason, 13, Warning));
            }
        }
    }

    private static SelectableTextBlock FilePath(string home, CodexProfileKind kind) {
        return new SelectableTextBlock {
            Text = Path.Combine(home, CodexProfileAdapter.TargetName(kind)),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            Foreground = Ink,
            SelectionBrush = Selected,
            SelectionForegroundBrush = Ink
        };
    }

    private void ShowFields(CodexProfileResult result) {
        void Row(string name, string before, string after, bool header = false) {
            TextBlock from = Label(before, 12, Muted, header);
            TextBlock to = Label(after, 12, header ? Muted : Accent, true);
            Grid.SetColumn(from, 1);
            Grid.SetColumn(to, 2);
            fields.Children.Add(new Grid {
                ColumnDefinitions = new ColumnDefinitions("1.5*,*,*"),
                ColumnSpacing = 8,
                Children = { Label(name, 12, header ? Muted : Ink, header), from, to }
            });
            fields.Children.Add(new Border { Height = 1, Background = Line });
        }
        fields.Children.Add(FilePath(CodexClientInstallation.HomeDirectory(), selected));
        Row("Поле", "Сейчас", "После применения", true);
        foreach (CodexFieldChange field in result.Fields) {
            Row(field.Name, field.Before, field.After);
        }
        fields.Children.Add(Label("Приватная часть адреса и токены скрыты.", 12, Muted));
    }

    public ProfilePanel(Func<ServiceStatus> status) {
        this.status = status;
        Spacing = 10;
        Children.Add(new TextBlock { Text = "Подключение Codex", FontSize = 17, FontWeight = FontWeight.SemiBold });
        Children.Add(new StackPanel {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { desktop, cli }
        });
        Children.Add(description);
        Children.Add(fields);
        confirmation.Children.Add(apply);
        confirmation.Children.Add(cancel);
        confirmation.IsVisible = false;
        Children.Add(confirmation);
        desktop.Click += (_, _) => Preview(CodexProfileKind.Desktop);
        cli.Click += (_, _) => Preview(CodexProfileKind.Cli);
        cancel.Click += (_, _) => Reset();
        apply.Click += (_, _) => Apply();
    }

    public void Update(bool ready) {
        IsEnabled = ready;
        if (!ready) {
            Reset();
        }
    }

    public void Reset() {
        fields.Children.Clear();
        adapter = null;
        plan = null;
        address = null;
        confirmation.IsVisible = false;
        description.Text = Hint;
    }

    private LocalAddress? CurrentAddress() {
        if (status().State != ServiceState.Ready) {
            return null;
        }
        try {
            string path = Path.Combine(ServiceLocation.DirectoryPath, "route");
            return LocalAddress.Load(ServiceLocation.Port, allowCreation: false, path);
        } catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException) {
            return null;
        }
    }

    private void Preview(CodexProfileKind kind) {
        Reset();
        LocalAddress? current = CurrentAddress();
        if (current is null) {
            description.Text = "Не удалось подтвердить адрес службы. Проверьте состояние AMI.";
            return;
        }
        selected = kind;
        address = current.BaseUrl;
        adapter = new CodexProfileAdapter(current, CodexClientInstallation.HomeDirectory());
        CodexProfileResult result = adapter.Preview(kind);
        if (result.Code != "preview" || result.PlanId is null) {
            ShowResult(result.Code, result.Reason);
            ProfilesChanged?.Invoke();
            return;
        }

        string file = CodexProfileAdapter.TargetName(kind);
        string action = result.CreatesFile ? $"Создать {file}" : result.Changes.Contains("update_provider")
            ? $"Обновить адрес AMI в {file}" : $"Добавить подключение AMI в {file}";
        string selection = result.Changes.Contains("initial_selection")
            ? "Начальная модель — Cloud.ru · GigaChat 4 708B."
            : "Текущий выбор модели сохранится.";
        description.Text = $"{action}. {selection}";
        ShowFields(result);
        plan = result.PlanId;
        confirmation.IsVisible = true;
        Dispatcher.UIThread.Post(() => {
            if (confirmation.IsVisible) {
                confirmation.BringIntoView();
            }
        }, DispatcherPriority.Background);
    }

    private void Apply() {
        if (adapter is null || plan is null || address is null || CurrentAddress()?.BaseUrl != address ||
            !adapter.UsesDirectory(CodexClientInstallation.HomeDirectory())) {
            ShowResult("stale_plan");
            return;
        }
        CodexProfileResult result = adapter.Apply(selected, plan);
        ShowResult(result.Code, result.Reason);
        ProfilesChanged?.Invoke();
    }

    private void ShowResult(string code, string? reason = null) {
        Reset();
        string client = selected == CodexProfileKind.Desktop ? "Codex Desktop" : "Codex CLI";
        string message = code switch {
            "applied" => "Профиль сохранён. Доступ к модели проверяется при обращении к ней.",
            "connected" => "Подключение AMI уже записано. Изменений нет.",
            "client_missing" => "Установите клиент и повторите проверку профиля.",
            "conflict" => reason ?? "Раздел [model_providers.ami] конфликтует с существующими настройками. Файл не изменён.",
            "stale_plan" => "Настройки изменились. Откройте предварительный просмотр заново.",
            "unsafe_path" => "Проверьте права на каталог и файл профиля.",
            "invalid_profile" => "Проверьте формат TOML и настройки клиента.",
            "recovery_required" => "Не удалось подтвердить восстановление. Проверьте профиль и резервную копию.",
            _ => "Не удалось настроить профиль. Проверьте доступ к файлу."
        };
        description.Text = $"{client}. {message}";
    }
}
