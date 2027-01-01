using Ami.Configuration;
using Ami.Dto;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using static Ami.Desktop.DashboardStyle;

namespace Ami.Desktop;

internal sealed class StatusWindow : Window {
    private readonly Button refresh;
    private readonly Button exit;
    private readonly Button reload;
    private readonly Button cancel;
    private readonly Button[] sections;
    private readonly TextBlock state = Label("", 14, Ink, true);
    private readonly TextBlock version = Label("", 12, Muted);
    private readonly TextBlock title = Label("", 25, Ink, true);
    private readonly TextBlock detail = Label("", 14, Muted);
    private readonly TextBlock notice = Label("", 13, Warning);
    private readonly StackPanel profileState = new() { Spacing = 7 };
    private readonly MacKeyOwner sessionOwner = new();
    private bool watching;
    private KeyClient? keyClient;
    private int generation;
    internal KeyWindow? Editor { get; private set; }
    // у списка, формы и результата проверки свое положение прокрутки
    private readonly Decorator page = new();
    private readonly ScrollViewer scroll = new();
    private readonly ScrollViewer settingsScroll = new();
    private readonly ScrollViewer probeScroll = new();
    private readonly ProfilePanel profiles;
    private readonly DashboardPanel dashboard;
    private readonly AboutPanel about;
    private readonly Control[] pages;
    private readonly ServiceClient service;
    private int section;
    private bool working;
    private bool loading;
    private bool probing;
    private ProbePanel? pendingCheck;
    private ModelDetailsPanel? modelEditor;
    private ServiceStatus? previous;
    public bool AllowClose { get; set; }

    public StatusWindow(
        WindowIcon icon,
        ServiceClient service,
        Action check,
        Action quit,
        Func<CancellationToken, Task<string>>? lookup = null) {
        about = new AboutPanel(lookup);
        this.service = service;
        profiles = new ProfilePanel(() => service.Status);
        profiles.ProfilesChanged += UpdateProfiles;
        dashboard = new DashboardPanel(command => _ = ChangeAsync(command), ShowSettings);
        Title = "Agent Model Integrator";
        Icon = icon;
        Width = 900;
        Height = 696;
        MinWidth = 758;
        MinHeight = 500;
        Background = DashboardStyle.Canvas;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        refresh = ActionButton("Проверить состояние", check);
        exit = ActionButton("Выйти из AMI", quit);
        reload = ActionButton("Обновить каталог", () => _ = ChangeAsync("reload"));
        reload.Classes.Add("accent");
        cancel = ActionButton("Отменить загрузку", () => _ = service.CancelOperationAsync());
        sections = [
            Navigation("Подключения", 0, "M3 4H17V10H3Z M3 14H17V20H3Z M6 7H8 M6 17H8"),
            Navigation("Профили Codex", 1, "M7 6L2 12L7 18 M15 6L20 12L15 18 M13 4L9 20"),
            Navigation("О программе", 2, "M11 2A9 9 0 1 1 10.99 2 M11 10V16 M11 6V8"),
            Navigation("Ключи", 3, "M9 11A6.5 6.5 0 1 1 13 15L11 17H8V20H5V22H2V18Z M17 7A1 1 0 1 1 15 7A1 1 0 1 1 17 7Z")
        ];
        var profilePage = new StackPanel {
            Spacing = 16,
            Children = {
                Card(profileState),
                Card(profiles),
                Label("AMI меняет профиль только после подтверждения. Уже открытый клиент может прочитать " +
                    "новые настройки после перезапуска. Выбор модели остаётся в чате.", 13, Muted)
            }
        };
        pages = [dashboard, profilePage, about];
        Closed += (_, _) => {
            about.Dispose();
            LockKeys();
            sessionOwner.Dispose();
        };
        Content = LayoutRoot();
        Closing += (_, args) => {
            if (!AllowClose) {
                args.Cancel = true;
                LockKeys();
                profiles.Reset();
                if (pendingCheck is not null) {
                    Select(0);
                }
                if (!working) {
                    notice.Text = "";
                }
                Hide();
            }
        };
        Select(0);
    }

    private Button Navigation(string name, int index, string path) {
        Button button = ActionButton(name, () => Select(index));
        var glyph = new Avalonia.Controls.Shapes.Path {
            Data = StreamGeometry.Parse(path),
            Width = 23,
            Height = 24,
            Stroke = Ink,
            StrokeThickness = 1.5
        };
        button.Content = new StackPanel {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children = { glyph, Label(name, 14, Ink, true) }
        };
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Left;
        button.BorderThickness = new Thickness(0);
        return button;
    }

