using Ami.Configuration;
using Ami.Dto;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using static Ami.Desktop.DashboardStyle;

namespace Ami.Desktop;

internal sealed class KeyWindow : Window {
    private readonly KeyClient client;
    private readonly Action changed;
    private readonly Func<bool> active;
    private readonly StackPanel content = new() { Spacing = 16, Margin = new Thickness(24) };
    private readonly DispatcherTimer timer = new();
    private KeyReceipt snapshot;
    private TextBox? input;
    private bool saving;
    private bool ended;

    public KeyWindow(KeyClient client, KeyReceipt snapshot, long started, Func<bool> active, Action changed) {
        this.active = active;
        this.client = client;
        this.changed = changed;
        this.snapshot = snapshot;
        Title = "Ключи · AMI";
        Background = DashboardStyle.Canvas;
        Width = 564;
        Height = 460;
        MinWidth = 484;
        MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = new ScrollViewer { Content = content };
        timer.Tick += (_, _) => LockWindow();
        Closing += (_, _) => EndSession();
        ShowProviders();
        TimeSpan remaining = KeyTransport.Lifetime - TimeProvider.System.GetElapsedTime(started);
        if (remaining > TimeSpan.Zero) {
            timer.Interval = remaining;
            timer.Start();
        }
    }

    public void LockWindow() {
        if (!ended) {
            EndSession();
            Close();
        }
    }

    private void EndSession() {
        if (ended) {
            return;
        }
        ended = true;
        timer.Stop();
        Reset();
        IsVisible = false;
        client.Revoke();
    }

    private void Reset() {
        if (input is not null) {
            input.Text = "";
            input = null;
        }
        content.Children.Clear();
    }

    private void ShowProviders(string message = "", bool warning = false) {
        Reset();
        var close = ActionButton("Заблокировать", LockWindow);
        content.Children.Add(Pair(Label("Ключи", 24, Ink, true), close));
        content.Children.Add(Provider("Cloud.ru", snapshot.Cloud, snapshot.CloudProblem, KeyAction.AddCloud,
            KeyAction.ReplaceCloud, KeyAction.RemoveCloud, KeyAction.RestoreCloud));
        content.Children.Add(Provider("Sber AI Studio", snapshot.Sber, snapshot.SberProblem, KeyAction.AddSber,
            KeyAction.ReplaceSber, KeyAction.RemoveSber, KeyAction.RestoreSber));
        if (message.Length > 0) {
            content.Children.Add(Label(message, 14, warning ? Warning : Accent, true));
        }
        content.Children.Add(Label("Ключи хранятся в связке macOS. Доступ действует до двух минут с запроса входа. " +
            "Повторный вход потребует подтверждения владельца.", 13, Muted));
    }

    private Control Provider(
        string name,
        KeySlot slot,
        KeyProblem problem,
        KeyAction add,
        KeyAction replace,
        KeyAction remove,
        KeyAction restore) {
        string state = slot switch {
            KeySlot.Stored => "Ключ задан",
            KeySlot.Empty => "Нет ключа",
            _ => "Нет доступа к связке macOS"
        };
        var data = new StackPanel { Spacing = 5 };
        data.Children.Add(Label(name, 16, Ink, true));
        data.Children.Add(Label(state, 13, slot == KeySlot.Unavailable ? Warning : Muted));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (slot == KeySlot.Stored) {
            buttons.Children.Add(ActionButton("Заменить", () => Edit(name, replace)));
            buttons.Children.Add(ActionButton("Удалить", () => Edit(name, remove)));
        } else if (slot == KeySlot.Empty) {
            buttons.Children.Add(ActionButton("Добавить", () => Edit(name, add)));
        } else if (problem.Stage == KeyStage.Approval) {
            buttons.Children.Add(ActionButton("Восстановить доступ", () => ConfirmAccess(name, restore)));
        } else if (problem.Stage == KeyStage.None) {
            data.Children.Add(Label("Проверьте права службы и состояние связки. Запись отключена.", 13, Muted));
        }
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(Pair(data, buttons));
        if (problem.Stage != KeyStage.None) {
            body.Children.Add(Label(Explain(problem), 14, Warning, true));
        }
        return Card(body);
    }

