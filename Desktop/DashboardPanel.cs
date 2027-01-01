using Ami.Dto;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using static Ami.Desktop.DashboardStyle;

namespace Ami.Desktop;

internal sealed class DashboardPanel : StackPanel {
    private readonly Action<string> send;
    private readonly Action<DashboardProvider, DashboardModel> configure;
    private DashboardSnapshot? previous;
    private readonly Dictionary<string, string> drafts = new(StringComparer.Ordinal);

    public DashboardPanel(
        Action<string> send,
        Action<DashboardProvider, DashboardModel> configure) {
        this.configure = configure;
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
            drafts.Clear();
            Children.Add(Label("Список подключений пока недоступен.", 14, Muted));
            return;
        }

        foreach (DashboardProvider provider in snapshot.Providers) {
            Children.Add(ProviderCard(provider));
        }
    }

    // при опросе службы не пересоздаем неизменившиеся элементы под курсором и фокусом
    private static bool SameRows(DashboardSnapshot before, DashboardSnapshot after) {
        if (before.SearchLinked != after.SearchLinked || before.Providers.Length != after.Providers.Length) {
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
            "no_catalog" => "Нет каталога",
            "incompatible" => "Неизвестный формат",
            "redirected" => "Адрес изменился",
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
            "no_catalog" => "Проверьте базовый адрес. Если у сервиса нет каталога, откройте «Ключи» → «Изменить подключение» и укажите ID модели.",
            "incompatible" => "AMI ожидает список моделей в формате OpenAI и ответы Chat Completions. Проверьте совместимость API.",
            "redirected" => "Сервер предложил другой адрес. AMI не пересылает туда ключ. Проверьте адрес в «Ключах».",
            "failed" or "stale" => "Проверьте связь и повторите обновление каталога.",
            "empty" when KeyProviderConfig.IsCustom(provider.Id) =>
                "Список пуст. Проверьте права доступа или укажите точный ID модели в окне «Ключи».",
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
        if (provider.Total > 0) {
            rows.Children.Add(Filters(provider));
        }
        foreach (DashboardModel model in provider.Models) {
            rows.Children.Add(new Border { Height = 1, Background = Line });
            rows.Children.Add(ModelRow(provider, model));
        }
        if (provider.Total > 0 && provider.Models.Length == 0) {
            rows.Children.Add(Label("Нет моделей для показа. Измените поиск или фильтр.", 13, Muted));
        }
        if (provider.Pages > 1) {
            DashboardView view = provider.View;
            Button back = ActionButton("Назад", () => send((view with { Page = view.Page - 1 }).Command()));
            Button next = ActionButton("Далее", () => send((view with { Page = view.Page + 1 }).Command()));
            back.IsEnabled = view.Page > 0;
            next.IsEnabled = view.Page + 1 < provider.Pages;
            rows.Children.Add(new StackPanel {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                Spacing = 12,
                Children = { back, Label($"{view.Page + 1} из {provider.Pages}  ·  моделей {provider.Matches}"), next }
            });
        }
        return Card(rows);
    }

    private Control Filters(DashboardProvider provider) {
        DashboardView view = provider.View;
        var input = new TextBox {
            Text = drafts.GetValueOrDefault(provider.Id, view.Query),
            PlaceholderText = "Название, ID или текст заметки",
            MaxLength = DashboardView.MaxQuery,
            FontSize = 13,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        Avalonia.Automation.AutomationProperties.SetName(input, $"Поиск моделей · {provider.Name}");
        input.TextChanged += (_, _) => drafts[provider.Id] = input.Text ?? "";
        void Search() {
            string query = (input.Text ?? "").Trim();
            drafts[provider.Id] = query;
            send((view with { Query = query, Page = 0 }).Command());
        }
        input.KeyDown += (_, args) => {
            if (args.Key == Avalonia.Input.Key.Enter) {
                args.Handled = true;
                Search();
            }
        };
        Button clear = ActionButton("Сбросить", () => {
            drafts.Remove(provider.Id);
            input.Text = "";
            send((view with { Query = "", Filter = "all", WithNotes = false, Page = 0 }).Command());
        });
        var buttons = new StackPanel {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { ActionButton("Найти", Search), clear }
        };
        var controls = new StackPanel { Spacing = 8, Children = { Pair(input, buttons) } };
        var filter = FilterMenu(provider);
        Button include = ActionButton("Выбрать все", () => send("batch-on-" + provider.BatchToken));
        Button exclude = ActionButton("Снять все", () => send("batch-off-" + provider.BatchToken));
        var scope = Label("", 12, Muted);
        void UpdateScope() {
            bool applied = (input.Text ?? "").Trim() == view.Query;
            include.IsEnabled = exclude.IsEnabled = applied && provider.Matches > 0 && provider.BatchToken.Length > 0;
            scope.Text = applied ? $"Найдено · {provider.Matches}" : "Нажмите «Найти»";
            string tip = $"Все страницы текущего отбора в {provider.Name}. Недоступные модели пропускаются.";
            ToolTip.SetTip(include, tip);
            ToolTip.SetTip(exclude, tip);
        }
        input.TextChanged += (_, _) => UpdateScope();
        UpdateScope();
        controls.Children.Add(new WrapPanel {
            ItemSpacing = 8, LineSpacing = 4, Children = { filter, scope, include, exclude }
        });
        return controls;
    }

    private Button FilterMenu(DashboardProvider provider) {
        DashboardView view = provider.View;
        var menu = new MenuFlyout();
        string caption = "Все";
        void Item(string name, bool selected, DashboardView next, bool radio = false) {
            var option = new MenuItem {
                Header = name,
                ToggleType = radio ? MenuItemToggleType.Radio : MenuItemToggleType.CheckBox,
                IsChecked = selected
            };
            option.Click += (_, _) => send((next with { Page = 0 }).Command());
            menu.Items.Add(option);
        }
        void Filter(string id, string title) {
            if (view.Filter == id) {
                caption = title;
            }
            Item(title, view.Filter == id, view with { Filter = id }, true);
        }
        Filter("all", "Все");
        Filter("available", "Доступны");
        Filter("unknown", "Не подтверждены");
        Filter("unavailable", "Недоступны");
        Filter("enabled", "Включены");
        Filter("disabled", "Выключены");
        menu.Items.Add(new Separator());
        Item("С заметками", view.WithNotes, view with { WithNotes = !view.WithNotes });
        if (view.WithNotes) {
            caption = view.Filter == "all" ? "С заметками" : caption + " · с заметками";
        }

        if (view.Filter == "all" && !view.WithNotes && view.Query.Length == 0 &&
            (provider.UnknownCount > 0 || provider.UnavailableCount > 0)) {
            menu.Items.Add(new Separator());
            if (provider.UnknownCount > 0) {
                Item($"Показывать неподтверждённые · {provider.UnknownCount}", view.Unknown,
                    view with { Unknown = !view.Unknown });
            }
            if (provider.UnavailableCount > 0) {
                Item($"Показывать недоступные · {provider.UnavailableCount}", view.Unavailable,
                    view with { Unavailable = !view.Unavailable });
            }
            if (!view.Unknown || !view.Unavailable) {
                caption = "Часть групп скрыта";
            }
        }
        var button = new Button {
            Content = "Фильтры · " + caption + "  ▾", Flyout = menu,
            FontSize = 13, Padding = new Thickness(10, 8), CornerRadius = new CornerRadius(7),
            Background = Selected, Foreground = Accent
        };
        Avalonia.Automation.AutomationProperties.SetName(button, $"Фильтры · {provider.Name} · {caption}");
        return button;
    }

    private Control ModelRow(DashboardProvider provider, DashboardModel model) {
        var info = new StackPanel { Spacing = 4 };
        info.Children.Add(Selectable(model.Name, 14, Ink, true));
        if (model.Id != model.Name) {
            info.Children.Add(Selectable(model.Id, 12, model.SharedName ? Accent : Muted, model.SharedName));
        }
        var publish = new CheckBox {
            Content = "Включить", FontSize = 13, IsChecked = model.Settings?.Current.Enabled == true,
            IsEnabled = model.Token is not null && model.Settings is not null
        };
        Avalonia.Automation.AutomationProperties.SetName(publish, $"Предоставлять приложениям · {provider.Name} · {model.Id}");
        publish.Click += (_, _) => {
            if (model.Settings?.Current is ModelSettings current && model.Token is string token) {
                // дожидаемся подтверждения записи от службы
                publish.IsChecked = current.Enabled;
                send((current with { Enabled = !current.Enabled }).Command(token));
            }
        };
        Button edit = ActionButton("Настроить модель", () => configure(provider, model));
        Avalonia.Automation.AutomationProperties.SetName(edit, $"Настроить модель · {provider.Name} · {model.Id}");
        var actions = new StackPanel {
            VerticalAlignment = VerticalAlignment.Center,
            Orientation = Orientation.Horizontal,
            Spacing = 14,
            Children = { publish, edit }
        };
        return Pair(info, actions);
    }

    internal static string LocalTime(DateTimeOffset value) => value.ToLocalTime().ToString("dd.MM.yyyy · HH:mm:ss");

    internal static string Problem(DashboardModel model, bool keyRejected) {
        return model.Error switch {
            "provider_limit" when model.RetryAt is DateTimeOffset time =>
                $"Провайдер ограничил запросы. Повтор возможен с {LocalTime(time)}.",
            "provider_limit" => "Провайдер ограничил запросы. Срок неизвестен. Повторите позже.",
            "busy" => "Очередь AMI заполнена. Дождитесь завершения других запросов.",
            "provider_auth" when keyRejected => "Провайдер отклонил ключ подключения.",
            "provider_auth" => "После отказа ключа доступ к этой модели ещё не подтверждён.",
            "provider_access" => "Проверьте права доступа к модели.",
            "timeout" => "Время ожидания истекло. Повторите запрос позже.",
            "cancelled" => "Запрос отменён.",
            "incomplete" => "Ответ не завершён.",
            "provider_not_configured" => "Подключение изменилось. Обновите каталог.",
            "provider_request" => "Проверьте историю и параметры запроса.",
            _ => "Не удалось получить ответ. Проверьте связь и повторите запрос."
        };
    }
}