    private Control LayoutRoot() {
        var logo = new Image {
            Source = new Bitmap(Path.Combine(DesktopPaths.ResourcesDirectory, "AMI.png")),
            Width = 40,
            Height = 40
        };
        var brand = new StackPanel {
            Margin = new Thickness(9, 4, 0, 25),
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Children = {
                new Border { Child = logo, ClipToBounds = true, CornerRadius = new CornerRadius(9) },
                Label("AMI", 23, Ink, true)
            }
        };
        var navigation = new StackPanel { Spacing = 5, Children = { brand } };
        foreach (Button button in sections) {
            navigation.Children.Add(button);
        }
        var actions = new StackPanel {
            VerticalAlignment = VerticalAlignment.Bottom,
            Spacing = 8,
            Children = {
                new Border { Height = 1, Background = Line, Margin = new Thickness(0, 0, 0, 6) },
                state, version, refresh, exit
            }
        };
        refresh.HorizontalAlignment = exit.HorizontalAlignment = HorizontalAlignment.Stretch;
        var sidebar = new Border {
            Background = Brushes.White,
            BorderBrush = Line,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Padding = new Thickness(15, 22, 15, 18),
            Child = new Grid { Children = { navigation, actions } }
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Children = { reload, cancel } };
        var header = new StackPanel {
            Spacing = 10,
            Margin = new Thickness(0, 0, 0, 18),
            Children = { Pair(title, buttons), detail, notice }
        };
        DockPanel.SetDock(header, Dock.Top);
        var main = new DockPanel {
            Margin = new Thickness(25, 26, 23, 20),
            Children = { header, page }
        };
        Grid.SetColumn(main, 1);
        return new Grid {
            ColumnDefinitions = new ColumnDefinitions("216,*"),
            Children = { sidebar, main }
        };
    }

    public void OpenKeys() => _ = OpenKeysAsync();

    private async Task OpenKeysAsync() {
        int current = Volatile.Read(ref generation);
        if (Editor is not null) {
            Editor.Activate();
            return;
        }
        if (keyClient is not null || working || !IsVisible) {
            return;
        }
        Select(0);
        if (service.Keys is not KeyClient client) {
            Warn("Для управления ключами нужна работающая служба AMI.");
            return;
        }
        if (!watching) {
            try {
                sessionOwner.Watch(LockKeys);
                watching = true;
            } catch (Exception) {
                Warn("Не удалось подключить системную защиту окна. Ключи закрыты.");
                return;
            }
        }
        if (current != Volatile.Read(ref generation)) {
            return;
        }
        keyClient = client;
        long started = TimeProvider.System.GetTimestamp();
        bool Active() => current == Volatile.Read(ref generation) && client == service.Keys &&
            TimeProvider.System.GetElapsedTime(started) < KeyTransport.Lifetime;
        notice.Text = "";
        UpdateActions();
        detail.Text = "Подтвердите вход в «Ключи» в системном окне macOS.";
        KeyReceipt reply = await client.RequestAsync(KeyAction.Open);
        if (current != Volatile.Read(ref generation)) {
            return;
        }
        detail.Text = Description(service.Status);
        if (reply.Outcome != KeyOutcome.Opened || !Active() || !IsVisible) {
            LockKeys();
            Warn("Владелец не подтверждён или служба недоступна. Ключи закрыты.");
            return;
        }
        var editor = new KeyWindow(client, reply, started, Active, () => _ = service.RequestAsync("dashboard"));
        editor.Closed += (_, _) => {
            if (Editor == editor) {
                Editor = null;
                keyClient = null;
                _ = service.RequestAsync("dashboard", background: true);
            }
        };
        Editor = editor;
        if (Active()) {
            editor.Show(this);
        } else {
            LockKeys();
        }
    }

    private void Warn(string message) {
        notice.Foreground = Warning;
        notice.Text = message;
        UpdateActions();
    }

    internal void LockKeys() {
        // сразу обесцениваем ответ, состояние окна меняем только в потоке интерфейса
        int current = Interlocked.Increment(ref generation);
        if (!Dispatcher.UIThread.CheckAccess()) {
            Dispatcher.UIThread.Post(() => CloseEditor(current), DispatcherPriority.Send);
        } else {
            CloseEditor(current);
        }
    }

    private void CloseEditor(int current) {
        if (current != Volatile.Read(ref generation)) {
            return;
        }
        KeyClient? client = keyClient;
        keyClient = null;
        if (Editor is { } editor) {
            editor.LockWindow();
        } else {
            client?.Revoke();
        }
        if (pendingCheck is null && modelEditor is null) {
            detail.Text = Description(service.Status);
        }
    }

