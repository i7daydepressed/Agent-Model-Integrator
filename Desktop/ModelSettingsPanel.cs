using System.Globalization;
using Ami.Dto;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using static Ami.Desktop.DashboardStyle;

namespace Ami.Desktop;

internal sealed class ModelSettingsPanel : StackPanel {
    private readonly TextBlock preview = Label("", 13, Muted);
    private readonly TextBox window;
    private readonly TextBox threshold;
    private readonly DashboardSettings settings;
    private readonly ComboBox mode = new() {
        ItemsSource = new[] { "Только текст", "Текст и вызовы функций" },
        HorizontalAlignment = HorizontalAlignment.Stretch
    };
    private readonly Button apply;

    public ModelSettingsPanel(DashboardProvider provider, DashboardModel model, Action<string> send, Action cancel) {
        settings = model.Settings!;
        string token = model.Token!;
        Spacing = 14;
        Margin = new Thickness(0, 0, 10, 0);
        var fields = new StackPanel { Spacing = 12 };
        fields.Children.Add(Label(provider.Name + " · " + model.Name, 17, Ink, true));
        if (model.Id != model.Name) {
            fields.Children.Add(Label(model.Id, 12, Muted));
        }
        if (settings.NeedsMode) {
            fields.Children.Add(Label("Провайдер не описал все возможности. Сохраните режим, чтобы добавить модель в Codex.", 13, Muted));
            mode.SelectedIndex = settings.Current.Mode == "tools" ? 1 : 0;
            mode.IsEnabled = settings.CanUseTools && !model.Search;
            if (model.Search) {
                fields.Children.Add(Label("Чтобы отключить функции или вернуть исходный режим, " +
                    "сначала снимите галочку «Поиск Exa» у этой модели.", 13, Warning));
            }
            fields.Children.Add(mode);
            fields.Children.Add(Label("Включайте функции только при поддержке со стороны API. " +
                "Для переписки без инструментов начните новый текстовый чат.", 13, Muted));
        } else {
            fields.Children.Add(Label(settings.CanUseTools ? "Текст и вызовы функций" :
                "Только текст. Инструменты и вложения недоступны.", 13, Accent, true));
        }
        window = Field("Размер окна", settings.Current.Window, "Не указан");
        threshold = Field("Порог сжатия", settings.Current.Threshold, "Выбирает Codex");
        var inputs = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 14 };
        inputs.Children.Add(Input("Окно контекста, токены", window));
        var second = Input("Порог сжатия, токены", threshold);
        Grid.SetColumn(second, 1);
        inputs.Children.Add(second);
        fields.Children.Add(inputs);
        fields.Children.Add(preview);
        fields.Children.Add(Label("Оставьте порог пустым, чтобы передать выбор Codex. " +
            "Изменение окна не увеличивает лимит у провайдера.", 13, Muted));
        apply = ActionButton("Сохранить", () => {
            if (Read() is ModelSettings value) {
                send(value.Command(token));
            }
        });
        apply.Background = Accent;
        apply.Foreground = Avalonia.Media.Brushes.White;
        var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        actions.Children.Add(apply);
        actions.Children.Add(ActionButton("Отмена", cancel));
        if (settings.Custom) {
            Button reset = ActionButton("Вернуть исходные", () => send("model-" + token + "-reset"));
            reset.IsEnabled = !model.Search || !settings.NeedsMode;
            actions.Children.Add(reset);
        }
        fields.Children.Add(actions);
        Children.Add(Card(fields));
        Children.Add(Label("Настройки действуют для этой модели у выбранного провайдера. " +
            "Чтобы Codex перечитал каталог, перезапустите его после сохранения.", 13, Muted));
        window.TextChanged += (_, _) => UpdatePreview();
        threshold.TextChanged += (_, _) => UpdatePreview();
        UpdatePreview();
    }

    private static TextBox Field(string name, int? value, string hint) {
        var field = new TextBox {
            Text = value?.ToString(CultureInfo.InvariantCulture) ?? "",
            PlaceholderText = hint,
            MaxLength = 16,
            FontSize = 15
        };
        Avalonia.Automation.AutomationProperties.SetName(field, name);
        return field;
    }

    private static StackPanel Input(string title, TextBox field) {
        return new StackPanel { Spacing = 5, Children = { Label(title, 13, Ink, true), field } };
    }

    internal static string Number(int value) => value.ToString("N0", CultureInfo.InvariantCulture).Replace(',', ' ');

    private static int? Parse(TextBox field) {
        string text = (field.Text ?? "").Trim().Replace(" ", "").Replace(" ", "").Replace(" ", "");
        if (text.Length == 0) {
            return null;
        }
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : -1;
    }

    private ModelSettings? Read() {
        int? size = Parse(window);
        int? limit = Parse(threshold);
        string choice = settings.NeedsMode ? mode.SelectedIndex == 1 ? "tools" : "text" : "default";
        var value = new ModelSettings(size, limit, choice);
        if (settings.Maximum is int maximum && (size is null || size > maximum)) {
            preview.Text = $"Введите размер окна до {Number(maximum)} токенов.";
        } else if (size is null && limit.HasValue) {
            preview.Text = "Чтобы задать порог, укажите размер окна.";
        } else if (size < 2 || limit < 1) {
            preview.Text = "Введите целые числа. Размер окна от 2 токенов, порог от 1.";
        } else if (!value.IsValid()) {
            preview.Text = $"Порог превышает доступные в Codex {Number(ModelSettings.Effective(size!.Value))} токенов.";
        } else {
            preview.Text = size is int count
                ? $"Окно в Codex · {Number(ModelSettings.Effective(count))} токенов (95 %)"
                : "Без размера окна Codex может не показать индикатор контекста.";
            return value;
        }
        return null;
    }

    private void UpdatePreview() {
        apply.IsEnabled = Read() is not null;
        preview.Foreground = apply.IsEnabled ? Accent : Warning;
    }
}
