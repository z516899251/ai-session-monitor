using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;

namespace AISessionCloudRelay;

/// <summary>
/// 多用户超省流云中继核心引擎（纯 TcpListener HTTP/1.1 + SSE，零管理员权限）
///
/// 核心机制：
///   1. 按识别码（token）严格隔离频道：每个用户独立维护在线态、运行中会话、历史事件与手机 SSE 连接池；
///   2. 防识别码重复冲突校验（/relay/check-token 与 push 时二次校验）：
///      - 每台本地电脑携带唯一持久化 pcId；
///      - 已被其他 pcId 占用的识别码立即返回 conflict=true（HTTP 409），防止多人填重串消息；
///      - 本机重启/重连携带相同 pcId 自动识别为自己，无缝续接；
///      - 本地更换识别码时通过 /relay/release-token 自动释放旧码，服务器 UI 也可一键释放任意频道；
///   3. 45 秒极简 4 字节心跳（:p\n\n）+ 每月流量自动计数与 5GB/月 保护熔断。
/// </summary>
public sealed class CloudRelayServer : IDisposable
{
    private const int MaxEventsPerChannel = 120;
    private const int HeartbeatIntervalMs = 45000;
    private const long PcOfflineThresholdMs = 240_000; // 4 分钟无心跳判定电脑离线
    private const long StaleChannelExpireMs = 30L * 24 * 3600 * 1000; // 30 天无任何活跃自动回收
    private const long StagedUploadTtlMs = 15L * 60 * 1000; // 暂存附件 15 分钟未被拉取自动清理

    private sealed record StagedUploadRecord(
        string UploadId,
        string Token,
        string TempPath,
        string FileName,
        string Mime,
        long Size,
        bool IsImage,
        long CreatedMs);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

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

