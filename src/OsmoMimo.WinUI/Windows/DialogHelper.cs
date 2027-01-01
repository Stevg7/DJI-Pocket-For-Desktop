using Microsoft.UI.Xaml.Controls;

namespace OsmoMimo.WinUI.Windows;

/// <summary>
/// Tracks the currently open ContentDialog per XamlRoot to enforce WinUI 3's single-open-dialog limit
/// and allow safe dismissal when exiting the window.
/// </summary>
public static class DialogHelper
{
    private static ContentDialog? _active;

    public static bool HasOpenDialog => _active != null;

    public static void CloseActive()
    {
        var dlg = _active;
        _active = null;
        if (dlg != null)
        {
            try { dlg.Hide(); } catch { }
        }
    }

    public static async Task<ContentDialogResult> ShowSafeAsync(ContentDialog dlg, bool replaceExisting = false)
    {
        if (_active != null)
        {
            if (!replaceExisting)
                return ContentDialogResult.None;
            CloseActive();
            // Yield once so WinUI finishes dismissing the previous dialog before opening the new one.
            await Task.Delay(30);
        }

        _active = dlg;
        try
        {
            return await dlg.ShowAsync();
        }
        catch (System.Runtime.InteropServices.COMException ex) when (ex.HResult == unchecked((int)0x80000019))
        {
            return ContentDialogResult.None;
        }
        finally
        {
            if (ReferenceEquals(_active, dlg))
                _active = null;
        }
    }
}
