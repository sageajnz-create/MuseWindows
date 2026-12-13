using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace MusePort;

public enum ApprovalDecision { Deny, AllowOnce, AllowAlways }

/// <summary>Native approval prompt for write operations in "ask" grant mode.
/// Auto-denies after 25 seconds (invoke timeouts are 30s).</summary>
public sealed class ApprovalWindow : Window
{
    public ApprovalDecision Decision { get; private set; } = ApprovalDecision.Deny;
    private readonly DispatcherTimer _timer;
    private readonly TextBlock _countdown;
    private int _secondsLeft = 25;

    public ApprovalWindow(string command, string path)
    {
        Title = "Muse is asking to modify a file";
        Width = 480;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;

        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock
        {
            Text = $"Muse wants to run {command} on:\n\n{path}\n\nAllow this once?",
            TextWrapping = TextWrapping.Wrap,
        });
        _countdown = new TextBlock { Margin = new Thickness(0, 10, 0, 0), Opacity = 0.7 };
        panel.Children.Add(_countdown);

        var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var deny = new System.Windows.Controls.Button { Content = "Deny", Width = 90, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        deny.Click += (_, _) => DialogResult = false;
        var always = new System.Windows.Controls.Button { Content = "Always allow writes here", Width = 170, Margin = new Thickness(0, 0, 8, 0) };
        always.Click += (_, _) => { Decision = ApprovalDecision.AllowAlways; DialogResult = true; };
        var allow = new System.Windows.Controls.Button { Content = "Allow once", Width = 110, IsDefault = true };
        allow.Click += (_, _) => { Decision = ApprovalDecision.AllowOnce; DialogResult = true; };
        buttons.Children.Add(deny);
        buttons.Children.Add(always);
        buttons.Children.Add(allow);
        panel.Children.Add(buttons);
        Content = panel;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) =>
        {
            _secondsLeft--;
            if (_secondsLeft <= 0) { DialogResult = false; return; }
            _countdown.Text = $"Auto-denies in {_secondsLeft}s";
        };
        _countdown.Text = $"Auto-denies in {_secondsLeft}s";
        _timer.Start();
        Closed += (_, _) => _timer.Stop();
    }
}
