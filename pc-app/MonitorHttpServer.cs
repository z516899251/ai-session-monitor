using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Web;

namespace AISessionMonitor;

/// <summary>
/// 轻量原生 HTTP/1.1 + SSE 实时推送服务 + UDP 局域网自动发现（基于 TcpListener，普通用户权限零 UAC 即可绑定 0.0.0.0 任意端口）
/// 完全兼容现有 Android「AI会话哨兵」App 的全部协议端点。
/// </summary>
public sealed class MonitorHttpServer
{
    public sealed class HttpReqContext
    {
        public string Method { get; init; } = "GET";
        public string Path { get; init; } = "/";
        public Dictionary<string, string> Query { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string Body { get; init; } = "";
        public byte[] InitialBodyBytes { get; init; } = Array.Empty<byte>();
        public long? ContentLength { get; init; }
        public bool IsChunked { get; init; }
        public IPAddress RemoteAddress { get; init; } = IPAddress.Loopback;
        public bool IsLoopback => IPAddress.IsLoopback(RemoteAddress) ||
                                  RemoteAddress.ToString() is "::ffff:127.0.0.1" or "127.0.0.1" or "::1";
    }

    private sealed class SseClient : IDisposable
    {
        public Guid Id { get; } = Guid.NewGuid();
        public TcpClient Tcp { get; }
        public NetworkStream Stream { get; }
        public string RemoteIp { get; }
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private int _disposed;

        public SseClient(TcpClient tcp, NetworkStream stream, string remoteIp)
        {
            Tcp = tcp;
            Stream = stream;
            RemoteIp = remoteIp;
        }

        public async Task<bool> SendRawAsync(string text, CancellationToken ct)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            try
            {
                await _writeLock.WaitAsync(ct);
                try
                {
                    if (Volatile.Read(ref _disposed) != 0 || !Tcp.Connected) return false;
                    var bytes = Encoding.UTF8.GetBytes(text);
                    await Stream.WriteAsync(bytes, 0, bytes.Length, ct);
                    await Stream.FlushAsync(ct);
                    return true;
                }
                finally
                {
                    _writeLock.Release();
                }
            }
            catch
            {
                return false;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { Stream.Dispose(); } catch { }
            try { Tcp.Dispose(); } catch { }
            try { _writeLock.Dispose(); } catch { }
        }
    }

    private readonly MonitorEngine _engine;
    private readonly Action<string> _log;

    private TcpListener? _tcpListener;
    private UdpClient? _udpClient;
    private CancellationTokenSource? _cts;
    private readonly ConcurrentDictionary<Guid, SseClient> _sseClients = new();
    private System.Threading.Timer? _heartbeatTimer;

    public int ListeningPort { get; private set; }
    public int UdpPort { get; private set; }
    public bool IsRunning => _tcpListener != null;
    public int ConnectedClientCount => _sseClients.Count;

    public event Action? ClientsChanged;

    public MonitorHttpServer(MonitorEngine engine, Action<string> log)
    {
        _engine = engine;
        _log = log;
    }

    /// <summary>启动 TCP 和 UDP 服务，loopbackOnly 使测试端口仅对本机可见。</summary>
    public void Start(int tcpPort, int udpPort, bool loopbackOnly = false)
    {
        Stop();

        ListeningPort = tcpPort;
        UdpPort = udpPort;
        _cts = new CancellationTokenSource();

        // 两个监听端口共用绑定地址，避免把合成配对码暴露给局域网。
        var bindAddress = loopbackOnly ? IPAddress.Loopback : IPAddress.Any;
        var listener = new TcpListener(bindAddress, tcpPort);
        listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        listener.Start();
        _tcpListener = listener;

        _ = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));

