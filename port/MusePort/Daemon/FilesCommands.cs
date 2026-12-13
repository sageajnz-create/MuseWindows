using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace MusePort.Daemon;

/// <summary>
/// files.* daemon command handlers (Windows equivalents of the macOS local
/// connector commands). Every path is checked against the grant ledger:
/// blocked/credential paths always deny; reads need any non-deny mode;
/// writes need write mode or an approved "ask" prompt.
/// </summary>
public static class FilesCommands
{
    private static readonly string[] CredentialFolderNames = { ".ssh", ".gnupg", ".aws", "credentials" };

    public sealed record InvokeRequest(string Path, string Verb, byte[] Body);

    public static async Task<(int Status, byte[] Body)> HandleAsync(
        InvokeRequest req, Grants grants, Func<string, string, Task<ApprovalDecision>>? approveWrite = null)
    {
        string command = CommandName(req);
        JsonElement root = default;
        bool haveRoot = false;
        try
        {
            if (req.Body.Length > 0)
            {
                using var doc = JsonDocument.Parse(req.Body);
                root = doc.RootElement.Clone();
                haveRoot = root.ValueKind == JsonValueKind.Object;
            }
        }
        catch { /* body may not be JSON; logged below */ }

        var keys = haveRoot ? string.Join(",", root.EnumerateObject().Select(p => p.Name)) : "(non-json)";
        Log.Net($"daemon invoke: path={req.Path} verb={req.Verb} command={command} bodyKeys=[{keys}] bodyLen={req.Body.Length}");

        JsonElement Params()
        {
            if (!haveRoot) return default;
            foreach (var key in new[] { "params", "arguments", "args", "input", "parameters" })
                if (root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Object) return v;
            return root;
        }

        var isWriteCommand = command is "files.write" or "files.edit" or "files.mkdir" or "files.rename"
            or "files.copy" or "files.trash" or "files.delete" or "system.run";
        try
        {
            var p = Params();
            object result = command switch
            {
                "files.list" => List(p, grants),
                "files.search" => Search(p, grants),
                "files.read" => Read(p, grants),
                "files.grep" => Grep(p, grants),
                "system.run" => await SystemRun(p, grants, approveWrite),
                "system.which" => Which(p),
                "files.write" => await Write(p, grants, approveWrite),
                "files.edit" => await Edit(p, grants, approveWrite),
                "files.mkdir" => await Mkdir(p, grants, approveWrite),
                "files.rename" => await Rename(p, grants, approveWrite),
                "files.copy" => await Copy(p, grants, approveWrite),
                "files.trash" => await Trash(p, grants, approveWrite, permanent: false),
                "files.delete" => await Trash(p, grants, approveWrite, permanent: true),
                "files.upload" => Error("unsupported_command", "files.upload is not supported by the Windows port yet; use files.read instead."),
                _ => Error("unsupported_command", $"Unknown daemon command '{command}'."),
            };
            if (!isWriteCommand)
            {
                var denied = result is Dictionary<string, object?> d && d.ContainsKey("error_code");
                GrantsStore.Audit(command, PrimaryPath(p) ?? "(?)", denied ? "denied" : "allowed(read)");
            }
            return (200, JsonBytes(result));
        }
        catch (Exception ex)
        {
            Log.Warn($"daemon command {command} failed: {ex.Message}");
            GrantsStore.Audit(command, "(?)", $"error:{ex.Message}");
            return (200, JsonBytes(Error("internal_error", ex.Message)));
        }
    }

