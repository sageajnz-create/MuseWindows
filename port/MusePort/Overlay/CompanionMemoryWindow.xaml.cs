using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace MusePort.Overlay;

/// <summary>
/// Edits Woob's general memory + per-game notes and roast level.
/// Contexts are edited in-memory and persisted together on Save.
/// </summary>
public partial class CompanionMemoryWindow : Window
{
    private const string GeneralKey = "__general";
    private readonly Dictionary<string, List<string>> _contexts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _contextKeys = new();
    private readonly HashSet<string> _existingGameKeys = new(StringComparer.OrdinalIgnoreCase);
    private string _currentKey = GeneralKey;
    private bool _loading;

    public CompanionMemoryWindow()
    {
        InitializeComponent();

        _contexts[GeneralKey] = CompanionMemory.Load();
        _names[GeneralKey] = "General (all games)";
        _contextKeys.Add(GeneralKey);

        foreach (var profile in GameProfiles.Load().Values)
        {
            _contexts[profile.Key] = new List<string>(profile.Notes);
            _names[profile.Key] = profile.Name;
            _contextKeys.Add(profile.Key);
            _existingGameKeys.Add(profile.Key);
        }

        // Offer the currently-foreground game too (transient until it has notes/saved).
        var detected = GameProfiles.Detect();
        if (detected is { } d && !_contexts.ContainsKey(d.Key))
        {
            _contexts[d.Key] = new List<string>();
            _names[d.Key] = d.Name;
            _contextKeys.Add(d.Key);
        }

        _loading = true;
        foreach (var key in _contextKeys) ContextCombo.Items.Add(_names[key]);
        ContextCombo.SelectedIndex = 0;
        _loading = false;
        LoadCurrent();
        RoastCombo.SelectedIndex = Math.Clamp(Options.CompanionRoastLevel, 1, 3) - 1;
    }

    private void LoadCurrent()
    {
        NotesList.Items.Clear();
        if (_contexts.TryGetValue(_currentKey, out var notes))
            foreach (var n in notes) NotesList.Items.Add(n);
    }

    private void CommitCurrent()
    {
        _contexts[_currentKey] = NotesList.Items.OfType<object>().Select(o => o.ToString() ?? "").ToList();
    }

    private void Context_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_loading) return;
        var idx = ContextCombo.SelectedIndex;
        if (idx < 0 || idx >= _contextKeys.Count) return;
        CommitCurrent();
        _currentKey = _contextKeys[idx];
        LoadCurrent();
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        var note = NoteText.Text.Trim();
        if (note.Length == 0) return;
        if (NotesList.Items.Count >= 30)
        {
            System.Windows.MessageBox.Show(this, "Woob's memory holds 30 notes per context — remove one first.", "Woob memory", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            return;
        }
        NotesList.Items.Add(note);
        NotesList.SelectedItem = NotesList.Items[^1];
        NoteText.Clear();
        NoteText.Focus();
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (NotesList.SelectedItem is { } sel) NotesList.Items.Remove(sel);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        CommitCurrent();
        CompanionMemory.Save(_contexts.TryGetValue(GeneralKey, out var general) ? general : new List<string>());
        var profiles = _contexts
            .Where(kv => kv.Key != GeneralKey)
            .Where(kv => _existingGameKeys.Contains(kv.Key) || kv.Value.Count > 0)
            .Select(kv => new GameProfile(kv.Key, _names.TryGetValue(kv.Key, out var n) ? n : kv.Key, kv.Value))
            .ToList();
        GameProfiles.SaveAll(profiles);
        Options.SetCompanionRoastLevel(RoastCombo.SelectedIndex + 1);
        Log.Info($"Woob memory saved: general={(_contexts.TryGetValue(GeneralKey, out var g) ? g.Count : 0)} notes, games={profiles.Count}, roast level {Options.CompanionRoastLevel}");
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
