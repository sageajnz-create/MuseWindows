using System.IO;
using System.Net.WebSockets;
using System.Security.Cryptography;

namespace MusePort.Daemon;

/// <summary>
/// Gateway Noise transport client mirroring the bundle's pZt/SZt:
/// Noise_XX handshake over wss, then protobuf ServiceFrame envelopes
/// chunked into NoiseTransportFrames (65489-byte payloads), AES-GCM
/// encrypted with empty AD, one WebSocket binary message per chunk.
/// </summary>
public sealed class GatewayClient : IDisposable
{
    public sealed record AppResponse(int Status, byte[] Body, List<(string Key, string Value)> Headers);
    public sealed record ServerRequest(long StreamId, string Verb, string Path, byte[] Body);

    private const int ChunkPayloadSize = 65489;
    private ClientWebSocket _ws = new();
    private CipherState _send = new();
    private CipherState _recv = new();
    private readonly object _sendLock = new();
    private readonly object _recvLock = new();
    private readonly object _gate = new();
    private long _nextStreamId = 1;
    private readonly Dictionary<long, (TaskCompletionSource<AppResponse> Tcs, bool FirstResponse)> _pending = new();
    private readonly Dictionary<long, (List<byte> Body, int Status, List<(string, string)> Headers)> _streams = new();
    private readonly Dictionary<long, (Dictionary<int, byte[]> Chunks, int Total)> _assemblies = new();
    private CancellationTokenSource? _loopCts;

    public bool IsConnected => _ws.State == WebSocketState.Open;

    /// <summary>Handler for server→client ApplicationRequests (invokes). Return (status, body).</summary>
    public Func<ServerRequest, Task<(int Status, byte[] Body)>>? OnServerRequest;

    public sealed record InvokeEventInfo(string RequestId, string? NodeId, string Command, System.Text.Json.JsonElement Params);

    /// <summary>Handler for node.invoke.request events arriving on event streams.</summary>
    public Func<InvokeEventInfo, Task>? OnInvokeEvent;

    /// <summary>Raised for chat/subscription events (delta.*, message.*, etc.) as parsed JSON roots.</summary>
    public Action<System.Text.Json.JsonElement>? ChatEvent;

    private readonly HashSet<long> _eventStreams = new();
    private readonly Dictionary<long, System.Text.StringBuilder> _eventBuffers = new();

    public async Task ConnectAsync(string url)
    {
        Log.Info($"gateway ws connect -> {new Uri(url).Host}/v1/noise");
        await _ws.ConnectAsync(new Uri(url), CancellationToken.None);
        Log.Info("gateway ws open; starting Noise XX handshake");

        var hs = new NoiseXX();
        hs.Initialize();
        var clientNonce = RandomNumberGenerator.GetBytes(32);
        var payload1 = new Proto.Writer().Bytes(1, clientNonce).Done();
        var msg1 = hs.WriteMessage1(payload1);
        await SendWsAsync(msg1);
        Log.Info($"handshake msg1 sent ({msg1.Length}b)");

        var msg2 = await RecvWsAsync();
        Log.Info($"handshake msg2 received ({msg2.Length}b)");
        var payload2 = hs.ReadMessage2(msg2);
        Log.Info($"handshake msg2 payload len={payload2.Length} (0 = standard VM path)");

        var msg3 = hs.WriteMessage3(Array.Empty<byte>());
        await SendWsAsync(msg3);
        Log.Info($"handshake msg3 sent ({msg3.Length}b)");

        (_send, _recv) = hs.Split();
        Log.Info("handshake complete; transport split done");
        _loopCts = new CancellationTokenSource();
        _ = Task.Run(() => ReceiveLoopAsync(_loopCts.Token));
    }

    private async Task SendWsAsync(byte[] data)
    {
        await _ws.SendAsync(data, WebSocketMessageType.Binary, true, CancellationToken.None);
    }

    private async Task<byte[]> RecvWsAsync()
    {
        var ms = new MemoryStream();
        var buf = new byte[65536];
        while (true)
        {
            var res = await _ws.ReceiveAsync(buf, CancellationToken.None);
            if (res.MessageType == WebSocketMessageType.Close)
                throw new InvalidOperationException($"gateway closed ws: {res.CloseStatus} {res.CloseStatusDescription}");
            ms.Write(buf, 0, res.Count);
            if (res.EndOfMessage) break;
        }
        return ms.ToArray();
    }