    private void Select(int index) {
        if (index == 3) {
            OpenKeys();
            return;
        }
        pendingCheck = null;
        modelEditor = null;
        if (index != section) {
            profiles.Reset();
        }
        if (!working) {
            notice.Text = "";
        }
        section = index;
        detail.Text = Description(service.Status);
        for (int i = 0; i < sections.Length; i++) {
            sections[i].Background = i == index ? Selected : Brushes.Transparent;
        }
        title.Text = index switch { 1 => "Профили Codex", 2 => "О программе", _ => "Подключения" };
        settingsScroll.Content = probeScroll.Content = null;
        if (scroll.Content != pages[index]) {
            scroll.Content = pages[index];
            scroll.Offset = Vector.Zero;
        }
        page.Child = scroll;
        if (section == 1) {
            UpdateProfiles();
        }
        UpdateActions();
    }

    private void ShowSettings(DashboardProvider provider, DashboardModel model) {
        if (working) {
            return;
        }
        modelEditor = new ModelDetailsPanel(provider, model, service.Status.Dashboard?.SearchLinked == true,
            command => _ = ChangeAsync(command), ConfirmAccess, () => Select(0));
        settingsScroll.Content = modelEditor;
        settingsScroll.Offset = Vector.Zero;
        ReturnToSettings();
    }

    private void ReturnToSettings() {
        pendingCheck = null;
        probeScroll.Content = null;
        notice.Text = "";
        title.Text = "Настройки модели";
        detail.Text = "Проверка доступа и разрешение Exa действуют отдельно от кнопки «Сохранить».";
        page.Child = settingsScroll;
        UpdateActions();
    }

    private void ConfirmAccess(DashboardProvider provider, DashboardModel model) {
        if (working || pendingCheck is not null || model.Token is null || !model.Available) {
            return;
        }
        notice.Text = "";
        ShowProbe(provider, model);
        UpdateActions();
    }

    private void ShowProbe(DashboardProvider provider, DashboardModel model) {
        title.Text = "Проверка доступа";
        detail.Text = model.Probe is null
            ? "AMI отправит один короткий запрос. Провайдер может взять плату за запрос и ответ."
            : "Результат хранится до выхода из AMI. Повторный запрос может быть платным.";
        pendingCheck = new ProbePanel(provider, model, token => _ = ChangeAsync("probe-" + token), ReturnToSettings);
        probeScroll.Content = pendingCheck;
        probeScroll.Offset = Vector.Zero;
        page.Child = probeScroll;
    }

    private void RefreshProbe(DashboardSnapshot? snapshot) {
        if (pendingCheck is null || probing) {
            return;
        }
        foreach (DashboardProvider provider in snapshot?.Providers ?? []) {
            foreach (DashboardModel row in provider.Models) {
                if (pendingCheck.IsCurrent(provider, row)) {
                    if (!pendingCheck.SameRow(row)) {
                        ShowProbe(provider, row);
                    }
                    return;
                }
            }
        }
        Select(0);
        notice.Foreground = Warning;
        notice.Text = "Список изменился. Выберите модель заново.";
    }

    public void RefreshProfiles() {
        if (section == 1) {
            UpdateProfiles();
        }
    }

    private void UpdateProfiles() {
        profiles.Describe(profileState);
    }

    private void UpdateActions() {
        bool ready = service.Status.State == ServiceState.Ready;
        reload.IsVisible = section == 0 && ready && !loading && !probing && pendingCheck is null && modelEditor is null;
        reload.IsEnabled = !working && service.Status.Configured == true;
        cancel.IsVisible = loading || probing;
        cancel.Content = probing ? "Отменить проверку" : "Отменить загрузку";
        dashboard.IsEnabled = ready && !working;
        if (modelEditor is not null) {
            modelEditor.IsEnabled = ready && !working;
        }
        pendingCheck?.SetBusy(working || !ready);
        refresh.IsEnabled = !working && service.Status.State is not (ServiceState.Stopping or ServiceState.StopTimeout);
        notice.IsVisible = !string.IsNullOrEmpty(notice.Text);
    }

