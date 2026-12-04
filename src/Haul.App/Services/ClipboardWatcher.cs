using Windows.ApplicationModel.DataTransfer;

namespace Haul.Services;

/// <summary>Passes copied text to the link grabber while clipboard monitoring is on.</summary>
public sealed class ClipboardWatcher
{
    private readonly Action<string> _onText;
    private string? _last;

    public ClipboardWatcher(Action<string> onText)
    {
        _onText = onText;
        Clipboard.ContentChanged += OnChanged;
    }

    /// <summary>Ignore the next copy of this text (e.g. "Copy link" from inside the app).</summary>
    public void Ignore(string text) => _last = text;

    private async void OnChanged(object? sender, object e)
    {
        if (!AppServices.Settings.Current.MonitorClipboard)
        {
            return;
        }

        try
        {
            var content = Clipboard.GetContent();
            if (!content.Contains(StandardDataFormats.Text))
            {
                return;
            }

            var text = await content.GetTextAsync();
            if (string.IsNullOrWhiteSpace(text) || text == _last)
            {
                return;
            }

            _last = text;
            _onText(text);
        }
        catch (Exception)
        {
            // The clipboard can be locked by another app; skip this change.
        }
    }
}
