using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace Ami.Preview;

internal sealed class StatusWindow : Window {
    private static readonly IBrush Ink = Brush.Parse("#18273B");
    private static readonly IBrush Muted = Brush.Parse("#52647A");
    private static readonly IBrush Green = Brush.Parse("#007057");
    private readonly TextBlock cloudStatus = Label("Доступен", 14, Green);
    private readonly TextBlock detail = Label("Обе модели 708B доступны в меню клиента.", 14, Muted);
    private readonly Button simulate = new() {
        Content = "Смоделировать отказ Cloud.ru",
        Background = Ink, Foreground = Brushes.White, CornerRadius = new CornerRadius(8),
        Padding = new Thickness(16, 9)
    };
    private bool unavailable;

    public StatusWindow() {
        Title = "Agent Model Integrator · Макет 022";
        Width = 644;
        Height = 458;
        CanResize = false;
        Background = Brush.Parse("#F1F4F8");
        string imagePath = Path.Combine(AppContext.BaseDirectory, "AMI.png");
        Icon = new WindowIcon(imagePath);
        simulate.Click += (_, _) => ToggleCloud();
        Content = new StackPanel {
            Margin = new Thickness(28, 24),
            Spacing = 16,
            Children = {
                Header(imagePath),
                Label("Разрешить поиск через Exa", 19, Ink, true),
                new Border {
                    Background = Brushes.White, CornerRadius = new CornerRadius(12),
                    Padding = new Thickness(18, 8),
                    Child = new StackPanel {
                        Children = {
                            Route("Cloud.ru", "GigaChat 4 708B", cloudStatus),
                            Route("Sber AI Studio", "GigaChat 4 708B", Label("Доступен", 14, Green)),
                            Route("Sber AI Studio", "GigaChat 4 37B", Label("Доступен", 14, Green))
                        }
                    }
                },
                detail,
                simulate,
                Label("Учебные данные. Настройки не сохраняются. Запросы в сеть не уходят.", 13, Muted)
            }
        };
    }

    private static StackPanel Header(string imagePath) {
        var logo = new Image { Source = new Bitmap(imagePath), Width = 64, Height = 64 };
        RenderOptions.SetBitmapInterpolationMode(logo, BitmapInterpolationMode.HighQuality);
        return new StackPanel {
            Orientation = Orientation.Horizontal, Spacing = 16,
            Children = {
                new Border { Child = logo, CornerRadius = new CornerRadius(12), ClipToBounds = true },
                new StackPanel {
                    Spacing = 4, VerticalAlignment = VerticalAlignment.Center,
                    Children = {
                        Label("Agent Model Integrator", 23, Ink, true),
                        Label("Служба работает   ·   Codex подключён   ·   Макет 022", 14, Green)
                    }
                }
            }
        };
    }

    private static Grid Route(string provider, string model, TextBlock status) {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("166,*,112,36"), Height = 54 };
        var name = Label(model, 15, Muted);
        var toggle = new CheckBox { MinWidth = 28, HorizontalAlignment = HorizontalAlignment.Right };
        Avalonia.Automation.AutomationProperties.SetName(toggle, $"Поиск Exa · {provider} · {model}");
        Grid.SetColumn(name, 1);
        Grid.SetColumn(status, 2);
        Grid.SetColumn(toggle, 3);
        row.Children.Add(Label(provider, 15, Ink, true));
        row.Children.Add(name);
        row.Children.Add(status);
        row.Children.Add(toggle);
        return row;
    }

    private static TextBlock Label(string text, double size, IBrush color, bool bold = false) {
        return new TextBlock {
            Text = text, FontSize = size, Foreground = color, VerticalAlignment = VerticalAlignment.Center,
            FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal
        };
    }

    private void ToggleCloud() {
        unavailable = !unavailable;
        cloudStatus.Text = unavailable ? "Лимит 429" : "Доступен";
        cloudStatus.Foreground = unavailable ? Brush.Parse("#A13912") : Green;
        detail.Text = unavailable
            ? "Cloud.ru ограничил запросы. Переключиться на Сбер можно вручную в чате."
            : "Обе модели 708B доступны в меню клиента.";
        simulate.Content = unavailable ? "Восстановить Cloud.ru" : "Смоделировать отказ Cloud.ru";
    }

    public void CaptureScenarios(string folder) {
        if (Path.Exists(folder)) {
            throw new IOException("Для снимков нужен новый каталог");
        }

        Directory.CreateDirectory(folder);
        Dispatcher.UIThread.Post(() => {
            SaveFrame(folder, "ready.png");
            ToggleCloud();
            SaveFrame(folder, "limited.png");
            Close();
        }, DispatcherPriority.Loaded);
    }

    private void SaveFrame(string folder, string fileName) {
        UpdateLayout();
        var size = PixelSize.FromSize(ClientSize, 1);
        using var frame = new RenderTargetBitmap(size);
        frame.Render(this);
        using var file = File.Open(Path.Combine(folder, fileName), FileMode.CreateNew);
        frame.Save(file, PngBitmapEncoderOptions.Default);
    }
}