    // ---------- framing ----------

    private void SendEnvelope(int service, byte[] serviceFrameBytes)
    {
        var envelope = new Proto.Writer().Enum(1, service).Bytes(2, serviceFrameBytes).Done();
        var chunkId = BitConverter.ToInt64(RandomNumberGenerator.GetBytes(8));
        var chunks = new List<byte[]>();
        if (envelope.Length == 0)
        {
            chunks.Add(ChunkFrame(chunkId, 0, 1, Array.Empty<byte>()));
        }
        else
        {
            var total = (int)Math.Ceiling(envelope.Length / (double)ChunkPayloadSize);
            for (var i = 0; i < total; i++)
            {
                var slice = envelope.AsSpan(i * ChunkPayloadSize, Math.Min(ChunkPayloadSize, envelope.Length - i * ChunkPayloadSize)).ToArray();
                chunks.Add(ChunkFrame(chunkId, i, total, slice));
            }
        }
        lock (_sendLock)
        {
            foreach (var chunk in chunks)
            {
                var ct = _send.Encrypt(Array.Empty<byte>(), chunk);
                _ws.SendAsync(ct, WebSocketMessageType.Binary, true, CancellationToken.None).GetAwaiter().GetResult();
            }
        }
    }

    private static byte[] ChunkFrame(long chunkId, int index, int total, byte[] payload)
    {
        return new Proto.Writer()
            .Int64(1, chunkId)
            .UInt32(2, (uint)index)
            .UInt32(3, (uint)total)
            .Bytes(4, payload)
            .Done();
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        try
        {
            while (_ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var msg = await RecvWsLoopAsync(ct);
                if (msg is null) break;
                byte[] pt;
                lock (_recvLock) pt = _recv.Decrypt(Array.Empty<byte>(), msg);
                var chunk = new Proto.Reader(pt);
                var chunkId = unchecked((long)chunk.Varint(1));
                var index = (int)chunk.Varint(2);
                var total = (int)chunk.Varint(3, 1);
                var payload = chunk.Bytes(4);
                byte[]? assembled = null;
                lock (_gate)
                {
                    if (!_assemblies.TryGetValue(chunkId, out var asm))
                    {
                        asm = (new Dictionary<int, byte[]>(), total);
                        _assemblies[chunkId] = asm;
                    }
                    asm.Chunks[index] = payload;
                    if (asm.Chunks.Count == asm.Total)
                    {
                        assembled = asm.Chunks.OrderBy(kv => kv.Key).SelectMany(kv => kv.Value).ToArray();
                        _assemblies.Remove(chunkId);
                    }
                }
                if (assembled is not null)
                    await DispatchEnvelopeAsync(assembled);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"gateway receive loop ended: {ex.Message}");
        }
    }

    private async Task<byte[]?> RecvWsLoopAsync(CancellationToken ct)
    {
        var ms = new MemoryStream();
        var buf = new byte[65536];
        while (true)
        {
            var res = await _ws.ReceiveAsync(buf, ct);
            if (res.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buf, 0, res.Count);
            if (res.EndOfMessage) break;
        }
        return ms.ToArray();
    }

