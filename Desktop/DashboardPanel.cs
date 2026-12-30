using Ami.Dto;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using static Ami.Desktop.DashboardStyle;

namespace Ami.Desktop;

internal sealed class DashboardPanel : StackPanel {
    private readonly Action<string> send;
    private readonly Action<DashboardProvider, DashboardModel> confirm;
    private DashboardSnapshot? previous;

    public DashboardPanel(Action<string> send, Action<DashboardProvider, DashboardModel> confirm) {
        this.confirm = confirm;
        this.send = send;
        Spacing = 14;
        Margin = new Thickness(0, 0, 10, 0);
    }

    public void ShowSnapshot(DashboardSnapshot? snapshot) {
        if (snapshot is not null && previous is not null && SameRows(previous, snapshot)) {
            return;
        }
        previous = snapshot;
        Children.Clear();
        if (snapshot is null or { Outcome: "unavailable" }) {
            Children.Add(Label("Список подключений пока недоступен.", 14, Muted));
            return;
        }

        if (!snapshot.SearchLinked && snapshot.Providers.Any(item => item.Total > 0)) {
            Children.Add(Label("Поиск в Codex пока не подключён. Можно сохранить разрешение.", 13, Muted));
        }
        foreach (DashboardProvider provider in snapshot.Providers) {
            Children.Add(ProviderCard(provider));
        }
        if (snapshot.Pages > 1) {
            var back = ActionButton("Назад", () => send($"dashboard-{snapshot.Page - 1}"));
            var next = ActionButton("Далее", () => send($"dashboard-{snapshot.Page + 1}"));
            back.IsEnabled = snapshot.Page > 0;
            next.IsEnabled = snapshot.Page + 1 < snapshot.Pages;
            Children.Add(new StackPanel {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                Spacing = 12,
                Children = { back, Label($"{snapshot.Page + 1} из {snapshot.Pages}"), next }
            });
        }

        if (snapshot.Providers.Any(item => item.Total > 0)) {
            Children.Add(Label("Чтобы запретить следующие поиски, снимите галочку. " +
                "Клиент может запросить дополнительное подтверждение.", 13, Muted));
        }
    }

    // при опросе службы не пересоздаем неизменившиеся элементы под курсором и фокусом
    private static bool SameRows(DashboardSnapshot before, DashboardSnapshot after) {
        if (before.Page != after.Page || before.Pages != after.Pages ||
            before.SearchLinked != after.SearchLinked || before.Providers.Length != after.Providers.Length) {
            return false;
        }
        return before.Providers.Zip(after.Providers).All(pair =>
            pair.First with { Models = pair.Second.Models } == pair.Second &&
            pair.First.Models.SequenceEqual(pair.Second.Models));
    }

    private Control ProviderCard(DashboardProvider provider) {
        var rows = new StackPanel { Spacing = 11 };
        bool ready = provider.Status == "ready";
        string caption = provider.Status switch {
            "vault_unavailable" => "Хранилище недоступно",
            "no_key" => "Нет ключа",
            "not_loaded" => "Каталог не загружен",
            "ready" when provider.KeyRejected => "Ключ отклонён",
            "ready" => $"Моделей в каталоге · {provider.Total}",
            "stale" => "Данные устарели",
            "access_denied" => "Доступ запрещён",
            "failed" => "Сбой загрузки",
            "empty" => "Нет доступных моделей",
            _ => "Состояние неизвестно"
        };
        var badge = Label(caption, 12, provider.KeyRejected ? Warning : ready ? Accent : Muted, true);
        rows.Children.Add(Pair(Label(provider.Name, 17, Ink, true), badge));
        string? help = provider.Status switch {
            "vault_unavailable" => "Проверьте доступ AMI к связке ключей macOS. Повторите вход в «Ключи».",
            "no_key" => "Добавьте ключ провайдера в разделе «Ключи», затем обновите каталог.",
            "not_loaded" => "Нажмите «Обновить каталог», чтобы получить список моделей.",
            "access_denied" => "Проверьте ключ и права доступа к каталогу.",
            "failed" or "stale" => "Проверьте связь и повторите обновление каталога.",
            "empty" => "Проверьте доступ к моделям у провайдера.",
            _ => null
        };
        if (help is not null) {
            rows.Children.Add(Label(help, 13, Muted));
        }
        if (provider.RefreshedAt is DateTimeOffset time) {
            rows.Children.Add(Label($"Последнее обновление · {LocalTime(time)}", 12, Muted));
        }
        if (provider.Deferred) {
            rows.Children.Add(Label("Провайдер занят. Обновите каталог ещё раз после завершения запроса.", 13, Warning));
        }
        foreach (DashboardModel model in provider.Models) {
            rows.Children.Add(new Border { Height = 1, Background = Line });
            rows.Children.Add(ModelRow(provider, model));
        }
        if (provider.Total > 0 && provider.Models.Length == 0) {
            rows.Children.Add(Label("Модели этого подключения на предыдущих страницах.", 13, Muted));
        }
        return Card(rows);
    }

