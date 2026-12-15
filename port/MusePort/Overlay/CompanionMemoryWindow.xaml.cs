using System;
using System.Linq;
using System.Windows;

namespace MusePort.Overlay;

/// <summary>Edits Woob's memory notes + roast level (persisted via CompanionMemory/Options).</summary>
public partial class CompanionMemoryWindow : Window
{
    public CompanionMemoryWindow()
    {
        InitializeComponent();
        foreach (var note in CompanionMemory.Load()) NotesList.Items.Add(note);
        RoastCombo.SelectedIndex = Math.Clamp(Options.CompanionRoastLevel, 1, 3) - 1;
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        var note = NoteText.Text.Trim();
        if (note.Length == 0) return;
        if (NotesList.Items.Count >= 30)
        {
            System.Windows.MessageBox.Show(this, "Woob's memory holds 30 notes max — remove one first.", "Woob memory", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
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
        var notes = NotesList.Items.OfType<object>().Select(o => o.ToString() ?? "").ToList();
        CompanionMemory.Save(notes);
        Options.SetCompanionRoastLevel(RoastCombo.SelectedIndex + 1);
        Log.Info($"Woob memory saved: {notes.Count} notes, roast level {Options.CompanionRoastLevel}");
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
