using Ami.Dto;
using Avalonia;
using Avalonia.Controls;
using static Ami.Desktop.DashboardStyle;

namespace Ami.Desktop;

// проверка и разрешения относятся к сохраненной модели, поля редактора остаются черновиком
internal sealed class ModelDetailsPanel : StackPanel {
    private readonly StackPanel status = new() { Spacing = 7 };
    private readonly ModelSettingsPanel? editor;
    private readonly Action<string> send;
    private readonly Action<DashboardProvider, DashboardModel> inspect;
    private readonly string providerId;
    private DashboardModel model;
    private bool linked;
    private bool rejected;

    public ModelDetailsPanel(
        DashboardProvider provider,
        DashboardModel model,
        bool searchLinked,
        Action<string> send,
        Action<DashboardProvider, DashboardModel> inspect,
        Action close) {
        providerId = provider.Id;
        this.model = model;
        this.send = send;
        this.inspect = inspect;
        Margin = new Thickness(0, 0, 10, 0);
        Spacing = 12;
        var identity = new StackPanel { Spacing = 6 };
        identity.Children.Add(Label(provider.Name, 13, Muted));
        identity.Children.Add(Selectable(model.Name, 17, Ink, true));
        if (model.Name != model.Id) {
            identity.Children.Add(Selectable(model.Id, 13, Ink));
        }
        if (model.SharedName) {
            identity.Children.Add(Label("У нескольких моделей одно название. Сверяйте их по ID.", 13, Accent));
        }
        identity.Children.Add(status);
        Children.Add(Card(identity));
        if (model.Settings is not null && model.Token is not null) {
            editor = new ModelSettingsPanel(provider, model, Save, close);
            Children.Add(editor);
        } else {
            Children.Add(ActionButton("К списку моделей", close));
        }
        UpdateStatus(provider, searchLinked);
    }

    private void Save(ModelSettings? value) {
        if (model.Token is string token) {
            send(value is null ? "model-" + token + "-reset" : value.Command(token));
        }
    }

    // после вызова действия служба выдает новый идентификатор для той же строки
    public bool Refresh(DashboardSnapshot snapshot, bool afterCommand) {
        var provider = snapshot.Providers.FirstOrDefault(item => item.Id == providerId);
        var current = provider?.Models.FirstOrDefault(item => item.Id == model.Id);
        if (provider is null || current is null || current.Settings != model.Settings ||
            (!afterCommand && model.Token != current.Token)) {
            return false;
        }
        if (current != model || linked != snapshot.SearchLinked || rejected != provider.KeyRejected) {
            model = current;
            UpdateStatus(provider, snapshot.SearchLinked);
        }
        return true;
    }

    private void UpdateStatus(DashboardProvider provider, bool searchLinked) {
        linked = searchLinked;
        rejected = provider.KeyRejected;
        status.Children.Clear();
        editor?.SetSearch(model.Search);
        if (model.AnsweredAt is DateTimeOffset time) {
            status.Children.Add(Label($"Последний ответ · {DashboardPanel.LocalTime(time)}", 12, model.Verified ? Accent : Muted));
        }
        if (!model.Available) {
            string reason = model.UnavailableReason switch {
                "capabilities_unknown" => "Для проверки включите модель и сохраните настройки.",
                "unsupported_effort" => "AMI не поддерживает заявленные уровни усилия.",
                "access_denied" => "Доступ к модели закрыт.",
                "ambiguous_model" => "Провайдер вернул противоречивые данные.",
                _ => "Модель недоступна. Обновите каталог."
            };
            status.Children.Add(Label(reason, 13, Muted));
        } else if (model.Error is not null) {
            status.Children.Add(Label(DashboardPanel.Problem(model, rejected), 13, Warning));
        } else if (!model.Verified) {
            status.Children.Add(Label("Ответ модели не подтверждён", 12, Muted));
        }

        var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        if (model.Available && model.ProbeEffort is not null && model.Token is not null) {
            actions.Children.Add(ActionButton(model.Probe is null ? "Проверить доступ" : "Результат проверки",
                () => inspect(provider, model)));
        }
        bool visible = model.Settings?.Current is { Enabled: true } saved && saved.Includes(DashboardApplication.Codex);
        bool allowed = visible && model.Available && model.Settings is { CanUseTools: true, Current.Mode: not "text" };
        if (model.Token is not null && (model.Search || allowed)) {
            string action = model.Search ? "off" : "on";
            actions.Children.Add(ActionButton(model.Search ? "Отозвать Exa" : "Разрешить Exa",
                () => send($"exa-{action}-{model.Token}")));
        }
        if (actions.Children.Count > 0) {
            status.Children.Add(actions);
        }
        if (model.Suspended) {
            string warning = !visible ? "Поиск приостановлен, пока модель скрыта от Codex." :
                model.Available ? "Отзыв не сохранён. Повторите отзыв до перезапуска." :
                "Разрешение приостановлено. Вы можете его отозвать.";
            status.Children.Add(Label(warning, 13, Warning));
        }
        if (model.Search || allowed) {
            string state = linked ? "" : "Поиск в Codex пока не подключён. ";
            status.Children.Add(Label(state + "Разрешение Exa сохраняется отдельно и позволяет передавать поисковые строки " +
                "с данными чата без подтверждения каждой отправки.", 12, Muted));
        } else if (model.Settings is { CanUseTools: true }) {
            status.Children.Add(Label("Чтобы разрешить Exa, включите модель, Codex и вызовы инструментов, затем сохраните настройки.", 12, Muted));
        }
    }
}
