using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OsmoMimo.Core.Localization;
using OsmoMimo.Core.Models;
using Windows.ApplicationModel.DataTransfer;

namespace OsmoMimo.WinUI.Windows;

/// <summary>Fluent 2 dialog showing probed USB/UVC capabilities for any supported camera model.</summary>
public static class CapabilityDialog
{
    public static async Task ShowAsync(XamlRoot xamlRoot, ProbeResult? d)
    {
        string text = FormatReport(d);
        string titleModel = (d != null && d.Ok && !string.IsNullOrWhiteSpace(d.ModelName))
            ? d.ModelName
            : "DJI Osmo";

        var reportBlock = new TextBlock
        {
            Text = text,
            IsTextSelectionEnabled = true,
            TextWrapping = TextWrapping.NoWrap,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 12,
            LineHeight = 19,
            Foreground = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"],
        };

        var scroller = new ScrollViewer
        {
            Height = 380,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Auto,
            VerticalScrollMode = ScrollMode.Auto,
            Padding = new Thickness(12, 10, 12, 10),
            Content = reportBlock,
        };

        var boxBorder = new Border
        {
            Background = (Brush)Application.Current.Resources["ControlFillColorSecondaryBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            MinWidth = 620,
            Child = scroller,
        };

        var dlg = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = Loc.F("cap_title", titleModel),
            Content = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new TextBlock
                    {
                        Text = Loc.T("cap_subtitle"),
                        FontSize = 12,
                        Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                        TextWrapping = TextWrapping.Wrap,
                    },
                    boxBorder,
                },
            },
            PrimaryButtonText = Loc.T("btn_close"),
            SecondaryButtonText = Loc.T("cap_copy_btn"),
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = ElementTheme.Dark,
        };
        dlg.Resources["ContentDialogMaxWidth"] = 780d;
        dlg.SecondaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            var dp = new DataPackage();
            dp.SetText(text);
            Clipboard.SetContent(dp);
        };

        await DialogHelper.ShowSafeAsync(dlg);
    }

    private static string FormatReport(ProbeResult? d)
    {
        if (d == null || !d.Ok)
            return Loc.F("cap_unconnected", d?.Error ?? Loc.T("cap_unknown_err"));

        string verLabel = d.Verification switch
        {
            ProfileVerification.HardwareVerified => Loc.T("cap_ver_verified"),
            ProfileVerification.HeuristicPendingHardware => Loc.T("cap_ver_heuristic"),
            ProfileVerification.CaptureCardRequired => Loc.T("cap_ver_capture"),
            _ => Loc.T("cap_ver_generic"),
        };

        var sb = new StringBuilder();
        sb.AppendLine(Loc.F("cap_model_line", d.ModelName, verLabel));
        sb.AppendLine(Loc.F("cap_dev_name", d.Name));
        sb.AppendLine(Loc.F("cap_dev_path", d.Path));
        sb.AppendLine();
        sb.AppendLine(Loc.T("cap_sec1"));
        foreach (var k in new[] { "pan", "tilt", "roll", "zoom" })
        {
            if (d.Axes.TryGetValue(k, out var a) && a.Supported)
                sb.AppendLine(Loc.F("cap_supported", k.ToUpperInvariant(), a.Min, a.Max, a.Step, a.Default, a.Current));
            else
                sb.AppendLine(Loc.F("cap_unsupported", k.ToUpperInvariant()));
        }

        sb.AppendLine();
        sb.AppendLine(Loc.T("cap_sec2"));
        var supExtra = d.ExtraCameraControl.Where(kv => kv.Value).Select(kv => kv.Key).ToList();
        sb.AppendLine(Loc.T("cap_support_prefix") + (supExtra.Count > 0 ? string.Join(", ", supExtra) : Loc.T("cap_sec2_none")));

        sb.AppendLine();
        sb.AppendLine(Loc.T("cap_sec3"));
        if (d.VideoProcAmpAvailable)
        {
            var supAmp = d.VideoProcAmp.Where(kv => kv.Value).Select(kv => kv.Key).ToList();
            sb.AppendLine(Loc.T("cap_support_prefix") + (supAmp.Count > 0 ? string.Join(", ", supAmp) : Loc.T("cap_none").Trim()));
        }
        else
        {
            sb.AppendLine(Loc.T("cap_sec3_none"));
        }

        sb.AppendLine();
        sb.AppendLine(Loc.T("cap_sec4"));
        if (d.ExtensionUnits.Count > 0)
        {
            foreach (var g in d.ExtensionUnits)
            {
                string note = g.Equals("41769ea2-04de-e347-8b2b-f4341aff003b", StringComparison.OrdinalIgnoreCase)
                    ? Loc.T("cap_sec4_h264") : "";
                sb.AppendLine($"  • {g}{note}");
            }
        }
        else sb.AppendLine(Loc.T("cap_none"));

        sb.AppendLine();
        sb.AppendLine(Loc.T("cap_sec5"));
        foreach (var f in d.Formats)
        {
            string orient = f.Vertical ? Loc.T("orient_port_full") : Loc.T("orient_land_full");
            sb.AppendLine($"  • {f.Codec,-4}  {f.Width}x{f.Height,-4} ({orient})  FPS {(int)f.MinFps}-{(int)f.MaxFps} ({(int)f.DefaultFps})");
        }
        return sb.ToString();
    }
}