    private async Task DispatchEnvelopeAsync(byte[] envelopeBytes)
    {
        var env = new Proto.Reader(envelopeBytes);
        var frameBytes = env.Bytes(1); // ServiceResponse.payload
        if (frameBytes.Length == 0) return;
        var frame = new Proto.Reader(frameBytes);
        var streamId = unchecked((long)frame.Varint(1));
        Log.Net($"frame stream={streamId} hasReq={frame.Has(2)} hasResp={frame.Has(3)} hasChunk={frame.Has(4)} hasReset={frame.Has(5)}");

        if (frame.Has(3) || frame.Has(4))
        {
            int status = -1;
            List<(string, string)> headers = new();
            byte[] data = Array.Empty<byte>();
            var end = false;
            if (frame.Has(3))
            {
                var ar = new Proto.Reader(frame.Bytes(3));
                status = (int)ar.Varint(1);
                data = ar.Bytes(3);
                end = ar.Varint(4) == 1;
                foreach (var hb in ar.AllBytes(2))
                {
                    var hr = new Proto.Reader(hb);
                    headers.Add((hr.Str(1), hr.Str(2)));
                }
            }
            else
            {
                var bc = new Proto.Reader(frame.Bytes(4));
                data = bc.Bytes(1);
                end = bc.Varint(2) == 1;
                if (_eventStreams.Contains(streamId))
                {
                    var text = System.Text.Encoding.UTF8.GetString(data);
                    lock (_gate)
                    {
                        if (!_eventBuffers.TryGetValue(streamId, out var buf))
                            _eventBuffers[streamId] = buf = new System.Text.StringBuilder();
                        buf.Append(text);
                    }
                    _ = ProcessEventBufferAsync(streamId);
                    return;
                }
                var preview = System.Text.Encoding.UTF8.GetString(data);
                Log.Net($"bodychunk stream={streamId} len={data.Length} end={end} data={preview[..Math.Min(300, preview.Length)]}");
            }
            CompleteStream(streamId, status, headers, data, end);
            return;
        }

        if (frame.Has(5))
        {
            var reset = new Proto.Reader(frame.Bytes(5));
            Log.Warn($"gateway stream {streamId} reset code={reset.Varint(1)} reason={reset.Str(2)}");
            CompleteStream(streamId, 0, new List<(string, string)>(), Array.Empty<byte>(), true);
            return;
        }

        if (frame.Has(2))
        {
            var ar = new Proto.Reader(frame.Bytes(2));
            var req = new ServerRequest(streamId, ar.Str(1), ar.Str(2), ar.Bytes(4));
            Log.Net($"gateway server-request stream={streamId} verb={req.Verb} path={req.Path} bodyLen={req.Body.Length}");
            int status = 200; byte[] respBody = Array.Empty<byte>();
            if (OnServerRequest is not null)
            {
                try { (status, respBody) = await OnServerRequest(req); }
                catch (Exception ex)
                {
                    Log.Warn($"server-request handler failed: {ex.Message}");
                    status = 500;
                }
            }
            var respFrame = new Proto.Writer()
                .Int64(1, streamId)
                .Bytes(3, new Proto.Writer()
                    .UInt32(1, (uint)status)
                    .Bytes(3, respBody)
                    .Bool(4, true)
                    .Done())
                .Done();
            SendEnvelope(0, respFrame);
        }
    }

