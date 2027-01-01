using System.Globalization;
using Ami.Codex;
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
    private readonly CheckBox enabled = new() { Content = "Предоставлять приложениям" };
    private readonly CheckBox tools = new() { Content = "Вызовы инструментов" };
    private readonly Dictionary<string, CheckBox> clients = new(StringComparer.Ordinal);
    private readonly TextBox menuName = new() { MaxLength = ModelSettings.MaxMenuName, PlaceholderText = "Исходное название" };
    private readonly CheckBox showProvider = new() { Content = "Показывать провайдера" };
    private readonly TextBlock menuPreview = Label("", 13, Accent, true);
    private readonly TextBox note = new() {
        MaxLength = ModelSettings.MaxNote, AcceptsReturn = true, MinHeight = 60, MaxHeight = 110,
        TextWrapping = Avalonia.Media.TextWrapping.Wrap, PlaceholderText = "Только для вас, на этом устройстве"
    };
    private readonly Button apply;

    private readonly TextBlock toolHint = Label("", 13, Muted);
    private readonly TextBlock resetHint = Label("", 13, Muted);
    private readonly Button? reset;

    public ModelSettingsPanel(
        DashboardProvider provider,
        DashboardModel model,
        Action<ModelSettings?> save,
        Action cancel) {
        settings = model.Settings!;
        Spacing = 10;
        var fields = new StackPanel { Spacing = 10 };
        enabled.IsChecked = settings.Current.Enabled;
        var recipients = new WrapPanel { ItemSpacing = 18, LineSpacing = 4, Children = { enabled } };
        foreach (var client in DashboardApplication.Registered) {
            var box = new CheckBox { Content = client.Name, IsChecked = settings.Current.Includes(client.Id) };
            clients.Add(client.Id, box);
            recipients.Children.Add(box);
        }
        fields.Children.Add(recipients);
        fields.Children.Add(Label("Общий выключатель скрывает модель во всех приложениях и сохраняет выбор получателей.", 13, Muted));
        tools.IsChecked = settings.CanUseTools && settings.Current.Mode != "text";
        fields.Children.Add(tools);
        fields.Children.Add(toolHint);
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
        menuName.Text = settings.Current.MenuName;
        showProvider.IsChecked = settings.Current.ShowProvider;
        Avalonia.Automation.AutomationProperties.SetName(menuName, "Имя в меню");
        fields.Children.Add(Pair(Input("Имя в меню", menuName), showProvider));
        fields.Children.Add(menuPreview);
        fields.Children.Add(Label("Пустое поле вернёт исходную подпись. При совпадении имён в меню AMI добавит номер.", 12, Muted));
        void PreviewName() {
            bool textOnly = settings.TextOnly || Mode() == "text";
            string label = CodexModelLabel.Format(provider.Id, provider.Name, model.Id, model.Name, model.SharedName,
                textOnly, menuName.Text ?? "", showProvider.IsChecked == true);
            menuPreview.Text = "В Codex · " + label;
        }
        menuName.TextChanged += (_, _) => PreviewName();
        showProvider.IsCheckedChanged += (_, _) => PreviewName();
        tools.IsCheckedChanged += (_, _) => PreviewName();
        PreviewName();
        note.Text = settings.Current.Note;
        Avalonia.Automation.AutomationProperties.SetName(note, "Личная заметка");
        fields.Children.Add(Input("Личная заметка · до 512 символов", note));
        apply = ActionButton("Сохранить", () => {
            if (Read() is ModelSettings value) {
                save(value);
            }
        });
        apply.Background = Accent;
        apply.Foreground = Avalonia.Media.Brushes.White;
        var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        actions.Children.Add(apply);
        actions.Children.Add(ActionButton("Отмена", cancel));
        if (settings.Custom) {
            reset = ActionButton("Вернуть исходные", () => save(null));
            fields.Children.Add(resetHint);
            actions.Children.Add(reset);
        }
        fields.Children.Add(actions);
        Children.Add(Card(fields));
        Children.Add(Label("Настройки действуют для этой модели у выбранного провайдера. " +
            "Чтобы Codex перечитал каталог, перезапустите его после сохранения.", 13, Muted));
        window.TextChanged += (_, _) => UpdatePreview();
        threshold.TextChanged += (_, _) => UpdatePreview();
        note.TextChanged += (_, _) => UpdatePreview();
        menuName.TextChanged += (_, _) => UpdatePreview();
        UpdatePreview();
    }

    internal void SetSearch(bool granted) {
        tools.IsEnabled = settings.CanUseTools && !granted;
        toolHint.Text = !settings.CanUseTools ? "Только текст. Инструменты недоступны для этой модели." :
            granted ? "Чтобы отключить инструменты, сначала отзовите разрешение Exa." :
            "Если API отклоняет вызовы функций, снимите галочку и начните текстовый чат.";
        if (granted) {
            tools.IsChecked = true;
        }
        if (reset is not null) {
            reset.IsEnabled = !granted;
            resetHint.Text = granted ? "Перед сбросом отзовите разрешение Exa." :
                "«Вернуть исходные» сбросит имя, выбор приложений, режим, контекст и заметку.";
        }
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

    private string Mode() {
        if (!settings.CanUseTools) {
            return settings.Current.Mode;
        }
        return tools.IsChecked == true ? settings.NeedsMode ? "tools" : "default" : "text";
    }

    private ModelSettings? Read() {
        int? size = Parse(window);
        int? limit = Parse(threshold);
        string choice = Mode();
        string[] selected = clients.Where(client => client.Value.IsChecked == true).Select(client => client.Key).ToArray();
        var value = new ModelSettings(size, limit, choice, enabled.IsChecked == true, selected,
            note.Text ?? "", (menuName.Text ?? "").Trim(), showProvider.IsChecked == true);
        if (!ModelSettings.ValidMenuName(value.MenuName)) {
            preview.Text = "Введите имя в одну строку без управляющих символов.";
        } else if (value.Note.Length > ModelSettings.MaxNote || value.Note.Contains('\0')) {
            preview.Text = "Проверьте текст заметки.";
        } else if (settings.Maximum is int maximum && (size is null || size > maximum)) {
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
