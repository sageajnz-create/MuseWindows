using System.IO;
using System.Text;
using System.Text.Json;

namespace MusePort.Daemon;

/// <summary>
/// Local-connector daemon probe: connects a second Noise gateway client
/// (the "node" role), completes the XX handshake, and attempts node.register.
/// Invoke handling (files.* commands) plugs into GatewayClient.OnServerRequest.
/// </summary>
public static class DaemonClient
{
    /// <summary>Chat/subscription events from the daemon connection (delta.*, message.*, …).</summary>
    public static event Action<JsonElement>? ChatEventReceived;

    /// <summary>Raised after each successful node registration (gateway reachable again).</summary>
    public static event Action? GatewayRecovered;

    private static Func<string, Task>? _subscribeSessionHook;

    /// <summary>Subscribes the live daemon connection to another chat session
    /// (so its events/replies arrive on this connection). No-op when disconnected.</summary>
    public static async Task SubscribeSessionAsync(string sessionId)
    {
        if (_subscribeSessionHook is { } hook) await hook(sessionId);
    }
    public static string BuildGatewayUrl(VmCredentials creds, string requestId)
    {
        // Mirrors tbt(): wss://hatch.metaaivm.com/v1/noise?vm_id&auth_token&notary_token&app_id&app_version&request_id
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(creds.VmName)) parts.Add($"vm_id={Uri.EscapeDataString(creds.VmName)}");
        parts.Add($"auth_token={Uri.EscapeDataString(creds.VmAuthToken ?? "")}");
        if (!string.IsNullOrEmpty(creds.NoiseNotaryToken)) parts.Add($"notary_token={Uri.EscapeDataString(creds.NoiseNotaryToken)}");
        parts.Add("app_id=endo-macos");
        parts.Add("app_version=1.0.0");
        parts.Add($"request_id={Uri.EscapeDataString(requestId)}");
        return $"wss://hatch.metaaivm.com/v1/noise?{string.Join("&", parts)}";
    }

    private static Dictionary<string, object?> Param(string type, string description) =>
        new() { ["type"] = type, ["description"] = description, ["enum_values"] = Array.Empty<string>() };

    private static Dictionary<string, object?> Cmd(string description, Dictionary<string, object?> required, Dictionary<string, object?> optional, int timeoutMs = 30000, string datatype = "") =>
        new()
        {
            ["description"] = description,
            ["required"] = required,
            ["optional"] = optional,
            ["permissions"] = Array.Empty<string>(),
            ["datatype"] = datatype,
            ["timeout_ms"] = timeoutMs,
        };

    /// <summary>files.* command schemas (descriptions adapted from the macOS daemon's tool specs).</summary>
    public static Dictionary<string, object?> CommandsV2() => new()
    {
        ["files.list"] = Cmd(
            "List one folder on this PC, largest first and 20 entries per page by default. Accepts only path, sort, limit and offset; any other argument is rejected. For filters or recursion, call files.search instead. For the next page pass next_offset as offset with the same path and sort. When partial=true, total_count is a lower bound.",
            new() { ["path"] = Param("string", "Absolute folder path. ~ is expanded. Example: /Users/you/Downloads.") },
            new()
            {
                ["sort"] = Param("string", "size_desc (default), size_asc, modified_desc, modified_asc, or name."),
                ["limit"] = Param("integer", "Entries to return, newest/largest first per sort (default 20, max 200). total_count reports the discovered count; check partial."),
                ["offset"] = Param("integer", "Zero-based offset, 0...999. Pass next_offset from the previous page with the same path and sort."),
            }, 10000),
        ["files.search"] = Cmd(
            "Find files and folders on this PC by name, kind, extension, size or date, searching subfolders unless recursive=false. For a plain listing of one folder, use files.list.",
            new() { ["path"] = Param("string", "Absolute folder on this PC; ~ is expanded. Blocked and credential folders are rejected.") },
            new()
            {
                ["query"] = Param("string", "Case-insensitive name substring, or whole-name glob with * and ?. Omit or leave empty to match every name."),
                ["recursive"] = Param("boolean", "Search subfolders (default true). Set false for a folder listing."),
                ["kind"] = Param("string", "any (default), file, or folder. file means any non-directory entry."),
                ["extension"] = Param("string", "Case-insensitive filename extension, e.g. pdf or .pdf."),
                ["min_size"] = Param("integer", "Inclusive minimum size in bytes."),
                ["max_size"] = Param("integer", "Inclusive maximum size in bytes."),
                ["modified_after"] = Param("string", "Inclusive modification lower bound, ISO 8601 with timezone."),
                ["modified_before"] = Param("string", "Inclusive modification upper bound, ISO 8601 with timezone."),
                ["created_after"] = Param("string", "Inclusive creation lower bound, ISO 8601 with timezone."),
                ["created_before"] = Param("string", "Inclusive creation upper bound, ISO 8601 with timezone."),
                ["sort"] = Param("string", "modified_desc (default), modified_asc, created_desc, created_asc, size_desc, size_asc, name, or name_desc."),
                ["offset"] = Param("integer", "Zero-based offset, 0...999."),
                ["limit"] = Param("integer", "Maximum entries per page (default 50, max 200)."),
            }, 30000),
        ["files.read"] = Cmd(
            "Read a UTF-8 text file on this PC one page at a time; follow next_offset until eof is true.",
            new() { ["path"] = Param("string", "Absolute file path. ~ is expanded. Credential files are rejected.") },
            new()
            {
                ["offset"] = Param("integer", "1-indexed line to start reading from (default 1)."),
                ["limit"] = Param("integer", "Maximum number of lines to return (default 2000)."),
            }, 30000),
        ["files.write"] = Cmd(
            "Create or overwrite a file on this PC. Pass exactly one of content (UTF-8 text) or vm_path (a file on the connected VM). The parent folder must exist (files.mkdir).",
            new() { ["path"] = Param("string", "Absolute file path to write, including the filename. ~ is expanded.") },
            new()
            {
                ["content"] = Param("string", "The full new UTF-8 contents of the file."),
                ["vm_path"] = Param("string", "Path of a regular file on the connected VM, relative to VM home."),
            }, 30000),
        ["files.edit"] = Cmd(
            "Replace one exact snippet in an existing text file on this PC; prefer this to rewriting the file with files.write. Copy old_text verbatim from files.read, whitespace included, with enough context to match exactly once.",
            new()
            {
                ["path"] = Param("string", "Absolute path of the existing file to edit. ~ is expanded."),
                ["old_text"] = Param("string", "The exact text to find, copied verbatim from the file including whitespace and indentation."),
            },
            new() { ["new_text"] = Param("string", "The replacement text. Use an empty string to delete the matched text.") }, 30000),
        ["files.mkdir"] = Cmd(
            "Create a folder on this PC.",
            new() { ["path"] = Param("string", "Absolute folder path to create. ~ is expanded.") },
            new() { ["create_intermediates"] = Param("boolean", "When true, also create any missing parent folders. Default false.") }, 10000),
        ["files.rename"] = Cmd(
            "Move or rename a file or folder on this PC; nothing is left at the source path (use files.copy to keep it). The destination must not exist.",
            new()
            {
                ["path"] = Param("string", "Absolute path of the existing file or folder to move. ~ is expanded."),
                ["destination"] = Param("string", "Absolute destination path. ~ is expanded. Must not already exist."),
            },
            new(), 30000),
        ["files.copy"] = Cmd(
            "Copy a file or folder on this PC byte-for-byte, binaries included, leaving the source unchanged; use this instead of files.read plus files.write. The destination must not exist. Refuses copies over 2 GiB or 50,000 items and folders containing credentials.",
            new()
            {
                ["path"] = Param("string", "Absolute path of the existing file or folder to copy. ~ is expanded."),
                ["destination"] = Param("string", "Absolute destination path. ~ is expanded. Must not already exist."),
            },
            new(), 120000),
        ["files.trash"] = Cmd(
            "Move files or folders on this PC to the Recycle Bin (recoverable). Each moved item's result carries trashed_path.",
            new() { ["paths"] = Param("string", "JSON array string of 1+ absolute paths to move to the Recycle Bin. Example: [\"/Users/you/Downloads/old.txt\"].") },
            new(), 30000),
        ["files.delete"] = Cmd(
            "Permanently delete files or folders on this PC; this cannot be undone. Use files.trash instead unless the user explicitly asks for permanent deletion.",
            new() { ["paths"] = Param("string", "JSON array string of 1+ absolute paths to permanently delete.") },
            new(), 30000),
        ["files.grep"] = Cmd(
            "Search file contents on this PC for a text or regex pattern. Walks the folder (skipping hidden, blocked, credential and build-output directories), reads text files, and returns matching lines with optional context. Binary files are skipped.",
            new()
            {
                ["path"] = Param("string", "Absolute file or folder path to search. ~ is expanded."),
                ["pattern"] = Param("string", "Text (or regex unless literal=true) to search for, per line."),
            },
            new()
            {
                ["literal"] = Param("boolean", "Treat pattern as literal text instead of a regex (default false)."),
                ["glob"] = Param("string", "Optional filename glob to limit which files are searched, e.g. *.cs."),
                ["case_sensitive"] = Param("boolean", "Case-sensitive matching (default false)."),
                ["context_lines"] = Param("integer", "Lines of context before/after each match (0-5, default 0)."),
                ["limit"] = Param("integer", "Maximum matches to return (default 100, max 500)."),
            }, 60000),
        ["system.run"] = Cmd(
            "Run a PowerShell command on this PC (pwsh, non-interactive) in a working directory, returning exit code and combined output. Requires write access to the working directory (or approval in ask mode).",
            new() { ["command"] = Param("string", "The PowerShell command line to run, e.g. Get-Date or git status.") },
            new()
            {
                ["cwd"] = Param("string", "Working directory (default: user profile folder). Must be an allowed folder."),
                ["timeout_seconds"] = Param("integer", "Timeout in seconds (default 30, max 120)."),
            }, 180000),
        ["system.which"] = Cmd(
            "Find a command-line tool's full path on this PC's PATH, to check that it is installed. Runs nothing; failure means not found.",
            new() { ["name"] = Param("string", "Bare executable name to resolve on PATH. Do not include slashes or shell syntax.") },
            new(), 10000),
        ["files.upload"] = Cmd(
            "Copy one complete regular file on this PC, up to 50 MB, to the VM media store, e.g. a binary or text that files.read truncated. Returns {uploaded_path (uploads/<filename>), media_id, size} and, for text files up to 1 MB, the file content inline as `content`. Prefer the returned content/media_id for reading the file back rather than assuming a VM-local path exists.",
            new() { ["path"] = Param("string", "Absolute path of the file on this PC. ~ is expanded.") },
            new(), 120000),
    };

    private static readonly string NodeIdentityPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MusePort", "node.json");

    /// <summary>
    /// Stable node identity, persisted across reconnects and restarts.
    /// Without this, every reconnect registers a brand new device
    /// server-side and invokes aimed at the previous node time out.
    /// </summary>
    private static (string NodeId, string LinkNonce) LoadOrCreateNodeIdentity()
    {
        try
        {
            if (File.Exists(NodeIdentityPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(NodeIdentityPath));
                var root = doc.RootElement;
                var nodeId = root.TryGetProperty("node_id", out var n) ? n.GetString() : null;
                var linkNonce = root.TryGetProperty("link_nonce", out var l) ? l.GetString() : null;
                if (Guid.TryParse(nodeId, out _) && Guid.TryParse(linkNonce, out _))
                    return (nodeId!, linkNonce!);
            }
        }
        catch (Exception ex) { Log.Warn($"node identity load failed: {ex.Message}"); }

        var identity = (NodeId: Guid.NewGuid().ToString(), LinkNonce: Guid.NewGuid().ToString());
        SaveNodeIdentity(identity.NodeId, identity.LinkNonce);
        return identity;
    }

    private static void SaveNodeIdentity(string nodeId, string linkNonce)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(NodeIdentityPath)!);
            File.WriteAllText(NodeIdentityPath, JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["node_id"] = nodeId,
                ["link_nonce"] = linkNonce,
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { Log.Warn($"node identity save failed: {ex.Message}"); }
    }

    /// <summary>Long-lived daemon: connect → register → heartbeat loop, with reconnect backoff.</summary>
    public static async Task RunAsync(Func<Task<VmCredentials?>> credsProvider, Func<Grants> grantsProvider, CancellationToken ct,
        Func<string, string, Task<ApprovalDecision>>? approveWrite = null)
    {
        var backoff = 5;
        while (!ct.IsCancellationRequested)
        {
            VmCredentials? creds = null;
            try { creds = await credsProvider(); }
            catch (Exception ex) { Log.Warn($"daemon creds fetch failed: {ex.Message}"); }
            if (creds?.VmAuthToken is null)
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct).ContinueWith(_ => { });
                continue;
            }

            using var client = new GatewayClient();
            client.ChatEvent = root => ChatEventReceived?.Invoke(root);
            _subscribeSessionHook = async sid =>
            {
                foreach (var bodyStr in new[]
                {
                    JsonSerializer.Serialize(new Dictionary<string, object?> { ["session_id"] = sid }),
                    JsonSerializer.Serialize(new Dictionary<string, object?> { ["kind"] = "thread", ["session_id"] = sid }),
                })
                {
                    try
                    {
                        var resp = await client.RequestAsync(0, "POST", "/chat/subscribe", Encoding.UTF8.GetBytes(bodyStr),
                            timeout: TimeSpan.FromSeconds(15), completeOnFirstResponse: true, eventStream: true);
                        Log.Info($"daemon subscribe session {sid} -> {resp.Status} {Snippet(Encoding.UTF8.GetString(resp.Body))}");
                        if (Encoding.UTF8.GetString(resp.Body).Contains("\"ok\":false")) continue;
                        break;
                    }
                    catch (Exception ex) { Log.Warn($"daemon subscribe session failed: {ex.Message}"); }
                }
            };
            var serverNodeId = "";
            client.OnInvokeEvent = async invoke =>
            {
                if (!string.IsNullOrEmpty(invoke.NodeId) && !string.IsNullOrEmpty(serverNodeId) && invoke.NodeId != serverNodeId)
                {
                    Log.Net($"invoke for other node {invoke.NodeId} (ours {serverNodeId}); ignoring");
                    return;
                }
                try
                {
                    var ackBody = JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["request_id"] = invoke.RequestId,
                        ["node_id"] = serverNodeId,
                    });
                    var ack = await client.RequestAsync(0, "POST", "/nodes/invoke-ack", Encoding.UTF8.GetBytes(ackBody), timeout: TimeSpan.FromSeconds(10));
                    Log.Net($"invoke-ack {invoke.Command} -> {ack.Status} {Snippet(Encoding.UTF8.GetString(ack.Body))}");
                }
                catch (Exception ex) { Log.Warn($"invoke-ack failed: {ex.Message}"); }

                if (invoke.Command == "files.upload")
                {
                    await HandleFilesUploadAsync(client, invoke, serverNodeId, grantsProvider(), creds?.RuploadToken ?? creds?.VmAuthToken);
                    return;
                }

                var paramsRaw = invoke.Params.ValueKind == JsonValueKind.Undefined ? "null" : invoke.Params.GetRawText();
                var synthetic = $"{{\"command\":{JsonSerializer.Serialize(invoke.Command)},\"params\":{paramsRaw}}}";
                var (_, resultBody) = await FilesCommands.HandleAsync(
                    new FilesCommands.InvokeRequest("/nodes/invoke", "POST", Encoding.UTF8.GetBytes(synthetic)), grantsProvider(), approveWrite);

                try
                {
                    var resultObj = JsonSerializer.Deserialize<JsonElement>(Encoding.UTF8.GetString(resultBody));
                    var resultOk = !(resultObj.ValueKind == JsonValueKind.Object && resultObj.TryGetProperty("error_code", out _));
                    Dictionary<string, object?> envelope;
                    if (resultOk)
                    {
                        envelope = new Dictionary<string, object?>
                        {
                            ["ok"] = true,
                            ["payload"] = resultObj,
                            ["transfer"] = new Dictionary<string, object?> { ["mode"] = "full" },
                        };
                    }
                    else
                    {
                        var code = resultObj.ValueKind == JsonValueKind.Object
                            && resultObj.TryGetProperty("error_code", out var ec) ? ec.GetString() ?? "error" : "error";
                        var message = resultObj.ValueKind == JsonValueKind.Object
                            && resultObj.TryGetProperty("message", out var em) ? em.GetString() ?? "" : "";
                        envelope = new Dictionary<string, object?>
                        {
                            ["ok"] = false,
                            ["error"] = new Dictionary<string, object?>
                            {
                                ["code"] = code,
                                ["error_code"] = code,
                                ["message"] = message,
                            },
                        };
                    }
                    await SendInvokeResultAsync(client, invoke, serverNodeId, envelope);
                }
                catch (Exception ex) { Log.Warn($"invoke-result send failed: {ex.Message}"); }
            };
            client.OnServerRequest = req =>
                FilesCommands.HandleAsync(new FilesCommands.InvokeRequest(req.Path, req.Verb, req.Body), grantsProvider());
            try
            {
                await client.ConnectAsync(BuildGatewayUrl(creds, Guid.NewGuid().ToString()));
                await RegisterCapabilitiesAsync(client);
                try
                {
                    await client.RequestAsync(0, "POST", "/chat/subscribe", Encoding.UTF8.GetBytes("{}"),
                        timeout: TimeSpan.FromSeconds(15), completeOnFirstResponse: true, eventStream: true);
                }
                catch (Exception ex) { Log.Warn($"daemon chat.subscribe: {ex.Message}"); }

                var (nodeId, linkNonce) = LoadOrCreateNodeIdentity();
                var body = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["node_id"] = nodeId,
                    ["link_nonce"] = linkNonce,
                    ["capabilities"] = Array.Empty<string>(),
                    ["commands_v2"] = CommandsV2(),
                    ["metadata"] = new Dictionary<string, string>
                    {
                        ["display_name"] = Environment.MachineName,
                        ["name"] = Environment.MachineName,
                        ["device_name"] = Environment.MachineName,
                        ["hostname"] = Environment.MachineName,
                        ["platform"] = "windows",
                        ["client"] = "muse-windows-port",
                    },
                });
                var resp = await client.RequestAsync(0, "POST", "/nodes/register", Encoding.UTF8.GetBytes(body), timeout: TimeSpan.FromSeconds(20));
                var respText = Encoding.UTF8.GetString(resp.Body);
                Log.Info($"daemon node.register -> status={resp.Status} body={Snippet(respText)}");
                if (resp.Status != 200 || !respText.Contains("\"registered\""))
                    throw new InvalidOperationException("node.register did not confirm registration");

                // Server assigns the canonical node_id; heartbeats must use it.
                // Persist it so the next cycle presents the same identity.
                serverNodeId = nodeId;
                try
                {
                    using var doc = JsonDocument.Parse(respText);
                    if (doc.RootElement.TryGetProperty("node_id", out var nid) && nid.GetString() is { Length: > 0 } sid)
                    {
                        serverNodeId = sid;
                        if (sid != nodeId) SaveNodeIdentity(serverNodeId, linkNonce);
                    }
                }
                catch { /* keep client node_id */ }

                Log.Info($"daemon registered node_id={serverNodeId}; heartbeat loop running");
                try { GatewayRecovered?.Invoke(); } catch (Exception ex) { Log.Warn($"gateway-recovered handler failed: {ex.Message}"); }
                backoff = 5;
                var firstHeartbeat = true;
                var missedHeartbeats = 0;
                while (!ct.IsCancellationRequested)
                {
                    if (!client.IsConnected)
                    {
                        Log.Warn("daemon ws closed; reconnecting");
                        break;
                    }
                    if (!firstHeartbeat) await Task.Delay(TimeSpan.FromSeconds(10), ct);
                    firstHeartbeat = false;
                    try
                    {
                        var hbBody = JsonSerializer.Serialize(new Dictionary<string, object?> { ["node_id"] = serverNodeId });
                        var hb = await client.RequestAsync(0, "POST", "/nodes/heartbeat", Encoding.UTF8.GetBytes(hbBody), timeout: TimeSpan.FromSeconds(10));
                        Log.Net($"daemon heartbeat -> {hb.Status} {Snippet(Encoding.UTF8.GetString(hb.Body))}");
                        if (hb.Status != 200)
                        {
                            missedHeartbeats++;
                            Log.Warn($"daemon heartbeat status {hb.Status} (missed {missedHeartbeats}/3)");
                            if (missedHeartbeats >= 3) break;
                            continue;
                        }
                        missedHeartbeats = 0;
                    }
                    catch (Exception ex)
                    {
                        missedHeartbeats++;
                        Log.Warn($"daemon heartbeat failed ({ex.Message}; missed {missedHeartbeats}/3)");
                        if (missedHeartbeats >= 3) break;
                    }
                }
                if (!ct.IsCancellationRequested)
                {
                    Log.Warn($"daemon reconnecting in {backoff}s");
                    await Task.Delay(TimeSpan.FromSeconds(backoff), ct).ContinueWith(_ => { });
                    backoff = Math.Min(backoff * 2, 30);
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Log.Warn($"daemon connection cycle failed: {ex.Message}");
                await Task.Delay(TimeSpan.FromSeconds(backoff), ct).ContinueWith(_ => { });
                backoff = Math.Min(backoff * 2, 30);
            }
        }
    }

    private static async Task<GatewayClient.AppResponse?> SendInvokeResultAsync(
        GatewayClient client, GatewayClient.InvokeEventInfo invoke, string serverNodeId, Dictionary<string, object?> envelope)
    {
        var resultJson = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["request_id"] = invoke.RequestId,
            ["node_id"] = serverNodeId,
            ["result"] = envelope,
        });
        Log.Net($"invoke-result body: {resultJson[..Math.Min(300, resultJson.Length)]}");
        var sent = await client.RequestAsync(0, "POST", "/nodes/invoke-result", Encoding.UTF8.GetBytes(resultJson), timeout: TimeSpan.FromSeconds(30));
        Log.Info($"invoke-result {invoke.Command} -> {sent.Status} {Snippet(Encoding.UTF8.GetString(sent.Body))}");
        return sent;
    }

    private static Dictionary<string, object?> ErrorEnvelope(string code, string message) =>
        new()
        {
            ["ok"] = false,
            ["error"] = new Dictionary<string, object?>
            {
                ["code"] = code,
                ["error_code"] = code,
                ["message"] = message,
            },
        };

    /// <summary>
    /// files.upload: copies a local file to the VM media store via rupload
    /// (the same infra as chat attachments) and returns {uploaded_path, media_id, size}
    /// plus inline `content` for text files up to 1 MB. (The chunked
    /// invoke-result transfer mode exists server-side but additionally requires
    /// a pending datatype-bearing upload session we could not elicit.)
    /// </summary>
    private static async Task HandleFilesUploadAsync(GatewayClient client, GatewayClient.InvokeEventInfo invoke, string serverNodeId, Grants grants, string? uploadToken)
    {
        var rawPath = invoke.Params.ValueKind == JsonValueKind.Object
            && invoke.Params.TryGetProperty("path", out var pv) ? pv.GetString() : null;
        if (rawPath is null)
        {
            await SendInvokeResultAsync(client, invoke, serverNodeId, ErrorEnvelope("invalid_params", "path is required"));
            return;
        }
        var path = rawPath;
        if (path.StartsWith("~/") || path.StartsWith("~\\") || path == "~")
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[1..].TrimStart('\\', '/'));
        path = Path.GetFullPath(path);

        if (!FilesCommands.CanReadPath(grants, path))
        {
            GrantsStore.Audit("files.upload", path, "denied");
            await SendInvokeResultAsync(client, invoke, serverNodeId,
                ErrorEnvelope("permission_denied", $"Access to {path} is not granted."));
            return;
        }
        if (!File.Exists(path))
        {
            await SendInvokeResultAsync(client, invoke, serverNodeId,
                ErrorEnvelope("not_found", $"File does not exist: {path}"));
            return;
        }

        var bytes = await File.ReadAllBytesAsync(path);
        if (bytes.Length > 50 * 1024 * 1024)
        {
            await SendInvokeResultAsync(client, invoke, serverNodeId,
                ErrorEnvelope("too_large", "files.upload refuses files over 50 MB."));
            return;
        }
        if (string.IsNullOrEmpty(uploadToken))
        {
            await SendInvokeResultAsync(client, invoke, serverNodeId,
                ErrorEnvelope("auth_unavailable", "No upload token available (login required)."));
            return;
        }

        GrantsStore.Audit("files.upload", path, $"allowed(read) {bytes.Length}b");
        var fileName = Path.GetFileName(path);
        var mime = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".txt" => "text/plain",
            ".md" => "text/markdown",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".pdf" => "application/pdf",
            ".json" => "application/json",
            ".mp3" => "audio/mpeg",
            ".mp4" => "video/mp4",
            ".zip" => "application/zip",
            _ => "application/octet-stream",
        };
        var (ok, mediaId, status) = await Rupload.UploadAsync(bytes, fileName, mime, uploadToken, false);
        if (!ok || mediaId is null)
        {
            await SendInvokeResultAsync(client, invoke, serverNodeId,
                ErrorEnvelope("upload_failed", $"Upload to VM media store failed ({status})."));
            return;
        }

        var result = new Dictionary<string, object?>
        {
            ["uploaded_path"] = $"uploads/{fileName}",
            ["media_id"] = mediaId,
            ["name"] = fileName,
            ["size"] = bytes.Length,
        };
        if (bytes.Length <= 1024 * 1024 && !bytes.Contains((byte)0))
            result["content"] = Encoding.UTF8.GetString(bytes);

        var envelope = new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["payload"] = result,
            ["transfer"] = new Dictionary<string, object?> { ["mode"] = "full" },
        };
        await SendInvokeResultAsync(client, invoke, serverNodeId, envelope);
        Log.Info($"files.upload complete: {path} -> media_id present(len={mediaId.Length})");
    }

    /// <summary>
    /// Resolves a chat session id by title via a short-lived gateway
    /// connection (sessions.list). Returns null when not found.
    /// </summary>
    public static async Task<string?> ResolveSessionIdByTitleAsync(
        Func<Task<VmCredentials?>> credsProvider, string title, CancellationToken ct)
    {
        var creds = await credsProvider();
        if (creds?.VmAuthToken is null) return null;
        using var client = new GatewayClient();
        try
        {
            await client.ConnectAsync(BuildGatewayUrl(creds, Guid.NewGuid().ToString()));
            await RegisterCapabilitiesAsync(client);
            try
            {
                await client.RequestAsync(0, "POST", "/chat/subscribe", Encoding.UTF8.GetBytes("{}"),
                    timeout: TimeSpan.FromSeconds(15), completeOnFirstResponse: true, eventStream: true);
            }
            catch (Exception ex) { Log.Warn($"resolve-session subscribe: {ex.Message}"); }

            var resp = await client.RequestAsync(0, "GET", "/api/session/list", Array.Empty<byte>(), timeout: TimeSpan.FromSeconds(20));
            if (resp.Status != 200)
            {
                Log.Warn($"sessions.list -> {resp.Status} {Snippet(Encoding.UTF8.GetString(resp.Body))}");
                return null;
            }
            using var doc = JsonDocument.Parse(resp.Body);
            var found = FindSessionIdByTitle(doc.RootElement, title);
            Log.Info($"sessions.list: title '{title}' found={found is not null}");
            return found;
        }
        catch (Exception ex)
        {
            Log.Warn($"resolve session by title failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Resolves the user's active Woob voice id via the gateway
    /// (voice.active_voice), trying the HTTP-mapped path variants the web
    /// transport uses. Returns null when unavailable (caller falls back).
    /// </summary>
    public static async Task<string?> GetActiveVoiceIdAsync(Func<Task<VmCredentials?>> credsProvider)
    {
        var creds = await credsProvider();
        if (creds?.VmAuthToken is null) return null;
        using var client = new GatewayClient();
        try
        {
            await client.ConnectAsync(BuildGatewayUrl(creds, Guid.NewGuid().ToString()));
            await RegisterCapabilitiesAsync(client);
            foreach (var (method, path) in new[]
            {
                ("POST", "/voice/active-voice"),
                ("GET", "/voice/active-voice"),
                ("POST", "/voice/active_voice"),
            })
            {
                try
                {
                    var body = method == "POST" ? Encoding.UTF8.GetBytes("{}") : Array.Empty<byte>();
                    var resp = await client.RequestAsync(0, method, path, body, timeout: TimeSpan.FromSeconds(15));
                    if (resp.Status != 200) continue;
                    using var doc = JsonDocument.Parse(resp.Body);
                    var voiceId = FindVoiceId(doc.RootElement);
                    if (voiceId is not null)
                    {
                        Log.Info($"voice.active_voice via {method} {path}: present(len={voiceId.Length})");
                        return voiceId;
                    }
                }
                catch (Exception ex) { Log.Net($"active-voice {method} {path} failed: {ex.Message}"); }
            }
            Log.Warn("voice.active_voice: no voice id from gateway (falling back to local TTS)");
            return null;
        }
        catch (Exception ex)
        {
            Log.Warn($"active-voice lookup failed: {ex.Message}");
            return null;
        }
    }

    private static string? FindVoiceId(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in e.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.String && p.Name is "voice_id" or "voiceId")
                    return p.Value.GetString();
            }
            foreach (var p in e.EnumerateObject())
            {
                var hit = FindVoiceId(p.Value);
                if (hit is not null) return hit;
            }
        }
        else if (e.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in e.EnumerateArray())
            {
                var hit = FindVoiceId(item);
                if (hit is not null) return hit;
            }
        }
        return null;
    }

    private static string? FindSessionIdByTitle(JsonElement e, string title)
    {
        if (e.ValueKind == JsonValueKind.Object)
        {
            string? titleVal = null, idVal = null;
            foreach (var p in e.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.String) continue;
                if (p.Name is "title" or "name" or "display_name") titleVal = p.Value.GetString();
                if (p.Name is "session_id" or "sessionId" or "id") idVal ??= p.Value.GetString();
            }
            if (idVal is not null && titleVal is not null
                && titleVal.Trim().Equals(title.Trim(), StringComparison.OrdinalIgnoreCase))
                return idVal;
            foreach (var p in e.EnumerateObject())
            {
                var hit = FindSessionIdByTitle(p.Value, title);
                if (hit is not null) return hit;
            }
        }
        else if (e.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in e.EnumerateArray())
            {
                var hit = FindSessionIdByTitle(item, title);
                if (hit is not null) return hit;
            }
        }
        return null;
    }

    private static async Task RegisterCapabilitiesAsync(GatewayClient client)
    {
        var regBody = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["client_id"] = "muse-windows-port",
            ["platform"] = "windows",
            ["display_name"] = "MusePort daemon",
            ["version"] = "1.0.0",
            ["capabilities"] = new Dictionary<string, object?>
            {
                ["data_sources"] = new Dictionary<string, object?>(),
                ["device_commands"] = new Dictionary<string, object?>(),
                ["hatch_app_commands"] = new Dictionary<string, object?>(),
                ["rendering"] = new Dictionary<string, object?>(),
            },
        });
        try
        {
            var resp = await client.RequestAsync(0, "POST", "/client/register-capabilities", Encoding.UTF8.GetBytes(regBody), timeout: TimeSpan.FromSeconds(20));
            Log.Info($"daemon client.register_capabilities -> status={resp.Status}");
        }
        catch (Exception ex) { Log.Warn($"daemon register_capabilities failed: {ex.Message}"); }
    }

    public static async Task RunProbeAsync(VmCredentials creds)
    {
        Log.Info($"x25519 self-test: {(X25519.SelfTest() ? "PASS" : "FAIL")}");
        using var client = new GatewayClient();
        client.OnServerRequest = req =>
        {
            Log.Net($"daemon probe: server request {req.Verb} {req.Path} (no handler yet)");
            return Task.FromResult((404, System.Text.Encoding.UTF8.GetBytes("{\"error\":\"no daemon handler\"}")));
        };
        var url = BuildGatewayUrl(creds, Guid.NewGuid().ToString());
        await client.ConnectAsync(url);

        var nodeId = Guid.NewGuid().ToString();
        var linkNonce = Guid.NewGuid().ToString();

        // 1) client.register_capabilities (chat-role registration; server requires
        //    an active subscription stream before node.register on this connection).
        var regBody = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["client_id"] = "muse-windows-port",
            ["platform"] = "windows",
            ["display_name"] = "MusePort daemon",
            ["version"] = "1.0.0",
            ["capabilities"] = new Dictionary<string, object?>
            {
                ["data_sources"] = new Dictionary<string, object?>(),
                ["device_commands"] = new Dictionary<string, object?>(),
                ["hatch_app_commands"] = new Dictionary<string, object?>(),
                ["rendering"] = new Dictionary<string, object?>(),
            },
        });
        try
        {
            var regResp = await client.RequestAsync(0, "POST", "/client/register-capabilities", Encoding.UTF8.GetBytes(regBody), timeout: TimeSpan.FromSeconds(20));
            Log.Info($"client.register_capabilities -> status={regResp.Status} body={Snippet(Encoding.UTF8.GetString(regResp.Body))}");
        }
        catch (Exception ex) { Log.Warn($"client.register_capabilities failed: {ex.Message}"); }

        // 2) chat.subscribe {} — activates the connection's stream.
        try
        {
            var subResp = await client.RequestAsync(0, "POST", "/chat/subscribe", Encoding.UTF8.GetBytes("{}"), timeout: TimeSpan.FromSeconds(20), completeOnFirstResponse: true);
            Log.Info($"chat.subscribe -> status={subResp.Status} body={Snippet(Encoding.UTF8.GetString(subResp.Body))}");
        }
        catch (Exception ex) { Log.Warn($"chat.subscribe failed: {ex.Message}"); }

        // 3) node.register probe.
        var body = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["node_id"] = nodeId,
            ["link_nonce"] = linkNonce,
            ["capabilities"] = Array.Empty<string>(),
            ["commands_v2"] = new Dictionary<string, object?>
            {
                ["files.list"] = new Dictionary<string, object?>
                {
                    ["description"] = "List one folder on this computer, largest first and 20 entries per page by default. Accepts only path, sort, limit and offset; any other argument is rejected. For filters or recursion, call files.search instead.",
                    ["required"] = new Dictionary<string, object?>
                    {
                        ["path"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Absolute folder path. ~ is expanded.", ["enum_values"] = Array.Empty<string>() },
                    },
                    ["optional"] = new Dictionary<string, object?>
                    {
                        ["sort"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "size_desc (default), size_asc, modified_desc, modified_asc, or name.", ["enum_values"] = Array.Empty<string>() },
                        ["limit"] = new Dictionary<string, object?> { ["type"] = "integer", ["description"] = "Entries to return (default 20, max 200).", ["enum_values"] = Array.Empty<string>() },
                        ["offset"] = new Dictionary<string, object?> { ["type"] = "integer", ["description"] = "Zero-based offset, 0...999.", ["enum_values"] = Array.Empty<string>() },
                    },
                    ["permissions"] = Array.Empty<string>(),
                    ["datatype"] = "",
                    ["timeout_ms"] = 10000,
                },
            },
            ["metadata"] = new Dictionary<string, string>(),
        });
        Log.Info($"node.register probe: node_id={nodeId}");
        string serverNodeId = nodeId;
        try
        {
            var resp = await client.RequestAsync(0, "POST", "/nodes/register", Encoding.UTF8.GetBytes(body), timeout: TimeSpan.FromSeconds(20));
            var respText = Encoding.UTF8.GetString(resp.Body);
            Log.Info($"node.register -> status={resp.Status} body={Snippet(respText)}");
            try
            {
                using var doc = JsonDocument.Parse(respText);
                if (doc.RootElement.TryGetProperty("node_id", out var nid)) serverNodeId = nid.GetString() ?? nodeId;
            }
            catch { }
        }
        catch (Exception ex)
        {
            Log.Warn($"node.register probe failed: {ex.Message}");
        }

        // Shape discovery for /nodes/invoke-result (fake request ids; server parse errors guide us).
        var fakeId = Guid.NewGuid().ToString();
        var sampleResult = new Dictionary<string, object?> { ["entries"] = Array.Empty<object>(), ["ok"] = true };
        Dictionary<string, object?> Wrap(Dictionary<string, object?> envelope) =>
            new() { ["request_id"] = fakeId, ["node_id"] = serverNodeId, ["result"] = envelope };
        var shapes = new (string Name, Dictionary<string, object?> Body)[]
        {
            ("C result-envelope", Wrap(new() { ["ok"] = true, ["result"] = sampleResult })),
            ("L full-obj", Wrap(new() { ["ok"] = true, ["payload"] = sampleResult, ["transfer"] = new Dictionary<string, object?> { ["mode"] = "full" } })),
            ("N chunked-uid", Wrap(new() { ["ok"] = true, ["payload"] = sampleResult, ["transfer"] = new Dictionary<string, object?> { ["mode"] = "chunked", ["upload_id"] = Guid.NewGuid().ToString() } })),
            ("O chunked-uid-idx", Wrap(new() { ["ok"] = true, ["payload"] = sampleResult, ["transfer"] = new Dictionary<string, object?> { ["mode"] = "chunked", ["upload_id"] = Guid.NewGuid().ToString(), ["chunk_index"] = 0, ["chunk_count"] = 1 } })),
            ("Q chunked+total", Wrap(new() { ["ok"] = true, ["payload"] = sampleResult, ["transfer"] = new Dictionary<string, object?> { ["mode"] = "chunked", ["upload_id"] = Guid.NewGuid().ToString(), ["chunk_index"] = 0, ["chunk_count"] = 1, ["total_bytes"] = 2 } })),
            ("P full-large", Wrap(new() { ["ok"] = true, ["payload"] = new Dictionary<string, object?> { ["data"] = new string('x', 600_000) }, ["transfer"] = new Dictionary<string, object?> { ["mode"] = "full" } })),
        };
        foreach (var (name, shape) in shapes)
        {
            try
            {
                var payload = JsonSerializer.Serialize(shape);
                var r = await client.RequestAsync(0, "POST", "/nodes/invoke-result", Encoding.UTF8.GetBytes(payload), timeout: TimeSpan.FromSeconds(10));
                Log.Info($"invoke-result shape {name} -> {r.Status} {Snippet(Encoding.UTF8.GetString(r.Body))}");
            }
            catch (Exception ex) { Log.Warn($"invoke-result shape {name} failed: {ex.Message}"); }
        }
        await Task.Delay(3000);
    }

    private static string Snippet(string s) => s[..Math.Min(500, s.Length)];
}
