using System.Reflection;
using Avalonia.Controls;
using static Ami.Desktop.DashboardStyle;

namespace Ami.Desktop;

internal sealed class AboutPanel : StackPanel, IDisposable {
    private readonly CancellationTokenSource lifetime = new();
    private readonly Func<CancellationToken, Task<string>> lookup;
    private readonly TextBlock service = Label("", 15, Ink);
    private readonly TextBlock result = Label("", 14);
    private readonly Button check;
    private readonly HyperlinkButton release = new() { IsVisible = false };
    private readonly string installed = typeof(AboutPanel).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+', 2)[0] ?? "неизвестна";

    internal AboutPanel(Func<CancellationToken, Task<string>>? lookup = null) {
        this.lookup = lookup ?? ReleaseFeed.LatestAsync;
        Spacing = 16;
        check = ActionButton("Проверить обновления", () => _ = CheckAsync());
        check.Classes.Add("accent");
        result.IsVisible = false;
        Children.Add(Card(new StackPanel {
            Spacing = 10,
            Children = {
                Label("Agent Model Integrator", 19, Ink, true),
                Label("Приложение · " + installed, 15),
                service,
                new HyperlinkButton { Content = "GitHub · " + ReleaseFeed.Repository, NavigateUri = new Uri(ReleaseFeed.Home) }
            }
        }));
        Children.Add(Card(new StackPanel {
            Spacing = 12,
            Children = {
                Label("Стабильные выпуски", 17, Ink, true),
                Label("AMI обращается к GitHub только по кнопке. Вы сами выбираете, скачивать и устанавливать ли выпуск.", 14, Muted),
                check, result, release
            }
        }));
        Children.Add(RemovalHelp());
        SetService(null);
    }

    // ручное удаление приложения и его данных остается выбором владельца
    private static Expander RemovalHelp() {
        var instructions = Label("", 14);
        void Show(bool keep) {
            instructions.Text = keep
                ? "Выйдите из AMI и перенесите только AMI.app в Корзину. " +
                    "Настройки и ключи останутся на Mac. При смене подписи macOS может запросить подтверждение."
                : "Сначала удалите нужные записи через «Ключи». Выйдите из AMI. " +
                    "Сохраните копию важных настроек. В Finder проверьте содержимое папки " +
                    "~/Library/Application Support/Agent Model Integrator и удалите только данные AMI. " +
                    "Отдельно перенесите AMI.app в Корзину. Профили Codex и ключи у провайдеров останутся.";
        }
        return new Expander {
            Header = "Как удалить AMI с Mac",
            Content = new StackPanel {
                Spacing = 10,
                Children = {
                    Label("Сохранить ключи и настройки? Выберите инструкцию. Кнопки ничего не удаляют.", 14),
                    new WrapPanel {
                        Children = {
                            ActionButton("Сохранить данные", () => Show(true)),
                            ActionButton("Как удалить данные", () => Show(false))
                        }
                    },
                    instructions
                }
            }
        };
    }

    public void SetService(string? version) {
        service.Text = "Служба · " + (version?.Split('+', 2)[0] ?? "версия недоступна");
    }

    private async Task CheckAsync() {
        if (!check.IsEnabled || lifetime.IsCancellationRequested) {
            return;
        }
        check.IsEnabled = false;
        release.IsVisible = false;
        release.NavigateUri = null;
        result.IsVisible = true;
        result.Foreground = Muted;
        result.Text = "Проверяем выпуски на GitHub…";
        try {
            string tag = await lookup(lifetime.Token);
            if (lifetime.IsCancellationRequested) {
                return;
            }
            result.Text = ReleaseFeed.Compare(installed, tag);
            result.Foreground = Ink;
            release.Content = $"Описание и файлы {tag}";
            release.NavigateUri = new Uri($"{ReleaseFeed.Home}/releases/tag/{tag}");
            release.IsVisible = true;
        } catch (Exception) {
            if (!lifetime.IsCancellationRequested) {
                result.Foreground = Warning;
                result.Text = "Не удалось проверить обновления. Попробуйте позже. Можно продолжать работу в чате.";
            }
        } finally {
            check.IsEnabled = true;
        }
    }

    public void Dispose() {
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
