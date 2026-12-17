using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace TailscaleSwitcher;

internal enum AppDialogKind
{
    Info,
    Question,
    Warning,
    Danger
}

internal sealed record AppDialogSpec(
    string BadgeBackgroundHex,
    string BadgeForegroundHex,
    string Glyph,
    string ConfirmStyleKey);

/// <summary>Безрамочный тёмный диалог подтверждения и уведомления в стиле MainWindow.</summary>
public partial class DarkMessageDialog : Window
{
    private static readonly BrushConverter BrushConv = new();

    private DarkMessageDialog(
        Window? owner,
        string message,
        AppDialogKind kind,
        string confirmText,
        string? cancelText,
        string title)
    {
        InitializeComponent();

        var resolvedOwner = ResolveOwner(owner);
        if (resolvedOwner != null)
        {
            Owner = resolvedOwner;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ShowInTaskbar = true;
            Topmost = true;
        }

        Title = title;
        TitleText.Text = title.ToUpperInvariant();
        MessageText.Text = message;

        var spec = ResolveSpec(kind);
        IconBadge.Background = ParseFrozenBrush(spec.BadgeBackgroundHex);
        IconGlyph.Foreground = ParseFrozenBrush(spec.BadgeForegroundHex);
        IconGlyph.Text = spec.Glyph;

        ConfirmButton.Content = confirmText;
        if (TryFindResource(spec.ConfirmStyleKey) is Style confirmStyle)
            ConfirmButton.Style = confirmStyle;

        if (string.IsNullOrEmpty(cancelText))
        {
            CancelButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            CancelButton.Content = cancelText;
            CancelButton.Visibility = Visibility.Visible;
        }
    }

    internal static AppDialogSpec ResolveSpec(AppDialogKind kind) => kind switch
    {
        AppDialogKind.Info => new("#1B332A", "#61E8BA", "i", "PrimaryButton"),
        AppDialogKind.Question => new("#1B332A", "#61E8BA", "?", "PrimaryButton"),
        AppDialogKind.Warning => new("#3D321B", "#FFD166", "!", "WarningButton"),
        AppDialogKind.Danger => new("#3D2227", "#FF8A80", "!", "DangerButton"),
        _ => new("#1B332A", "#61E8BA", "?", "PrimaryButton")
    };

    internal static Window? ResolveOwner(Window? owner) =>
        owner is { IsVisible: true, IsLoaded: true } ? owner : null;

    internal static bool Confirm(
        Window? owner,
        string message,
        AppDialogKind kind = AppDialogKind.Question,
        string confirmText = "Да",
        string cancelText = "Нет",
        string title = "Tailscale Switcher")
    {
        var dialog = new DarkMessageDialog(owner, message, kind, confirmText, cancelText, title);
        return dialog.ShowDialog() == true;
    }

    internal static void Info(
        Window? owner,
        string message,
        string okText = "Понятно",
        string title = "Tailscale Switcher")
    {
        var dialog = new DarkMessageDialog(owner, message, AppDialogKind.Info, okText, cancelText: null, title);
        dialog.ShowDialog();
    }

    private static Brush ParseFrozenBrush(string hex)
    {
        var brush = (SolidColorBrush)BrushConv.ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }

    private void OnTitleBarMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DialogResult = false;
            Close();
            return;
        }
        base.OnPreviewKeyDown(e);
    }
}
