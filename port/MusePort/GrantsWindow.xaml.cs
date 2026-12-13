using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace MusePort;

public partial class GrantsWindow : Window
{
    public Grants Edited { get; }
    private readonly ObservableCollection<FolderGrant> _allowed = new();

    public GrantsWindow(Grants current)
    {
        InitializeComponent();
        Edited = new Grants
        {
            ProfileMode = current.ProfileMode,
            AllowedFolders = new List<FolderGrant>(current.AllowedFolders.Select(f => new FolderGrant { Path = f.Path, Mode = f.Mode })),
            BlockedFolders = new List<string>(current.BlockedFolders),
        };
        foreach (var f in Edited.AllowedFolders) _allowed.Add(f);
        if (AllowedGrid.Columns.Count > 1 && AllowedGrid.Columns[1] is DataGridComboBoxColumn modeColumn)
            modeColumn.ItemsSource = new[] { "read", "write", "ask" };
        AllowedGrid.ItemsSource = _allowed;

        var mode = Edited.ProfileMode;
        foreach (ComboBoxItem item in ProfileModeBox.Items)
        {
            if ((item.Tag as string) == mode) { ProfileModeBox.SelectedItem = item; break; }
        }
        if (ProfileModeBox.SelectedItem is null) ProfileModeBox.SelectedIndex = 0;

        RefreshBlocked();
        AuditList.ItemsSource = GrantsStore.RecentAudit(15);
    }

    private static readonly string[] ModeChoicesStatic = { "read", "write", "ask" };

    private void OnProfileModeChanged(object sender, SelectionChangedEventArgs e)
    {
        // Edited.ProfileMode read back on OK from the combo box.
    }

    private string SelectedProfileMode =>
        (ProfileModeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "off";

    private void RefreshBlocked()
    {
        BlockedList.ItemsSource = null;
        BlockedList.ItemsSource = Edited.BlockedFolders;
    }

    private string? PickFolder(string description)
    {
        var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = description,
            ShowNewFolderButton = true,
        };
        var result = dlg.ShowDialog(new WpfOwner(this));
        return result == System.Windows.Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath)
            ? dlg.SelectedPath
            : null;
    }

    private void OnAddAllowed(object sender, RoutedEventArgs e)
    {
        if (PickFolder("Choose a folder to allow Muse access") is { } p
            && !_allowed.Any(f => f.Path.Equals(p, StringComparison.OrdinalIgnoreCase)))
        {
            _allowed.Add(new FolderGrant { Path = p, Mode = "read" });
        }
    }

    private void OnRemoveAllowed(object sender, RoutedEventArgs e)
    {
        if (AllowedGrid.SelectedItem is FolderGrant f) _allowed.Remove(f);
    }

    private void OnAddBlocked(object sender, RoutedEventArgs e)
    {
        if (PickFolder("Choose a folder to block from Muse access") is { } p
            && !Edited.BlockedFolders.Contains(p, StringComparer.OrdinalIgnoreCase))
        {
            Edited.BlockedFolders.Add(p);
            RefreshBlocked();
        }
    }

    private void OnRemoveBlocked(object sender, RoutedEventArgs e)
    {
        if (BlockedList.SelectedItem is string p)
        {
            Edited.BlockedFolders.Remove(p);
            RefreshBlocked();
        }
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        Edited.ProfileMode = SelectedProfileMode;
        Edited.AllowedFolders = _allowed.ToList();
        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    private sealed class WpfOwner : System.Windows.Forms.IWin32Window
    {
        private readonly Window _window;
        public WpfOwner(Window window) => _window = window;
        public IntPtr Handle => new WindowInteropHelper(_window).Handle;
    }
}
