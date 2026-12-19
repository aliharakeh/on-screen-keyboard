using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using static OnScreenKeyboard.NativeMethods;

namespace OnScreenKeyboard;

/// <summary>
/// Temporary box that receives dictation for AI voice mode: it takes focus, presses the voice typing shortcut,
/// and whatever voice app the user configured types the request into it.
/// </summary>
public partial class AiVoiceWindow : Window
{
    private readonly Shortcut _voice;
    private bool _dictating;
    private bool _finishing;

    /// <summary>The user asked to send the request (Enter or the Send button).</summary>
    public event Action? SendRequested;
    /// <summary>The user cancelled (Esc, Cancel, or closed the window).</summary>
    public event Action? Cancelled;

    public AiVoiceWindow(Shortcut voice)
    {
        _voice = voice;
        InitializeComponent();
        ContentRendered += async (_, _) => await StartListeningAsync();
    }

    private nint Handle => new WindowInteropHelper(this).Handle;

    /// <summary>Focuses the text box, then presses the voice shortcut so the dictation lands here.</summary>
    private async Task StartListeningAsync()
    {
        if (_finishing) return;
        Activate();
        TranscriptBox.Focus();
        TranscriptBox.CaretIndex = TranscriptBox.Text.Length;
        for (int i = 0; i < 20 && GetForegroundWindow() != Handle; i++)
        {
            await Task.Delay(25);
            if (i == 8) { SetForegroundWindow(Handle); Activate(); }
        }
        if (_finishing) return;
        if (GetForegroundWindow() != Handle)
        {
            // Never press the shortcut into another app: it would dictate there instead.
            SetState("Click here, then 🎤 Listen again", listening: false);
            return;
        }
        // Let the focus settle so the voice app sees an editable field.
        await Task.Delay(120);
        if (_finishing) return;
        _voice.Press();
        _voice.Release();
        _dictating = true;
        SetState("Listening…", listening: true);
    }

    private void SetState(string text, bool listening)
    {
        Header.Text = "AI voice · " + text;
        Dot.Fill = listening ? System.Windows.Media.Brushes.IndianRed : System.Windows.Media.Brushes.Gray;
    }

    /// <summary>
    /// Stops dictation and waits for the last words to arrive: many voice apps type the transcript only after
    /// they stop. Returns the request text, or "" if nothing was dictated or typed.
    /// </summary>
    public async Task<string> FinishAsync()
    {
        _finishing = true;
        SendButton.IsEnabled = ListenButton.IsEnabled = false;
        SetState("Finishing…", listening: false);
        if (_dictating && GetForegroundWindow() == Handle)
        {
            _voice.Press();
            _voice.Release();
        }
        _dictating = false;

        // Done once the text has not changed for a moment; wait longer while it is still empty.
        var last = TranscriptBox.Text;
        var stable = DateTime.UtcNow;
        var started = DateTime.UtcNow;
        while (IsLoaded)
        {
            await Task.Delay(100);
            if (TranscriptBox.Text != last)
            {
                last = TranscriptBox.Text;
                stable = DateTime.UtcNow;
            }
            var quiet = DateTime.UtcNow - stable;
            var total = DateTime.UtcNow - started;
            if (last.Trim().Length > 0 ? quiet > TimeSpan.FromMilliseconds(700) : total > TimeSpan.FromSeconds(4)) break;
            if (total > TimeSpan.FromSeconds(10)) break;
        }
        var text = TranscriptBox.Text.Trim();
        if (text.Length == 0 && IsLoaded)
        {
            // Nothing heard: stay open so the user can try again or type.
            _finishing = false;
            SendButton.IsEnabled = ListenButton.IsEnabled = true;
            SetState("Nothing heard yet", listening: false);
            Hint.Text = "No text arrived. Use 🎤 Listen again, or type your request and press Enter.";
            TranscriptBox.Focus();
        }
        return text;
    }

    /// <summary>Stops dictation without sending, if this window still has focus.</summary>
    public void StopDictation()
    {
        _finishing = true;
        if (_dictating && GetForegroundWindow() == Handle)
        {
            _voice.Press();
            _voice.Release();
        }
        _dictating = false;
    }

    private async void Listen_Click(object sender, RoutedEventArgs e)
    {
        Hint.Text = "Speak your request. You can also edit it here. Enter or ✨ sends it, Shift+Enter adds a line, Esc cancels.";
        _dictating = false;
        await StartListeningAsync();
    }

    private void Send_Click(object sender, RoutedEventArgs e) => SendRequested?.Invoke();

    private void Cancel_Click(object sender, RoutedEventArgs e) => Cancel();

    private void Cancel()
    {
        if (_cancelled) return;
        _cancelled = true;
        Cancelled?.Invoke();
    }

    private bool _cancelled;

    private void TranscriptBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Cancel();
        }
        else if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            e.Handled = true;
            if (SendButton.IsEnabled) SendRequested?.Invoke();
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    /// <summary>Closed by the owner after sending; closed any other way (Alt+F4) counts as cancel.</summary>
    public bool ClosedByOwner { get; set; }

    public bool IsClosed { get; private set; }

    protected override void OnClosed(EventArgs e)
    {
        IsClosed = true;
        _finishing = true;
        if (!ClosedByOwner) Cancel();
        base.OnClosed(e);
    }
}
