using Ami.Codex;
using Ami.Configuration;
using Ami.Desktop;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Ami.Tests;

internal static class DashboardTests {
    private static bool CheckTimeout => Environment.GetEnvironmentVariable("AMI_TEST_KEY_TIMEOUT") == "1";

    public static void Run() {
        string home = Environment.CurrentDirectory;
        if (!OperatingSystem.IsMacOS() || Environment.IsPrivilegedProcess ||
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) != home ||
            Environment.GetEnvironmentVariable("CODEX_HOME") != Path.Combine(home, ".codex") ||
            Environment.GetEnvironmentVariable("AMI_TEST_STATE") != ServiceLocation.DirectoryPath ||
            !Path.GetFileName(home).StartsWith("ami-window-", StringComparison.Ordinal)) {
            throw new InvalidOperationException("Требуется изолированный профиль");
        }

        CheckOwnerBridge();
        AppBuilder.Configure<DesktopApplication>().UsePlatformDetect().SetupWithoutStarting();
        using var done = new CancellationTokenSource(TimeSpan.FromSeconds(CheckTimeout ? 170 : 35));
        Task? check = null;
        Dispatcher.UIThread.Post(() => {
            check = CheckAsync();
            _ = check.ContinueWith(_ => done.Cancel(), TaskScheduler.Default);
        });
        Dispatcher.UIThread.MainLoop(done.Token);
        if (check?.IsCompleted != true) {
            throw new TimeoutException();
        }
        check.GetAwaiter().GetResult();
    }

    // отменяем нативный запрос до запуска, диалог владельца не открывается
    private static void CheckOwnerBridge() {
        var api = new KeyOwnerNative();
        var replies = new List<(long Id, int Result)>();
        KeyOwnerNative.OwnerResult callback = (id, result) => replies.Add((id, result));
        nint request = api.CreateRequest(17, callback);
        Require(request != 0, "создание запроса владельца");
        try {
            api.CancelRequest(request);
            api.CancelRequest(request);
            Require(replies.Count == 1 && replies[0] == (17, 0), "отмена системной проверки");
        } finally {
            api.ReleaseRequest(request);
            GC.KeepAlive(callback);
        }
    }

    private static async Task CheckAsync() {
        using var service = new ServiceClient();
        var icon = new WindowIcon(Path.Combine(DesktopPaths.ResourcesDirectory, "AMI.png"));
        int checks = 0;
        Task<string> Lookup(CancellationToken cancellation) {
            cancellation.ThrowIfCancellationRequested();
            return ++checks == 1 ? Task.FromResult("v9.4.1") : Task.FromException<string>(new HttpRequestException());
        }
        var window = new StatusWindow(icon, service, () => _ = service.StartOrStatusAsync(),
            () => _ = service.StopAsync(), Lookup);
        service.Changed += _ => Dispatcher.UIThread.Post(() => window.UpdateStatus(service.Status, service.HasSession));
        window.Show();
        try {
            await service.StartOrStatusAsync();
            await UntilAsync(() => service.Status.State is not (ServiceState.Starting or ServiceState.SlowStart));
            Require(service.Status.State == ServiceState.Ready, service.Status.CheckName);
            Require(await service.RequestAsync("dashboard"), "первое состояние");
            await UntilAsync(() => Boxes(window).Length == 5);
            await CheckAboutAsync(window, service, () => checks);
            await UntilAsync(() => Boxes(window).Length == 5);
            Require(Boxes(window).Count(box => box.IsChecked == true) == 4, "исходная выдача");
            Button Action(string name) => window.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Content as string == name);
            Button Last(string title) => window.GetVisualDescendants().OfType<Button>().Last(b => b.Content as string == title);
            Button Edit(int index = 2) => window.GetVisualDescendants().OfType<Button>()
                .Where(button => button.Content is "Настроить модель").ElementAt(index);
            void Filter(string title) {
                var menu = (MenuFlyout)window.GetVisualDescendants().OfType<Button>().Last(b => b.Flyout is MenuFlyout).Flyout!;
                var item = menu.Items.OfType<MenuItem>().Single(i => i.Header as string == title);
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            }
            Require(!Has(window, "Разрешить Exa") && !Has(window, "Проверить доступ"), "лишние действия в списке");
            var names = window.GetVisualDescendants().OfType<SelectableTextBlock>().Select(t => t.Text);
            Require(names.Contains("GigaChat 4 37B") && names.Contains("GigaChat-4-37B-A4B"), "выделение названия и ID");
            Capture(window, "catalog");
            DateTimeOffset? loaded = service.Status.Dashboard!.Providers.First(p => p.Id == "cloudru").RefreshedAt;
            Button refresh = window.GetVisualDescendants().OfType<Button>().Single(button =>
                button.Content is "Обновить каталог");
            Click(refresh);
            await UntilAsync(() => refresh.IsEnabled &&
                service.Status.Dashboard!.Providers.First(p => p.Id == "cloudru").RefreshedAt > loaded);
            var viewer = window.GetVisualDescendants().OfType<ScrollViewer>().Single(v => v.Content is DashboardPanel);
            window.UpdateLayout();
            viewer.Offset = new Vector(0, 145);
            window.UpdateLayout();
            double position = viewer.Offset.Y;
            Require(position > 0, "длинный список");
            Click(Edit(0));
            await UntilAsync(() => Has(window, "Разрешить Exa"));
            Click(Action("Разрешить Exa"));
            await UntilAsync(() => Has(window, "Отозвать Exa"));
            Require(service.Status.Dashboard!.Providers.SelectMany(p => p.Models).Count(m => m.Search) == 1, "изолированное право");
            Click(Action("Отмена"));
            await UntilAsync(() => Boxes(window).Length == 5);
            Click(Edit());
            await UntilAsync(() => Has(window, "Личная заметка"));
            TextBox[] fields = window.GetVisualDescendants().OfType<TextBox>().ToArray();
            Require(fields.Length == 4 && fields[0].Text == "1000000" && fields[1].Text == "258000", "исходное окно");
            fields[0].Text = "200000";
            await UntilAsync(() => !Action("Сохранить").IsEnabled);
            fields[1].Text = "150000";
            await UntilAsync(() => Has(window, "190 000") && Action("Сохранить").IsEnabled);
            fields[2].Text = "Моя 37B";
            Option("Показывать провайдера").IsChecked = false;
            await UntilAsync(() => Has(window, "В Codex · Моя 37B"));
            Capture(window, "model-settings");
            Click(Action("Отмена"));
            await UntilAsync(() => Boxes(window).Length == 5);
            window.UpdateLayout();
            Require(viewer.Offset.Y == position, "прокрутка после отмены");
            Click(Edit());
            await UntilAsync(() => Has(window, "950 000"));
            Require(Option("Показывать провайдера").IsChecked == true, "отмена имени");
            window.GetVisualDescendants().OfType<TextBox>().ElementAt(1).Text = "154000";
            Click(Action("Сохранить"));
            await UntilAsync(() => Boxes(window).Length == 5);
            window.UpdateLayout();
            Require(viewer.Offset.Y == position, "прокрутка после сохранения");
            Click(Edit());
            await UntilAsync(() => Has(window, "Вернуть исходные"));
            Require(window.GetVisualDescendants().OfType<TextBox>().ElementAt(1).Text == "154000", "порог сжатия");
            Click(Action("Вернуть исходные"));
            await UntilAsync(() => Boxes(window).Length == 5);
            Click(Edit(4));
            await UntilAsync(() => Has(window, "Личная заметка"));
            CheckBox Option(string text) => window.GetVisualDescendants().OfType<CheckBox>()
                .Single(box => box.Content as string == text);
            var tools = Option("Вызовы инструментов");
            Require(tools.IsChecked == true && tools.IsEnabled, "исходный режим новой модели");
            tools.IsChecked = false;
            Option("Предоставлять приложениям").IsChecked = true;
            window.GetVisualDescendants().OfType<TextBox>().Last().Text = "личная метка";
            Capture(window, "model-mode");
            Click(Action("Сохранить"));
            await UntilAsync(() => Boxes(window).Length == 5);
            Require(Boxes(window)[4].IsChecked == true, "текстовый режим");
            Click(Edit(4));
            await UntilAsync(() => Has(window, "Личная заметка"));
            Require(Option("Вызовы инструментов").IsChecked == false, "сохраненный ручной режим");
            Require(!Has(window, "Разрешить Exa"), "нет поиска в текстовом режиме");
            Option("Codex").IsChecked = false;
            Click(Action("Сохранить"));
            await UntilAsync(() => Boxes(window).Length == 5);
            Filter("С заметками");
            await UntilAsync(() => Boxes(window).Length == 2);
            Click(Last("Снять все"));
            await UntilAsync(() => Boxes(window).Last().IsChecked == false);
            Click(Last("Выбрать все"));
            await UntilAsync(() => Boxes(window).Last().IsChecked == true);
            Click(Last("Сбросить"));
            await UntilAsync(() => Boxes(window).Length == 5);
            Click(Edit(4));
            await UntilAsync(() => Has(window, "Вернуть исходные"));
            Require(Option("Codex").IsChecked == false, "выбор получателей после групповой команды");
            Click(Action("Вернуть исходные"));
            await UntilAsync(() => Boxes(window).Length == 5);
            Click(Edit());
            await UntilAsync(() => Has(window, "Проверить доступ"));
            window.GetVisualDescendants().OfType<TextBox>().Last().Text = "черновик";
            Click(Action("Проверить доступ"));
            await UntilAsync(() => Has(window, "Отправить запрос"));
            Require(Has(window, "Sber AI Studio") && Has(window, "GigaChat-4-37B-A4B") &&
                Has(window, "взять плату") && Has(window, "17 + 26"), "предупреждение перед отправкой");
            Capture(window, "confirm");
            Click(Action("Отмена"));
            await UntilAsync(() => Has(window, "Проверить доступ"));
            Require(window.GetVisualDescendants().OfType<TextBox>().Last().Text == "черновик", "черновик после отмены проверки");
            await StepAsync("cancelled");
            Click(Action("Проверить доступ"));
            await UntilAsync(() => Has(window, "Отправить запрос"));
            Click(Action("Отправить запрос"));
            await UntilAsync(() => Has(window, "Модель ответила") && Has(window, "Повторить запрос"));
            Require(Has(window, "Входные токены") && Has(window, "Выходные токены") &&
                Has(window, "Длительность") && Has(window, "53"), "ответ и счетчики");
            Capture(window, "result");
            Require(await service.RequestAsync("dashboard"), "обновление статуса");
            await UntilAsync(() => Has(window, "К настройкам"));
            Click(Action("К настройкам"));
            await UntilAsync(() => Has(window, "Результат проверки"));
            Require(window.GetVisualDescendants().OfType<TextBox>().Last().Text == "черновик", "черновик после ответа");
            Click(Action("Результат проверки"));
            await UntilAsync(() => Has(window, "Модель ответила") && Has(window, "53"));
            Click(Action("К настройкам"));
            await UntilAsync(() => Has(window, "Результат проверки"));
            Click(Action("Отмена"));
            await UntilAsync(() => Boxes(window).Length == 5);
            Require(service.Status.Dashboard!.Providers.SelectMany(p => p.Models).Single(row => row.Search)
                == service.Status.Dashboard.Providers.First(p => p.Id == "cloudru").Models[0],
                "проверка не меняет разрешения");

            Require(service.Status.Dashboard!.Providers.Single(p => p.Id == "sber")
                .Models.Single(row => row.Verified).Id == "GigaChat-4-37B-A4B", "проверили другую модель");
            await StepAsync("first");
            Require(await service.RequestAsync("dashboard"), "первый ответ");
            await UntilAsync(() => Boxes(window).Length == 5);
            var first = service.Status.Dashboard!.Providers.First(p => p.Id == "cloudru").Models[0];
            Require(first.Verified && first.AnsweredAt.HasValue, "подтверждение первого ответа");
            Capture(window, "connections");
            window.Close();
            Require(!window.IsVisible && service.HasSession, "закрытие окна");
            await StepAsync("hidden");
            window.Show();
            await service.StartOrStatusAsync();
            var second = service.Status.Dashboard!.Providers.First(p => p.Id == "cloudru").Models[0];
            Require(second.Verified && second.AnsweredAt > first.AnsweredAt && second.Search, "второй ответ");
            Click(Edit());
            await UntilAsync(() => Has(window, "Провайдер ограничил"));
            Capture(window, "limit");
            Click(Action("Результат проверки"));
            bool ShownAnswer() => window.GetVisualDescendants().OfType<TextBlock>().Any(block => block.Text == "53");
            await UntilAsync(() => Has(window, "Модель ответила") && ShownAnswer());
            Click(Action("Повторить запрос"));
            await UntilAsync(() => Has(window, "Ответ не получен") && Has(window, "Провайдер ограничил"));
            Require(!ShownAnswer(), "после отказа виден прежний ответ");
            Require(await service.RequestAsync("dashboard"), "проверка статуса после отказа");
            await UntilAsync(() => Has(window, "Ответ не получен") && Action("Повторить запрос").IsEnabled);
            Capture(window, "retry");
            await StepAsync("retry");
            Click(Action("Повторить запрос"));
            await UntilAsync(() => Has(window, "Модель ответила") && ShownAnswer());
            Click(Action("К настройкам"));
            await UntilAsync(() => Has(window, "Результат проверки"));
            Click(Action("Отмена"));
            await UntilAsync(() => Boxes(window).Length == 5);
            var query = window.GetVisualDescendants().OfType<TextBox>().Last();
            query.Text = "37b-a4b";
            Click(window.GetVisualDescendants().OfType<Button>().Last(button => button.Content is "Найти"));
            await UntilAsync(() => Boxes(window).Length == 2 && Has(window, "37B"));
            Click(window.GetVisualDescendants().OfType<Button>().Last(button => button.Content is "Сбросить"));
            await UntilAsync(() => Boxes(window).Length == 5);
            Filter("Показывать неподтверждённые · 1");
            await UntilAsync(() => Boxes(window).Length == 4);
            window.GetVisualDescendants().OfType<TextBox>().Last().Text = "Omni";
            Click(window.GetVisualDescendants().OfType<Button>().Last(button => button.Content is "Найти"));
            await UntilAsync(() => Boxes(window).Length == 2 && Has(window, "Omni"));
            Click(window.GetVisualDescendants().OfType<Button>().Last(button => button.Content is "Сбросить"));
            await UntilAsync(() => Boxes(window).Length == 4);
            Filter("Показывать неподтверждённые · 1");
            await UntilAsync(() => Boxes(window).Length == 5);
            Click(Edit(0));
            await UntilAsync(() => Has(window, "Отозвать Exa"));
            Click(Action("Отозвать Exa"));
            await UntilAsync(() => Has(window, "Разрешить Exa"));
            Click(Action("Отмена"));
            await UntilAsync(() => Boxes(window).Length == 5);
            Click(Boxes(window)[2]);
            await UntilAsync(() => Boxes(window)[2].IsChecked == false);
            Click(Boxes(window)[2]);
            await UntilAsync(() => Boxes(window)[2].IsChecked == true);
            Button profileTab = window.GetVisualDescendants().OfType<Button>().Single(button =>
                button.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == "Профили Codex"));
            Click(profileTab);
            await UntilAsync(() => Has(window, "Уже открытый клиент"));
            Capture(window, "profiles");
            if (CodexClientInstallation.IsAvailable(CodexProfileKind.Desktop)) {
                Click(Action("Codex Desktop"));
                await UntilAsync(() => Has(window, "Применить"));
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Capture(window, "preview");
                Click(Action("Отмена"));
            }
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            await UntilAsync(() => window.ClientSize.Width <= window.MinWidth + 1);
            await CheckKeyWindowAsync(window, service);
            await StepAsync("reject");
            Require(await service.RequestAsync("dashboard"), "статус после 401");
            await UntilAsync(() => Has(window, "Ключ отклонён"));
            Capture(window, "rejected");
            await StepAsync("recover");
            Require(await service.RequestAsync("dashboard"), "статус после восстановления доступа");
            await UntilAsync(() => !Has(window, "Ключ отклонён"));
            await EditKeysAsync(window, service);
            Require(await service.RequestAsync("reload"), "каталог после закрытия ключей");
            await StepAsync("closed-keys");
            Require(!Directory.Exists(Path.Combine(Environment.CurrentDirectory, ".codex")), "лишняя запись профиля");
            Require(await service.StopAsync() && !service.HasSession, "завершение службы");
            await UntilAsync(() => Has(window, "Служба остановлена"));
            Console.WriteLine("passed");
        } finally {
            window.AllowClose = true;
            window.Close();
            await service.StopAsync();
        }
    }

    private static async Task CheckAboutAsync(StatusWindow window, ServiceClient service, Func<int> checks) {
        Button Section(string name) => window.GetVisualDescendants().OfType<Button>().Single(button =>
            button.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == name));
        Click(Section("О программе"));
        await UntilAsync(() => Has(window, "Приложение · ") && Has(window, "Служба · " + service.Status.Version?.Split('+')[0]));
        Require(checks() == 0, "проверка выпуска без запроса");
        Click(Find(window, "Проверить обновления"));
        await UntilAsync(() => Has(window, "Доступна стабильная версия v9.4.1"));
        HyperlinkButton[] links = window.GetVisualDescendants().OfType<HyperlinkButton>().ToArray();
        Require(links.Length == 2 && links[0].NavigateUri == new Uri(ReleaseFeed.Home) &&
            links[1].NavigateUri == new Uri(ReleaseFeed.Home + "/releases/tag/v9.4.1"), "адреса проекта и выпуска");
        Capture(window, "about-test");
        Click(Find(window, "Проверить обновления"));
        await UntilAsync(() => Has(window, "Не удалось проверить обновления"));
        Require(checks() == 2 && links[1].NavigateUri is null && !links[1].IsVisible &&
            Has(window, "Приложение · ") && Has(window, "Служба · ") &&
            await service.RequestAsync("dashboard"), "ошибка GitHub затронула службу");
        Capture(window, "about-failed");
        var help = window.GetVisualDescendants().OfType<Expander>().Single();
        help.IsExpanded = true;
        await UntilAsync(() => Has(window, "Выберите инструкцию"));
        Click(Find(window, "Сохранить данные"));
        Require(Has(window, "останутся на Mac"), "сохранение настроек");
        Click(Find(window, "Как удалить данные"));
        Require(Has(window, "удалите только данные AMI") && checks() == 2, "отдельное удаление данных");
        Click(Section("Подключения"));
    }

    private static async Task CheckKeyWindowAsync(StatusWindow window, ServiceClient service) {
        var keys = window.GetVisualDescendants().OfType<Button>().Single(button =>
            button.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == "Ключи"));
        Click(keys);
        Require(window.Editor is null, "преждевременное открытие");
        await UntilAsync(() => Has(window, "Владелец не подтверждён"));
        Require(window.Editor is null, "отказ открыл окно");
        window.OpenKeys();
        await Task.Delay(75);
        await Task.Run(window.LockKeys);
        await Task.Delay(450);
        Require(window.Editor is null, "запоздалое подтверждение");
        window.OpenKeys();
        await UntilAsync(() => window.Editor is { IsVisible: true });
        KeyWindow editor = window.Editor!;
        Require(Has(editor, "Ключ задан") && !Has(window, "Ключ задан"), "отдельное окно");
        if (Environment.GetEnvironmentVariable("AMI_TEST_KEY_ERROR") == "1") {
            Require(Has(editor, "Код macOS -25293"), "отказ чтения");
            Click(Find(editor, "Восстановить доступ"));
            Require(Has(editor, "мошенники") && Has(editor, "Никому не сообщайте") &&
                !editor.GetVisualDescendants().OfType<TextBox>().Any(), "предупреждение перед доступом");
            Capture(editor, "key-access");
            Click(Find(editor, "Отмена"));
            Require(Has(editor, "Код macOS -25293"), "отмена изменила доступ");
            Click(Find(editor, "Восстановить доступ"));
            Click(Find(editor, "Запросить доступ в macOS"));
            await UntilAsync(() => Has(editor, "Служба снова читает ключ"));
            Require(!Has(editor, "fixture-"), "ключ в подтверждении");
        }
        Capture(editor, "keys");
        Click(Find(editor, "Заменить ключ"));
        var field = editor.GetVisualDescendants().OfType<TextBox>().Single();
        Require(!field.IsUndoEnabled && field.PasswordChar != default, "незащищенное поле");
        Capture(editor, "key-edit");
        field.Text = "fixture-unsaved";
        await Task.Run(window.LockKeys);
        await UntilAsync(() => window.Editor is null);
        Require(!editor.IsVisible && string.IsNullOrEmpty(field.Text), "черновик после блокировки");
        Click(keys);
        await UntilAsync(() => window.Editor is null && Has(window, "Владелец не подтверждён"));
        Require(service.Status.State == ServiceState.Ready, "служба после отказа");
    }

    private static Button Find(Window editor, string name, int index = 0) {
        return editor.GetVisualDescendants().OfType<Button>()
            .Where(button => button.Content as string == name).ElementAt(index);
    }

    private static async Task EditKeysAsync(StatusWindow window, ServiceClient service) {
        long started = TimeProvider.System.GetTimestamp();
        window.OpenKeys();
        await UntilAsync(() => window.Editor is { IsVisible: true });
        KeyWindow editor = window.Editor!;
        var closed = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        editor.Closed += (_, _) => closed.TrySetResult(TimeProvider.System.GetElapsedTime(started));
        for (int index = 0; index < 2; index++) {
            Click(Find(editor, "Удалить ключ", index));
            Click(Find(editor, "Отмена"));
            Click(Find(editor, "Заменить ключ", index));
            var field = editor.GetVisualDescendants().OfType<TextBox>().Single();
            field.Text = "bad input";
            Click(Find(editor, "Заменить ключ"));
            Require(Has(editor, "Проверьте ключ"), "формат ключа");
            field.Text = "fixture-replacement";
            Click(Find(editor, "Заменить ключ"));
            if (index == 0 && Environment.GetEnvironmentVariable("AMI_TEST_KEY_ERROR") == "1") {
                await UntilAsync(() => Has(editor, "Код macOS -34018"));
                Require(Has(editor, "Не удалось заменить ключ") && !Has(editor, "fixture-") &&
                    string.IsNullOrEmpty(field.Text), "ошибка связки и очистка поля");
                Capture(editor, "key-error");
                Click(Find(editor, "Заменить ключ", index));
                field = editor.GetVisualDescendants().OfType<TextBox>().Single();
                field.Text = "fixture-replacement";
                Click(Find(editor, "Заменить ключ"));
            }
            await UntilAsync(() => Has(editor, "Ключ сохранён"));
            Require(string.IsNullOrEmpty(field.Text), "ввод остался после сохранения");
            Click(Find(editor, "Удалить ключ", index));
            Click(Find(editor, "Удалить ключ"));
            await UntilAsync(() => Has(editor, "Ключ удалён") && Has(editor, "Нет ключа"));
            Click(Find(editor, "Добавить ключ"));
            field = editor.GetVisualDescendants().OfType<TextBox>().Single();
            field.Text = index == 0 ? "fixture-cloudru" : "fixture-sber";
            Click(Find(editor, "Добавить ключ"));
            await UntilAsync(() => Has(editor, "Ключ сохранён") && !Has(editor, "Нет ключа"));
        }
        await CheckCustomAsync(editor, service);
        if (CheckTimeout) {
            window.Title = "AMI · Идёт автоматическая проверка";
            editor.Title = "Ключи · Проверка AMI · Окно закроется само через 2 минуты";
            Click(Find(editor, "Заменить ключ"));
            var draft = editor.GetVisualDescendants().OfType<TextBox>().Single();
            draft.Text = "fixture-unsaved";
            // измеряем момент закрытия, таймер проверки может проснуться позже своего срока
            TimeSpan elapsed = await closed.Task.WaitAsync(KeyTransport.Lifetime + TimeSpan.FromSeconds(12));
            Console.WriteLine($"locked-ms={elapsed.TotalMilliseconds:F0}");
            Require(elapsed >= KeyTransport.Lifetime, "окно закрылось раньше срока");
            Require(!editor.IsVisible && string.IsNullOrEmpty(draft.Text), "истёк срок доступа");
            window.OpenKeys();
            await UntilAsync(() => window.Editor is { IsVisible: true });
            editor = window.Editor!;
        }
        Click(Find(editor, "Заблокировать"));
        await UntilAsync(() => window.Editor is null);
        Require(await service.RequestAsync("dashboard") && service.Status.Configured == true, "служба после закрытия");
    }

    private static async Task CheckCustomAsync(KeyWindow editor, ServiceClient service) {
        TextBox[] Inputs() => editor.GetVisualDescendants().OfType<TextBox>().ToArray();
        void Confirm(string host, string? model = null) {
            var fields = Inputs();
            Require(fields.Length == 3, "поля описания");
            fields[0].Text = "Учебный API";
            fields[1].Text = "https://" + host + ".example/v1";
            fields[2].Text = model;
            Click(Find(editor, "Далее"));
            Require(Has(editor, "https://" + host + ".example/v1/") &&
                Inputs().Single() is { IsUndoEnabled: false, PasswordChar: '●' }, "проверка получателя");
        }
        async Task SaveAsync(string step, string key) {
            var input = Inputs().Single();
            input.Text = key;
            Click(Find(editor, "Сохранить подключение"));
            await UntilAsync(() => Has(editor, "Подключение сохранено"));
            Require(string.IsNullOrEmpty(input.Text) && !Has(editor, "fixture-"), "очистка ключа");
            await StepAsync(step);
        }

        Click(Find(editor, "Добавить провайдера"));
        Inputs()[0].Text = "Учебный API";
        Inputs()[1].Text = "http://third.example/v1";
        Click(Find(editor, "Далее"));
        Require(Has(editor, "Проверьте имя") && Inputs().Length == 3, "отклонение HTTP");
        Click(Find(editor, "Отмена"));
        Click(Find(editor, "Добавить провайдера"));
        Capture(editor, "provider-add");
        Confirm("third");
        Capture(editor, "provider-confirm");
        Inputs().Single().Text = "fixture-cancelled";
        Click(Find(editor, "Отмена"));
        await StepAsync("custom-cancel");
        Click(Find(editor, "Добавить провайдера"));
        Confirm("third");
        await SaveAsync("custom", "fixture-custom-one");
        Capture(editor, "all-providers");
        Require(await service.RequestAsync("dashboard"), "появление нового провайдера");
        var provider = service.Status.Dashboard!.Providers.Single(item => item.Id.StartsWith("user-", StringComparison.Ordinal));
        var model = provider.Models.Single();
        Require(model.Settings!.Current.Enabled == false, "новое подключение требует выбора");
        Require(await service.RequestAsync((model.Settings.Current with { Enabled = true, MenuName = "Проба", ShowProvider = false }).Command(model.Token!)),
            "публикация выбранной модели");
        await StepAsync("custom-on");
        Click(Find(editor, "Изменить подключение"));
        Confirm("other");
        Click(Find(editor, "Сохранить подключение"));
        Require(Has(editor, "Проверьте ключ"), "смена адреса без ключа");
        await SaveAsync("custom-other", "fixture-custom-two");
        foreach (string step in new[] { "manual", "denied", "invalid", "redirect" }) {
            Click(Find(editor, "Изменить подключение"));
            Confirm("other", "manual-model");
            await SaveAsync(step, "");
        }
        Click(Find(editor, "Удалить провайдера"));
        Click(Find(editor, "Отмена"));
        Click(Find(editor, "Удалить провайдера"));
        Click(Find(editor, "Удалить подключение"));
        await UntilAsync(() => Has(editor, "Подключение и ключ удалены"));
        Require(!Has(editor, "Учебный API"), "удаление провайдера");
    }

    private static bool Has(Window window, string text) {
        return window.GetVisualDescendants().OfType<TextBlock>().Any(block =>
            block.Text?.Contains(text, StringComparison.Ordinal) == true);
    }

    private static CheckBox[] Boxes(Window window) {
        return window.GetVisualDescendants().OfType<CheckBox>().Where(box => box.Content is "Включить").ToArray();
    }

    private static void Click(Button button) {
        Require(button.IsEffectivelyEnabled, "кнопка недоступна");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static async Task StepAsync(string name) {
        Console.WriteLine(name);
        Require(await Task.Run(Console.ReadLine) == "continue", name);
    }

    private static async Task UntilAsync(Func<bool> condition) {
        for (int i = 0; i < 200; i++) {
            if (condition()) {
                return;
            }
            await Task.Delay(20);
        }
        throw new TimeoutException("Не дождались состояния окна");
    }

    private static void Require(bool result, string stage) {
        if (!result) {
            throw new InvalidOperationException(stage);
        }
    }

    private static void Capture(Window window, string name) {
        window.UpdateLayout();
        using var frame = new RenderTargetBitmap(PixelSize.FromSize(window.ClientSize, 1));
        frame.Render(window);
        using var file = File.Open(name + ".png", FileMode.CreateNew);
        frame.Save(file, PngBitmapEncoderOptions.Default);
    }
}
