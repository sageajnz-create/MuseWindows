using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace MusePort.Overlay;

/// <summary>Per-game companion context: notes keyed by foreground process,
/// injected into Ask prompts ("Known about this game: ...") so Woob's tips
/// and roasts adapt to what you're actually playing.</summary>
public sealed record GameProfile(string Key, string Name, List<string> Notes);

public static class GameProfiles
{
    public static string ProfilesPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MusePort", "companion-games.json");

    private const int MaxNotes = 30;
    private const int MaxNoteLength = 200;

    public static Dictionary<string, GameProfile> Load()
    {
        var result = new Dictionary<string, GameProfile>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(ProfilesPath)) return result;
            using var doc = JsonDocument.Parse(File.ReadAllText(ProfilesPath));
            if (!doc.RootElement.TryGetProperty("games", out var games) || games.ValueKind != JsonValueKind.Object)
                return result;
            foreach (var g in games.EnumerateObject())
            {
                var key = g.Name;
                var name = "";
                var notes = new List<string>();
                if (g.Value.ValueKind == JsonValueKind.Object)
                {
                    if (g.Value.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                        name = n.GetString() ?? "";
                    if (g.Value.TryGetProperty("notes", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in arr.EnumerateArray())
                        {
                            if (item.ValueKind != JsonValueKind.String) continue;
                            var note = Clean(item.GetString() ?? "");
                            if (note.Length > 0) notes.Add(note);
                            if (notes.Count >= MaxNotes) break;
                        }
                    }
                }
                result[key] = new GameProfile(key, name.Length > 0 ? name : key, notes);
            }
        }
        catch { /* fall through with whatever loaded */ }
        return result;
    }

    public static void SaveAll(IEnumerable<GameProfile> profiles)
    {
        try
        {
            var games = new Dictionary<string, object>();
            foreach (var p in profiles)
            {
                games[p.Key] = new
                {
                    name = p.Name,
                    notes = p.Notes.Select(Clean).Where(n => n.Length > 0).Take(MaxNotes).ToList(),
                };
            }
            Directory.CreateDirectory(Path.GetDirectoryName(ProfilesPath)!);
            File.WriteAllText(ProfilesPath,
                JsonSerializer.Serialize(new { games }, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { Log.Warn($"game profiles save failed: {ex.Message}"); }
    }

    /// <summary>Detect the foreground game/app. Returns (key, displayName) or null for
    /// MusePort itself/desktop. Packaged apps (ApplicationFrameHost) key off the title.</summary>
    public static (string Key, string Name)? Detect()
    {
        var fg = CaptureService.ForegroundInfo();
        var parts = fg.Split('|', 2);
        var process = parts.Length > 0 ? parts[0].Trim() : "";
        var title = parts.Length > 1 ? parts[1].Trim() : "";
        if (process.Equals("MusePort", StringComparison.OrdinalIgnoreCase)
            || title.Contains("Muse (Windows port)", StringComparison.OrdinalIgnoreCase)
            || title.Equals("Program Manager", StringComparison.OrdinalIgnoreCase)
            || title.Length == 0)
            return null;

        string rawKey;
        if (process.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
            rawKey = Slug(title);
        else
            rawKey = Slug(process);
        if (rawKey.Length == 0) return null;

        var name = title;
        // Trim trailing " - AppName" suffixes for a cleaner display name.
        var dash = name.LastIndexOf(" - ", StringComparison.Ordinal);
        if (dash > 8) name = name[..dash].Trim();
        if (name.Length > 60) name = name[..60].Trim();
        return (rawKey, name.Length > 0 ? name : process);
    }

    /// <summary>Get a profile from the store, creating a transient empty one if unknown
    /// (persisted later when the user saves the memory dialog).</summary>
    public static GameProfile GetOrCreate(Dictionary<string, GameProfile> store, string key, string name)
    {
        if (!store.TryGetValue(key, out var profile))
        {
            profile = new GameProfile(key, name, new List<string>());
            store[key] = profile;
        }
        return profile;
    }

    public static string ContextLine(GameProfile profile)
    {
        var hint = HintFor(profile.Key, profile.Name);
        var known = profile.Notes.Count > 0
            ? $" Known about this game: {string.Join("; ", profile.Notes)}."
            : "";
        return $"Context: I'm playing {profile.Name}. {hint} Tailor your tips and roasts to this game specifically.{known} ";
    }

    private static string HintFor(string key, string name)
    {
        var k = key.ToLowerInvariant();
        var n = name.ToLowerInvariant();
        if (k.Contains("pathofexile") || n.Contains("path of exile"))
            return "Watch for: deaths, low HP/flask panic, juicy loot, boss mechanics, scuffed gear decisions.";
        if (k.Contains("ghwor") || k.Contains("guitar") || k.Contains("clonehero") || n.Contains("guitar hero"))
            return "Watch for: broken streaks, star power waste, overstrumming, failed songs, reckless difficulty picks.";
        if (k.Contains("valorant") || k.Contains("cs2") || k.Contains("overwatch") || k.Contains("apex"))
            return "Watch for: dry-peeking corners, whiffed ults, eco-round sins, aim excuses.";
        if (k.Contains("minecraft"))
            return "Watch for: digging straight down, creeper proximity, getting lost, inventory hoarding.";
        return "Watch for: deaths, big moments, loot, mistakes and decisions worth roasting.";
    }

    private static string Slug(string s)
    {
        var chars = s.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray();
        var slug = new string(chars).Trim('-');
        while (slug.Contains("--")) slug = slug.Replace("--", "-");
        return slug.Length > 40 ? slug[..40].Trim('-') : slug;
    }

    private static string Clean(string note)
    {
        var s = note.Trim().Replace("\r", " ").Replace("\n", " ");
        return s.Length > MaxNoteLength ? s[..MaxNoteLength] : s;
    }
}