        try
        {
            var udp = new UdpClient();
            udp.ExclusiveAddressUse = false;
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(bindAddress, udpPort));
            udp.EnableBroadcast = true;
            _udpClient = udp;
            _ = Task.Run(() => UdpDiscoveryLoopAsync(udp, _cts.Token));
            _log($"UDP 局域网自动发现已监听 {bindAddress}:{udpPort}");
        }
        catch (Exception ex)
        {
            _log($"UDP 自动发现端口 {udpPort} 绑定失败（不影响手动填 IP 连接）：{ex.Message}");
        }

        _heartbeatTimer = new System.Threading.Timer(_ => _ = SendHeartbeatsAsync(), null, 15000, 15000);
    }

    public void Stop()
    {
        _heartbeatTimer?.Dispose();
        _heartbeatTimer = null;

        try { _cts?.Cancel(); } catch { }

        try { _tcpListener?.Stop(); } catch { }
        _tcpListener = null;

        try { _udpClient?.Close(); _udpClient?.Dispose(); } catch { }
        _udpClient = null;

        foreach (var kv in _sseClients)
        {
            if (_sseClients.TryRemove(kv.Key, out var client))
            {
                client.Dispose();
            }
        }
        ClientsChanged?.Invoke();

        _cts?.Dispose();
        _cts = null;
    }

    public void BroadcastSse(string eventName, object dataObj, long? id = null)
    {
        if (_sseClients.IsEmpty) return;
        var frame = FormatSseFrame(eventName, dataObj, id);
        var ct = _cts?.Token ?? CancellationToken.None;
        _ = Task.Run(async () =>
        {
            foreach (var kv in _sseClients.ToArray())
            {
                bool ok = await kv.Value.SendRawAsync(frame, ct);
                if (!ok)
                {
                    RemoveClient(kv.Key);
                }
            }
        });
    }

    private async Task SendHeartbeatsAsync()
    {
        if (_sseClients.IsEmpty) return;
        var ping = $": ping {DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}\n\n";
        var ct = _cts?.Token ?? CancellationToken.None;
        foreach (var kv in _sseClients.ToArray())
        {
            bool ok = await kv.Value.SendRawAsync(ping, ct);
            if (!ok)
            {
                RemoveClient(kv.Key);
            }
        }
    }

    private void RemoveClient(Guid id)
    {
        if (_sseClients.TryRemove(id, out var client))
        {
            var ip = client.RemoteIp;
            client.Dispose();
            _log($"手机断开 SSE 连接 ({ip})，当前在线 {_sseClients.Count} 台");
            ClientsChanged?.Invoke();
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient tcp;
            try
            {
                tcp = await listener.AcceptTcpClientAsync(ct);
            }
            catch
            {
                break;
            }
            _ = Task.Run(() => HandleTcpClientAsync(tcp, ct), ct);
        }
    }

    private async Task HandleTcpClientAsync(TcpClient tcp, CancellationToken ct)
    {
        tcp.NoDelay = true;
        var remoteIp = (tcp.Client.RemoteEndPoint as IPEndPoint)?.Address ?? IPAddress.Loopback;
        var stream = tcp.GetStream();
        bool keepAliveAsSse = false;

        try
        {
            var req = await ReadHttpRequestAsync(stream, remoteIp, ct);
            if (req == null) return;

            if (req.Method.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                await WriteResponseAsync(stream, 204, "No Content", "text/plain", "", ct);
                return;
            }

            // 1. 公开基础状态页
            if (req.Method == "GET" && req.Path == "/")
            {
                if (!req.IsLoopback && !_engine.CheckPin(req))
                {
                    var lockedHtml = "<!doctype html><meta charset=\"utf-8\"><body style=\"background:#0b0f17;color:#e6edf6;font-family:sans-serif;padding:24px;\"><h2>AI 会话哨兵服务在线</h2><p>请在手机 App 中输入电脑端显示的 6 位配对码进行连接。</p></body>";
                    await WriteResponseAsync(stream, 200, "OK", "text/html; charset=utf-8", lockedHtml, ct);
                    return;
                }
                await WriteResponseAsync(stream, 200, "OK", "text/html; charset=utf-8", _engine.RenderStatusHtml(), ct);
                return;
            }

            // 2. 轻量健康检查（不暴露私密会话内容）
            if (req.Method == "GET" && req.Path == "/api/health")
            {
                var health = _engine.BuildHealthPayload(req.IsLoopback);
                await WriteJsonAsync(stream, 200, health, ct);
                return;
            }

            // 3. 本机专属内部接口（兼容原有反重力技能热刷新凭证 / 配置云中继 / 远程状态）
            if (req.Path == "/api/internal/refresh-ag" && req.Method == "POST")
            {
                if (!req.IsLoopback)
                {
                    await WriteJsonAsync(stream, 403, new { ok = false, error = "Loopback only" }, ct);
                    return;
                }
                var respObj = await _engine.HandleInternalRefreshAgAsync(req.Body);
                await WriteJsonAsync(stream, 200, respObj, ct);
                return;
            }

            if (req.Path == "/api/internal/config-cloud" && req.Method == "POST")
            {
                if (!req.IsLoopback)
                {
                    await WriteJsonAsync(stream, 403, new { ok = false, error = "Loopback only" }, ct);
                    return;
                }
                var respObj = await _engine.HandleInternalConfigCloudAsync(req.Body);
                await WriteJsonAsync(stream, 200, respObj, ct);
                return;
            }

            if (req.Path == "/api/internal/shutdown" && req.Method == "POST")
            {
                if (!req.IsLoopback)
                {
                    await WriteJsonAsync(stream, 403, new { ok = false, error = "Loopback only" }, ct);
                    return;
                }
                await WriteJsonAsync(stream, 200, new { ok = true, message = "Stopping monitor" }, ct);
                _engine.RequestStopFromApi();
                return;
            }

            // 4. 需 PIN 鉴权的业务 API
            if (!_engine.CheckPin(req))
            {
                await WriteJsonAsync(stream, 401, new { ok = false, error = "配对码错误，请核对电脑端显示的 6 位配对码" }, ct);
                return;
            }

            if (req.Method == "GET" && req.Path == "/api/state")
            {
                var statePayload = _engine.BuildFullStatePayload(null);
                await WriteJsonAsync(stream, 200, statePayload, ct);
                return;
            }

            if (req.Method == "GET" && req.Path == "/api/sessions")
            {
                string src = req.Query.TryGetValue("source", out var sVal) ? sVal : "all";
                int lim = req.Query.TryGetValue("limit", out var lVal) && int.TryParse(lVal, out var lv) ? lv : 100;
                var listPayload = await _engine.GetSessionsListAsync(src, lim);
                await WriteJsonAsync(stream, 200, listPayload, ct);
                return;
            }

            if (req.Method == "GET" && req.Path == "/api/session/messages")
            {
                string src = req.Query.TryGetValue("source", out var sVal) ? sVal : "";
                string sid = req.Query.TryGetValue("id", out var idVal) ? idVal : "";
                int lim = req.Query.TryGetValue("limit", out var lVal) && int.TryParse(lVal, out var lv) ? lv : 80;
                var detailPayload = await _engine.GetSessionMessagesAsync(src, sid, lim);
                await WriteJsonAsync(stream, 200, detailPayload, ct);
                return;
            }

            if (req.Method == "GET" && req.Path == "/api/media")
            {
                string mid = req.Query.TryGetValue("id", out var idVal) ? idVal : "";
                var (ok, bytes, contentType, err) = _engine.GetCompressedMedia(mid);
                if (!ok || bytes == null)
                {
                    await WriteJsonAsync(stream, 404, new { ok = false, error = err }, ct);
                    return;
                }
                await WriteBinaryResponseAsync(stream, 200, "OK", contentType, bytes, "private, max-age=3600", ct);
                return;
            }

            if (req.Method == "POST" && req.Path == "/api/test-push")
            {
                var resObj = _engine.TriggerTestPushFromBody(req.Body);
                await WriteJsonAsync(stream, 200, resObj, ct);
                return;
            }

            if (req.Method == "POST" && req.Path == "/api/upload")
            {
                if (!_engine.Config.AllowRemoteReply)
                {
                    await WriteJsonAsync(stream, 403, new
                    {
                        ok = false,
                        error = "电脑端未开启「允许手机远程回复」开关，请先在电脑端勾选开启"
                    }, ct);
                    return;
                }

                string rawName = req.Query.TryGetValue("name", out var qName) && !string.IsNullOrWhiteSpace(qName)
                    ? qName
                    : (req.Headers.TryGetValue("x-file-name", out var hName) && !string.IsNullOrWhiteSpace(hName)
                        ? Uri.UnescapeDataString(hName)
                        : "attachment.bin");
                string rawMime = req.Query.TryGetValue("mime", out var qMime) && !string.IsNullOrWhiteSpace(qMime)
                    ? qMime
                    : (req.Headers.TryGetValue("x-file-mime", out var hMime) && !string.IsNullOrWhiteSpace(hMime)
                        ? hMime
                        : (req.Headers.TryGetValue("content-type", out var ctHdr) ? ctHdr.Split(';')[0].Trim() : "application/octet-stream"));

                if (req.Headers.TryGetValue("expect", out var expHdr) &&
                    expHdr.Contains("100-continue", StringComparison.OrdinalIgnoreCase))
                {
                    var contBytes = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
                    await stream.WriteAsync(contBytes, 0, contBytes.Length, ct);
                    await stream.FlushAsync(ct);
                }

                var (ok, attachment, err) = await _engine.SaveUploadedAttachmentAsync(
                    rawName,
                    rawMime,
                    (destStream, copyCt) => CopyRequestBodyToStreamAsync(stream, req, destStream, copyCt),
                    ct);

                if (!ok || attachment == null)
                {
                    await WriteJsonAsync(stream, 400, new { ok = false, error = string.IsNullOrEmpty(err) ? "附件上传失败" : err }, ct);
                    return;
                }
                await WriteJsonAsync(stream, 200, new { ok = true, attachment }, ct);
                return;
            }

            if (req.Method == "POST" && req.Path == "/api/reply")
            {
                var resObj = await _engine.HandleRemoteReplyFromBodyAsync(req.Body);
                int statusCode = resObj.Ok ? 200 : (resObj.StatusCode >= 400 ? resObj.StatusCode : 502);
                await WriteJsonAsync(stream, statusCode, resObj, ct);
                return;
            }

            if (req.Method == "POST" && req.Path == "/api/session/control")
            {
                var resObj = await _engine.HandleSessionControlFromBodyAsync(req.Body);
                int statusCode = resObj.Ok ? 200 : (resObj.StatusCode >= 400 ? resObj.StatusCode : 502);
                await WriteJsonAsync(stream, statusCode, resObj, ct);
                return;
            }

            // 5. SSE 实时推送长连接（支持 ?since=<seq> 或 Last-Event-ID 断线补发）
            if (req.Method == "GET" && req.Path == "/api/events")
            {
                long sinceSeq = 0;
                if (req.Query.TryGetValue("since", out var sVal) && long.TryParse(sVal, out var parsedQ))
                {
                    sinceSeq = Math.Max(0, parsedQ);
                }
                else if (req.Headers.TryGetValue("last-event-id", out var lVal) && long.TryParse(lVal, out var parsedH))
                {
                    sinceSeq = Math.Max(0, parsedH);
                }

                var headerStr =
                    "HTTP/1.1 200 OK\r\n" +
                    "Content-Type: text/event-stream; charset=utf-8\r\n" +
                    "Cache-Control: no-cache, no-transform\r\n" +
                    "Connection: close\r\n" +
                    "Access-Control-Allow-Origin: *\r\n" +
                    "X-Accel-Buffering: no\r\n\r\n";
                var headerBytes = Encoding.ASCII.GetBytes(headerStr);
                await stream.WriteAsync(headerBytes, 0, headerBytes.Length, ct);
                await stream.FlushAsync(ct);

                var client = new SseClient(tcp, stream, remoteIp.ToString());
                _sseClients[client.Id] = client;
                keepAliveAsSse = true;

                _log($"手机已连接 SSE 实时推送 ({client.RemoteIp}, since={sinceSeq})，当前在线 {_sseClients.Count} 台");
                ClientsChanged?.Invoke();

                var missed = _engine.GetMissedEvents(sinceSeq);
                var snapshot = _engine.BuildFullStatePayload(missed);
                var snapFrame = FormatSseFrame("snapshot", snapshot, _engine.LatestSeq);

                if (!await client.SendRawAsync(snapFrame, ct))
                {
                    RemoveClient(client.Id);
                    return;
                }

                // 挂起监听客户端主动断开
                var probeBuf = new byte[16];
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        int n = await stream.ReadAsync(probeBuf, 0, probeBuf.Length, ct);
                        if (n <= 0) break;
                    }
                }
                catch
                {
                    // 客户端断开或服务停止
                }
                finally
                {
                    RemoveClient(client.Id);
                }
                return;
            }

            await WriteJsonAsync(stream, 404, new { ok = false, error = "Not Found" }, ct);
        }
        catch
        {
            // 忽略异常连接
        }
        finally
        {
            if (!keepAliveAsSse)
            {
                try { stream.Dispose(); } catch { }
                try { tcp.Dispose(); } catch { }
            }
        }
    }

    private static async Task<HttpReqContext?> ReadHttpRequestAsync(NetworkStream stream, IPAddress remoteIp, CancellationToken ct)
    {
        using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readTimeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
        var token = readTimeoutCts.Token;

        var rawBuf = new MemoryStream();
        var chunk = new byte[4096];
        int headerEnd = -1;

        while (headerEnd < 0 && rawBuf.Length < 32768)
        {
            int n = await stream.ReadAsync(chunk, 0, chunk.Length, token);
            if (n <= 0) return null;
            rawBuf.Write(chunk, 0, n);

            var data = rawBuf.GetBuffer();
            int len = (int)rawBuf.Length;
            for (int i = Math.Max(0, len - n - 3); i <= len - 4; i++)
            {
                if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                {
                    headerEnd = i;
                    break;
                }
            }
        }

        if (headerEnd < 0) return null;

        var allBytes = rawBuf.ToArray();
        var headerText = Encoding.ASCII.GetString(allBytes, 0, headerEnd);
        var lines = headerText.Split("\r\n");
        if (lines.Length == 0) return null;

        var reqLine = lines[0].Split(' ');
        if (reqLine.Length < 2) return null;

        var method = reqLine[0].Trim().ToUpperInvariant();
        var rawTarget = reqLine[1].Trim();

        var pathOnly = rawTarget;
        var queryStr = "";
        int qIdx = rawTarget.IndexOf('?');
        if (qIdx >= 0)
        {
            pathOnly = rawTarget[..qIdx];
            queryStr = rawTarget[(qIdx + 1)..];
        }

        var ctxHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            var key = lines[i][..colon].Trim();
            var val = lines[i][(colon + 1)..].Trim();
            ctxHeaders[key] = val;
        }

        int bodyStart = headerEnd + 4;
        byte[] initialBodyBytes = allBytes.Length > bodyStart
            ? allBytes[bodyStart..]
            : Array.Empty<byte>();

        long? parsedContentLength = null;
        if (ctxHeaders.TryGetValue("content-length", out var clStr) &&
            long.TryParse(clStr.Trim(), out var clVal) && clVal >= 0)
        {
            parsedContentLength = clVal;
        }
        bool isChunked = ctxHeaders.TryGetValue("transfer-encoding", out var teHdr) &&
                         teHdr.Contains("chunked", StringComparison.OrdinalIgnoreCase);

        bool isRawStreamingUpload = method == "POST" && pathOnly == "/api/upload";
        string bodyText = "";

        if (!isRawStreamingUpload)
        {
            var bodyBytes = new MemoryStream();
            if (initialBodyBytes.Length > 0)
            {
                bodyBytes.Write(initialBodyBytes, 0, initialBodyBytes.Length);
            }

            if (parsedContentLength.HasValue && parsedContentLength.Value > 0)
            {
                long contentLen = Math.Min(parsedContentLength.Value, 1024 * 1024);
                while (bodyBytes.Length < contentLen)
                {
                    int need = (int)Math.Min(chunk.Length, contentLen - bodyBytes.Length);
                    int n = await stream.ReadAsync(chunk, 0, need, token);
                    if (n <= 0) break;
                    bodyBytes.Write(chunk, 0, n);
                }
                bodyText = Encoding.UTF8.GetString(bodyBytes.ToArray());
            }
            else if (isChunked)
            {
                bodyText = await ReadChunkedBodyAsync(stream, bodyBytes.ToArray(), token);
            }
        }

        var ctx = new HttpReqContext
        {
            Method = method,
            Path = pathOnly,
            Body = bodyText,
            InitialBodyBytes = isRawStreamingUpload ? initialBodyBytes : Array.Empty<byte>(),
            ContentLength = parsedContentLength,
            IsChunked = isChunked,
            RemoteAddress = remoteIp
        };

        foreach (var kv in ctxHeaders)
        {
            ctx.Headers[kv.Key] = kv.Value;
        }

        if (!string.IsNullOrEmpty(queryStr))
        {
            var parsed = HttpUtility.ParseQueryString(queryStr);
            foreach (var key in parsed.AllKeys)
            {
                if (key != null) ctx.Query[key] = parsed[key] ?? "";
            }
        }

        return ctx;
    }

    private sealed class StreamingBodyReader
    {
        private readonly NetworkStream _stream;
        private readonly byte[] _initial;
        private int _initPos;
        private readonly byte[] _buf = new byte[65536];
        private int _bufPos;
        private int _bufLen;

        public StreamingBodyReader(NetworkStream stream, byte[] initial)
        {
            _stream = stream;
            _initial = initial;
        }

        private async Task<int> FillBufferAsync(CancellationToken ct)
        {
            if (_bufPos < _bufLen) return _bufLen - _bufPos;
            if (_initPos < _initial.Length)
            {
                int copy = Math.Min(_buf.Length, _initial.Length - _initPos);
                Buffer.BlockCopy(_initial, _initPos, _buf, 0, copy);
                _initPos += copy;
                _bufPos = 0;
                _bufLen = copy;
                return copy;
            }
            using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            idleCts.CancelAfter(TimeSpan.FromSeconds(60));
            int n = await _stream.ReadAsync(_buf, 0, _buf.Length, idleCts.Token);
            _bufPos = 0;
            _bufLen = Math.Max(0, n);
            return _bufLen;
        }

        public async Task<string> ReadLineAsync(CancellationToken ct)
        {
            var sb = new StringBuilder(32);
            while (sb.Length < 4096)
            {
                if (_bufPos >= _bufLen)
                {
                    int got = await FillBufferAsync(ct);
                    if (got <= 0) throw new EndOfStreamException("分块上传流意外中断");
                }
                byte b = _buf[_bufPos++];
                if (b == '\n')
                {
                    if (sb.Length > 0 && sb[^1] == '\r') sb.Length--;
                    return sb.ToString();
                }
                sb.Append((char)b);
            }
            throw new InvalidOperationException("分块头部行过长");
        }

        public async Task CopyExactAsync(Stream dest, long count, CancellationToken ct)
        {
            long remaining = count;
            while (remaining > 0)
            {
                if (_bufPos >= _bufLen)
                {
                    int got = await FillBufferAsync(ct);
                    if (got <= 0) throw new EndOfStreamException("上传连接意外中断，文件未传输完整");
                }
                int take = (int)Math.Min(remaining, _bufLen - _bufPos);
                await dest.WriteAsync(_buf, _bufPos, take, ct);
                _bufPos += take;
                remaining -= take;
            }
        }
    }

    private static async Task<long> CopyRequestBodyToStreamAsync(
        NetworkStream stream,
        HttpReqContext req,
        Stream dest,
        CancellationToken ct)
    {
        if (req.IsChunked)
        {
            var reader = new StreamingBodyReader(stream, req.InitialBodyBytes);
            long total = 0;
            while (true)
            {
                var line = await reader.ReadLineAsync(ct);
                var hex = line.Split(';')[0].Trim();
                if (!long.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out long chunkLen) || chunkLen < 0)
                {
                    throw new InvalidOperationException("分块上传编码格式无效");
                }
                if (chunkLen == 0)
                {
                    // 消费末尾 trailer 直到空行
                    while (true)
                    {
                        var trailer = await reader.ReadLineAsync(ct);
                        if (trailer.Length == 0) break;
                    }
                    break;
                }
                await reader.CopyExactAsync(dest, chunkLen, ct);
                total += chunkLen;
                // 消费每个 chunk 末尾的 CRLF
                await reader.ReadLineAsync(ct);
            }
            await dest.FlushAsync(ct);
            return total;
        }

        if (req.ContentLength.HasValue)
        {
            long expected = req.ContentLength.Value;
            if (expected <= 0) return 0;

            long written = 0;
            if (req.InitialBodyBytes.Length > 0)
            {
                int first = (int)Math.Min(expected, req.InitialBodyBytes.Length);
                await dest.WriteAsync(req.InitialBodyBytes, 0, first, ct);
                written += first;
            }

            var buf = new byte[65536];
            while (written < expected)
            {
                int need = (int)Math.Min(buf.Length, expected - written);
                using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                idleCts.CancelAfter(TimeSpan.FromSeconds(60));
                int n = await stream.ReadAsync(buf, 0, need, idleCts.Token);
                if (n <= 0)
                {
                    throw new EndOfStreamException("上传连接意外中断，文件未传输完整");
                }
                await dest.WriteAsync(buf, 0, n, ct);
                written += n;
            }
            await dest.FlushAsync(ct);
            return written;
        }

        if (req.InitialBodyBytes.Length > 0)
        {
            await dest.WriteAsync(req.InitialBodyBytes, 0, req.InitialBodyBytes.Length, ct);
            await dest.FlushAsync(ct);
            return req.InitialBodyBytes.Length;
        }
        return 0;
    }

    private static async Task<string> ReadChunkedBodyAsync(NetworkStream stream, byte[] alreadyRead, CancellationToken ct)
    {
        var raw = new MemoryStream();
        raw.Write(alreadyRead, 0, alreadyRead.Length);
        var decoded = new MemoryStream();
        var tmp = new byte[4096];

        // 简易 chunked 读取（面向小型 JSON 控制请求）
        while (raw.Length < 512 * 1024)
        {
            var txt = Encoding.UTF8.GetString(raw.ToArray());
            if (txt.Contains("\r\n0\r\n\r\n", StringComparison.Ordinal) || txt.StartsWith("0\r\n\r\n", StringComparison.Ordinal))
            {
                break;
            }
            int n = await stream.ReadAsync(tmp, 0, tmp.Length, ct);
            if (n <= 0) break;
            raw.Write(tmp, 0, n);
        }

        var buf = raw.ToArray();
        int pos = 0;
        while (pos < buf.Length)
        {
            int crlf = IndexOfCrlf(buf, pos);
            if (crlf < 0) break;
            var sizeHex = Encoding.ASCII.GetString(buf, pos, crlf - pos).Split(';')[0].Trim();
            if (!int.TryParse(sizeHex, System.Globalization.NumberStyles.HexNumber, null, out int chunkLen) || chunkLen <= 0)
            {
                break;
            }
            pos = crlf + 2;
            int copyLen = Math.Min(chunkLen, buf.Length - pos);
            if (copyLen > 0) decoded.Write(buf, pos, copyLen);
            pos += copyLen + 2;
        }
        return Encoding.UTF8.GetString(decoded.ToArray());
    }

    private static int IndexOfCrlf(byte[] buf, int start)
    {
        for (int i = start; i < buf.Length - 1; i++)
        {
            if (buf[i] == '\r' && buf[i + 1] == '\n') return i;
        }
        return -1;
    }

    private static string FormatSseFrame(string eventName, object dataObj, long? id)
    {
        var sb = new StringBuilder();
        if (id.HasValue) sb.Append("id: ").Append(id.Value).Append('\n');
        if (!string.IsNullOrEmpty(eventName)) sb.Append("event: ").Append(eventName).Append('\n');
        sb.Append("data: ").Append(JsonSerializer.Serialize(dataObj)).Append("\n\n");
        return sb.ToString();
    }

    private static Task WriteJsonAsync(NetworkStream stream, int code, object obj, CancellationToken ct)
    {
        var reason = code switch
        {
            200 => "OK",
            400 => "Bad Request",
            401 => "Unauthorized",
            403 => "Forbidden",
            404 => "Not Found",
            502 => "Bad Gateway",
            503 => "Service Unavailable",
            504 => "Gateway Timeout",
            _ => "Error"
        };
        var json = JsonSerializer.Serialize(obj);
        return WriteResponseAsync(stream, code, reason, "application/json; charset=utf-8", json, ct);
    }

    private static async Task WriteBinaryResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        string contentType,
        byte[] bodyBytes,
        string cacheControl,
        CancellationToken ct)
    {
        var headers =
            $"HTTP/1.1 {statusCode} {reason}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            "Access-Control-Allow-Origin: *\r\n" +
            "Access-Control-Allow-Headers: Content-Type, X-Monitor-Pin, X-Relay-Token, X-File-Name, X-File-Mime\r\n" +
            "Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n" +
            $"Cache-Control: {cacheControl}\r\n" +
            "Connection: close\r\n\r\n";
        var headerBytes = Encoding.ASCII.GetBytes(headers);
        await stream.WriteAsync(headerBytes, 0, headerBytes.Length, ct);
        if (bodyBytes.Length > 0)
        {
            await stream.WriteAsync(bodyBytes, 0, bodyBytes.Length, ct);
        }
        await stream.FlushAsync(ct);
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        string contentType,
        string body,
        CancellationToken ct)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var headers =
            $"HTTP/1.1 {statusCode} {reason}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            "Access-Control-Allow-Origin: *\r\n" +
            "Access-Control-Allow-Headers: Content-Type, X-Monitor-Pin, X-Relay-Token, X-File-Name, X-File-Mime\r\n" +
            "Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n\r\n";
        var headerBytes = Encoding.ASCII.GetBytes(headers);
        await stream.WriteAsync(headerBytes, 0, headerBytes.Length, ct);
        if (bodyBytes.Length > 0)
        {
            await stream.WriteAsync(bodyBytes, 0, bodyBytes.Length, ct);
        }
        await stream.FlushAsync(ct);
    }

    private async Task UdpDiscoveryLoopAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var recv = await udp.ReceiveAsync(ct);
                var msg = Encoding.UTF8.GetString(recv.Buffer).Trim();
                if (!msg.StartsWith("AISESSION_DISCOVER", StringComparison.Ordinal)) continue;

                var ips = MonitorHelpers.GetLanIPs();
                var replyObj = new
                {
                    magic = "AISESSION_MONITOR_V1",
                    appName = "AI 会话哨兵",
                    version = MonitorHelpers.AppVersion,
                    hostName = Environment.MachineName,
                    ips,
                    primaryIp = ips.Count > 0 ? ips[0] : "127.0.0.1",
                    port = ListeningPort,
                    pinRequired = !string.IsNullOrWhiteSpace(_engine.Config.Pin)
                };
                var replyBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(replyObj));
                await udp.SendAsync(replyBytes, replyBytes.Length, recv.RemoteEndPoint);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                // 忽略单次收发错误
            }
        }
    }
}
