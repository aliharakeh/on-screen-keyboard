using System.IO;
using System.Windows;
using static OnScreenKeyboard.NativeMethods;

namespace OnScreenKeyboard;

/// <summary>
/// Inserts whole strings into the focused app through the clipboard (Ctrl+V), then puts the user's
/// clipboard back. Pasting arrives in one piece, so autocomplete, auto-closing brackets or a busy app
/// cannot drop or reorder characters the way per-character Unicode keystrokes can.
/// </summary>
internal static class TextInserter
{
    // The target app reads the clipboard when it processes Ctrl+V, which happens some time after we send it.
    private static readonly TimeSpan RestoreDelay = TimeSpan.FromMilliseconds(600);

    private static IDataObject? _saved;
    private static uint _ourSequence;
    private static int _pending;

    /// <summary>Must be called on the UI thread. Returns false if Windows rejected the input.</summary>
    public static bool Paste(string text)
    {
        if (text.Length == 0) return true;
        try
        {
            // While an earlier paste is still waiting to restore, the clipboard holds our own text: keep the original snapshot.
            if (_pending == 0) _saved = Snapshot();
            Clipboard.SetDataObject(PrivateText(text), copy: true);
            _ourSequence = GetClipboardSequenceNumber();
        }
        catch
        {
            // The clipboard is locked by another app: fall back to typing.
            if (_pending == 0) _saved = null;
            return TypeText(text);
        }

        bool sent = SendPasteShortcut();
        RestoreLater();
        return sent;
    }

    private static async void RestoreLater()
    {
        _pending++;
        try { await Task.Delay(RestoreDelay); }
        finally { _pending--; }
        if (_pending > 0) return;
        var saved = _saved;
        _saved = null;
        // The user copied something new in the meantime: leave it alone.
        if (GetClipboardSequenceNumber() != _ourSequence) return;
        try
        {
            if (saved != null) Clipboard.SetDataObject(saved, copy: true);
            else Clipboard.Clear();
        }
        catch { /* Clipboard busy: nothing more we can do. */ }
    }

    /// <summary>Text that stays out of Windows clipboard history (Win+V), cloud sync and clipboard managers.</summary>
    private static DataObject PrivateText(string text)
    {
        var data = new DataObject();
        data.SetText(text, TextDataFormat.UnicodeText);
        data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[4]));
        data.SetData("CanIncludeInClipboardHistory", new MemoryStream(BitConverter.GetBytes(0)));
        data.SetData("CanUploadToCloudClipboard", new MemoryStream(BitConverter.GetBytes(0)));
        return data;
    }

    private static IDataObject? Snapshot()
    {
        var source = Clipboard.GetDataObject();
        if (source == null) return null;
        var copy = new DataObject();
        bool any = false;
        foreach (var format in source.GetFormats(autoConvert: false))
        {
            try
            {
                if (source.GetData(format, autoConvert: false) is { } value)
                {
                    copy.SetData(format, value, autoConvert: false);
                    any = true;
                }
            }
            catch { /* Some formats cannot be read back (e.g. private delayed rendering): skip them. */ }
        }
        return any ? copy : null;
    }
}