        public async Task<(bool Ok, int BytesWritten)> SendRawAsync(string text, CancellationToken ct)
        {
            if (Volatile.Read(ref _disposed) != 0) return (false, 0);
            try
            {
                await _writeLock.WaitAsync(ct);
                try
                {
                    if (Volatile.Read(ref _disposed) != 0 || !Tcp.Connected) return (false, 0);
                    var bytes = Encoding.UTF8.GetBytes(text);
                    await Stream.WriteAsync(bytes, 0, bytes.Length, ct);
                    await Stream.FlushAsync(ct);
                    return (true, bytes.Length);
                }
                finally
                {
                    _writeLock.Release();
                }
            }
            catch
            {
                return (false, 0);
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

    private sealed class ReplyAckPayload
    {
        public bool Ok { get; init; }
        public int StatusCode { get; init; } = 200;
        public string Mode { get; init; } = "";
        public string Message { get; init; } = "";
        public string Error { get; init; } = "";
    }

    private sealed class ControlAckPayload
    {
        public bool Ok { get; init; }
        public int StatusCode { get; init; } = 200;
        public string Action { get; init; } = "";
        public string Mode { get; init; } = "";
        public string Status { get; init; } = "";
        public string Message { get; init; } = "";
        public string Error { get; init; } = "";
    }

    private sealed class RpcRelayPayload
    {
        public int StatusCode { get; init; } = 200;
        public string ContentType { get; init; } = "application/json; charset=utf-8";
        public bool IsBase64 { get; init; }
        public string Body { get; init; } = "";
    }

    private sealed class RelayChannel
    {
        public object Sync { get; } = new();
        public string Token { get; }
        public string OwnerPcId { get; set; } = "";
        public string PcHostName { get; set; } = "";
        public long PcLastSeenMs { get; set; }
        public long LatestSeq { get; set; }
        public long EventsRelayed { get; set; }
        public long BytesIn { get; set; }
        public long BytesOut { get; set; }
        public bool RemoteReplyEnabled { get; set; }
        public bool RemoteReplyAgReady { get; set; }
        public bool RemoteReplyCodexReady { get; set; }
        public bool HasEverUsedPcStream { get; set; }
        public bool ExplicitlyOffline { get; set; }
        public JsonElement? Sources { get; set; }
        public JsonElement? ActiveSessions { get; set; }
        public List<JsonElement> RecentEvents { get; } = new();
        public ConcurrentDictionary<Guid, SseClient> SseClients { get; } = new();
        public ConcurrentDictionary<Guid, SseClient> PcStreams { get; } = new();
        public ConcurrentDictionary<string, TaskCompletionSource<ReplyAckPayload>> PendingReplies { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, TaskCompletionSource<ControlAckPayload>> PendingControls { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, TaskCompletionSource<RpcRelayPayload>> PendingRpcs { get; } = new(StringComparer.Ordinal);

        public RelayChannel(string token) => Token = token;

        public bool IsPcOnline()
        {
            if (ExplicitlyOffline) return false;
            if (!PcStreams.IsEmpty) return true;
            // 新版电脑端（已接入 /relay/pc-stream）断开长连接即代表电脑已关闭或切走，秒级判离线，不再滞留 4 分钟
            if (HasEverUsedPcStream) return false;
            return PcLastSeenMs > 0 && (RelayHelpers.NowMs() - PcLastSeenMs) < PcOfflineThresholdMs;
        }

        public bool IsExpired() => PcLastSeenMs > 0 && SseClients.IsEmpty && PcStreams.IsEmpty && (RelayHelpers.NowMs() - PcLastSeenMs) > StaleChannelExpireMs;
    }

    private sealed class HttpReq
    {
        public string Method { get; init; } = "GET";
        public string Path { get; init; } = "/";
        public Dictionary<string, string> Query { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string Body { get; init; } = "";
        public int RawBodyBytes { get; init; }
        public byte[] InitialBodyBytes { get; init; } = Array.Empty<byte>();
        public long? ContentLength { get; init; }
        public bool IsChunked { get; init; }
        public IPAddress RemoteAddress { get; init; } = IPAddress.Loopback;
    }

    public string DataDir { get; }
    private string ConfigPath => Path.Combine(DataDir, "relay-config.json");
    private string StatePath => Path.Combine(DataDir, "relay-channels.json");
    private string TmpUploadsDir => Path.Combine(DataDir, "tmp_uploads");

    public RelayConfig Config { get; private set; }
    private readonly ConcurrentDictionary<string, RelayChannel> _channels = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, StagedUploadRecord> _stagedUploads = new(StringComparer.Ordinal);
    private readonly object _persistLock = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private System.Threading.Timer? _heartbeatTimer;
    private System.Threading.Timer? _saveTimer;
    private volatile bool _stateDirty;

    private string _trafficMonth = DateTime.Now.ToString("yyyy-MM");
    private long _monthlyBytesIn;
    private long _monthlyBytesOut;
    private long _startedAtMs;

    public bool IsRunning => _listener != null;
    public long MonthlyTotalBytes => Interlocked.Read(ref _monthlyBytesIn) + Interlocked.Read(ref _monthlyBytesOut);

    public event Action<string>? LogAppended;
    public event Action? StateUpdated;

    public CloudRelayServer(string? overrideDataDir = null)
    {
        DataDir = RelayHelpers.ResolveWritableDataDir(overrideDataDir);
        Config = LoadConfig();
        LoadPersistedState();
    }

    private RelayConfig LoadConfig()
    {
        RelayConfig? cfg = null;
        if (File.Exists(ConfigPath))
        {
            try { cfg = JsonSerializer.Deserialize<RelayConfig>(File.ReadAllText(ConfigPath), JsonOpts); }
            catch { cfg = null; }
        }
        cfg ??= new RelayConfig();
        if (cfg.Port < 1024 || cfg.Port > 65535) cfg.Port = 18767;
        if (cfg.MinTokenLength < 4 || cfg.MinTokenLength > 32) cfg.MinTokenLength = 6;
        if (cfg.MonthlyTrafficCapMB < 0) cfg.MonthlyTrafficCapMB = 4500;
        cfg.AutoStartWithWindows = RelayHelpers.IsAutoStartRegistered();
        SaveConfig(cfg);
        return cfg;
    }

    public void SaveConfig(RelayConfig cfg)
    {
        Config = cfg;
        var tmp = ConfigPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(cfg, JsonOpts));
        File.Move(tmp, ConfigPath, overwrite: true);
    }

    private void LoadPersistedState()
    {
        if (!File.Exists(StatePath)) return;
        try
        {
            var saved = JsonSerializer.Deserialize<PersistedRelayState>(File.ReadAllText(StatePath), JsonOpts);
            if (saved == null) return;

            var curMonth = DateTime.Now.ToString("yyyy-MM");
            if (saved.TrafficMonth == curMonth)
            {
                _trafficMonth = curMonth;
                _monthlyBytesIn = saved.MonthlyBytesIn;
                _monthlyBytesOut = saved.MonthlyBytesOut;
            }
            else
            {
                _trafficMonth = curMonth;
                _monthlyBytesIn = 0;
                _monthlyBytesOut = 0;
            }

            foreach (var chData in saved.Channels ?? new List<PersistedChannelData>())
            {
                if (string.IsNullOrWhiteSpace(chData.Token)) continue;
                var ch = new RelayChannel(chData.Token)
                {
                    OwnerPcId = chData.OwnerPcId ?? "",
                    PcHostName = chData.PcHostName ?? "",
                    PcLastSeenMs = chData.PcLastSeenMs,
                    LatestSeq = chData.LatestSeq,
                    EventsRelayed = chData.EventsRelayed,
                    BytesIn = chData.BytesIn,
                    BytesOut = chData.BytesOut
                };
                if (chData.RecentEvents != null)
                {
                    foreach (var ev in chData.RecentEvents.Take(MaxEventsPerChannel))
                        ch.RecentEvents.Add(ev.Clone());
                }
                if (!ch.IsExpired())
                {
                    _channels[ch.Token] = ch;
                }
            }
        }
        catch
        {
            // 忽略损坏缓存
        }
    }

    private void SavePersistedStateNow()
    {
        lock (_persistLock)
        {
            try
            {
                EnsureCurrentMonth();
                var list = new List<PersistedChannelData>();
                foreach (var ch in _channels.Values)
                {
                    if (ch.IsExpired()) continue;
                    lock (ch.Sync)
                    {
                        list.Add(new PersistedChannelData
                        {
                            Token = ch.Token,
                            OwnerPcId = ch.OwnerPcId,
                            PcHostName = ch.PcHostName,
                            PcLastSeenMs = ch.PcLastSeenMs,
                            LatestSeq = ch.LatestSeq,
                            EventsRelayed = ch.EventsRelayed,
                            BytesIn = ch.BytesIn,
                            BytesOut = ch.BytesOut,
                            RecentEvents = ch.RecentEvents.Take(MaxEventsPerChannel).ToList()
                        });
                    }
                }

                var payload = new PersistedRelayState
                {
                    TrafficMonth = _trafficMonth,
                    MonthlyBytesIn = Interlocked.Read(ref _monthlyBytesIn),
                    MonthlyBytesOut = Interlocked.Read(ref _monthlyBytesOut),
                    Channels = list
                };

                var tmp = StatePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(payload, JsonOpts));
                File.Move(tmp, StatePath, overwrite: true);
                _stateDirty = false;
            }
            catch
            {
                // 忽略落盘异常
            }
        }
    }

    private void EnsureCurrentMonth()
    {
        var cur = DateTime.Now.ToString("yyyy-MM");
        if (_trafficMonth != cur)
        {
            _trafficMonth = cur;
            Interlocked.Exchange(ref _monthlyBytesIn, 0);
            Interlocked.Exchange(ref _monthlyBytesOut, 0);
            _stateDirty = true;
        }
    }

    public void ResetMonthlyTraffic()
    {
        _trafficMonth = DateTime.Now.ToString("yyyy-MM");
        Interlocked.Exchange(ref _monthlyBytesIn, 0);
        Interlocked.Exchange(ref _monthlyBytesOut, 0);
        foreach (var ch in _channels.Values)
        {
            lock (ch.Sync)
            {
                ch.BytesIn = 0;
                ch.BytesOut = 0;
            }
        }
        SavePersistedStateNow();
        EmitLog("已重置本月流量统计计数。");
        StateUpdated?.Invoke();
    }

    private bool IsTrafficCapExceeded()
    {
        EnsureCurrentMonth();
        if (Config.MonthlyTrafficCapMB <= 0) return false;
        long capBytes = (long)Config.MonthlyTrafficCapMB * 1024L * 1024L;
        return MonthlyTotalBytes >= capBytes;
    }

    private void RecordTraffic(RelayChannel? ch, long bytesIn, long bytesOut)
    {
        EnsureCurrentMonth();
        if (bytesIn > 0) Interlocked.Add(ref _monthlyBytesIn, bytesIn);
        if (bytesOut > 0) Interlocked.Add(ref _monthlyBytesOut, bytesOut);
        if (ch != null)
        {
            lock (ch.Sync)
            {
                ch.BytesIn += bytesIn;
                ch.BytesOut += bytesOut;
            }
        }
        _stateDirty = true;
    }

    public void EmitLog(string msg)
    {
        LogAppended?.Invoke($"[{DateTime.Now:HH:mm:ss}] {msg}");
    }

    /// <summary>启动云中继，loopbackOnly 用于将自动化测试限制在本机。</summary>
    public void Start(RelayConfig updatedConfig, bool loopbackOnly = false)
    {
        Stop();
        SaveConfig(updatedConfig);

        _startedAtMs = RelayHelpers.NowMs();
        _cts = new CancellationTokenSource();
        ResetTmpUploadsDir();

        // 正式服务对外提供连接，测试时只绑定回环网卡。
        var bindAddress = loopbackOnly ? IPAddress.Loopback : IPAddress.Any;
        var listener = new TcpListener(bindAddress, Config.Port);
        listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        listener.Start();
        _listener = listener;

        _ = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
        _heartbeatTimer = new System.Threading.Timer(_ => _ = SendHeartbeatsAsync(), null, HeartbeatIntervalMs, HeartbeatIntervalMs);
        _saveTimer = new System.Threading.Timer(_ =>
        {
            CleanupExpiredStagedUploads();
            if (_stateDirty) SavePersistedStateNow();
        }, null, 15000, 15000);

        EmitLog($"云中继服务已启动：监听 {bindAddress}:{Config.Port}（月流量保护阈值：{(Config.MonthlyTrafficCapMB > 0 ? Config.MonthlyTrafficCapMB + " MB" : "不限制")}）");
        StateUpdated?.Invoke();
    }

    public void Stop()
    {
        _heartbeatTimer?.Dispose();
        _heartbeatTimer = null;
        _saveTimer?.Dispose();
        _saveTimer = null;

        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        bool wasRunning = _listener != null;
        _listener = null;

        foreach (var ch in _channels.Values)
        {
            foreach (var kv in ch.SseClients.ToArray())
            {
                if (ch.SseClients.TryRemove(kv.Key, out var cli)) cli.Dispose();
            }
            foreach (var kv in ch.PcStreams.ToArray())
            {
                if (ch.PcStreams.TryRemove(kv.Key, out var pc)) pc.Dispose();
            }
            foreach (var kv in ch.PendingReplies.ToArray())
            {
                if (ch.PendingReplies.TryRemove(kv.Key, out var tcs)) tcs.TrySetCanceled();
            }
            foreach (var kv in ch.PendingControls.ToArray())
            {
                if (ch.PendingControls.TryRemove(kv.Key, out var tcs)) tcs.TrySetCanceled();
            }
            foreach (var kv in ch.PendingRpcs.ToArray())
            {
                if (ch.PendingRpcs.TryRemove(kv.Key, out var tcs)) tcs.TrySetCanceled();
            }
        }

        foreach (var kv in _stagedUploads.ToArray())
        {
            if (_stagedUploads.TryRemove(kv.Key, out var rec))
            {
                TryDeleteFileQuietly(rec.TempPath);
            }
        }

        if (_stateDirty) SavePersistedStateNow();

        _cts?.Dispose();
        _cts = null;

        if (wasRunning)
        {
            EmitLog("云中继服务已停止。");
            StateUpdated?.Invoke();
        }
    }

    public bool ReleaseChannel(string token)
    {
        if (!_channels.TryRemove(token, out var ch)) return false;
        foreach (var kv in ch.SseClients.ToArray())
        {
            if (ch.SseClients.TryRemove(kv.Key, out var cli)) cli.Dispose();
        }
        foreach (var kv in ch.PcStreams.ToArray())
        {
            if (ch.PcStreams.TryRemove(kv.Key, out var pc)) pc.Dispose();
        }
        foreach (var kv in ch.PendingReplies.ToArray())
        {
            if (ch.PendingReplies.TryRemove(kv.Key, out var tcs)) tcs.TrySetCanceled();
        }
        foreach (var kv in ch.PendingControls.ToArray())
        {
            if (ch.PendingControls.TryRemove(kv.Key, out var tcs)) tcs.TrySetCanceled();
        }
        foreach (var kv in ch.PendingRpcs.ToArray())
        {
            if (ch.PendingRpcs.TryRemove(kv.Key, out var tcs)) tcs.TrySetCanceled();
        }
        foreach (var kv in _stagedUploads.ToArray())
        {
            if (string.Equals(kv.Value.Token, token, StringComparison.Ordinal) &&
                _stagedUploads.TryRemove(kv.Key, out var rec))
            {
                TryDeleteFileQuietly(rec.TempPath);
            }
        }
        SavePersistedStateNow();
        EmitLog($"已释放识别码频道：{RelayHelpers.MaskToken(token)}（原绑定主机：{ch.PcHostName}）");
        StateUpdated?.Invoke();
        return true;
    }

    public List<ChannelSummaryDto> GetChannelSummaries()
    {
        var list = new List<ChannelSummaryDto>();
        foreach (var ch in _channels.Values)
        {
            if (ch.IsExpired()) continue;
            lock (ch.Sync)
            {
                list.Add(new ChannelSummaryDto
                {
                    Token = ch.Token,
                    MaskedToken = RelayHelpers.MaskToken(ch.Token),
                    OwnerPcId = ch.OwnerPcId,
                    PcHostName = string.IsNullOrEmpty(ch.PcHostName) ? "（未上报）" : ch.PcHostName,
                    PcOnline = ch.IsPcOnline(),
                    MobileClients = ch.SseClients.Count,
                    EventsRelayed = ch.EventsRelayed,
                    TotalKB = (ch.BytesIn + ch.BytesOut) / 1024,
                    PcLastSeenMs = ch.PcLastSeenMs
                });
            }
        }
        return list.OrderByDescending(x => x.PcOnline).ThenByDescending(x => x.PcLastSeenMs).ToList();
    }

    public (int OnlinePcs, int TotalChannels, int MobileClients) GetOverviewCounts()
    {
        int onlinePcs = 0, total = 0, phones = 0;
        foreach (var ch in _channels.Values)
        {
            if (ch.IsExpired()) continue;
            total++;
            if (ch.IsPcOnline()) onlinePcs++;
            phones += ch.SseClients.Count;
        }
        return (onlinePcs, total, phones);
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient tcp;
            try { tcp = await listener.AcceptTcpClientAsync(ct); }
            catch { break; }
            _ = Task.Run(() => HandleClientAsync(tcp, ct), ct);
        }
    }

    private static string ExtractToken(HttpReq req)
    {
        if (req.Headers.TryGetValue("x-relay-token", out var h1) && !string.IsNullOrWhiteSpace(h1)) return h1.Trim();
        if (req.Headers.TryGetValue("x-monitor-pin", out var h2) && !string.IsNullOrWhiteSpace(h2)) return h2.Trim();
        if (req.Query.TryGetValue("token", out var q1) && !string.IsNullOrWhiteSpace(q1)) return q1.Trim();
        if (req.Query.TryGetValue("pin", out var q2) && !string.IsNullOrWhiteSpace(q2)) return q2.Trim();
        return "";
    }

    private bool ValidateTokenFormat(string token, out string error)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            error = "请填写识别码（中继密钥）";
            return false;
        }
        if (token.Length < Config.MinTokenLength)
        {
            error = $"识别码长度至少需要 {Config.MinTokenLength} 位";
            return false;
        }
        if (token.Length > 64)
        {
            error = "识别码长度不能超过 64 位";
            return false;
        }
        error = "";
        return true;
    }

