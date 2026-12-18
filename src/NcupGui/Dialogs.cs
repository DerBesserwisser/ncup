using Avalonia.Controls;
using Avalonia.Layout;

namespace NcupGui;

/// <summary>Kleine Rückfrage- und Eingabedialoge.</summary>
static class Dialogs
{
    public static async Task<bool> ConfirmAsync(Window owner, string title, string text, string yes, string no)
    {
        var result = false;
        var dlg = Make(title);
        var yesBtn = new Button { Content = yes, Classes = { "accent" } };
        var noBtn = new Button { Content = no };
        yesBtn.Click += (_, _) => { result = true; dlg.Close(); };
        noBtn.Click += (_, _) => dlg.Close();
        dlg.Content = Layout(new TextBlock { Text = text, TextWrapping = Avalonia.Media.TextWrapping.Wrap }, noBtn, yesBtn);
        await dlg.ShowDialog(owner);
        return result;
    }

    public static async Task<string?> PromptAsync(Window owner, string title, string label)
    {
        string? result = null;
        var dlg = Make(title);
        var box = new TextBox();
        var ok = new Button { Content = "OK", Classes = { "accent" }, IsDefault = true };
        var cancel = new Button { Content = "Abbrechen", IsCancel = true };
        ok.Click += (_, _) => { result = box.Text; dlg.Close(); };
        cancel.Click += (_, _) => dlg.Close();
        var content = new StackPanel { Spacing = 8, Children = { new TextBlock { Text = label }, box } };
        dlg.Content = Layout(content, cancel, ok);
        dlg.Opened += (_, _) => box.Focus();
        await dlg.ShowDialog(owner);
        return result;
    }

    static Window Make(string title) => new()
    {
        Title = title,
        Width = 440,
        SizeToContent = SizeToContent.Height,
        CanResize = false,
        WindowStartupLocation = WindowStartupLocation.CenterOwner,
        ShowInTaskbar = false,
    };

    static Control Layout(Control body, params Button[] buttons) => new StackPanel
    {
        Margin = new Avalonia.Thickness(20),
        Spacing = 16,
        Children =
        {
            body,
            new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
                Children = { buttons[0], buttons[1] },
            },
        },
    };
}