    private static string? PrimaryPath(JsonElement p)
    {
        if (GetStr(p, "path") is { } direct) return direct;
        if (GetStr(p, "paths") is { } raw)
        {
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
                    return doc.RootElement[0].GetString();
            }
            catch { }
            return raw;
        }
        return null;
    }

    private static string CommandName(InvokeRequest req)
    {
        try
        {
            if (req.Body.Length > 0)
            {
                using var doc = JsonDocument.Parse(req.Body);
                var root = doc.RootElement;
                foreach (var key in new[] { "command", "method", "name", "tool" })
                    if (root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s)
                        return s;
            }
        }
        catch { }
        var path = req.Path.Trim('/');
        var last = path.Split('/').LastOrDefault() ?? "";
        return last.Contains('.') ? last : path.Replace('/', '.');
    }

    // ---------- helpers ----------

    private static byte[] JsonBytes(object value) =>
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value));

    private static Dictionary<string, object?> Error(string code, string message) =>
        new() { ["error_code"] = code, ["message"] = message };

    private static string Expand(string path)
    {
        if (path.StartsWith("~/") || path.StartsWith("~\\") || path == "~")
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[1..].TrimStart('\\', '/'));
        return Path.GetFullPath(path);
    }

    private static string? GetStr(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int GetInt(JsonElement p, string name, int def) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : def;

    private static bool GetBool(JsonElement p, string name, bool def) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
            ? v.GetBoolean() : def;

    private static bool IsCredentialPath(string path) =>
        path.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)
            .Any(seg => CredentialFolderNames.Contains(seg.ToLowerInvariant()));

    public static bool CanReadPath(Grants g, string path) =>
        !GrantsStore.IsBlocked(g, path) && !IsCredentialPath(path) && GrantsStore.CanRead(g, path);

    /// <summary>Returns null when the write may proceed, or an error result object.</summary>
    private static async Task<Dictionary<string, object?>?> CheckWriteAsync(
        string command, string path, Grants g, Func<string, string, Task<ApprovalDecision>>? approveWrite,
        string? displayPath = null)
    {
        if (GrantsStore.IsBlocked(g, path) || IsCredentialPath(path))
        {
            GrantsStore.Audit(command, path, "denied(blocked/credential)");
            return Error("permission_denied", $"Access to {path} is blocked.");
        }
        var mode = GrantsStore.EffectiveMode(g, path);
        switch (mode)
        {
            case AccessMode.Write:
                GrantsStore.Audit(command, path, "allowed(write mode)");
                return null;
            case AccessMode.Ask:
                if (approveWrite is not null)
                {
                    var decision = await approveWrite(command, displayPath ?? path);
                    if (decision == ApprovalDecision.AllowOnce)
                    {
                        GrantsStore.Audit(command, path, "allowed(ask approved once)");
                        return null;
                    }
                    if (decision == ApprovalDecision.AllowAlways)
                    {
                        GrantsStore.PersistAlwaysAllow(Path.GetDirectoryName(path) ?? path);
                        GrantsStore.Audit(command, path, "allowed(ask always-allow folder)");
                        return null;
                    }
                }
                GrantsStore.Audit(command, path, "denied(ask not approved)");
                return Error("user_denied", "The user declined this write (approval prompt).");
            default:
                GrantsStore.Audit(command, path, $"denied(mode={mode})");
                return Error("permission_denied",
                    $"Write access to {path} is not granted (mode={mode.ToString().ToLowerInvariant()}). " +
                    "Enable read+write or ask-before-writes in MusePort tray → Manage local file access…");
        }
    }

    private static object Entry(string path)
    {
        var fi = new FileInfo(path);
        var di = new DirectoryInfo(path);
        var isDir = di.Exists && !fi.Exists || (Directory.Exists(path) && !File.Exists(path));
        var name = isDir ? di.Name : fi.Name;
        FileSystemInfo info = isDir ? di : fi;
        var modified = info.Exists ? info.LastWriteTimeUtc.ToString("o") : null;
        return new Dictionary<string, object?>
        {
            ["name"] = name,
            ["path"] = path,
            ["kind"] = isDir ? "folder" : "file",
            ["size"] = isDir ? 0 : (fi.Exists ? fi.Length : 0),
            ["modifiedAt"] = modified,
            ["modified_at"] = modified,
        };
    }

    private static bool GlobMatch(string name, string pattern)
    {
        var regex = "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
        return System.Text.RegularExpressions.Regex.IsMatch(name, regex, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    private static bool SkipEntry(string path, Grants g)
    {
        if (GrantsStore.IsBlocked(g, path)) return true;
        if (IsCredentialPath(path)) return true;
        var name = Path.GetFileName(path.TrimEnd('\\'));
        if (name.StartsWith('.') && name.Length > 1) return true; // hidden
        try { if ((File.GetAttributes(path) & FileAttributes.Hidden) != 0) return true; } catch { return true; }
        return false;
    }

    private static List<object> SortEntries(List<object> entries, string sort)
    {
        object SizeOf(object e) => e is Dictionary<string, object?> d && d.TryGetValue("size", out var s) ? s : 0;
        object ModOf(object e) => e is Dictionary<string, object?> d && d.TryGetValue("modifiedAt", out var s) ? s : null;
        string NameOf(object e) => e is Dictionary<string, object?> d && d.TryGetValue("name", out var s) ? s?.ToString() ?? "" : "";
        return sort switch
        {
            "size_asc" => entries.OrderBy(SizeOf).ToList(),
            "modified_desc" => entries.OrderByDescending(ModOf).ToList(),
            "modified_asc" => entries.OrderBy(ModOf).ToList(),
            "name" => entries.OrderBy(NameOf, StringComparer.OrdinalIgnoreCase).ToList(),
            _ => entries.OrderByDescending(SizeOf).ToList(), // size_desc default
        };
    }

    // ---------- read commands ----------

    private static object List(JsonElement p, Grants g)
    {
        var rawPath = GetStr(p, "path") ?? throw new InvalidOperationException("path is required");
        var path = Expand(rawPath);
        if (!Directory.Exists(path)) throw new InvalidOperationException($"folder does not exist: {path}");
        if (!CanReadPath(g, path)) return Error("permission_denied", $"Access to {path} is not granted (see MusePort tray → Manage local file access…).");
        var sort = GetStr(p, "sort") ?? "size_desc";
        var limit = Math.Clamp(GetInt(p, "limit", 20), 1, 200);
        var offset = Math.Clamp(GetInt(p, "offset", 0), 0, 999);

        var entries = new List<object>();
        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
        {
            if (SkipEntry(entry, g)) continue;
            entries.Add(Entry(entry));
        }
        entries = SortEntries(entries, sort);
        var total = entries.Count;
        var page = entries.Skip(offset).Take(limit).ToList();
        return new Dictionary<string, object?>
        {
            ["entries"] = page,
            ["total_count"] = total,
            ["partial"] = false,
            ["next_offset"] = offset + page.Count < total ? offset + page.Count : null,
        };
    }

    private static object Search(JsonElement p, Grants g)
    {
        var rawPath = GetStr(p, "path") ?? throw new InvalidOperationException("path is required");
        var path = Expand(rawPath);
        if (!Directory.Exists(path)) throw new InvalidOperationException($"folder does not exist: {path}");
        if (!CanReadPath(g, path)) return Error("permission_denied", $"Access to {path} is not granted.");
        var query = GetStr(p, "query") ?? "";
        var recursive = GetBool(p, "recursive", true);
        var kind = GetStr(p, "kind") ?? "any";
        var ext = GetStr(p, "extension")?.TrimStart('.').ToLowerInvariant();
        var sort = GetStr(p, "sort") ?? "modified_desc";
        var limit = Math.Clamp(GetInt(p, "limit", 50), 1, 200);
        var offset = Math.Clamp(GetInt(p, "offset", 0), 0, 999);
        long? minSize = p.TryGetProperty("min_size", out var mn) && mn.ValueKind == JsonValueKind.Number ? mn.GetInt64() : null;
        long? maxSize = p.TryGetProperty("max_size", out var mx) && mx.ValueKind == JsonValueKind.Number ? mx.GetInt64() : null;

        var matches = new List<object>();
        var scanned = 0;
        void Scan(string dir)
        {
            if (scanned > 100_000 || matches.Count > 1000) return;
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(dir); } catch { return; }
            foreach (var entry in entries)
            {
                scanned++;
                if (SkipEntry(entry, g)) continue;
                var isDir = Directory.Exists(entry);
                var name = Path.GetFileName(entry);
                var nameMatch = query.Length == 0 || name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || (query.Contains('*') && GlobMatch(name, query));
                var kindMatch = kind switch { "file" => !isDir, "folder" => isDir, _ => true };
                var extMatch = ext is null || (!isDir && Path.GetExtension(name).TrimStart('.').Equals(ext, StringComparison.OrdinalIgnoreCase));
                var size = isDir ? 0 : new FileInfo(entry).Length;
                var sizeMatch = (minSize is null || size >= minSize) && (maxSize is null || size <= maxSize);
                var mtime = isDir ? new DirectoryInfo(entry).LastWriteTimeUtc : new FileInfo(entry).LastWriteTimeUtc;
                bool DateMatch(string key, bool after)
                {
                    if (GetStr(p, key) is not { } raw || !DateTimeOffset.TryParse(raw, out var bound)) return true;
                    return after ? mtime > bound.UtcDateTime : mtime < bound.UtcDateTime;
                }
                var dateMatch = DateMatch("modified_after", true) && DateMatch("modified_before", false)
                    && DateMatch("created_after", true) && DateMatch("created_before", false);
                if (nameMatch && kindMatch && extMatch && sizeMatch && dateMatch) matches.Add(Entry(entry));
                if (recursive && isDir) Scan(entry);
                if (scanned > 100_000 || matches.Count > 1000) return;
            }
        }
        Scan(path);
        matches = SortEntries(matches, sort);
        var total = matches.Count;
        var page = matches.Skip(offset).Take(limit).ToList();
        return new Dictionary<string, object?>
        {
            ["entries"] = page,
            ["total_count"] = total,
            ["partial"] = scanned > 100_000,
            ["next_offset"] = offset + page.Count < total ? offset + page.Count : null,
        };
    }

    private static object Read(JsonElement p, Grants g)
    {
        var rawPath = GetStr(p, "path") ?? throw new InvalidOperationException("path is required");
        var path = Expand(rawPath);
        if (!File.Exists(path)) throw new InvalidOperationException($"file does not exist: {path}");
        if (!CanReadPath(g, path)) return Error("permission_denied", $"Access to {path} is not granted.");
        var startLine = Math.Max(1, GetInt(p, "offset", 1));
        var maxLines = Math.Clamp(GetInt(p, "limit", 2000), 1, 2000);

        var bytes = File.ReadAllBytes(path);
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var imageMime = ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            _ => null,
        };
        if (imageMime is not null && bytes.Length <= 3 * 1024 * 1024)
        {
            return new Dictionary<string, object?>
            {
                ["path"] = path,
                ["image"] = new Dictionary<string, object?>
                {
                    ["media_type"] = imageMime,
                    ["data_base64"] = Convert.ToBase64String(bytes),
                },
            };
        }
        if (bytes.Contains((byte)0))
            return Error("binary_file", "Binary files are not returned as text by files.read in the Windows port yet (images up to 3 MB are returned as image data).");
        var text = Encoding.UTF8.GetString(bytes);
        var lines = text.Split('\n');
        var slice = lines.Skip(startLine - 1).Take(maxLines).ToList();
        var consumed = startLine - 1 + slice.Count;
        return new Dictionary<string, object?>
        {
            ["path"] = path,
            ["content"] = string.Join("\n", slice),
            ["next_offset"] = consumed < lines.Length ? consumed + 1 : null,
            ["eof"] = consumed >= lines.Length,
            ["total_lines"] = lines.Length,
        };
    }

    // ---------- content grep + shell ----------

    private static readonly string[] GrepSkipDirs = { ".git", "node_modules", "bin", "obj", ".vs", ".hg", "packages", "target" };

    private static object Grep(JsonElement p, Grants g)
    {
        var rawPath = GetStr(p, "path") ?? throw new InvalidOperationException("path is required");
        var pattern = GetStr(p, "pattern") ?? throw new InvalidOperationException("pattern is required");
        var path = Expand(rawPath);
        if (!CanReadPath(g, path)) return Error("permission_denied", $"Access to {path} is not granted.");
        var literal = GetBool(p, "literal", false);
        var caseSensitive = GetBool(p, "case_sensitive", false);
        var context = Math.Clamp(GetInt(p, "context_lines", 0), 0, 5);
        var limit = Math.Clamp(GetInt(p, "limit", 100), 1, 500);
        var glob = GetStr(p, "glob");

        System.Text.RegularExpressions.Regex regex;
        try
        {
            regex = new System.Text.RegularExpressions.Regex(
                literal ? System.Text.RegularExpressions.Regex.Escape(pattern) : pattern,
                (caseSensitive ? System.Text.RegularExpressions.RegexOptions.None : System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                    | System.Text.RegularExpressions.RegexOptions.Multiline,
                TimeSpan.FromSeconds(2));
        }
        catch (Exception ex) { return Error("invalid_pattern", ex.Message); }

        var files = new List<string>();
        var partial = false;
        if (File.Exists(path)) files.Add(path);
        else if (Directory.Exists(path))
        {
            void Walk(string dir)
            {
                if (files.Count > 20_000) { partial = true; return; }
                IEnumerable<string> entries;
                try { entries = Directory.EnumerateFileSystemEntries(dir); } catch { return; }
                foreach (var entry in entries)
                {
                    if (Directory.Exists(entry))
                    {
                        var name = Path.GetFileName(entry);
                        if (GrepSkipDirs.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                        if (SkipEntry(entry, g)) continue;
                        Walk(entry);
                    }
                    else if (!SkipEntry(entry, g))
                    {
                        files.Add(entry);
                    }
                    if (files.Count > 20_000) { partial = true; return; }
                }
            }
            Walk(path);
        }
        else throw new InvalidOperationException($"path does not exist: {path}");

        var matches = new List<object>();
        var scanned = 0;
        var deadline = DateTime.UtcNow.AddSeconds(25);
        foreach (var file in files)
        {
            if (matches.Count >= limit) { partial = true; break; }
            if (scanned > 20_000 || DateTime.UtcNow > deadline) { partial = true; break; }
            if (glob is not null && !GlobMatch(Path.GetFileName(file), glob)) continue;
            scanned++;
            byte[] bytes;
            try
            {
                var fi = new FileInfo(file);
                if (fi.Length > 2 * 1024 * 1024) continue;
                bytes = File.ReadAllBytes(file);
            }
            catch { continue; }
            if (bytes.AsSpan(0, Math.Min(bytes.Length, 8192)).Contains((byte)0)) continue; // binary
            var text = Encoding.UTF8.GetString(bytes);
            var lines = text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (!regex.IsMatch(lines[i])) continue;
                var entry = new Dictionary<string, object?>
                {
                    ["path"] = file,
                    ["line"] = i + 1,
                    ["text"] = lines[i].Length > 500 ? lines[i][..500] : lines[i],
                };
                if (context > 0)
                {
                    entry["before"] = lines.Skip(Math.Max(0, i - context)).Take(context).ToList();
                    entry["after"] = lines.Skip(i + 1).Take(context).ToList();
                }
                matches.Add(entry);
                if (matches.Count >= limit) break;
            }
        }
        if (matches.Count >= limit) partial = true;
        return new Dictionary<string, object?>
        {
            ["matches"] = matches,
            ["total_matches"] = matches.Count,
            ["files_scanned"] = scanned,
            ["partial"] = partial,
        };
    }

    private static string Truncate(string s) =>
        s.Length <= 100_000 ? s : s[..50_000] + "\n...[truncated]...\n" + s[^50_000..];

    private static async Task<object> SystemRun(JsonElement p, Grants g, Func<string, string, Task<ApprovalDecision>>? approveWrite)
    {
        var command = GetStr(p, "command") ?? GetStr(p, "cmd") ?? throw new InvalidOperationException("command is required");
        var cwdRaw = GetStr(p, "cwd") ?? GetStr(p, "working_directory") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var cwd = Expand(cwdRaw);
        if (!Directory.Exists(cwd)) return Error("destination_folder_missing", $"Working directory doesn't exist: {cwd}");
        if (await CheckWriteAsync("system.run", cwd, g, approveWrite, $"{command}\n(cwd: {cwd})") is { } denied) return denied;

        var timeoutSec = Math.Clamp(GetInt(p, "timeout_seconds", 30), 1, 120);
        var psi = new ProcessStartInfo
        {
            FileName = "pwsh.exe",
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(command);

        var started = DateTime.UtcNow;
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("failed to start pwsh.exe");
        try { proc.StandardInput.Close(); } catch { }
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        var timedOut = false;
        try
        {
            await proc.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec)).Token);
        }
        catch (OperationCanceledException)
        {
            timedOut = true;
            try { proc.Kill(entireProcessTree: true); } catch { }
        }
        var stdout = await stdoutTask.ContinueWith(t => t.Status == TaskStatus.RanToCompletion ? t.Result : "", TaskScheduler.Default);
        var stderr = await stderrTask.ContinueWith(t => t.Status == TaskStatus.RanToCompletion ? t.Result : "", TaskScheduler.Default);
        return new Dictionary<string, object?>
        {
            ["exit_code"] = timedOut ? null : proc.ExitCode,
            ["stdout"] = Truncate(stdout),
            ["stderr"] = Truncate(stderr),
            ["duration_ms"] = (int)(DateTime.UtcNow - started).TotalMilliseconds,
            ["timed_out"] = timedOut,
            ["cwd"] = cwd,
        };
    }

    private static object Which(JsonElement p)
    {
        var name = GetStr(p, "name") ?? GetStr(p, "command") ?? GetStr(p, "program") ?? GetStr(p, "tool")
            ?? throw new InvalidOperationException("name is required");
        if (name.Contains('/') || name.Contains('\\'))
            return Error("invalid_argument", "Pass a bare executable name, no slashes or shell syntax.");
        var candidates = new[] { name, name + ".exe", name + ".cmd", name + ".bat", name + ".ps1" };
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var cand in candidates)
            {
                var full = Path.Combine(dir, cand);
                if (File.Exists(full)) return new Dictionary<string, object?> { ["path"] = Path.GetFullPath(full), ["name"] = name };
            }
        }
        return Error("not_found", $"`{name}` was not found on PATH.");
    }

    // ---------- write commands ----------

    private static async Task<object> Write(JsonElement p, Grants g, Func<string, string, Task<ApprovalDecision>>? approveWrite)
    {
        var rawPath = GetStr(p, "path") ?? throw new InvalidOperationException("path is required");
        var path = Expand(rawPath);
        if (await CheckWriteAsync("files.write", path, g, approveWrite) is { } denied) return denied;
        if (GetStr(p, "vm_path") is not null)
            return Error("unsupported_mode", "Writing from a VM file (vm_path) is not supported by the Windows port yet; pass content instead.");
        var content = GetStr(p, "content") ?? throw new InvalidOperationException("content is required");
        var parent = Path.GetDirectoryName(path);
        if (parent is null || !Directory.Exists(parent))
            return Error("destination_folder_missing", $"The destination folder doesn't exist: {parent}");
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return new Dictionary<string, object?> { ["path"] = path, ["size"] = new FileInfo(path).Length };
    }

    private static async Task<object> Edit(JsonElement p, Grants g, Func<string, string, Task<ApprovalDecision>>? approveWrite)
    {
        var rawPath = GetStr(p, "path") ?? throw new InvalidOperationException("path is required");
        var path = Expand(rawPath);
        if (!CanReadPath(g, path)) return Error("permission_denied", $"Access to {path} is not granted.");
        if (await CheckWriteAsync("files.edit", path, g, approveWrite) is { } denied) return denied;
        var oldText = GetStr(p, "old_text") ?? throw new InvalidOperationException("old_text is required");
        var newText = GetStr(p, "new_text") ?? "";
        var text = File.ReadAllText(path, Encoding.UTF8);
        var first = text.IndexOf(oldText, StringComparison.Ordinal);
        if (first < 0) return Error("old_text_not_found", "old_text does not occur in the file.");
        if (text.IndexOf(oldText, first + 1, StringComparison.Ordinal) >= 0)
            return Error("old_text_ambiguous", "old_text occurs more than once.");
        text = text[..first] + newText + text[(first + oldText.Length)..];
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return new Dictionary<string, object?> { ["path"] = path, ["size"] = new FileInfo(path).Length };
    }

    private static async Task<object> Mkdir(JsonElement p, Grants g, Func<string, string, Task<ApprovalDecision>>? approveWrite)
    {
        var rawPath = GetStr(p, "path") ?? throw new InvalidOperationException("path is required");
        var path = Expand(rawPath);
        if (await CheckWriteAsync("files.mkdir", path, g, approveWrite) is { } denied) return denied;
        var intermediates = GetBool(p, "create_intermediates", false);
        var parent = Path.GetDirectoryName(path);
        if (!intermediates && parent is not null && !Directory.Exists(parent))
            return Error("destination_folder_missing", $"The parent folder doesn't exist: {parent}");
        Directory.CreateDirectory(path);
        return new Dictionary<string, object?> { ["path"] = path };
    }

    private static async Task<object> Rename(JsonElement p, Grants g, Func<string, string, Task<ApprovalDecision>>? approveWrite)
    {
        var from = Expand(GetStr(p, "path") ?? GetStr(p, "from") ?? throw new InvalidOperationException("path is required"));
        var to = Expand(GetStr(p, "destination") ?? GetStr(p, "to") ?? GetStr(p, "new_path") ?? throw new InvalidOperationException("destination is required"));
        if (!CanReadPath(g, from)) return Error("permission_denied", $"Access to {from} is not granted.");
        if (await CheckWriteAsync("files.rename", from, g, approveWrite) is { } d1) return d1;
        if (await CheckWriteAsync("files.rename", to, g, approveWrite) is { } d2) return d2;
        if (File.Exists(to) || Directory.Exists(to)) return Error("destination_exists", $"Destination already exists: {to}");
        if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to);
        return new Dictionary<string, object?> { ["path"] = to };
    }

    private static async Task<object> Copy(JsonElement p, Grants g, Func<string, string, Task<ApprovalDecision>>? approveWrite)
    {
        var from = Expand(GetStr(p, "path") ?? GetStr(p, "from") ?? GetStr(p, "source") ?? throw new InvalidOperationException("path is required"));
        var to = Expand(GetStr(p, "destination") ?? GetStr(p, "to") ?? GetStr(p, "destination_path") ?? throw new InvalidOperationException("destination is required"));
        if (!CanReadPath(g, from)) return Error("permission_denied", $"Access to {from} is not granted.");
        if (await CheckWriteAsync("files.copy", to, g, approveWrite) is { } denied) return denied;
        if (File.Exists(to) || Directory.Exists(to)) return Error("destination_exists", $"Destination already exists: {to}");
        if (File.Exists(from))
        {
            if (new FileInfo(from).Length > 2L * 1024 * 1024 * 1024) return Error("too_large", "Refusing to copy files over 2 GiB.");
            File.Copy(from, to);
        }
        else if (Directory.Exists(from))
        {
            var count = Directory.EnumerateFileSystemEntries(from, "*", SearchOption.AllDirectories).Take(50_001).Count();
            if (count > 50_000) return Error("too_many_items", "Refusing to copy folders with more than 50,000 items.");
            CopyDir(from, to);
        }
        else throw new InvalidOperationException($"source does not exist: {from}");
        return new Dictionary<string, object?> { ["path"] = to };
    }

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var entry in Directory.EnumerateFileSystemEntries(src))
        {
            var target = Path.Combine(dst, Path.GetFileName(entry));
            if (Directory.Exists(entry)) CopyDir(entry, target);
            else File.Copy(entry, target);
        }
    }

    private static async Task<object> Trash(JsonElement p, Grants g, Func<string, string, Task<ApprovalDecision>>? approveWrite, bool permanent)
    {
        var command = permanent ? "files.delete" : "files.trash";
        var pathsRaw = GetStr(p, "paths") ?? GetStr(p, "path") ?? throw new InvalidOperationException("paths is required");
        List<string> paths;
        try
        {
            using var doc = JsonDocument.Parse(pathsRaw);
            paths = doc.RootElement.EnumerateArray().Select(e => e.GetString() ?? "").Where(s => s.Length > 0).ToList();
        }
        catch { paths = new List<string> { pathsRaw }; }

        var results = new List<object>();
        var okCount = 0;
        foreach (var raw in paths)
        {
            var path = Expand(raw);
            if (await CheckWriteAsync(command, path, g, approveWrite) is { } denied)
            {
                results.Add(new Dictionary<string, object?> { ["path"] = path, ["ok"] = false, ["error_code"] = denied["error_code"] });
                continue;
            }
            try
            {
                if (permanent)
                {
                    if (Directory.Exists(path)) Directory.Delete(path, true); else File.Delete(path);
                }
                else
                {
                    var option = Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin;
                    var ui = Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs;
                    if (Directory.Exists(path))
                        Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path, ui, option);
                    else
                        Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, ui, option);
                }
                okCount++;
                results.Add(new Dictionary<string, object?>
                {
                    ["path"] = path,
                    ["ok"] = true,
                    ["trashed_path"] = permanent ? null : path,
                });
            }
            catch (Exception ex)
            {
                results.Add(new Dictionary<string, object?> { ["path"] = path, ["ok"] = false, ["error_code"] = "failed", ["message"] = ex.Message });
            }
        }
        return new Dictionary<string, object?>
        {
            ["ok"] = okCount > 0,
            ["results"] = results,
            ["failed_count"] = results.Count - okCount,
        };
    }
}