    private async Task HandleClientAsync(TcpClient tcp, CancellationToken ct)
    {
        tcp.NoDelay = true;
        var remoteIp = (tcp.Client.RemoteEndPoint as IPEndPoint)?.Address ?? IPAddress.Loopback;
        var stream = tcp.GetStream();
        bool keepAliveAsSse = false;

        try
        {
            var req = await ReadHttpRequestAsync(stream, remoteIp, ct);
            if (req == null) return;

            if (req.Method == "OPTIONS")
            {
                await WriteResponseAsync(stream, 204, "No Content", "text/plain", "", ct);
                return;
            }

            // 1. 公开健康检查
            if (req.Method == "GET" && req.Path == "/api/health")
            {
                var (onlinePcs, totalChannels, phones) = GetOverviewCounts();
                long uptimeSec = _startedAtMs > 0 ? Math.Max(0, (RelayHelpers.NowMs() - _startedAtMs) / 1000) : 0;
                await WriteJsonAsync(stream, 200, new
                {
                    ok = true,
                    mode = "cloud",
                    multiUser = true,
                    version = RelayHelpers.AppVersion,
                    onlinePcs,
                    totalChannels,
                    connectedPhones = phones,
                    trafficCapExceeded = IsTrafficCapExceeded(),
                    uptimeSec
                }, null, ct);
                return;
            }

            // 2. 识别码防冲突校验接口（供本地电脑 EXE 设置/启动前自动校验是否重复）
            if (req.Method == "POST" && req.Path == "/relay/check-token")
            {
                await HandleCheckTokenAsync(stream, req, ct);
                return;
            }

            // 3. 本地电脑更换识别码时主动释放旧识别码
            if (req.Method == "POST" && req.Path == "/relay/release-token")
            {
                await HandleReleaseTokenAsync(stream, req, ct);
                return;
            }

            // 以下业务接口均需携带有效识别码
            var token = ExtractToken(req);
            if (!ValidateTokenFormat(token, out var tokenErr))
            {
                await WriteJsonAsync(stream, 401, new { ok = false, error = tokenErr }, null, ct);
                return;
            }

            if (IsTrafficCapExceeded())
            {
                await WriteJsonAsync(stream, 429, new
                {
                    ok = false,
                    error = $"云服务器本月流量已达保护上限（{Config.MonthlyTrafficCapMB} MB），已自动暂停中继以保护流量套餐"
                }, null, ct);
                return;
            }

            // 4. PC 上行：推送状态与心跳（含冲突保护）
            if (req.Method == "POST" && req.Path == "/relay/push-state")
            {
                await HandlePushStateAsync(stream, req, token, ct);
                return;
            }

            // 5. PC 上行：推送会话完成/提问等待/异常事件（含冲突保护）
            if (req.Method == "POST" && req.Path == "/relay/push-event")
            {
                await HandlePushEventAsync(stream, req, token, ct);
                return;
            }

            // 5.1 PC 双向指令通道：极简反向 SSE 长连接（用于实时接收手机发来的远程回复指令）
            if (req.Method == "GET" && req.Path == "/relay/pc-stream")
            {
                keepAliveAsSse = await HandlePcCommandStreamAsync(tcp, stream, req, token, remoteIp, ct);
                return;
            }

            // 5.2 PC 上行：回传远程回复执行结果
            if (req.Method == "POST" && req.Path == "/relay/reply-ack")
            {
                await HandlePcReplyAckAsync(stream, req, token, ct);
                return;
            }

            // 5.2.5 PC 上行：回传会话控制（停止执行）结果
            if (req.Method == "POST" && req.Path == "/relay/control-ack")
            {
                await HandlePcControlAckAsync(stream, req, token, ct);
                return;
            }

            // 5.3 PC 上行：回传按需拉取数据（会话列表 / 聊天时间线 / 压缩图片）
            if (req.Method == "POST" && req.Path == "/relay/rpc-response")
            {
                await HandlePcRpcResponseAsync(stream, req, token, ct);
                return;
            }

            // 5.4 PC 主动离线通知（停止监听或切回局域网模式时立即广播手机端离线）
            if (req.Method == "POST" && req.Path == "/relay/pc-offline")
            {
                await HandlePcOfflineAsync(stream, req, token, ct);
                return;
            }

            // 5.5 PC 下行：流式拉取手机暂存的二进制附件（阅后即焚，不限单文件大小）
            if (req.Method == "GET" && req.Path == "/relay/upload")
            {
                await HandlePcDownloadUploadAsync(stream, req, token, ct);
                return;
            }

            // 6. 手机端：查询所属识别码频道的状态
            if (req.Method == "GET" && req.Path == "/api/state")
            {
                var ch = GetOrCreateChannelReadOnly(token);
                var payload = BuildClientStatePayload(ch, null);
                await WriteJsonAsync(stream, 200, payload, ch, ct);
                return;
            }

            // 6.0 手机端按需拉取：全部会话列表 / 单会话对话历史 / 消息内压缩图片
            if (req.Method == "GET" && req.Path == "/api/sessions")
            {
                await HandleClientRpcAsync(stream, req, token, "sessions", ct);
                return;
            }
            if (req.Method == "GET" && req.Path == "/api/session/messages")
            {
                await HandleClientRpcAsync(stream, req, token, "session_messages", ct);
                return;
            }
            if (req.Method == "GET" && req.Path == "/api/media")
            {
                await HandleClientRpcAsync(stream, req, token, "media", ct);
                return;
            }

            // 6.0.5 手机端：流式上传二进制附件暂存到云中继（64 KB 缓冲区直写磁盘，无单文件大小限制）
            if (req.Method == "POST" && req.Path == "/api/upload")
            {
                await HandleClientUploadAsync(stream, req, token, ct);
                return;
            }

            // 6.1 手机端：向您的电脑指定会话发送远程回复指令（含可选附件列表与中途插话标记）
            if (req.Method == "POST" && req.Path == "/api/reply")
            {
                await HandleClientReplyAsync(stream, req, token, ct);
                return;
            }

            // 6.2 手机端：控制正在执行会话的状态（停止执行）
            if (req.Method == "POST" && req.Path == "/api/session/control")
            {
                await HandleClientControlAsync(stream, req, token, ct);
                return;
            }

            // 7. 手机端：触发该频道的云中继测试推送
            if (req.Method == "POST" && req.Path == "/api/test-push")
            {
                await HandleClientTestPushAsync(stream, req, token, ct);
                return;
            }

            // 8. 手机端：建立所属识别码频道的 SSE 持久推送流（45s 极简 4 字节心跳 + ?since 断线补发）
            if (req.Method == "GET" && req.Path == "/api/events")
            {
                var ch = _channels.GetOrAdd(token, t => new RelayChannel(t));
                long sinceSeq = 0;
                if (req.Query.TryGetValue("since", out var sVal) && long.TryParse(sVal, out var pq))
                    sinceSeq = Math.Max(0, pq);
                else if (req.Headers.TryGetValue("last-event-id", out var lVal) && long.TryParse(lVal, out var ph))
                    sinceSeq = Math.Max(0, ph);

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
                ch.SseClients[client.Id] = client;
                keepAliveAsSse = true;

                EmitLog($"手机接入频道 {RelayHelpers.MaskToken(token)} ({client.RemoteIp}, since={sinceSeq})，该频道手机 {ch.SseClients.Count} 台");
                StateUpdated?.Invoke();

                var missed = GetMissedEvents(ch, sinceSeq);
                var snap = BuildClientStatePayload(ch, missed);
                long latestSeq;
                lock (ch.Sync) { latestSeq = ch.LatestSeq; }

                var frame = FormatSseFrame("snapshot", snap, latestSeq);
                var (sentOk, written) = await client.SendRawAsync(frame, ct);
                RecordTraffic(ch, 0, headerBytes.Length + written);

                if (!sentOk)
                {
                    RemoveSseClient(ch, client.Id);
                    return;
                }

                var probe = new byte[16];
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        int n = await stream.ReadAsync(probe, 0, probe.Length, ct);
                        if (n <= 0) break;
                    }
                }
                catch { }
                finally
                {
                    RemoveSseClient(ch, client.Id);
                }
                return;
            }

