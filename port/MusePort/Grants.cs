using System.IO;
using System.Text.Json;

namespace MusePort;

/// <summary>Access modes for a path: deny / read / write / ask (prompt for writes).</summary>
public enum AccessMode { Deny, Read, Write, Ask }

public sealed class FolderGrant
{
    public string Path { get; set; } = "";
    public string Mode { get; set; } = "read"; // read|write|ask
}

/// <summary>
/// Local file-access ledger (v2): a profile-wide mode plus per-folder grants,
/// with blocked folders always winning. Migrates v1 (booleans + string lists) on load.
/// </summary>
public sealed class Grants
{
    /// <summary>off|read|write|ask — applies under the user profile folder.</summary>
    public string ProfileMode { get; set; } = "off";
    public List<FolderGrant> AllowedFolders { get; set; } = new();
    public List<string> BlockedFolders { get; set; } = new();

    // Legacy v1 fields (migration only; ignored on save).
    public bool? FullProfileAccess { get; set; }
    public bool? PhotosAccess { get; set; }
}

public static class GrantsStore
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MusePort", "grants.json");
    private static readonly string AuditPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MusePort", "file-access.log");

    public static Grants Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new Grants();
            using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
            var root = doc.RootElement;
            var g = new Grants();
            if (root.ValueKind != JsonValueKind.Object) return g;

            string? GetStr(JsonElement e, string name)
            {
                foreach (var p in e.EnumerateObject())
                    if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                        return p.Value.GetString();
                return null;
            }
            bool GetBool(JsonElement e, string name) =>
                e.EnumerateObject().Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.True);

            // v2 profile mode, or migrate v1 FullProfileAccess.
            if (GetStr(root, "ProfileMode") is { } pm) g.ProfileMode = pm;
            else if (GetBool(root, "FullProfileAccess")) g.ProfileMode = "read";

            // Allowed folders: v2 objects {Path,Mode} or v1 plain strings.
            if (root.EnumerateObject().FirstOrDefault(p => p.Name.Equals("AllowedFolders", StringComparison.OrdinalIgnoreCase)).Value.ValueKind == JsonValueKind.Array)
            {
                var arr = root.EnumerateObject().First(p => p.Name.Equals("AllowedFolders", StringComparison.OrdinalIgnoreCase)).Value;
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s)
                        g.AllowedFolders.Add(new FolderGrant { Path = s, Mode = "read" });
                    else if (item.ValueKind == JsonValueKind.Object)
                    {
                        var path = GetStr(item, "Path");
                        if (path is { Length: > 0 })
                            g.AllowedFolders.Add(new FolderGrant { Path = path, Mode = GetStr(item, "Mode") ?? "read" });
                    }
                }
            }

            // v1 PhotosAccess -> Pictures read grant.
            if (GetBool(root, "PhotosAccess"))
            {
                var pics = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
                if (!g.AllowedFolders.Any(f => f.Path.Equals(pics, StringComparison.OrdinalIgnoreCase)))
                    g.AllowedFolders.Add(new FolderGrant { Path = pics, Mode = "read" });
            }

            if (root.EnumerateObject().FirstOrDefault(p => p.Name.Equals("BlockedFolders", StringComparison.OrdinalIgnoreCase)).Value.ValueKind == JsonValueKind.Array)
            {
                var arr = root.EnumerateObject().First(p => p.Name.Equals("BlockedFolders", StringComparison.OrdinalIgnoreCase)).Value;
                foreach (var item in arr.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s)
                        g.BlockedFolders.Add(s);
            }
            return g;
        }
        catch (Exception ex)
        {
            Log.Warn($"grants load failed: {ex.Message}");
            return new Grants();
        }
    }

    public static void Save(Grants g)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var clean = new Grants
            {
                ProfileMode = g.ProfileMode,
                AllowedFolders = g.AllowedFolders,
                BlockedFolders = g.BlockedFolders,
            };
            File.WriteAllText(FilePath, JsonSerializer.Serialize(clean, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { Log.Warn($"grants save failed: {ex.Message}"); }
    }

    public static void Audit(string command, string path, string decision)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AuditPath)!);
            File.AppendAllText(AuditPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {command} {path} -> {decision}{Environment.NewLine}");
        }
        catch { /* ignore */ }
    }

    public static List<string> RecentAudit(int count)
    {
        try
        {
            if (!File.Exists(AuditPath)) return new List<string>();
            return File.ReadLines(AuditPath).TakeLast(count).Reverse().ToList();
        }
        catch { return new List<string>(); }
    }

    /// <summary>Builds the window.endoHatch.setFileSystemAccessSettings snapshot JSON.</summary>
    public static string SnapshotJson(Grants g)
    {
        var granted = g.ProfileMode != "off";
        var snapshot = new
        {
            fullDiskAccess = new
            {
                available = true,
                authorization = granted ? "granted" : "denied",
                usable = granted,
                requiresRestart = false,
                pending = false,
            },
            blockedFolders = g.BlockedFolders.Select(p => new
            {
                name = FolderName(p),
                displayPath = p,
                path = p,
                iconDataUrl = "",
            }).ToList(),
            blockedFoldersLoading = false,
            fullDiskAccessSettingsHint = "MusePort (Windows): profile access covers your user folder, except blocked folders.",
        };
        return JsonSerializer.Serialize(snapshot);
    }

    public static string FolderName(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? trimmed : name;
    }

    private static string Canon(string path)
    {
        // Resolve symlinks/junctions so a link inside an allowed folder
        // cannot smuggle access to a blocked/outside target.
        try
        {
            FileSystemInfo? link = Directory.Exists(path) ? new DirectoryInfo(path).ResolveLinkTarget(true)
                : File.Exists(path) ? new FileInfo(path).ResolveLinkTarget(true) : null;
            if (link is not null) path = link.FullName;
        }
        catch { /* unresolvable link: fall through with the literal path */ }
        return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    /// <summary>Persist an "always allow writes here" grant for a folder (approval Always button).</summary>
    public static void PersistAlwaysAllow(string folderPath)
    {
        try
        {
            var g = Load();
            var existing = g.AllowedFolders.FirstOrDefault(f => f.Path.Equals(folderPath, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
                g.AllowedFolders.Add(new FolderGrant { Path = folderPath, Mode = "write" });
            else
                existing.Mode = "write";
            Save(g);
        }
        catch (Exception ex) { Log.Warn($"persist always-allow failed: {ex.Message}"); }
    }

    private static bool IsUnder(string path, string root)
    {
        try
        {
            var p = Canon(path);
            var r = Canon(root);
            return p.Equals(r, StringComparison.OrdinalIgnoreCase)
                || p.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public static bool IsBlocked(Grants g, string path) =>
        g.BlockedFolders.Any(b => IsUnder(path, b));

    public static AccessMode ParseMode(string? mode) => mode?.ToLowerInvariant() switch
    {
        "write" => AccessMode.Write,
        "ask" => AccessMode.Ask,
        "read" => AccessMode.Read,
        _ => AccessMode.Deny,
    };

    /// <summary>Effective access mode for a path. Blocked always denies; otherwise the
    /// most permissive matching grant wins (folder grants and profile mode only ever
    /// add access — use Blocked folders to carve out exceptions).</summary>
    public static AccessMode EffectiveMode(Grants g, string path)
    {
        if (IsBlocked(g, path)) return AccessMode.Deny;

        var best = AccessMode.Deny;
        void Consider(AccessMode m)
        {
            if (Rank(m) > Rank(best)) best = m;
        }
        foreach (var f in g.AllowedFolders)
            if (IsUnder(path, f.Path)) Consider(ParseMode(f.Mode));

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (IsUnder(path, profile)) Consider(ParseMode(g.ProfileMode));
        return best;

        static int Rank(AccessMode m) => m switch
        {
            AccessMode.Write => 3,
            AccessMode.Ask => 2,
            AccessMode.Read => 1,
            _ => 0,
        };
    }

    public static bool CanRead(Grants g, string path) => EffectiveMode(g, path) != AccessMode.Deny;

    // Back-compat boolean check used by older callers.
    public static bool IsAllowed(Grants g, string path) => CanRead(g, path);
}