    internal static string Explain(KeyProblem problem) {
        string message = problem.Stage switch {
            KeyStage.Approval => "Служба не может прочитать сохранённый ключ.",
            KeyStage.Read => "Не удалось прочитать ключ.",
            KeyStage.Add => "Не удалось добавить ключ.",
            KeyStage.Update => "Не удалось заменить ключ.",
            KeyStage.Delete => "Не удалось удалить ключ.",
            KeyStage.Settings => "Не удалось сохранить настройки AMI. Изменение ключа отменено.",
            KeyStage.Recovery => "Не удалось вернуть прежнюю запись. Подключение заблокировано.",
            KeyStage.Conflict => "Запись в связке не совпадает с настройками AMI. Изменения заблокированы.",
            KeyStage.Locked => "Связка заблокирована. Разблокируйте её и откройте «Ключи» снова.",
            _ => "Нет доступа к связке macOS."
        };
        string reason = problem.Status switch {
            -34018 => "У службы нет необходимых прав на связку.",
            -25308 => "Для доступа требуется подтверждение macOS. Проверьте блокировку связки и права службы.",
            -25293 => "macOS отклонила доступ к записи.",
            -25299 => "Запись уже существует.",
            -25294 => "Связка не найдена.",
            _ => ""
        };
        if (reason.Length > 0) {
            message += " " + reason;
        }
        return problem.Status == 0 ? message : $"{message} Код macOS {problem.Status}.";
    }

    private bool CanEdit() {
        if (!active()) {
            LockWindow();
        }
        return !ended && !saving;
    }

    private void ConfirmAccess(string name, KeyAction action) {
        if (!CanEdit()) {
            return;
        }
        Reset();
        content.Children.Add(Label("Восстановить доступ к ключу?", 22, Ink, true));
        content.Children.Add(Label(name, 17, Ink, true));
        content.Children.Add(Label("Служба ami запросит у macOS доступ к этой записи. " +
            "Пароль вводите только в системном окне. Разовое разрешение может не сохраниться для следующих запросов.", 14, Ink));
        content.Children.Add(Label("Осторожно, мошенники", 16, Warning, true));
        content.Children.Add(Label("Если вас просят подтвердить доступ по телефону или в переписке, нажмите «Отмена». " +
            "Продолжайте, только если вы сами установили AMI и доверяете источнику. " +
            "Никому не сообщайте пароль Mac или API-ключ.", 14, Ink));
        var cancel = ActionButton("Отмена", () => ShowProviders());
        var confirm = ActionButton("Запросить доступ в macOS", () => _ = RestoreAsync(action));
        content.Children.Add(new StackPanel {
            Orientation = Orientation.Horizontal,
            Spacing = 9,
            Children = { cancel, confirm }
        });
        cancel.Focus();
    }

    private async Task RestoreAsync(KeyAction action) {
        if (!CanEdit()) {
            return;
        }
        saving = true;
        Reset();
        content.Children.Add(Label("Ждём решения macOS…", 16, Ink));
        content.Children.Add(ActionButton("Отмена", LockWindow));
        KeyReceipt result = await client.RequestAsync(action);
        saving = false;
        if (ended) {
            return;
        }
        if (!active() || result.Outcome == KeyOutcome.Denied) {
            LockWindow();
            return;
        }
        snapshot = result;
        string name = action == KeyAction.RestoreCloud ? "Cloud.ru" : "Sber AI Studio";
        string message = result.Outcome switch {
            KeyOutcome.Restored => "Служба снова читает ключ. Обновите каталог в «Подключениях».",
            KeyOutcome.AccessCancelled => "Системный запрос отменён. Код macOS -128.",
            KeyOutcome.TemporaryAccess => "Разовое чтение удалось, но у службы по-прежнему нет доступа к ключу.",
            KeyOutcome.Changed => "Состояние подключения изменилось. Проверьте его ещё раз.",
            _ => "Восстановление не подтверждено. AMI не меняла запись в связке."
        };
        ShowProviders($"{name} · {message}", result.Outcome != KeyOutcome.Restored);
        changed();
    }

