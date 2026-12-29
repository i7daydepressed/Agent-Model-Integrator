using Ami.Codex;
using Ami.Configuration;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Ami.Desktop;

internal sealed class ProfilePanel : StackPanel {
    private const string Hint = "Выберите клиент, чтобы проверить профиль и увидеть изменения до записи.";
    private readonly Button desktop = new() { Content = "Codex Desktop" };
    private readonly Button cli = new() { Content = "Codex CLI" };
    private readonly Button apply = new() { Content = "Применить" };
    private readonly Button cancel = new() { Content = "Отмена" };
    private readonly StackPanel confirmation = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly TextBlock description = new() { Text = Hint, FontSize = 14, TextWrapping = TextWrapping.Wrap };
    private readonly Func<ServiceStatus> status;
    private CodexProfileAdapter? adapter;
    private CodexProfileKind selected;
    private string? plan;
    private string? address;

    public event Action? Applied;

    public string Describe() {
        LocalAddress? current = CurrentAddress();
        if (current is null) {
            return "Проверка профилей доступна после запуска службы.";
        }
        var inspector = new CodexProfileAdapter(current, CodexClientInstallation.HomeDirectory());
        return $"Codex Desktop · {State(CodexProfileKind.Desktop)}\nCodex CLI · {State(CodexProfileKind.Cli)}";

        string State(CodexProfileKind kind) {
            return inspector.Status(kind).Code switch {
                "connected" => "профиль настроен",
                "not_connected" => "подключение не добавлено",
                "update_required" => "нужно обновить адрес",
                "client_missing" => "клиент не найден",
                "conflict" => "конфликт настроек",
                _ => "проверьте доступ и формат профиля"
            };
        }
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
            ShowResult(result.Code);
            return;
        }

        string file = kind == CodexProfileKind.Desktop ? "config.toml" : "ami.config.toml";
        string action = result.Changes.Contains("update_provider") ? "Обновить адрес AMI" : "Добавить подключение AMI";
        string selection = result.Changes.Contains("initial_selection")
            ? "В новом профиле будет выбрана GigaChat 4 708B через Cloud.ru без дополнительного усилия."
            : "Текущий выбор модели сохранится.";
        description.Text = $"{action} в {file}. {selection}";
        plan = result.PlanId;
        confirmation.IsVisible = true;
    }

    private void Apply() {
        if (adapter is null || plan is null || address is null || CurrentAddress()?.BaseUrl != address) {
            ShowResult("stale_plan");
            return;
        }
        CodexProfileResult result = adapter.Apply(selected, plan);
        ShowResult(result.Code);
        Applied?.Invoke();
    }

    private void ShowResult(string code) {
        Reset();
        string client = selected == CodexProfileKind.Desktop ? "Codex Desktop" : "Codex CLI";
        string message = code switch {
            "applied" => "Профиль сохранён. Доступ к модели проверяется при обращении к ней.",
            "connected" => "Подключение AMI уже записано. Изменений нет.",
            "client_missing" => "Установите клиент и повторите проверку профиля.",
            "conflict" => "Настройки AMI заняты или изменены вручную. Профиль сохранён без изменений.",
            "stale_plan" => "Настройки изменились. Откройте предварительный просмотр заново.",
            "unsafe_path" => "Проверьте права на каталог и файл профиля.",
            "invalid_profile" => "Проверьте формат TOML и настройки клиента.",
            "recovery_required" => "Не удалось подтвердить восстановление. Проверьте профиль и резервную копию.",
            _ => "Не удалось настроить профиль. Проверьте доступ к файлу."
        };
        description.Text = $"{client}. {message}";
    }
}