            await WriteJsonAsync(stream, 404, new { ok = false, error = "Not Found" }, null, ct);
        }
        catch
        {
            // 忽略瞬态连接中断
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

    private async Task HandleCheckTokenAsync(NetworkStream stream, HttpReq req, CancellationToken ct)
    {
        string token = ExtractToken(req);
        string pcId = "";
        string hostName = "";

        if (!string.IsNullOrWhiteSpace(req.Body))
        {
            try
            {
                using var doc = JsonDocument.Parse(req.Body);
                var r = doc.RootElement;
                if (r.TryGetProperty("token", out var tEl) && tEl.GetString() is string t && !string.IsNullOrWhiteSpace(t))
                    token = t.Trim();
                if (r.TryGetProperty("pcId", out var pEl) && pEl.GetString() is string p)
                    pcId = p.Trim();
                if (r.TryGetProperty("hostName", out var hEl) && hEl.GetString() is string h)
                    hostName = h.Trim();
            }
            catch { }
        }

        if (!ValidateTokenFormat(token, out var formatErr))
        {
            await WriteJsonAsync(stream, 200, new
            {
                ok = false,
                available = false,
                conflict = false,
                message = formatErr
            }, null, ct);
            return;
        }

        if (_channels.TryGetValue(token, out var existing) && !existing.IsExpired())
        {
            string ownerPcId;
            string ownerHost;
            bool pcOnline;
            lock (existing.Sync)
            {
                ownerPcId = existing.OwnerPcId;
                ownerHost = existing.PcHostName;
                pcOnline = existing.IsPcOnline();
            }

            if (!string.IsNullOrEmpty(ownerPcId) &&
                !string.Equals(ownerPcId, pcId, StringComparison.OrdinalIgnoreCase))
            {
                EmitLog($"拦截重复识别码 {RelayHelpers.MaskToken(token)}：来自 {hostName}，已被 {ownerHost} 占用");
                await WriteJsonAsync(stream, 200, new
                {
                    ok = false,
                    available = false,
                    conflict = true,
                    ownerHost,
                    pcOnline,
                    message = $"识别码已被另一台电脑（{(string.IsNullOrEmpty(ownerHost) ? "其他设备" : ownerHost)}）占用，请更换一个不同的识别码"
                }, null, ct);
                return;
            }

            await WriteJsonAsync(stream, 200, new
            {
                ok = true,
                available = true,
                conflict = false,
                ownedBySelf = !string.IsNullOrEmpty(ownerPcId),
                message = "识别码已绑定当前电脑，可正常使用"
            }, null, ct);
            return;
        }

        await WriteJsonAsync(stream, 200, new
        {
            ok = true,
            available = true,
            conflict = false,
            ownedBySelf = false,
            message = "识别码未被占用，可以使用"
        }, null, ct);
    }

    private async Task HandleReleaseTokenAsync(NetworkStream stream, HttpReq req, CancellationToken ct)
    {
        string token = ExtractToken(req);
        string pcId = "";
        if (!string.IsNullOrWhiteSpace(req.Body))
        {
            try
            {
                using var doc = JsonDocument.Parse(req.Body);
                var r = doc.RootElement;
                if (r.TryGetProperty("token", out var tEl) && tEl.GetString() is string t) token = t.Trim();
                if (r.TryGetProperty("pcId", out var pEl) && pEl.GetString() is string p) pcId = p.Trim();
            }
            catch { }
        }

        if (!string.IsNullOrEmpty(token) && _channels.TryGetValue(token, out var ch))
        {
            bool canRelease;
            lock (ch.Sync)
            {
                canRelease = string.IsNullOrEmpty(ch.OwnerPcId) ||
                             string.Equals(ch.OwnerPcId, pcId, StringComparison.OrdinalIgnoreCase);
            }
            if (canRelease)
            {
                ReleaseChannel(token);
                await WriteJsonAsync(stream, 200, new { ok = true, released = true }, null, ct);
                return;
            }
            await WriteJsonAsync(stream, 403, new { ok = false, error = "无权释放其他电脑绑定的识别码" }, null, ct);
            return;
        }

        await WriteJsonAsync(stream, 200, new { ok = true, released = false }, null, ct);
    }

    private bool CheckOrBindOwner(RelayChannel ch, string pcId, string hostName, out string conflictHost)
    {
        conflictHost = "";
        lock (ch.Sync)
        {
            if (ch.IsExpired())
            {
                ch.OwnerPcId = "";
                ch.PcHostName = "";
            }

            if (!string.IsNullOrEmpty(pcId))
            {
                if (!string.IsNullOrEmpty(ch.OwnerPcId) &&
                    !string.Equals(ch.OwnerPcId, pcId, StringComparison.OrdinalIgnoreCase))
                {
                    conflictHost = ch.PcHostName;
                    return false;
                }
                if (string.IsNullOrEmpty(ch.OwnerPcId))
                {
                    ch.OwnerPcId = pcId;
                    EmitLog($"新频道已注册：{RelayHelpers.MaskToken(ch.Token)} ← 绑定电脑 {hostName}");
                }
            }

            if (!string.IsNullOrEmpty(hostName)) ch.PcHostName = hostName;
            ch.ExplicitlyOffline = false;
            ch.PcLastSeenMs = RelayHelpers.NowMs();
            return true;
        }
    }

    private async Task HandlePushStateAsync(NetworkStream stream, HttpReq req, string token, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(req.Body) ? "{}" : req.Body);
        var r = doc.RootElement;

        string pcId = r.TryGetProperty("pcId", out var pEl) ? (pEl.GetString()?.Trim() ?? "") : "";
        string hostName = r.TryGetProperty("hostName", out var hEl) ? (hEl.GetString()?.Trim() ?? "") : "";
        bool heartbeatOnly = r.TryGetProperty("heartbeatOnly", out var hbEl) && hbEl.ValueKind == JsonValueKind.True;

        var ch = _channels.GetOrAdd(token, t => new RelayChannel(t));
        if (!CheckOrBindOwner(ch, pcId, hostName, out var conflictHost))
        {
            await WriteJsonAsync(stream, 409, new
            {
                ok = false,
                conflict = true,
                ownerHost = conflictHost,
                error = $"识别码已被另一台电脑（{(string.IsNullOrEmpty(conflictHost) ? "其他设备" : conflictHost)}）占用，请更换识别码"
            }, null, ct);
            return;
        }

        RecordTraffic(ch, req.RawBodyBytes, 0);

        JsonElement? sourcesClone = null;
        JsonElement? activeClone = null;
        long totalKB;
        lock (ch.Sync)
        {
            if (r.TryGetProperty("sources", out var sEl)) ch.Sources = sEl.Clone();
            if (r.TryGetProperty("activeSessions", out var aEl) && aEl.ValueKind == JsonValueKind.Array)
                ch.ActiveSessions = aEl.Clone();
            if (r.TryGetProperty("latestSeq", out var seqEl) && seqEl.TryGetInt64(out var seq) && seq > ch.LatestSeq)
                ch.LatestSeq = seq;
            if (r.TryGetProperty("remoteReply", out var rrEl) && rrEl.ValueKind == JsonValueKind.Object)
            {
                ch.RemoteReplyEnabled = rrEl.TryGetProperty("enabled", out var enEl) && enEl.ValueKind == JsonValueKind.True;
                ch.RemoteReplyAgReady = rrEl.TryGetProperty("antigravityReady", out var agEl) && agEl.ValueKind == JsonValueKind.True;
                ch.RemoteReplyCodexReady = rrEl.TryGetProperty("codexReady", out var cxEl) && cxEl.ValueKind == JsonValueKind.True;
            }
            sourcesClone = ch.Sources;
            activeClone = ch.ActiveSessions;
            totalKB = (ch.BytesIn + ch.BytesOut) / 1024;
        }

        if (!heartbeatOnly && !ch.SseClients.IsEmpty)
        {
            object remoteReplyObj;
            lock (ch.Sync)
            {
                remoteReplyObj = new
                {
                    enabled = ch.RemoteReplyEnabled,
                    antigravityReady = ch.RemoteReplyAgReady,
                    codexReady = ch.RemoteReplyCodexReady,
                    channelReady = !ch.PcStreams.IsEmpty
                };
            }
            BroadcastChannelSse(ch, "active_update", new
            {
                activeSessions = activeClone,
                sources = sourcesClone,
                pcOnline = true,
                remoteReply = remoteReplyObj,
                serverTime = RelayHelpers.NowIso()
            }, null);
        }

        StateUpdated?.Invoke();
        await WriteJsonAsync(stream, 200, new
        {
            ok = true,
            remoteClients = ch.SseClients.Count,
            trafficKB = totalKB
        }, ch, ct);
    }

    private async Task HandlePushEventAsync(NetworkStream stream, HttpReq req, string token, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(req.Body) ? "{}" : req.Body);
        var r = doc.RootElement;

        string pcId = r.TryGetProperty("pcId", out var pEl) ? (pEl.GetString()?.Trim() ?? "") : "";
        string hostName = r.TryGetProperty("hostName", out var hEl) ? (hEl.GetString()?.Trim() ?? "") : "";

        var ch = _channels.GetOrAdd(token, t => new RelayChannel(t));
        if (!CheckOrBindOwner(ch, pcId, hostName, out var conflictHost))
        {
            await WriteJsonAsync(stream, 409, new
            {
                ok = false,
                conflict = true,
                ownerHost = conflictHost,
                error = $"识别码已被另一台电脑（{(string.IsNullOrEmpty(conflictHost) ? "其他设备" : conflictHost)}）占用，请更换识别码"
            }, null, ct);
            return;
        }

        RecordTraffic(ch, req.RawBodyBytes, 0);

        if (!r.TryGetProperty("event", out var evtEl) || evtEl.ValueKind != JsonValueKind.Object)
        {
            await WriteJsonAsync(stream, 400, new { ok = false, error = "Missing event payload" }, ch, ct);
            return;
        }

        var evtClone = evtEl.Clone();
        string evtId = evtClone.TryGetProperty("id", out var idEl) ? (idEl.GetString() ?? "") : "";
        long evtSeq = evtClone.TryGetProperty("seq", out var seqEl) && seqEl.TryGetInt64(out var sv) ? sv : 0;
        string sessionName = evtClone.TryGetProperty("sessionName", out var snEl) ? (snEl.GetString() ?? "") : "";
        string sourceLabel = evtClone.TryGetProperty("sourceLabel", out var slEl) ? (slEl.GetString() ?? "") : "";

        bool duplicated;
        lock (ch.Sync)
        {
            if (r.TryGetProperty("sources", out var sEl)) ch.Sources = sEl.Clone();
            if (r.TryGetProperty("activeSessions", out var aEl) && aEl.ValueKind == JsonValueKind.Array)
                ch.ActiveSessions = aEl.Clone();

            duplicated = ch.RecentEvents.Any(existing =>
            {
                var exId = existing.TryGetProperty("id", out var eid) ? eid.GetString() : null;
                var exSeq = existing.TryGetProperty("seq", out var eseq) && eseq.TryGetInt64(out var v) ? v : -1;
                return (!string.IsNullOrEmpty(evtId) && exId == evtId) || (evtSeq > 0 && exSeq == evtSeq);
            });

            if (!duplicated)
            {
                ch.RecentEvents.Insert(0, evtClone);
                if (ch.RecentEvents.Count > MaxEventsPerChannel)
                    ch.RecentEvents.RemoveRange(MaxEventsPerChannel, ch.RecentEvents.Count - MaxEventsPerChannel);
                if (evtSeq > ch.LatestSeq) ch.LatestSeq = evtSeq;
                ch.EventsRelayed++;
                _stateDirty = true;
            }
        }

        if (!duplicated)
        {
            EmitLog($"转发频道 {RelayHelpers.MaskToken(token)} 事件 #{evtSeq} [{sourceLabel}] {sessionName}（手机 {ch.SseClients.Count} 台）");
            BroadcastChannelSse(ch, "task_event", evtClone, evtSeq);
            StateUpdated?.Invoke();
        }

        await WriteJsonAsync(stream, 200, new
        {
            ok = true,
            remoteClients = ch.SseClients.Count,
            duplicated
        }, ch, ct);
    }

    private async Task<bool> HandlePcCommandStreamAsync(
        TcpClient tcp,
        NetworkStream stream,
        HttpReq req,
        string token,
        IPAddress remoteIp,
        CancellationToken ct)
    {
        req.Query.TryGetValue("pcId", out var pcId);
        req.Query.TryGetValue("hostName", out var hostName);
        pcId = (pcId ?? "").Trim();
        hostName = (hostName ?? "").Trim();

        var ch = _channels.GetOrAdd(token, t => new RelayChannel(t));
        if (!CheckOrBindOwner(ch, pcId, hostName, out var conflictHost))
        {
            await WriteJsonAsync(stream, 409, new
            {
                ok = false,
                conflict = true,
                ownerHost = conflictHost,
                error = $"识别码已被另一台电脑（{(string.IsNullOrEmpty(conflictHost) ? "其他设备" : conflictHost)}）占用，请更换识别码"
            }, null, ct);
            return false;
        }

        // 替换该频道旧的 PC 指令长连接，保证单通道精准投递
        foreach (var old in ch.PcStreams.ToArray())
        {
            if (ch.PcStreams.TryRemove(old.Key, out var oldCli)) oldCli.Dispose();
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

        var pcClient = new SseClient(tcp, stream, remoteIp.ToString());
        lock (ch.Sync)
        {
            ch.HasEverUsedPcStream = true;
            ch.ExplicitlyOffline = false;
        }
        ch.PcStreams[pcClient.Id] = pcClient;

        EmitLog($"电脑接入双向指令通道 {RelayHelpers.MaskToken(token)} ({(string.IsNullOrEmpty(hostName) ? pcClient.RemoteIp : hostName)})");
        BroadcastChannelLiveStatus(ch);
        StateUpdated?.Invoke();

        var readyFrame = FormatSseFrame("ready", new { ok = true, serverTime = RelayHelpers.NowIso() }, null);
        var (sentOk, written) = await pcClient.SendRawAsync(readyFrame, ct);
        RecordTraffic(ch, 0, headerBytes.Length + written);

        if (!sentOk)
        {
            RemovePcStream(ch, pcClient.Id);
            return true;
        }

        var probe = new byte[16];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n = await stream.ReadAsync(probe, 0, probe.Length, ct);
                if (n <= 0) break;
            }
        }
        catch { }
        finally
        {
            RemovePcStream(ch, pcClient.Id);
        }
        return true;
    }

    private async Task HandlePcOfflineAsync(NetworkStream stream, HttpReq req, string token, CancellationToken ct)
    {
        if (!_channels.TryGetValue(token, out var ch))
        {
            await WriteJsonAsync(stream, 200, new { ok = true }, null, ct);
            return;
        }
        string pcId = "";
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(req.Body) ? "{}" : req.Body);
            if (doc.RootElement.TryGetProperty("pcId", out var pEl)) pcId = pEl.GetString()?.Trim() ?? "";
        }
        catch { }

        bool allowed;
        lock (ch.Sync)
        {
            allowed = string.IsNullOrEmpty(ch.OwnerPcId) ||
                      string.IsNullOrEmpty(pcId) ||
                      string.Equals(ch.OwnerPcId, pcId, StringComparison.OrdinalIgnoreCase);
            if (allowed)
            {
                ch.ExplicitlyOffline = true;
            }
        }
        if (allowed)
        {
            foreach (var kv in ch.PcStreams.ToArray())
            {
                if (ch.PcStreams.TryRemove(kv.Key, out var pcCli)) pcCli.Dispose();
            }
            EmitLog($"电脑主动下线通知 {RelayHelpers.MaskToken(token)}（已广播手机端状态）");
            BroadcastChannelLiveStatus(ch);
            StateUpdated?.Invoke();
        }
        await WriteJsonAsync(stream, 200, new { ok = true }, ch, ct);
    }

    private void RemovePcStream(RelayChannel ch, Guid id)
    {
        if (ch.PcStreams.TryRemove(id, out var pcCli))
        {
            pcCli.Dispose();
            EmitLog($"电脑断开双向指令通道 {RelayHelpers.MaskToken(ch.Token)}");
            BroadcastChannelLiveStatus(ch);
            StateUpdated?.Invoke();
        }
    }

    private void BroadcastChannelLiveStatus(RelayChannel ch)
    {
        if (ch.SseClients.IsEmpty) return;
        object? activeClone;
        object? sourcesClone;
        bool pcOnline;
        object remoteReplyObj;
        lock (ch.Sync)
        {
            pcOnline = ch.IsPcOnline();
            object offlineSources = new
            {
                antigravity = new { source = "antigravity", label = "反重力", connected = false, activeCount = 0, lastError = "您的电脑离线或未开启云同步" },
                codex = new { source = "codex", label = "Codex", connected = false, activeCount = 0, lastError = "您的电脑离线或未开启云同步" }
            };
            activeClone = pcOnline && ch.ActiveSessions.HasValue ? ch.ActiveSessions.Value : Array.Empty<object>();
            sourcesClone = pcOnline && ch.Sources.HasValue ? ch.Sources.Value : offlineSources;
            remoteReplyObj = new
            {
                enabled = pcOnline && ch.RemoteReplyEnabled,
                antigravityReady = pcOnline && ch.RemoteReplyAgReady,
                codexReady = pcOnline && ch.RemoteReplyCodexReady,
                channelReady = !ch.PcStreams.IsEmpty
            };
        }
        BroadcastChannelSse(ch, "active_update", new
        {
            activeSessions = activeClone,
            sources = sourcesClone,
            pcOnline,
            remoteReply = remoteReplyObj,
            serverTime = RelayHelpers.NowIso()
        }, null);
    }

    private async Task HandleClientReplyAsync(NetworkStream stream, HttpReq req, string token, CancellationToken ct)
    {
        string source = "";
        string sessionId = "";
        string sessionName = "";
        string message = "";
        bool steer = false;
        var attachments = new List<object>();
        var uploadIds = new List<string>();

        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(req.Body) ? "{}" : req.Body);
            var r = doc.RootElement;
            source = r.TryGetProperty("source", out var sEl) ? (sEl.GetString()?.Trim() ?? "") : "";
            sessionId = r.TryGetProperty("sessionId", out var sidEl) ? (sidEl.GetString()?.Trim() ?? "") : "";
            sessionName = r.TryGetProperty("sessionName", out var snEl) ? (snEl.GetString()?.Trim() ?? "") : "";
            message = r.TryGetProperty("message", out var mEl) ? (mEl.GetString()?.Trim() ?? "") : "";
            steer = r.TryGetProperty("steer", out var stEl) && stEl.ValueKind == JsonValueKind.True;
            if (r.TryGetProperty("attachments", out var attEl) && attEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in attEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string upId = item.TryGetProperty("uploadId", out var uEl) ? (uEl.GetString()?.Trim() ?? "") : "";
                    if (string.IsNullOrEmpty(upId)) continue;
                    string aName = item.TryGetProperty("name", out var nEl) ? (nEl.GetString()?.Trim() ?? "attachment.bin") : "attachment.bin";
                    string aMime = item.TryGetProperty("mime", out var miEl) ? (miEl.GetString()?.Trim() ?? "application/octet-stream") : "application/octet-stream";
                    long aSize = item.TryGetProperty("size", out var szEl) && szEl.TryGetInt64(out var sz) ? sz : 0;
                    bool aImg = item.TryGetProperty("isImage", out var imEl) && imEl.ValueKind == JsonValueKind.True;
                    uploadIds.Add(upId);
                    attachments.Add(new { uploadId = upId, name = aName, mime = aMime, size = aSize, isImage = aImg });
                }
            }
        }
        catch
        {
            await WriteJsonAsync(stream, 400, new { ok = false, error = "请求体 JSON 格式无效" }, null, ct);
            return;
        }

        if (source is not ("antigravity" or "codex"))
        {
            await WriteJsonAsync(stream, 400, new { ok = false, error = "不支持的会话来源类型" }, null, ct);
            return;
        }
        if (string.IsNullOrEmpty(sessionId))
        {
            await WriteJsonAsync(stream, 400, new { ok = false, error = "缺少目标会话 ID" }, null, ct);
            return;
        }
        if (string.IsNullOrEmpty(message) && attachments.Count == 0)
        {
            await WriteJsonAsync(stream, 400, new { ok = false, error = "回复内容不能为空" }, null, ct);
            return;
        }
        if (message.Length > 16000)
        {
            await WriteJsonAsync(stream, 400, new { ok = false, error = "回复内容过长（最多 16000 字）" }, null, ct);
            return;
        }
        if (attachments.Count > 20)
        {
            await WriteJsonAsync(stream, 400, new { ok = false, error = "单条回复最多附带 20 个附件" }, null, ct);
            return;
        }

        if (!_channels.TryGetValue(token, out var ch))
        {
            await WriteJsonAsync(stream, 503, new { ok = false, error = "未匹配到在线电脑，请核对云配对码是否一致" }, null, ct);
            return;
        }

        RecordTraffic(ch, req.RawBodyBytes, 0);

        var pcStream = ch.PcStreams.Values.FirstOrDefault();
        if (pcStream == null)
        {
            string err = ch.IsPcOnline()
                ? "您的电脑尚未升级到支持远程回复的版本，或双向指令通道尚未就绪"
                : "您的电脑当前离线或未开启云推送，无法投递回复";
            await WriteJsonAsync(stream, 503, new { ok = false, error = err }, ch, ct);
            return;
        }

        bool replyEnabled;
        lock (ch.Sync) { replyEnabled = ch.RemoteReplyEnabled; }
        if (!replyEnabled)
        {
            await WriteJsonAsync(stream, 403, new { ok = false, error = "电脑端未开启「允许手机远程回复」开关，请先在电脑端勾选开启" }, ch, ct);
            return;
        }

        foreach (var upId in uploadIds)
        {
            if (!_stagedUploads.TryGetValue(upId, out var staged) ||
                !string.Equals(staged.Token, token, StringComparison.Ordinal) ||
                !File.Exists(staged.TempPath))
            {
                await WriteJsonAsync(stream, 400, new { ok = false, error = "暂存附件已过期或不存在，请重新选择上传" }, ch, ct);
                return;
            }
        }

        string replyId = Guid.NewGuid().ToString("N")[..12];
        var tcs = new TaskCompletionSource<ReplyAckPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        ch.PendingReplies[replyId] = tcs;

        var cmdObj = new
        {
            replyId,
            source,
            sessionId,
            sessionName,
            message,
            steer,
            attachments,
            timestamp = RelayHelpers.NowIso()
        };
        var frame = FormatSseFrame("reply_command", cmdObj, null);
        var (sentOk, written) = await pcStream.SendRawAsync(frame, ct);
        RecordTraffic(ch, 0, written);

        if (!sentOk)
        {
            ch.PendingReplies.TryRemove(replyId, out _);
            RemovePcStream(ch, pcStream.Id);
            await WriteJsonAsync(stream, 503, new { ok = false, error = "向您的电脑下发回复指令失败，连接已断开，请稍后重试" }, ch, ct);
            return;
        }

        string attNote = attachments.Count > 0 ? $"（含 {attachments.Count} 个附件）" : "";
        EmitLog($"转发手机远程回复 {RelayHelpers.MaskToken(token)} → [{source}] {sessionId[..Math.Min(8, sessionId.Length)]}…{attNote}");

        int timeoutSec = attachments.Count > 0 ? 180 : 22;
        try
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
            var ack = await tcs.Task.WaitAsync(waitCts.Token);

            int code = ack.Ok ? 200 : (ack.StatusCode >= 400 ? ack.StatusCode : 502);
            await WriteJsonAsync(stream, code, new
            {
                ok = ack.Ok,
                replyId,
                source,
                sessionId,
                mode = ack.Mode,
                message = ack.Message,
                error = ack.Error
            }, ch, ct);
        }
        catch (OperationCanceledException)
        {
            ch.PendingReplies.TryRemove(replyId, out _);
            await WriteJsonAsync(stream, 504, new
            {
                ok = false,
                replyId,
                error = $"等待电脑端执行回复超时（{timeoutSec}秒），请检查电脑端状态"
            }, ch, ct);
        }
    }

    private async Task HandleClientControlAsync(NetworkStream stream, HttpReq req, string token, CancellationToken ct)
    {
        string source = "";
        string sessionId = "";
        string sessionName = "";
        string action = "";

        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(req.Body) ? "{}" : req.Body);
            var r = doc.RootElement;
            source = r.TryGetProperty("source", out var sEl) ? (sEl.GetString()?.Trim() ?? "") : "";
            sessionId = r.TryGetProperty("sessionId", out var sidEl) ? (sidEl.GetString()?.Trim() ?? "") : "";
            sessionName = r.TryGetProperty("sessionName", out var snEl) ? (snEl.GetString()?.Trim() ?? "") : "";
            action = r.TryGetProperty("action", out var aEl) ? (aEl.GetString()?.Trim().ToLowerInvariant() ?? "") : "";
        }
        catch
        {
            await WriteJsonAsync(stream, 400, new { ok = false, error = "请求体 JSON 格式无效" }, null, ct);
            return;
        }

        if (source is not ("antigravity" or "codex"))
        {
            await WriteJsonAsync(stream, 400, new { ok = false, error = "不支持的会话来源类型" }, null, ct);
            return;
        }
        if (string.IsNullOrEmpty(sessionId))
        {
            await WriteJsonAsync(stream, 400, new { ok = false, error = "缺少目标会话 ID" }, null, ct);
            return;
        }
        if (action != "stop")
        {
            await WriteJsonAsync(stream, 400, new { ok = false, error = $"不支持的控制动作：{action}" }, null, ct);
            return;
        }

        if (!_channels.TryGetValue(token, out var ch))
        {
            await WriteJsonAsync(stream, 503, new { ok = false, error = "未匹配到在线电脑，请核对云配对码是否一致" }, null, ct);
            return;
        }

        RecordTraffic(ch, req.RawBodyBytes, 0);

        var pcStream = ch.PcStreams.Values.FirstOrDefault();
        if (pcStream == null)
        {
            await WriteJsonAsync(stream, 503, new { ok = false, error = "您的电脑当前离线或未开启云推送，无法执行控制操作" }, ch, ct);
            return;
        }

        bool replyEnabled;
        lock (ch.Sync) { replyEnabled = ch.RemoteReplyEnabled; }
        if (!replyEnabled)
        {
            await WriteJsonAsync(stream, 403, new { ok = false, error = "电脑端未开启「允许手机远程回复」开关，请先在电脑端勾选开启" }, ch, ct);
            return;
        }

        string controlId = Guid.NewGuid().ToString("N")[..12];
        var tcs = new TaskCompletionSource<ControlAckPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        ch.PendingControls[controlId] = tcs;

        var frame = FormatSseFrame("control_command", new
        {
            controlId,
            source,
            sessionId,
            sessionName,
            action,
            timestamp = RelayHelpers.NowIso()
        }, null);
        var (sentOk, written) = await pcStream.SendRawAsync(frame, ct);
        RecordTraffic(ch, 0, written);

        if (!sentOk)
        {
            ch.PendingControls.TryRemove(controlId, out _);
            RemovePcStream(ch, pcStream.Id);
            await WriteJsonAsync(stream, 503, new { ok = false, error = "向您的电脑下发控制指令失败，连接已断开" }, ch, ct);
            return;
        }

        EmitLog($"转发手机停止控制 {RelayHelpers.MaskToken(token)} → [{source}] {sessionId[..Math.Min(8, sessionId.Length)]}…");

        try
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(TimeSpan.FromSeconds(22));
            var ack = await tcs.Task.WaitAsync(waitCts.Token);

            int code = ack.Ok ? 200 : (ack.StatusCode >= 400 ? ack.StatusCode : 502);
            await WriteJsonAsync(stream, code, new
            {
                ok = ack.Ok,
                controlId,
                source,
                sessionId,
                action = string.IsNullOrEmpty(ack.Action) ? action : ack.Action,
                mode = ack.Mode,
                status = ack.Status,
                message = ack.Message,
                error = ack.Error
            }, ch, ct);
        }
        catch (OperationCanceledException)
        {
            ch.PendingControls.TryRemove(controlId, out _);
            await WriteJsonAsync(stream, 504, new
            {
                ok = false,
                controlId,
                error = "等待电脑端执行停止控制超时（22秒）"
            }, ch, ct);
        }
    }

    private async Task HandlePcControlAckAsync(NetworkStream stream, HttpReq req, string token, CancellationToken ct)
    {
        if (!_channels.TryGetValue(token, out var ch))
        {
            await WriteJsonAsync(stream, 404, new { ok = false, error = "Channel not found" }, null, ct);
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(req.Body) ? "{}" : req.Body);
            var r = doc.RootElement;
            string pcId = r.TryGetProperty("pcId", out var pEl) ? (pEl.GetString()?.Trim() ?? "") : "";
            if (!CheckOrBindOwner(ch, pcId, "", out var conflictHost))
            {
                await WriteJsonAsync(stream, 409, new { ok = false, conflict = true, ownerHost = conflictHost, error = "识别码冲突" }, null, ct);
                return;
            }

            RecordTraffic(ch, req.RawBodyBytes, 0);

            string controlId = r.TryGetProperty("controlId", out var idEl) ? (idEl.GetString()?.Trim() ?? "") : "";
            bool ok = r.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            int statusCode = r.TryGetProperty("statusCode", out var scEl) && scEl.TryGetInt32(out var sc) ? sc : (ok ? 200 : 502);
            string action = r.TryGetProperty("action", out var aEl) ? (aEl.GetString() ?? "") : "";
            string mode = r.TryGetProperty("mode", out var mEl) ? (mEl.GetString() ?? "") : "";
            string status = r.TryGetProperty("status", out var stEl) ? (stEl.GetString() ?? "") : "";
            string message = r.TryGetProperty("message", out var msgEl) ? (msgEl.GetString() ?? "") : "";
            string error = r.TryGetProperty("error", out var errEl) ? (errEl.GetString() ?? "") : "";

            bool resolved = false;
            if (!string.IsNullOrEmpty(controlId) && ch.PendingControls.TryRemove(controlId, out var tcs))
            {
                resolved = tcs.TrySetResult(new ControlAckPayload
                {
                    Ok = ok,
                    StatusCode = statusCode,
                    Action = action,
                    Mode = mode,
                    Status = status,
                    Message = message,
                    Error = error
                });
            }

            await WriteJsonAsync(stream, 200, new { ok = true, resolved }, ch, ct);
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(stream, 400, new { ok = false, error = ex.Message }, ch, ct);
        }
    }

    private async Task HandleClientUploadAsync(NetworkStream stream, HttpReq req, string token, CancellationToken ct)
    {
        if (!_channels.TryGetValue(token, out var ch))
        {
            await WriteJsonAsync(stream, 503, new { ok = false, error = "未匹配到在线电脑，请核对云配对码是否一致" }, null, ct);
            return;
        }

        if (ch.PcStreams.IsEmpty)
        {
            await WriteJsonAsync(stream, 503, new { ok = false, error = "您的电脑当前离线或未开启云推送，无法上传附件" }, ch, ct);
            return;
        }

        bool replyEnabled;
        lock (ch.Sync) { replyEnabled = ch.RemoteReplyEnabled; }
        if (!replyEnabled)
        {
            await WriteJsonAsync(stream, 403, new { ok = false, error = "电脑端未开启「允许手机远程回复」开关，请先在电脑端勾选开启" }, ch, ct);
            return;
        }

        string rawName = req.Query.TryGetValue("name", out var qName) && !string.IsNullOrWhiteSpace(qName)
            ? qName.Trim()
            : (req.Headers.TryGetValue("x-file-name", out var hName) && !string.IsNullOrWhiteSpace(hName)
                ? Uri.UnescapeDataString(hName).Trim()
                : "attachment.bin");
        string rawMime = req.Query.TryGetValue("mime", out var qMime) && !string.IsNullOrWhiteSpace(qMime)
            ? qMime.Trim()
            : (req.Headers.TryGetValue("x-file-mime", out var hMime) && !string.IsNullOrWhiteSpace(hMime)
                ? hMime.Trim()
                : (req.Headers.TryGetValue("content-type", out var ctHdr) ? ctHdr.Split(';')[0].Trim() : "application/octet-stream"));

        if (req.Headers.TryGetValue("expect", out var expHdr) &&
            expHdr.Contains("100-continue", StringComparison.OrdinalIgnoreCase))
        {
            var contBytes = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
            await stream.WriteAsync(contBytes, 0, contBytes.Length, ct);
            await stream.FlushAsync(ct);
        }

        Directory.CreateDirectory(TmpUploadsDir);
        string uploadId = "up_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(10)).ToLowerInvariant();
        string partPath = Path.Combine(TmpUploadsDir, uploadId + ".part");
        string finalPath = Path.Combine(TmpUploadsDir, uploadId + ".bin");

        long totalBytes = 0;
        try
        {
            await using (var fs = new FileStream(
                partPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 65536,
                options: FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                totalBytes = await CopyRequestBodyToStreamAsync(stream, req, fs, ct);
                await fs.FlushAsync(ct);
            }

            if (totalBytes <= 0)
            {
                TryDeleteFileQuietly(partPath);
                await WriteJsonAsync(stream, 400, new { ok = false, error = "上传文件为空（0 字节）" }, ch, ct);
                return;
            }

            File.Move(partPath, finalPath, overwrite: true);
        }
        catch (Exception ex)
        {
            TryDeleteFileQuietly(partPath);
            await WriteJsonAsync(stream, 400, new { ok = false, error = $"接收附件流失败：{ex.Message}" }, ch, ct);
            return;
        }

        RecordTraffic(ch, totalBytes, 0);
        bool isImage = IsRasterImage(rawName, rawMime);
        var rec = new StagedUploadRecord(
            uploadId,
            token,
            finalPath,
            rawName,
            rawMime,
            totalBytes,
            isImage,
            RelayHelpers.NowMs());
        _stagedUploads[uploadId] = rec;

        EmitLog($"暂存手机附件 {RelayHelpers.MaskToken(token)}：{rawName}（{RelayHelpers.FormatBytes(totalBytes)}）");
        StateUpdated?.Invoke();

        await WriteJsonAsync(stream, 200, new
        {
            ok = true,
            attachment = new
            {
                uploadId,
                name = rawName,
                mime = rawMime,
                size = totalBytes,
                isImage
            }
        }, ch, ct);
    }

    private async Task HandlePcDownloadUploadAsync(NetworkStream stream, HttpReq req, string token, CancellationToken ct)
    {
        if (!_channels.TryGetValue(token, out var ch))
        {
            await WriteJsonAsync(stream, 404, new { ok = false, error = "Channel not found" }, null, ct);
            return;
        }

        req.Query.TryGetValue("pcId", out var pcId);
        if (!string.IsNullOrWhiteSpace(pcId) && !CheckOrBindOwner(ch, pcId.Trim(), "", out var conflictHost))
        {
            await WriteJsonAsync(stream, 409, new { ok = false, conflict = true, ownerHost = conflictHost, error = "识别码冲突" }, null, ct);
            return;
        }

        req.Query.TryGetValue("id", out var upId);
        upId = (upId ?? "").Trim();
        if (string.IsNullOrEmpty(upId) ||
            !_stagedUploads.TryGetValue(upId, out var peek) ||
            !string.Equals(peek.Token, token, StringComparison.Ordinal))
        {
            await WriteJsonAsync(stream, 404, new { ok = false, error = "暂存附件不存在或已过期" }, ch, ct);
            return;
        }

        if (!_stagedUploads.TryRemove(upId, out var rec))
        {
            await WriteJsonAsync(stream, 404, new { ok = false, error = "暂存附件已被拉取或已清理" }, ch, ct);
            return;
        }

        try
        {
            if (!File.Exists(rec.TempPath))
            {
                await WriteJsonAsync(stream, 404, new { ok = false, error = "暂存附件文件已不存在" }, ch, ct);
                return;
            }

            var fi = new FileInfo(rec.TempPath);
            long fileLen = fi.Length;
            var headers =
                "HTTP/1.1 200 OK\r\n" +
                $"Content-Type: {(string.IsNullOrWhiteSpace(rec.Mime) ? "application/octet-stream" : rec.Mime)}\r\n" +
                $"Content-Length: {fileLen}\r\n" +
                "Access-Control-Allow-Origin: *\r\n" +
                "Cache-Control: no-store\r\n" +
                "Connection: close\r\n\r\n";
            var headerBytes = Encoding.ASCII.GetBytes(headers);
            await stream.WriteAsync(headerBytes, 0, headerBytes.Length, ct);

            await using var fs = new FileStream(
                rec.TempPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 65536,
                options: FileOptions.Asynchronous | FileOptions.SequentialScan);
            var buf = new byte[65536];
            long sent = 0;
            while (true)
            {
                int n = await fs.ReadAsync(buf, 0, buf.Length, ct);
                if (n <= 0) break;
                await stream.WriteAsync(buf, 0, n, ct);
                sent += n;
            }
            await stream.FlushAsync(ct);

            RecordTraffic(ch, 0, headerBytes.Length + sent);
            EmitLog($"电脑已取走附件 {RelayHelpers.MaskToken(token)}：{rec.FileName}（{RelayHelpers.FormatBytes(sent)}，已自动焚毁暂存文件）");
            StateUpdated?.Invoke();
        }
        finally
        {
            TryDeleteFileQuietly(rec.TempPath);
        }
    }

    private void ResetTmpUploadsDir()
    {
        try
        {
            Directory.CreateDirectory(TmpUploadsDir);
            foreach (var file in Directory.EnumerateFiles(TmpUploadsDir))
            {
                TryDeleteFileQuietly(file);
            }
        }
        catch { }
    }

    private void CleanupExpiredStagedUploads()
    {
        long now = RelayHelpers.NowMs();
        foreach (var kv in _stagedUploads.ToArray())
        {
            if (now - kv.Value.CreatedMs > StagedUploadTtlMs)
            {
                if (_stagedUploads.TryRemove(kv.Key, out var expired))
                {
                    TryDeleteFileQuietly(expired.TempPath);
                }
            }
        }
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try
        {
            if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    private static bool IsRasterImage(string fileName, string mime)
    {
        var m = (mime ?? "").Trim().ToLowerInvariant();
        if (m.StartsWith("image/", StringComparison.Ordinal) && !m.Contains("svg", StringComparison.Ordinal))
            return true;
        var ext = Path.GetExtension((fileName ?? "").Trim()).ToLowerInvariant();
        return ext is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp";
    }

    private async Task HandlePcReplyAckAsync(NetworkStream stream, HttpReq req, string token, CancellationToken ct)
    {
        if (!_channels.TryGetValue(token, out var ch))
        {
            await WriteJsonAsync(stream, 404, new { ok = false, error = "Channel not found" }, null, ct);
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(req.Body) ? "{}" : req.Body);
            var r = doc.RootElement;
            string pcId = r.TryGetProperty("pcId", out var pEl) ? (pEl.GetString()?.Trim() ?? "") : "";
            if (!CheckOrBindOwner(ch, pcId, "", out var conflictHost))
            {
                await WriteJsonAsync(stream, 409, new { ok = false, conflict = true, ownerHost = conflictHost, error = "识别码冲突" }, null, ct);
                return;
            }

            RecordTraffic(ch, req.RawBodyBytes, 0);

            string replyId = r.TryGetProperty("replyId", out var idEl) ? (idEl.GetString()?.Trim() ?? "") : "";
            bool ok = r.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            int statusCode = r.TryGetProperty("statusCode", out var scEl) && scEl.TryGetInt32(out var sc) ? sc : (ok ? 200 : 502);
            string mode = r.TryGetProperty("mode", out var mEl) ? (mEl.GetString() ?? "") : "";
            string message = r.TryGetProperty("message", out var msgEl) ? (msgEl.GetString() ?? "") : "";
            string error = r.TryGetProperty("error", out var errEl) ? (errEl.GetString() ?? "") : "";

            bool resolved = false;
            if (!string.IsNullOrEmpty(replyId) && ch.PendingReplies.TryRemove(replyId, out var tcs))
            {
                resolved = tcs.TrySetResult(new ReplyAckPayload
                {
                    Ok = ok,
                    StatusCode = statusCode,
                    Mode = mode,
                    Message = message,
                    Error = error
                });
            }

            await WriteJsonAsync(stream, 200, new { ok = true, resolved }, ch, ct);
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(stream, 400, new { ok = false, error = ex.Message }, ch, ct);
        }
    }

    private async Task HandleClientRpcAsync(NetworkStream stream, HttpReq req, string token, string action, CancellationToken ct)
    {
        if (!_channels.TryGetValue(token, out var ch))
        {
            await WriteJsonAsync(stream, 503, new { ok = false, error = "未匹配到在线电脑，请核对云配对码" }, null, ct);
            return;
        }

        var pcStream = ch.PcStreams.Values.FirstOrDefault();
        if (pcStream == null)
        {
            string err = ch.IsPcOnline()
                ? "您的电脑尚未升级到最新版，或双向数据通道未就绪"
                : "您的电脑当前离线或未开启云推送";
            await WriteJsonAsync(stream, 503, new { ok = false, error = err }, ch, ct);
            return;
        }

        string reqId = Guid.NewGuid().ToString("N")[..12];
        var tcs = new TaskCompletionSource<RpcRelayPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        ch.PendingRpcs[reqId] = tcs;

        // 透传查询参数（去除鉴权参数 token/pin）
        var cleanQuery = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in req.Query)
        {
            if (kv.Key.Equals("token", StringComparison.OrdinalIgnoreCase) ||
                kv.Key.Equals("pin", StringComparison.OrdinalIgnoreCase)) continue;
            cleanQuery[kv.Key] = kv.Value;
        }

        var frame = FormatSseFrame("rpc_request", new
        {
            reqId,
            action,
            query = cleanQuery
        }, null);

        var (sentOk, written) = await pcStream.SendRawAsync(frame, ct);
        RecordTraffic(ch, 0, written);

        if (!sentOk)
        {
            ch.PendingRpcs.TryRemove(reqId, out _);
            RemovePcStream(ch, pcStream.Id);
            await WriteJsonAsync(stream, 503, new { ok = false, error = "向您的电脑请求数据失败，连接已断开" }, ch, ct);
            return;
        }

        try
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(TimeSpan.FromSeconds(18));
            var res = await tcs.Task.WaitAsync(waitCts.Token);

            int code = res.StatusCode >= 200 ? res.StatusCode : 200;
            string reason = MapReasonPhrase(code);
            if (res.IsBase64)
            {
                byte[] bin = string.IsNullOrEmpty(res.Body) ? Array.Empty<byte>() : Convert.FromBase64String(res.Body);
                int bytesOut = await WriteBinaryResponseAsync(stream, code, reason, res.ContentType, bin, "private, max-age=3600", ct);
                RecordTraffic(ch, 0, bytesOut);
            }
            else
            {
                int bytesOut = await WriteResponseAsync(stream, code, reason, res.ContentType, res.Body ?? "{}", ct);
                RecordTraffic(ch, 0, bytesOut);
            }
        }
        catch (OperationCanceledException)
        {
            ch.PendingRpcs.TryRemove(reqId, out _);
            await WriteJsonAsync(stream, 504, new { ok = false, error = "等待电脑端返回数据超时（18秒）" }, ch, ct);
        }
    }

    private async Task HandlePcRpcResponseAsync(NetworkStream stream, HttpReq req, string token, CancellationToken ct)
    {
        if (!_channels.TryGetValue(token, out var ch))
        {
            await WriteJsonAsync(stream, 404, new { ok = false, error = "Channel not found" }, null, ct);
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(req.Body) ? "{}" : req.Body);
            var r = doc.RootElement;
            string pcId = r.TryGetProperty("pcId", out var pEl) ? (pEl.GetString()?.Trim() ?? "") : "";
            if (!CheckOrBindOwner(ch, pcId, "", out var conflictHost))
            {
                await WriteJsonAsync(stream, 409, new { ok = false, conflict = true, ownerHost = conflictHost, error = "识别码冲突" }, null, ct);
                return;
            }

            RecordTraffic(ch, req.RawBodyBytes, 0);

            string reqId = r.TryGetProperty("reqId", out var idEl) ? (idEl.GetString()?.Trim() ?? "") : "";
            int statusCode = r.TryGetProperty("statusCode", out var scEl) && scEl.TryGetInt32(out var sc) ? sc : 200;
            string contentType = r.TryGetProperty("contentType", out var ctEl) ? (ctEl.GetString() ?? "application/json; charset=utf-8") : "application/json; charset=utf-8";
            bool isBase64 = r.TryGetProperty("isBase64", out var b64El) && b64El.ValueKind == JsonValueKind.True;
            string body = r.TryGetProperty("body", out var bEl) ? (bEl.GetString() ?? "") : "";

            bool resolved = false;
            if (!string.IsNullOrEmpty(reqId) && ch.PendingRpcs.TryRemove(reqId, out var tcs))
            {
                resolved = tcs.TrySetResult(new RpcRelayPayload
                {
                    StatusCode = statusCode,
                    ContentType = contentType,
                    IsBase64 = isBase64,
                    Body = body
                });
            }

            await WriteJsonAsync(stream, 200, new { ok = true, resolved }, ch, ct);
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(stream, 400, new { ok = false, error = ex.Message }, ch, ct);
        }
    }

    private async Task HandleClientTestPushAsync(NetworkStream stream, HttpReq req, string token, CancellationToken ct)
    {
        var ch = _channels.GetOrAdd(token, t => new RelayChannel(t));
        string source = "antigravity";
        if (!string.IsNullOrWhiteSpace(req.Body))
        {
            try
            {
                using var doc = JsonDocument.Parse(req.Body);
                if (doc.RootElement.TryGetProperty("source", out var sEl) && sEl.GetString() == "codex")
                    source = "codex";
            }
            catch { }
        }

        string sourceLabel = source == "codex" ? "Codex" : "反重力";
        long seq;
        long totalKB;
        bool pcOnline;
        lock (ch.Sync)
        {
            seq = Math.Max(ch.LatestSeq + 1, 1);
            ch.LatestSeq = seq;
            totalKB = (ch.BytesIn + ch.BytesOut) / 1024;
            pcOnline = ch.IsPcOnline();
        }

        var evtObj = new
        {
            seq,
            id = $"cloud_test_{RelayHelpers.NowMs()}",
            source,
            sourceLabel,
            sessionId = $"cloud-test-{RelayHelpers.NowMs()}",
            sessionName = $"{sourceLabel} 云中继联调测试",
            status = "completed",
            statusLabel = "已完成",
            conclusion = $"### 云中继推送测试成功\n\n当前通过专属识别码频道（`{RelayHelpers.MaskToken(token)}`）收到中继推送。\n\n- 电脑在线状态：{(pcOnline ? "在线" : "离线（请在本地电脑开启云同步）")}\n- 本频道累计中继流量：约 {totalKB} KB",
            preview = "云中继推送测试成功，外出 4G/5G 专属频道已打通！",
            project = "云中继",
            durationMs = 1000,
            timestamp = RelayHelpers.NowIso()
        };

        var evtJson = JsonSerializer.SerializeToElement(evtObj);
        lock (ch.Sync)
        {
            ch.RecentEvents.Insert(0, evtJson);
            if (ch.RecentEvents.Count > MaxEventsPerChannel)
                ch.RecentEvents.RemoveRange(MaxEventsPerChannel, ch.RecentEvents.Count - MaxEventsPerChannel);
            ch.EventsRelayed++;
            _stateDirty = true;
        }

        BroadcastChannelSse(ch, "task_event", evtJson, seq);
        StateUpdated?.Invoke();
        await WriteJsonAsync(stream, 200, new { ok = true, @event = evtObj, clientsNotified = ch.SseClients.Count }, ch, ct);
    }

    private RelayChannel GetOrCreateChannelReadOnly(string token)
    {
        return _channels.TryGetValue(token, out var existing) ? existing : new RelayChannel(token);
    }

    private List<JsonElement> GetMissedEvents(RelayChannel ch, long sinceSeq)
    {
        if (sinceSeq <= 0) return new List<JsonElement>();
        lock (ch.Sync)
        {
            return ch.RecentEvents
                .Where(e => e.TryGetProperty("seq", out var s) && s.TryGetInt64(out var sv) && sv > sinceSeq)
                .OrderBy(e => e.TryGetProperty("seq", out var s) && s.TryGetInt64(out var sv) ? sv : 0)
                .ToList();
        }
    }

    private object BuildClientStatePayload(RelayChannel ch, List<JsonElement>? missedEvents)
    {
        lock (ch.Sync)
        {
            bool pcOnline = ch.IsPcOnline();
            object offlineSources = new
            {
                antigravity = new { source = "antigravity", label = "反重力", connected = false, activeCount = 0, lastError = "您的电脑离线或未开启云同步" },
                codex = new { source = "codex", label = "Codex", connected = false, activeCount = 0, lastError = "您的电脑离线或未开启云同步" }
            };

            var serverInfo = new
            {
                appName = "AI 会话哨兵（云中继）",
                version = RelayHelpers.AppVersion,
                mode = "cloud",
                hostName = string.IsNullOrEmpty(ch.PcHostName) ? "云中继服务" : $"{ch.PcHostName} (云中继)",
                pcOnline,
                pcLastSeenAt = ch.PcLastSeenMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ch.PcLastSeenMs).ToString("yyyy-MM-ddTHH:mm:ss.fffZ") : null,
                connectedClients = ch.SseClients.Count,
                uptimeSec = _startedAtMs > 0 ? Math.Max(0, (RelayHelpers.NowMs() - _startedAtMs) / 1000) : 0,
                remoteReply = new
                {
                    enabled = pcOnline && ch.RemoteReplyEnabled,
                    antigravityReady = pcOnline && ch.RemoteReplyAgReady,
                    codexReady = pcOnline && ch.RemoteReplyCodexReady,
                    channelReady = !ch.PcStreams.IsEmpty,
                    attachmentsSupported = true,
                    controlSupported = true
                },
                traffic = new
                {
                    bytesIn = ch.BytesIn,
                    bytesOut = ch.BytesOut,
                    totalKB = (ch.BytesIn + ch.BytesOut) / 1024,
                    eventsRelayed = ch.EventsRelayed
                }
            };

            object activeObj = pcOnline && ch.ActiveSessions.HasValue ? ch.ActiveSessions.Value : Array.Empty<object>();
            object sourcesObj = pcOnline && ch.Sources.HasValue ? ch.Sources.Value : offlineSources;
            var recent = ch.RecentEvents.Take(60).ToList();

            if (missedEvents != null)
            {
                return new
                {
                    ok = true,
                    serverInfo,
                    sources = sourcesObj,
                    activeSessions = activeObj,
                    recentEvents = recent,
                    missedEvents,
                    latestSeq = ch.LatestSeq,
                    serverTime = RelayHelpers.NowIso()
                };
            }

            return new
            {
                ok = true,
                serverInfo,
                sources = sourcesObj,
                activeSessions = activeObj,
                recentEvents = recent,
                latestSeq = ch.LatestSeq,
                serverTime = RelayHelpers.NowIso()
            };
        }
    }

    private void BroadcastChannelSse(RelayChannel ch, string eventName, object dataObj, long? id)
    {
        if (ch.SseClients.IsEmpty) return;
        var frame = FormatSseFrame(eventName, dataObj, id);
        var ct = _cts?.Token ?? CancellationToken.None;

        _ = Task.Run(async () =>
        {
            foreach (var kv in ch.SseClients.ToArray())
            {
                var (ok, written) = await kv.Value.SendRawAsync(frame, ct);
                if (ok) RecordTraffic(ch, 0, written);
                else RemoveSseClient(ch, kv.Key);
            }
        });
    }

    private async Task SendHeartbeatsAsync()
    {
        const string ping = ":p\n\n";
        var ct = _cts?.Token ?? CancellationToken.None;
        foreach (var ch in _channels.Values)
        {
            if (!ch.SseClients.IsEmpty)
            {
                foreach (var kv in ch.SseClients.ToArray())
                {
                    var (ok, written) = await kv.Value.SendRawAsync(ping, ct);
                    if (ok) RecordTraffic(ch, 0, written);
                    else RemoveSseClient(ch, kv.Key);
                }
            }
            if (!ch.PcStreams.IsEmpty)
            {
                foreach (var kv in ch.PcStreams.ToArray())
                {
                    var (ok, written) = await kv.Value.SendRawAsync(ping, ct);
                    if (ok)
                    {
                        RecordTraffic(ch, 0, written);
                        lock (ch.Sync) { ch.PcLastSeenMs = RelayHelpers.NowMs(); }
                    }
                    else
                    {
                        RemovePcStream(ch, kv.Key);
                    }
                }
            }
        }
    }

    private void RemoveSseClient(RelayChannel ch, Guid id)
    {
        if (ch.SseClients.TryRemove(id, out var cli))
        {
            cli.Dispose();
            EmitLog($"手机断开频道 {RelayHelpers.MaskToken(ch.Token)} ({cli.RemoteIp})，该频道剩余 {ch.SseClients.Count} 台");
            StateUpdated?.Invoke();
        }
    }

    private static string FormatSseFrame(string eventName, object dataObj, long? id)
    {
        var sb = new StringBuilder();
        if (id.HasValue) sb.Append("id:").Append(id.Value).Append('\n');
        if (!string.IsNullOrEmpty(eventName)) sb.Append("event:").Append(eventName).Append('\n');
        sb.Append("data:").Append(JsonSerializer.Serialize(dataObj)).Append("\n\n");
        return sb.ToString();
    }

    private static string MapReasonPhrase(int code) => code switch
    {
        200 => "OK",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        409 => "Conflict",
        429 => "Too Many Requests",
        500 => "Internal Server Error",
        502 => "Bad Gateway",
        503 => "Service Unavailable",
        504 => "Gateway Timeout",
        _ => "Error"
    };

    private async Task WriteJsonAsync(NetworkStream stream, int code, object obj, RelayChannel? ch, CancellationToken ct)
    {
        var reason = MapReasonPhrase(code);
        var json = JsonSerializer.Serialize(obj);
        int bytesOut = await WriteResponseAsync(stream, code, reason, "application/json; charset=utf-8", json, ct);
        if (ch != null) RecordTraffic(ch, 0, bytesOut);
    }

    private static async Task<int> WriteBinaryResponseAsync(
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
            "Access-Control-Allow-Headers: Content-Type, X-Relay-Token, X-Monitor-Pin, X-File-Name, X-File-Mime\r\n" +
            "Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n" +
            $"Cache-Control: {cacheControl}\r\n" +
            "Connection: close\r\n\r\n";
        var headerBytes = Encoding.ASCII.GetBytes(headers);
        await stream.WriteAsync(headerBytes, 0, headerBytes.Length, ct);
        if (bodyBytes.Length > 0) await stream.WriteAsync(bodyBytes, 0, bodyBytes.Length, ct);
        await stream.FlushAsync(ct);
        return headerBytes.Length + bodyBytes.Length;
    }

    private static async Task<int> WriteResponseAsync(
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
            "Access-Control-Allow-Headers: Content-Type, X-Relay-Token, X-Monitor-Pin, X-File-Name, X-File-Mime\r\n" +
            "Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n\r\n";
        var headerBytes = Encoding.ASCII.GetBytes(headers);
        await stream.WriteAsync(headerBytes, 0, headerBytes.Length, ct);
        if (bodyBytes.Length > 0) await stream.WriteAsync(bodyBytes, 0, bodyBytes.Length, ct);
        await stream.FlushAsync(ct);
        return headerBytes.Length + bodyBytes.Length;
    }

    private static async Task<HttpReq?> ReadHttpRequestAsync(NetworkStream stream, IPAddress remoteIp, CancellationToken ct)
    {
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readCts.CancelAfter(TimeSpan.FromSeconds(10));
        var token = readCts.Token;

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
        var lines = Encoding.ASCII.GetString(allBytes, 0, headerEnd).Split("\r\n");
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

        var hdrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int c = lines[i].IndexOf(':');
            if (c > 0) hdrs[lines[i][..c].Trim()] = lines[i][(c + 1)..].Trim();
        }

        int bodyStart = headerEnd + 4;
        byte[] initialBodyBytes = allBytes.Length > bodyStart
            ? allBytes[bodyStart..]
            : Array.Empty<byte>();

        long? parsedContentLength = null;
        if (hdrs.TryGetValue("content-length", out var clStr) &&
            long.TryParse(clStr.Trim(), out long clVal) && clVal >= 0)
        {
            parsedContentLength = clVal;
        }
        bool isChunked = hdrs.TryGetValue("transfer-encoding", out var teHdr) &&
                         teHdr.Contains("chunked", StringComparison.OrdinalIgnoreCase);

        bool isRawStreamingUpload = method == "POST" && pathOnly == "/api/upload";
        string bodyText = "";
        int rawBodyLen = 0;

        if (!isRawStreamingUpload)
        {
            var bodyStream = new MemoryStream();
            if (initialBodyBytes.Length > 0) bodyStream.Write(initialBodyBytes, 0, initialBodyBytes.Length);

            if (parsedContentLength.HasValue && parsedContentLength.Value > 0)
            {
                long cl = Math.Min(parsedContentLength.Value, 4 * 1024 * 1024);
                while (bodyStream.Length < cl)
                {
                    int need = (int)Math.Min(chunk.Length, cl - bodyStream.Length);
                    int n = await stream.ReadAsync(chunk, 0, need, token);
                    if (n <= 0) break;
                    bodyStream.Write(chunk, 0, n);
                }
                bodyText = Encoding.UTF8.GetString(bodyStream.ToArray());
            }
            rawBodyLen = (int)bodyStream.Length;
        }

        var req = new HttpReq
        {
            Method = method,
            Path = pathOnly,
            Body = bodyText,
            RawBodyBytes = rawBodyLen,
            InitialBodyBytes = isRawStreamingUpload ? initialBodyBytes : Array.Empty<byte>(),
            ContentLength = parsedContentLength,
            IsChunked = isChunked,
            RemoteAddress = remoteIp
        };
        foreach (var kv in hdrs) req.Headers[kv.Key] = kv.Value;
        if (!string.IsNullOrEmpty(queryStr))
        {
            var parsed = HttpUtility.ParseQueryString(queryStr);
            foreach (var k in parsed.AllKeys)
            {
                if (k != null) req.Query[k] = parsed[k] ?? "";
            }
        }
        return req;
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
        HttpReq req,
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
                    while (true)
                    {
                        var trailer = await reader.ReadLineAsync(ct);
                        if (trailer.Length == 0) break;
                    }
                    break;
                }
                await reader.CopyExactAsync(dest, chunkLen, ct);
                total += chunkLen;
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

    public void Dispose()
    {
        Stop();
    }
}
