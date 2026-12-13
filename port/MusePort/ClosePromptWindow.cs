using System.Windows;
using System.Windows.Controls;

namespace MusePort;

public enum CloseChoice { Cancel, Tray, Close }

/// <summary>Prompt shown when the user clicks the window close button.</summary>
public sealed class ClosePromptWindow : Window
{
    public CloseChoice Choice { get; private set; } = CloseChoice.Cancel;

    public ClosePromptWindow()
    {
        Title = "Close MusePort?";
        Width = 420;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;

        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock
        {
            Text = "You can keep MusePort running in the tray — Muse stays connected and your files stay reachable — or quit it completely.",
            TextWrapping = TextWrapping.Wrap,
        });

        var buttons = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0),
        };
        var cancel = new System.Windows.Controls.Button { Content = "Cancel", Width = 80, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        cancel.Click += (_, _) => DialogResult = false;
        var close = new System.Windows.Controls.Button { Content = "Close MusePort", Width = 120, Margin = new Thickness(0, 0, 8, 0) };
        close.Click += (_, _) => { Choice = CloseChoice.Close; DialogResult = true; };
        var tray = new System.Windows.Controls.Button { Content = "Minimize to tray", Width = 130, IsDefault = true };
        tray.Click += (_, _) => { Choice = CloseChoice.Tray; DialogResult = true; };
        buttons.Children.Add(cancel);
        buttons.Children.Add(close);
        buttons.Children.Add(tray);
        panel.Children.Add(buttons);
        Content = panel;
    }
}
