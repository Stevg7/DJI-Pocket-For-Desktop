using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OsmoMimo.Core.Localization;
using OsmoMimo.Core.Models;

namespace OsmoMimo.WinUI.Windows;

/// <summary>Fluent 2 modal viewer displaying project CHANGELOG.md.</summary>
public static class ChangelogDialog
{
    public static string ResolveChangelogPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 8 && dir != null; i++)
        {
            var candidate = Path.Combine(dir.FullName, "CHANGELOG.md");
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        return Path.Combine(AppContext.BaseDirectory, "CHANGELOG.md");
    }

    public static async Task ShowAsync(XamlRoot xamlRoot)
    {
        var path = ResolveChangelogPath();
        string body = File.Exists(path)
            ? File.ReadAllText(path)
            : Loc.T("changelog_missing");

        var textBlock = new TextBlock
        {
            Text = body,
            IsTextSelectionEnabled = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Cascadia Mono, Consolas, Segoe UI Variable Text, Microsoft YaHei UI"),
            FontSize = 12,
            LineHeight = 20,
            Foreground = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"],
        };

        var scroller = new ScrollViewer
        {
            Height = 420,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(14, 12, 14, 12),
            Content = textBlock,
        };

        var box = new Border
        {
            Background = (Brush)Application.Current.Resources["ControlFillColorSecondaryBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            MinWidth = 600,
            Child = scroller,
        };

        var dlg = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = $"{Loc.T("changelog_title")}  ·  v{AppInfo.Version}",
            Content = box,
            CloseButtonText = Loc.T("btn_close"),
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = ElementTheme.Dark,
        };
        dlg.Resources["ContentDialogMaxWidth"] = 780d;
        await DialogHelper.ShowSafeAsync(dlg);
    }
}
