using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using OsmoMimo.Core.Localization;
using OsmoMimo.Core.Models;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace OsmoMimo.WinUI.Windows;

/// <summary>
/// Fluent 2 About dialog: centered app icon, title, clickable version (opens changelog),
/// Author (Kura), GitHub repo link, MIT license link, and diagnostic summary copy / export actions.
/// </summary>
public static class AboutDialog
{
    public const string AppVersion = AppInfo.Version;
    public const string AppAuthor = AppInfo.Author;

    public static async Task ShowAsync(XamlRoot xamlRoot, ProbeResult? probe, string? lastFrameInfo)
    {
        var accentFg = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"];
        var primaryFg = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];
        var secondaryFg = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];

        ContentDialog? dlgRef = null;
        bool openChangelogAfterClose = false;

        var closeBtn = new Button
        {
            Width = 34,
            Height = 34,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, -8, -8, 0),
            Content = new FontIcon { Glyph = "\uE8BB", FontSize = 12, Foreground = secondaryFg },
        };
        ToolTipService.SetToolTip(closeBtn, Loc.T("btn_close"));
        AutomationProperties.SetName(closeBtn, Loc.T("btn_close"));
        closeBtn.Click += (_, _) => dlgRef?.Hide();

        var logoImg = new Image
        {
            Width = 76,
            Height = 76,
            Source = new BitmapImage(new Uri("ms-appx:///Assets/app_icon.png")),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        var nameText = new TextBlock
        {
            Text = AppInfo.Name,
            FontSize = 20,
            FontWeight = FontWeights.Bold,
            Foreground = primaryFg,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 10, 0, 0),
        };

        var verBtn = new HyperlinkButton
        {
            Content = Loc.F("about_version", AppVersion),
            FontSize = 13,
            Padding = new Thickness(6, 2, 6, 2),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 14),
            Foreground = secondaryFg,
        };
        ToolTipService.SetToolTip(verBtn, Loc.T("about_changelog_btn"));
        verBtn.Click += (_, _) =>
        {
            openChangelogAfterClose = true;
            dlgRef?.Hide();
        };

        Grid MakeRow(string label, FrameworkElement rightElement)
        {
            var g = new Grid { MinHeight = 38 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var lb = new TextBlock
            {
                Text = label,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = primaryFg,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(lb, 0);
            g.Children.Add(lb);
            rightElement.HorizontalAlignment = HorizontalAlignment.Right;
            rightElement.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(rightElement, 1);
            g.Children.Add(rightElement);
            return g;
        }

        var githubLink = new HyperlinkButton
        {
            Content = AppInfo.GitHubDisplay,
            NavigateUri = new Uri(AppInfo.GitHubUrl),
            FontSize = 13,
            Padding = new Thickness(0, 2, 0, 2),
            Foreground = accentFg,
        };
        ToolTipService.SetToolTip(githubLink, AppInfo.GitHubUrl);

        var licenseLink = new HyperlinkButton
        {
            Content = AppInfo.LicenseName,
            NavigateUri = new Uri(AppInfo.LicenseUrl),
            FontSize = 13,
            Padding = new Thickness(0, 2, 0, 2),
            Foreground = accentFg,
        };
        ToolTipService.SetToolTip(licenseLink, AppInfo.LicenseUrl);

        var feedbackText = new TextBlock
        {
            Text = "",
            FontSize = 11,
            Foreground = accentFg,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 8, 0, 0),
        };
        void ShowFeedback(string msg)
        {
            feedbackText.Text = msg;
            feedbackText.Visibility = Visibility.Visible;
        }

        string BuildDiagnosticSummary()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"App: {AppInfo.DisplayTitle} v{AppVersion} (WinUI 3 / .NET 8)");
            sb.AppendLine($"Author: {AppAuthor}");
            sb.AppendLine($"Repository: {AppInfo.GitHubUrl}");
            sb.AppendLine($"License: {AppInfo.LicenseName}");
            sb.AppendLine($"Language: {Loc.ActiveLanguage} (configured={Loc.ConfiguredLanguage})");
            sb.AppendLine($"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture})");
            sb.AppendLine($"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            if (probe != null && probe.Ok)
            {
                sb.AppendLine($"Profile: {probe.ModelName} ({probe.ProfileId}, {probe.Verification})");
                sb.AppendLine($"Device: {probe.Name}");
                sb.AppendLine($"Path: {probe.Path}");
                sb.AppendLine($"Formats: {probe.Formats.Count}  XUs: {probe.ExtensionUnits.Count}");
                foreach (var k in new[] { "pan", "tilt", "roll", "zoom" })
                {
                    if (probe.Axes.TryGetValue(k, out var a) && a.Supported)
                        sb.AppendLine($"  {k.ToUpperInvariant()}: [{a.Min}, {a.Max}] default={a.Default} current={a.Current}");
                }
            }
            else
            {
                sb.AppendLine("Device: Not connected");
            }
            if (!string.IsNullOrEmpty(lastFrameInfo))
                sb.AppendLine($"Stream: {lastFrameInfo}");
            return sb.ToString();
        }

        var copyBtn = new Button
        {
            Content = Loc.T("about_copy_summary"),
            Padding = new Thickness(8, 4, 8, 4),
            FontSize = 12,
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Foreground = secondaryFg,
        };
        copyBtn.Click += (_, _) =>
        {
            var dp = new DataPackage();
            dp.SetText(BuildDiagnosticSummary());
            Clipboard.SetContent(dp);
            ShowFeedback(Loc.T("about_copied"));
        };

        var exportBtn = new Button
        {
            Content = Loc.T("about_export_diag"),
            Padding = new Thickness(12, 4, 12, 4),
            FontSize = 12,
        };
        exportBtn.Click += (_, _) =>
        {
            try
            {
                var cfgDir = Path.GetDirectoryName(AppSettings.ResolveConfigFile()) ?? AppContext.BaseDirectory;
                Directory.CreateDirectory(cfgDir);
                var outPath = Path.Combine(cfgDir, $"diag_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
                var content = new StringBuilder(BuildDiagnosticSummary());
                var crashLog = Path.Combine(cfgDir, "last_crash.log");
                if (File.Exists(crashLog))
                {
                    content.AppendLine();
                    content.AppendLine("--- last_crash.log ---");
                    content.AppendLine(File.ReadAllText(crashLog));
                }
                File.WriteAllText(outPath, content.ToString(), new UTF8Encoding(false));
                ShowFeedback(Loc.F("about_exported", Path.GetFileName(outPath)));
            }
            catch (Exception ex)
            {
                ShowFeedback(Loc.F("about_export_fail", ex.Message));
            }
        };

        var diagActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { copyBtn, exportBtn },
        };

        var rows = new StackPanel
        {
            Spacing = 4,
            Margin = new Thickness(4, 0, 4, 0),
            Children =
            {
                MakeRow(Loc.T("about_author"), new TextBlock { Text = AppAuthor, FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = accentFg }),
                MakeRow(Loc.T("about_github"), githubLink),
                MakeRow(Loc.T("about_license"), licenseLink),
                MakeRow(Loc.T("about_diag"), diagActions),
            },
        };

        var contentGrid = new Grid { MinWidth = 376 };
        contentGrid.Children.Add(closeBtn);
        contentGrid.Children.Add(new StackPanel
        {
            Padding = new Thickness(8, 18, 8, 6),
            Children = { logoImg, nameText, verBtn, rows, feedbackText },
        });

        var dlg = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Content = contentGrid,
            RequestedTheme = ElementTheme.Dark,
        };
        dlg.Resources["ContentDialogPadding"] = new Thickness(20, 18, 20, 18);
        dlg.Resources["ContentDialogMinWidth"] = 420d;
        dlg.Resources["ContentDialogMaxWidth"] = 480d;
        dlg.CornerRadius = new CornerRadius(12);
        dlg.KeyDown += (_, e) =>
        {
            if (e.Key == global::Windows.System.VirtualKey.Escape)
            {
                e.Handled = true;
                dlg.Hide();
            }
        };
        dlgRef = dlg;

        await DialogHelper.ShowSafeAsync(dlg);
        if (openChangelogAfterClose)
            await ChangelogDialog.ShowAsync(xamlRoot);
    }
}
