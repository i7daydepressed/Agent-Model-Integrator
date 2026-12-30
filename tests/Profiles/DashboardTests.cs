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
    public static void Run() {
        string home = Environment.CurrentDirectory;
        if (!OperatingSystem.IsMacOS() || Environment.IsPrivilegedProcess ||
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) != home ||
            Environment.GetEnvironmentVariable("CODEX_HOME") != Path.Combine(home, ".codex") ||
            Environment.GetEnvironmentVariable("AMI_TEST_STATE") != ServiceLocation.DirectoryPath ||
            !Path.GetFileName(home).StartsWith("ami-window-", StringComparison.Ordinal)) {
            throw new InvalidOperationException("Требуется изолированный профиль");
        }

        AppBuilder.Configure<DesktopApplication>().UsePlatformDetect().SetupWithoutStarting();
        using var done = new CancellationTokenSource(TimeSpan.FromSeconds(35));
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

    private static async Task CheckAsync() {
        using var service = new ServiceClient();
        var icon = new WindowIcon(Path.Combine(DesktopPaths.ResourcesDirectory, "AMI.png"));
        var window = new StatusWindow(icon, service, () => _ = service.StartOrStatusAsync(), () => _ = service.StopAsync());
        service.Changed += _ => Dispatcher.UIThread.Post(() => window.UpdateStatus(service.Status, service.HasSession));
        window.Show();
        try {
            await service.StartOrStatusAsync();
            await UntilAsync(() => service.Status.State is not (ServiceState.Starting or ServiceState.SlowStart));
            Require(service.Status.State == ServiceState.Ready, service.Status.CheckName);
            Require(await service.RequestAsync("dashboard"), "первое состояние");
            await UntilAsync(() => Boxes(window).Length == 5);
            Require(Boxes(window).Count(box => box.IsEnabled) == 3, "доступные строки");
            Require(Boxes(window).All(box => box.IsChecked == false), "исходные права");
            DateTimeOffset? loaded = service.Status.Dashboard!.Providers.First(p => p.Id == "cloudru").RefreshedAt;
            Button refresh = window.GetVisualDescendants().OfType<Button>().Single(button =>
                button.Content is "Обновить каталог");
            Click(refresh);
            await UntilAsync(() => refresh.IsEnabled &&
                service.Status.Dashboard!.Providers.First(p => p.Id == "cloudru").RefreshedAt > loaded);
            Click(Boxes(window)[0]);
            await UntilAsync(() => Boxes(window)[0].IsChecked == true);
            Require(Boxes(window).Skip(1).All(box => box.IsChecked == false), "изолированное право");
            Button[] Checks() => window.GetVisualDescendants().OfType<Button>()
                .Where(button => button.Content is "Проверить доступ").ToArray();
            Button Action(string name) => window.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Content as string == name);
            Require(Checks().Length == 3, "проверка только доступных моделей");
            Click(Checks()[2]);
            await UntilAsync(() => Has(window, "Отправить запрос"));
            Require(Has(window, "Sber AI Studio") && Has(window, "GigaChat-4-37B-A4B") &&
                Has(window, "взять плату") && Has(window, "17 + 26"), "предупреждение перед отправкой");
            Capture(window, "confirm");
            Click(Action("Отмена"));
            await UntilAsync(() => Checks().Length == 3);
            await StepAsync("cancelled");
            Click(Checks()[2]);
            await UntilAsync(() => Has(window, "Отправить запрос"));
            Click(Action("Отправить запрос"));
            await UntilAsync(() => Has(window, "Модель ответила") && Boxes(window).Length == 5);
            Require(Boxes(window)[0].IsChecked == true && Boxes(window)[2].IsChecked == false,
                "проверка не меняет разрешения");
            Require(service.Status.Dashboard!.Providers.Single(p => p.Id == "sber")
                .Models.Single(row => row.Verified).Id == "GigaChat-4-37B-A4B", "проверили другую модель");
            await StepAsync("first");
            Require(await service.RequestAsync("dashboard"), "первый ответ");
            await UntilAsync(() => Has(window, "Последний ответ"));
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
            await UntilAsync(() => Has(window, "Провайдер ограничил"));
            Capture(window, "limit");
            Click(Boxes(window)[0]);
            await UntilAsync(() => Boxes(window)[0].IsChecked == false && Boxes(window)[0].IsEnabled);
            Button profileTab = window.GetVisualDescendants().OfType<Button>().Single(button =>
                button.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == "Профили Codex"));
            Click(profileTab);
            await UntilAsync(() => Has(window, "Уже открытый клиент"));
            Capture(window, "profiles");
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            await UntilAsync(() => window.ClientSize.Width <= window.MinWidth + 1);
            window.OpenKeys();
            await UntilAsync(() => Has(window, "Значения ключей"));
            Capture(window, "keys");
            await StepAsync("reject");
            Require(await service.RequestAsync("dashboard"), "статус после 401");
            await UntilAsync(() => Has(window, "Ключ отклонён"));
            Capture(window, "rejected");
            await StepAsync("recover");
            Require(await service.RequestAsync("dashboard"), "статус после восстановления доступа");
            await UntilAsync(() => !Has(window, "Ключ отклонён") && Has(window, "Настроен"));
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

    private static bool Has(Window window, string text) {
        return window.GetVisualDescendants().OfType<TextBlock>().Any(block =>
            block.Text?.Contains(text, StringComparison.Ordinal) == true);
    }

    private static CheckBox[] Boxes(Window window) {
        return window.GetVisualDescendants().OfType<CheckBox>().ToArray();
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