    private void Edit(string name, KeyAction action) {
        if (!CanEdit()) {
            return;
        }
        Reset();
        bool removing = action is KeyAction.RemoveCloud or KeyAction.RemoveSber;
        bool adding = action is KeyAction.AddCloud or KeyAction.AddSber;
        string verb = removing ? "Удалить" : adding ? "Добавить" : "Заменить";
        content.Children.Add(Label($"{verb} ключ", 24, Ink, true));
        content.Children.Add(Label(name, 18, Ink, true));
        if (!removing) {
            input = new TextBox {
                PasswordChar = '●',
                IsUndoEnabled = false,
                AcceptsReturn = false,
                PlaceholderText = "Введите API-ключ провайдера",
                FontSize = 16
            };
            content.Children.Add(input);
        }
        string explanation = adding ? "После сохранения обновите каталог в окне «Подключения»." :
            "AMI сбросит отметки ответов и разрешения на поиск у моделей этого провайдера. " +
            "Настройки другого подключения сохранятся.";
        if (removing) {
            explanation += " Ключ удалится только из AMI на этом Mac.";
        }
        content.Children.Add(Label(explanation, 14, Muted));
        var feedback = Label("", 14, Warning);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9 };
        var back = ActionButton("Отмена", () => ShowProviders());
        var submit = ActionButton(verb + " ключ", () => _ = SaveAsync(action, feedback));
        submit.Classes.Add("accent");
        buttons.Children.Add(back);
        buttons.Children.Add(submit);
        content.Children.Add(buttons);
        content.Children.Add(feedback);
        if (input is null) {
            back.Focus();
        } else {
            input.Focus();
        }
    }

    private async Task SaveAsync(KeyAction action, TextBlock feedback) {
        if (!CanEdit()) {
            return;
        }
        string value = input?.Text ?? "";
        if (input is not null && (value.Length is 0 or > KeyTransport.Maximum ||
            value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.' or '~' or '+' or '/' or '=')))) {
            feedback.Text = "Проверьте ключ. Нужны от 1 до 8192 символов без пробелов и переносов.";
            return;
        }
        saving = true;
        Reset();
        content.Children.Add(Label("Обновляем связку ключей…", 16, Ink));
        Task<KeyReceipt> operation = client.RequestAsync(action, value);
        value = "";
        KeyReceipt result = await operation;
        saving = false;
        if (ended) {
            return;
        }
        if (!active() || result.Outcome == KeyOutcome.Denied) {
            LockWindow();
            return;
        }
        snapshot = result;
        bool saved = result.Outcome == KeyOutcome.Saved;
        bool removed = action is KeyAction.RemoveCloud or KeyAction.RemoveSber;
        string message = result.Outcome switch {
            KeyOutcome.Saved when removed => "Ключ удалён с этого Mac.",
            KeyOutcome.Saved => "Ключ сохранён. Обновите каталог в «Подключениях».",
            KeyOutcome.Failed when (action is KeyAction.RemoveCloud or KeyAction.ReplaceCloud or KeyAction.AddCloud
                ? result.CloudProblem : result.SberProblem).Stage == KeyStage.Read =>
                "Изменение не подтверждено. Проверьте запись после восстановления доступа.",
            KeyOutcome.Failed => "",
            KeyOutcome.Changed => "Состояние изменилось. Проверьте подключение.",
            KeyOutcome.Invalid => "Проверьте формат ключа.",
            _ => "Сохранение не подтверждено. Проверьте доступ к связке."
        };
        ShowProviders(message, !saved);
        changed();
    }
}
