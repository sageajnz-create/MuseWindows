using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace MusePort.Overlay;

/// <summary>
/// Woob's long-term memory: short user-authored notes (build, goals, habits)
/// persisted to %LOCALAPPDATA%\MusePort\companion-memory.json and injected
/// into every Ask prompt. Woob can also update this file himself via the
/// normal file grants if the user grants write access to the MusePort folder.
/// </summary>
public static class CompanionMemory
{
    public static string MemoryPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MusePort", "companion-memory.json");

    private const int MaxNotes = 30;
    private const int MaxNoteLength = 200;

    public static List<string> Load()
    {
        try
        {
            if (!File.Exists(MemoryPath)) return new List<string>();
            using var doc = JsonDocument.Parse(File.ReadAllText(MemoryPath));
            if (!doc.RootElement.TryGetProperty("notes", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return new List<string>();
            var notes = new List<string>();
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) continue;
                var note = Clean(item.GetString() ?? "");
                if (note.Length > 0) notes.Add(note);
                if (notes.Count >= MaxNotes) break;
            }
            return notes;
        }
        catch { return new List<string>(); }
    }

    public static void Save(IEnumerable<string> notes)
    {
        var cleaned = notes.Select(Clean).Where(n => n.Length > 0).Take(MaxNotes).ToList();
        Directory.CreateDirectory(Path.GetDirectoryName(MemoryPath)!);
        File.WriteAllText(MemoryPath, JsonSerializer.Serialize(new { notes = cleaned }, new JsonSerializerOptions { WriteIndented = true }));
    }

    public static string SummaryOf(IReadOnlyList<string> notes) =>
        notes.Count == 0 ? "" : string.Join("; ", notes);

    private static string Clean(string note)
    {
        var s = note.Trim().Replace("\r", " ").Replace("\n", " ");
        return s.Length > MaxNoteLength ? s[..MaxNoteLength] : s;
    }
}
