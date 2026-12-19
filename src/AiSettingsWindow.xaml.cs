using System.Windows;

namespace OnScreenKeyboard;

/// <summary>Chooses the opencode model and optional standing instructions for AI voice mode.</summary>
public partial class AiSettingsWindow : Window
{
    public string? Model { get; private set; }
    public string? Instructions { get; private set; }

    public AiSettingsWindow(string? model, string? instructions)
    {
        InitializeComponent();
        ModelBox.Text = model ?? "";
        InstructionsBox.Text = instructions ?? "";
        var exe = AiAgent.FindExecutable();
        Status.Text = exe != null ? $"opencode: {exe}" : "opencode was not found on PATH. Install it to use AI voice.";
        Loaded += async (_, _) =>
        {
            ModelBox.Focus();
            var models = await AiAgent.ListModelsAsync();
            var typed = ModelBox.Text;
            ModelBox.ItemsSource = models;
            ModelBox.Text = typed;
            if (models.Count > 0) ModelHint.Text = $"Leave empty to use opencode's default model. {models.Count} models available: open the list or type provider/model.";
        };
    }

    private static string? Clean(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        Model = Clean(ModelBox.Text);
        Instructions = Clean(InstructionsBox.Text);
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
