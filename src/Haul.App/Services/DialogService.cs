using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Haul.Services;

/// <summary>
/// Shows ContentDialogs safely: WinUI allows one open dialog per window and throws on a second.
/// </summary>
public static class DialogService
{
    private static bool _isOpen;

    public static bool IsOpen => _isOpen;

    public static async Task<ContentDialogResult> ShowAsync(ContentDialog dialog, FrameworkElement owner)
    {
        if (_isOpen || owner.XamlRoot is null)
        {
            return ContentDialogResult.None;
        }

        dialog.XamlRoot = owner.XamlRoot;
        dialog.RequestedTheme = owner.ActualTheme;
        dialog.Style ??= (Style)Application.Current.Resources["DefaultContentDialogStyle"];
        _isOpen = true;
        try
        {
            return await dialog.ShowAsync();
        }
        catch (COMException)
        {
            return ContentDialogResult.None;
        }
        finally
        {
            _isOpen = false;
        }
    }
}