    private async Task ChangeAsync(string command) {
        if (working || service.Status.State != ServiceState.Ready) {
            return;
        }
        working = true;
        loading = command == "reload";
        probing = command.StartsWith("probe-", StringComparison.Ordinal);
        notice.Foreground = Warning;
        notice.Text = probing ? "Проверяем доступ к модели…" :
            loading ? "Запрашиваем списки моделей у подключённых провайдеров…" : "";
        UpdateActions();
        bool success = await service.RequestAsync(command);
        bool wasProbe = probing;
        string? outcome = service.Status.Dashboard?.Outcome;
        if (modelEditor is not null && (wasProbe || command.StartsWith("exa-", StringComparison.Ordinal) ||
            outcome == "failed") && (outcome == "stale" || service.Status.Dashboard is not { } snapshot ||
            !modelEditor.Refresh(snapshot, afterCommand: true))) {
            Select(0);
            outcome = "stale";
        }
        working = loading = probing = false;
        UpdateStatus(service.Status, service.HasSession);
        if (command.StartsWith("model-", StringComparison.Ordinal) || command.StartsWith("batch-", StringComparison.Ordinal)) {
            if (modelEditor is not null && outcome is "ok" or "stale") {
                Select(0);
            }
            if (success && outcome == "ok") {
                notice.Foreground = Accent;
                notice.Text = "Настройки сохранены. Перезапустите Codex, чтобы он перечитал каталог.";
                UpdateActions();
                return;
            }
        }
        notice.Foreground = Warning;
        notice.Text = outcome switch {
            "stale" => "Список изменился. Проверьте модель и повторите действие.",
            "cancelled" when wasProbe => "Проверка остановлена. Уже отправленный запрос мог быть учтён провайдером.",
            "cancelled" => "Обновление отменено.",
            "probe_failed" => pendingCheck is null ? "Проверка не пройдена. Откройте результат у модели." : "",
            "failed" => "Изменение не сохранено. Проверьте доступ к настройкам и повторите действие.",
            _ when !success => "Нет подтверждения от службы. Проверьте состояние перед повтором.",
            _ => ""
        };
        UpdateActions();
    }

    public void UpdateStatus(ServiceStatus current, bool hasSession) {
        state.Text = current.State switch {
            ServiceState.Starting => "Запуск службы",
            ServiceState.SlowStart => "Ожидание запуска",
            ServiceState.Ready => "Служба работает",
            ServiceState.Occupied => "Порт занят",
            ServiceState.AlreadyRunning => "AMI уже запущен",
            ServiceState.Failed => "Ошибка запуска",
            ServiceState.StateError => "Ошибка настроек",
            ServiceState.Unsupported => "Запуск недоступен",
            ServiceState.Lost => "Связь потеряна",
            ServiceState.Stopping => "Остановка службы",
            ServiceState.StopTimeout => "Остановка не подтверждена",
            _ => "Служба остановлена"
        };
        bool ready = current.State == ServiceState.Ready;
        state.Foreground = ready ? Accent : Ink;
        version.Text = ready ? $"Версия службы {current.Version?.Split('+', 2)[0]}" : "Версия неизвестна";
        about.SetService(ready ? current.Version : null);
        if (previous?.State != current.State || (!working && previous?.Dashboard != current.Dashboard)) {
            notice.Text = "";
        }
        profiles.Update(ready);
        if (section == 1 && previous?.State != current.State) {
            UpdateProfiles();
        }
        // при опросе обновляем статус в карточке, сохраняя поля и привязку к исходной строке
        if (!working && modelEditor is not null && current.Dashboard is { } snapshot && previous?.Dashboard != snapshot &&
            !modelEditor.Refresh(snapshot, afterCommand: false)) {
            Select(0);
            notice.Foreground = Warning;
            notice.Text = "Список изменился. Выберите модель заново.";
        }
        RefreshProbe(current.Dashboard);
        if (pendingCheck is null && modelEditor is null) {
            detail.Text = Description(current);
        }
        dashboard.ShowSnapshot(current.Dashboard);
        if (!ready && (keyClient is not null || Editor is not null)) {
            LockKeys();
        }
        previous = current;
        refresh.Content = hasSession ? "Проверить состояние" : "Запустить службу";
        exit.IsEnabled = current.State != ServiceState.Stopping;
        exit.Content = current.State == ServiceState.StopTimeout ? "Повторить выход" : "Выйти из AMI";
        UpdateActions();
    }

    private string Description(ServiceStatus current) {
        if (section == 2) {
            return "Версии на этом Mac и выпуски проекта";
        }
        if (current.State == ServiceState.Ready) {
            return section switch {
                1 => "Путь к файлу можно выделить мышью и скопировать.",
                _ when current.Configured == false => "В разделе «Ключи» укажите ключ или добавьте своего провайдера.",
                _ => "Включите нужные модели. Чтобы обновить меню, полностью перезапустите Codex."
            };
        }
        return current.State switch {
            ServiceState.Starting or ServiceState.SlowStart => "Ждём ответа от службы. Если запуск затянулся, проверьте состояние.",
            ServiceState.Occupied => "Освободите порт и повторите запуск.",
            ServiceState.AlreadyRunning => "Выберите «Выйти из AMI» в меню другого экземпляра.",
            ServiceState.Lost => "Проверьте состояние службы. Если она завершилась, запустите её снова.",
            ServiceState.Stopping => "Ждём завершения процесса.",
            ServiceState.StopTimeout => "Повторите выход. Пока процесс не завершится, AMI останется открытым.",
            ServiceState.Unsupported => "Для запуска нужна поддерживаемая версия macOS.",
            ServiceState.StateError => "Проверьте доступ к папке настроек AMI.",
            _ => "Запустите службу из меню слева. Если ошибка повторится, проверьте установку приложения."
        };
    }
}
