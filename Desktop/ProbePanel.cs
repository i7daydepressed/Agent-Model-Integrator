using Ami.Dto;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using static Ami.Desktop.DashboardStyle;

namespace Ami.Desktop;

internal sealed class ProbePanel : StackPanel {
    private readonly Button submit;
    private readonly Button back;
    private readonly DashboardModel model;
    private readonly string providerId;

    public ProbePanel(DashboardProvider provider, DashboardModel model, Action<string> send, Action close) {
        this.model = model;
        providerId = provider.Id;
        Spacing = 10;
        DashboardProbe? probe = model.Probe;
        var rows = new StackPanel { Spacing = 9 };
        void Row(string field, string value, IBrush? color = null, bool strong = false) {
            TextBlock content = field is "Модель" or "ID модели"
                ? Selectable(value, 13, Ink)
                : Label(value, 13, color ?? Ink, strong);
            Grid.SetColumn(content, 1);
            rows.Children.Add(new Grid {
                ColumnDefinitions = new ColumnDefinitions("145,*"),
                ColumnSpacing = 12,
                Children = { Label(field, 13, Muted, strong), content }
            });
            rows.Children.Add(new Border { Height = 1, Background = Line });
        }

        Row("Параметр", "Значение", Muted, true);
        Row("Провайдер", provider.Name);
        Row("Модель", model.Name);
        Row("ID модели", model.Id);
        Row("Уровень усилия", probe?.Effort ?? model.ProbeEffort ?? "Нет данных");
        Row("Вопрос", DashboardModel.ProbeQuestion);
        if (probe is not null) {
            string outcome = probe.Error is null ? "Модель ответила" :
                DashboardPanel.Problem(model with { Error = probe.Error, RetryAt = probe.RetryAt }, probe.Error == "provider_auth");
            Row("Итог", outcome, probe.Error is null ? Accent : Warning, true);
            Row("Ответ", probe.Answer ?? "Ответ не получен", Ink, true);
            Row("Время проверки", DashboardPanel.LocalTime(probe.FinishedAt));
            Row("Длительность", $"{probe.ElapsedMs} мс");
            Row("Входные токены", probe.InputTokens?.ToString() ?? "Нет данных");
            Row("Выходные токены", probe.OutputTokens?.ToString() ?? "Нет данных");
        }

        Children.Add(Card(rows));
        Children.Add(Label("История чата и инструменты не передаются. Выбор модели в Codex сохранится.", 13, Muted));
        submit = ActionButton(probe is null ? "Отправить запрос" : "Повторить запрос", () => send(model.Token!));
        submit.Classes.Add("accent");
        back = ActionButton(probe is null ? "Отмена" : "К настройкам", close);
        Children.Add(new StackPanel {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children = { submit, back }
        });
    }

    public bool IsCurrent(DashboardProvider provider, DashboardModel row) =>
        provider.Id == providerId && row.Id == model.Id && row.Available && row.Token is not null;

    public bool SameRow(DashboardModel row) => row == model;

    public void SetBusy(bool busy) {
        submit.IsEnabled = !busy;
        back.IsEnabled = !busy;
    }
}