    private async Task ProcessEventBufferAsync(long streamId)
    {
        while (true)
        {
            string? json = null;
            lock (_gate)
            {
                if (!_eventBuffers.TryGetValue(streamId, out var buf) || buf.Length == 0) return;
                var text = buf.ToString();
                var end = FindJsonEnd(text);
                if (end <= 0) return; // incomplete; wait for more chunks
                json = text[..end];
                buf.Remove(0, end);
                while (buf.Length > 0 && char.IsWhiteSpace(buf[0])) buf.Remove(0, 1);
            }
            if (json is null) return;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                var root = doc.RootElement;
                var method = root.TryGetProperty("method", out var m) ? m.GetString() : null;
                if (method != "node.invoke.request")
                {
                    if (root.TryGetProperty("event", out var ev) && ev.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        var evName = ev.GetString();
                        if (evName is "delta.message_start" or "delta.message_done" or "message.assistant" or "message.user")
                        {
                            var mid = root.TryGetProperty("payload", out var pl) && pl.ValueKind == System.Text.Json.JsonValueKind.Object
                                && pl.TryGetProperty("message_id", out var mv) ? mv.GetString() : null;
                            var sess = root.TryGetProperty("payload", out var pl2) && pl2.ValueKind == System.Text.Json.JsonValueKind.Object
                                && pl2.TryGetProperty("session_id", out var sv) ? sv.GetString() : null;
                            Log.Net($"chat event {evName} message_id={mid} session_id={sess}");
                        }
                        try { ChatEvent?.Invoke(root.Clone()); } catch (Exception ex) { Log.Warn($"chat event handler failed: {ex.Message}"); }
                    }
                    continue;
                }
                var p = root.TryGetProperty("params", out var par) ? par.Clone() : default;
                var requestId = (p.TryGetProperty("request_id", out var rid) ? rid.GetString() : null)
                    ?? (root.TryGetProperty("id", out var idv) ? idv.GetString() : null) ?? "";
                var nodeId = p.TryGetProperty("node_id", out var nid) ? nid.GetString() : null;
                var command = p.TryGetProperty("command", out var c) ? c.GetString() ?? "" : "";
                var invokeParams = p.TryGetProperty("params", out var ip) ? ip.Clone() : default;
                Log.Net($"invoke event: request_id={requestId} node_id={nodeId} command={command} paramsKeys=[{(invokeParams.ValueKind == System.Text.Json.JsonValueKind.Object ? string.Join(",", invokeParams.EnumerateObject().Select(x => x.Name)) : invokeParams.ValueKind.ToString())}]");
                if (OnInvokeEvent is not null)
                    await OnInvokeEvent(new InvokeEventInfo(requestId, nodeId, command, invokeParams));
            }
            catch (Exception ex)
            {
                Log.Warn($"invoke event parse/handler failed: {ex.Message}");
            }
        }
    }

    private static int FindJsonEnd(string text)
    {
        var depth = 0;
        var inStr = false;
        var esc = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (esc) { esc = false; continue; }
            if (ch == '\\' && inStr) { esc = true; continue; }
            if (ch == '"') { inStr = !inStr; continue; }
            if (inStr) continue;
            if (ch == '{' || ch == '[') depth++;
            else if (ch == '}' || ch == ']')
            {
                depth--;
                if (depth == 0) return i + 1;
            }
        }
        return -1;
    }

    private void CompleteStream(long streamId, int status, List<(string, string)> headers, byte[] data, bool end)
    {
        TaskCompletionSource<AppResponse>? tcs = null;
        lock (_gate)
        {
            if (!_streams.TryGetValue(streamId, out var st))
                _streams[streamId] = st = (new List<byte>(), -1, new List<(string, string)>());
            if (status >= 0) st.Status = status;
            st.Headers.AddRange(headers);
            st.Body.AddRange(data);
            var shouldComplete = end;
            if (!shouldComplete && status >= 0 && _pending.TryGetValue(streamId, out var pend) && pend.FirstResponse)
                shouldComplete = true;
            if (shouldComplete)
            {
                if (_pending.TryGetValue(streamId, out var p))
                {
                    _pending.Remove(streamId);
                    var final = new AppResponse(st.Status < 0 ? 200 : st.Status, st.Body.ToArray(), st.Headers);
                    _streams.Remove(streamId);
                    p.Tcs.TrySetResult(final);
                }
                else _streams.Remove(streamId);
            }
        }
    }

    public async Task<AppResponse> RequestAsync(int service, string verb, string path, byte[] body,
        List<(string, string)>? headers = null, TimeSpan? timeout = null, bool completeOnFirstResponse = false, bool eventStream = false)
    {
        long streamId;
        lock (_gate) streamId = _nextStreamId++;
        var tcs = new TaskCompletionSource<AppResponse>();
        lock (_gate)
        {
            _pending[streamId] = (tcs, completeOnFirstResponse);
            if (eventStream) _eventStreams.Add(streamId);
        }

        var reqWriter = new Proto.Writer().String(1, verb).String(2, path);
        var hdrs = headers is not null ? new List<(string, string)>(headers) : new List<(string, string)>();
        if (body.Length > 0 && !hdrs.Any(h => h.Item1.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)))
            hdrs.Add(("Content-Type", "application/json"));
        foreach (var (k, v) in hdrs)
            reqWriter.Bytes(3, new Proto.Writer().String(1, k).String(2, v).Done());
        reqWriter.Bytes(4, body).Bool(5, true);
        var frame = new Proto.Writer()
            .Int64(1, streamId)
            .Bytes(2, reqWriter.Done())
            .Done();
        SendEnvelope(service, frame);

        var completed = await Task.WhenAny(tcs.Task, Task.Delay(timeout ?? TimeSpan.FromSeconds(30)));
        if (completed != tcs.Task)
        {
            lock (_gate) _pending.Remove(streamId);
            throw new TimeoutException($"gateway request {verb} {path} timed out");
        }
        return await tcs.Task;
        // (stream entry cleaned up in CompleteStream)
    }

    public void Dispose()
    {
        try { _loopCts?.Cancel(); } catch { }
        try { _ws.Dispose(); } catch { }
    }
}