    private Control ModelRow(DashboardProvider provider, DashboardModel model) {
        var info = new StackPanel { Spacing = 4 };
        info.Children.Add(Label(model.Name, 14, Ink, true));
        if (model.Id != model.Name) {
            info.Children.Add(Label(model.Id, 12, Muted));
        }

        if (model.AnsweredAt is DateTimeOffset time) {
            info.Children.Add(Label($"Последний ответ · {LocalTime(time)}", 12, model.Verified ? Accent : Muted));
        }
        if (!model.Available) {
            string reason = model.UnavailableReason switch {
                "capabilities_unknown" => "Возможности модели не подтверждены.",
                "access_denied" => "Доступ к модели закрыт.",
                "ambiguous_model" => "Провайдер вернул противоречивые данные.",
                _ => "Модель недоступна. Обновите каталог."
            };
            info.Children.Add(Label(reason, 13, Muted));
        } else if (model.Error is not null) {
            info.Children.Add(Label(Problem(model, provider.KeyRejected), 13, Warning));
        } else if (!model.Verified) {
            info.Children.Add(Label("Ответ модели не подтверждён", 12, Muted));
        }
        if (model.Suspended) {
            string notice = model.Available
                ? "Отзыв не сохранён. До перезапуска поиск заблокирован. Повторите снятие галочки."
                : "Разрешение сохранено, но приостановлено. Его можно снять.";
            info.Children.Add(Label(notice, 13, Warning));
        }

        var search = new CheckBox {
            Content = "Поиск Exa",
            FontSize = 13,
            IsChecked = model.Search,
            IsEnabled = model.Token is not null && (model.Available || model.Search),
            VerticalAlignment = VerticalAlignment.Center
        };
        Avalonia.Automation.AutomationProperties.SetName(search, $"Поиск Exa · {provider.Name} · {model.Id}");
        search.Click += (_, _) => {
            // показываем только состояние, которое служба подтвердила после записи
            search.IsChecked = model.Search;
            if (model.Token is not null) {
                string action = model.Search ? "off" : "on";
                send($"exa-{action}-{model.Token}");
            }
        };
        if (!model.Available || model.ProbeEffort is null || model.Token is null) {
            return Pair(info, search);
        }

        Button check = ActionButton("Проверить доступ", () => confirm(provider, model));
        Avalonia.Automation.AutomationProperties.SetName(check, $"Проверить доступ · {provider.Name} · {model.Id}");
        var actions = new StackPanel {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { check, search }
        };
        return Pair(info, actions);
    }

    private static string LocalTime(DateTimeOffset value) => value.ToLocalTime().ToString("dd.MM.yyyy · HH:mm:ss");

    private static string Problem(DashboardModel model, bool keyRejected) {
        return model.Error switch {
            "provider_limit" when model.RetryAt is DateTimeOffset time =>
                $"Провайдер ограничил запросы. Повтор возможен с {LocalTime(time)}.",
            "provider_limit" => "Провайдер ограничил запросы. Срок неизвестен. Повторите позже в чате.",
            "busy" => "Очередь AMI заполнена. Дождитесь завершения других запросов.",
            "provider_auth" when keyRejected => "Провайдер отклонил ключ подключения.",
            "provider_auth" => "После отказа ключа доступ к этой модели ещё не подтверждён.",
            "provider_access" => "Проверьте права доступа к модели.",
            "timeout" => "Время ожидания истекло. Повторите запрос в чате.",
            "cancelled" => "Запрос отменён.",
            "incomplete" => "Ответ прерван. Проверьте последнее сообщение в чате.",
            "provider_request" => "Проверьте историю и параметры запроса.",
            _ => "Не удалось получить ответ. Проверьте связь и повторите запрос."
        };
    }
}
