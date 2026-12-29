using System.Text;
using System.Text.Json;

namespace AISessionMonitor;

/// <summary>
/// 监听引擎总控中心：协调反重力监听、Codex 监听、HTTP/SSE/UDP 服务与外出云中继
/// </summary>
public sealed class MonitorEngine : IDisposable
{
    public ConfigAndStore Store { get; }
    public AppConfig Config => Store.Config;

    private readonly AntigravityWatcher _agWatcher;
    private readonly CodexWatcher _codexWatcher;
    private readonly CloudRelayUplink _cloudRelay;
    private readonly MonitorHttpServer _httpServer;
    private readonly SessionReplyService _replyService;
    private readonly SessionHistoryService _historyService;

    private System.Threading.Timer? _pollTimer;
    private int _pollInFlight;
    private DateTime _lastSidecarMetaPollUtc = DateTime.MinValue;
    private string _lastActiveFingerprint = "";
    private long _startedAtMs;
    private volatile bool _isRunning;

    public bool IsRunning => _isRunning;
    public bool IsCloudMode => string.Equals(Config.PushMode, "cloud", StringComparison.OrdinalIgnoreCase);
    public int ConnectedClients => _httpServer.ConnectedClientCount;
    public long LatestSeq => Store.LatestSeq;

    public event Action<string>? LogAppended;
    public event Action? StateUpdated;
    public event Action? StopRequestedByApi;

    // 截图和合成测试隔离本机数据源，并限制测试服务只能在回环接口上访问。
    private readonly bool _isolated;

    /// <summary>初始化监听引擎，isolated 仅供截图和自动化测试使用。</summary>
    public MonitorEngine(string? overrideDataDir = null, bool isolated = false)
    {
        _isolated = isolated;
        Store = new ConfigAndStore(overrideDataDir);

        _historyService = new SessionHistoryService(
            getAgBrainDir: () => MonitorHelpers.ResolveAntigravityBrainDir(Config),
            getCodexHomeDir: () => MonitorHelpers.ResolveCodexHomeDir(Config),
            getDataDir: () => Store.DataDir,
            getActiveSessions: GetCombinedActiveSessions,
            log: EmitLog) { UseSidecar = !isolated };

        _agWatcher = new AntigravityWatcher(
            getBrainDir: () => MonitorHelpers.ResolveAntigravityBrainDir(Config),
            getNotifyAskQuestion: () => Config.NotifyAskQuestion,
            onEvent: e => HandleNewTaskEvent(e),
            log: EmitLog,
            getCachedTitle: id => _historyService.TryGetCachedAntigravityTitle(id, out var t) ? t : null,
            getCachedProject: id => _historyService.TryGetCachedAntigravityProject(id, out var p) ? p : null);

        _codexWatcher = new CodexWatcher(
            getCodexHome: () => MonitorHelpers.ResolveCodexHomeDir(Config),
            onEvent: e => HandleNewTaskEvent(e),
            log: EmitLog);

        _historyService.IsCodexStoppedByUserAfter = (sid, mtimeUtc) => _codexWatcher.WasStoppedByUserAfter(sid, mtimeUtc);

        _cloudRelay = new CloudRelayUplink(Config.CloudRelay, () => Config.PcId, EmitLog);
        _httpServer = new MonitorHttpServer(this, EmitLog);
        _replyService = new SessionReplyService(
            EmitLog,
            () => MonitorHelpers.ResolveCodexHomeDir(Config),
            () => _isolated ? Path.Combine(Store.DataDir, "uploads") : SessionReplyService.GetDefaultUploadsDir(),
            onCodexProcessKilled: sid =>
            {
                _codexWatcher.MarkStoppedByUser(sid);
                BroadcastLiveStateNow();
            });
        _httpServer.ClientsChanged += () => StateUpdated?.Invoke();
    }

    public Task<object> GetSessionsListAsync(string sourceFilter, int limit)
        => _historyService.GetSessionsListAsync(sourceFilter, limit);

    public Task<object> GetSessionMessagesAsync(string source, string sessionId, int limit)
        => _historyService.GetSessionMessagesAsync(source, sessionId, limit);

    public (bool Ok, byte[]? Bytes, string ContentType, string Error) GetCompressedMedia(string mediaId)
        => _historyService.GetCompressedMedia(mediaId);

    public async Task<RpcTunnelResponse> HandleRpcTunnelRequestAsync(RpcTunnelRequest req)
    {
        var q = req.Query ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var action = (req.Action ?? "").Trim().ToLowerInvariant();
        try
        {
            if (action == "sessions")
            {
                string src = q.TryGetValue("source", out var s) ? s : "all";
                int lim = q.TryGetValue("limit", out var l) && int.TryParse(l, out var lv) ? lv : 100;
                var data = await GetSessionsListAsync(src, lim);
                return new RpcTunnelResponse { StatusCode = 200, JsonBody = JsonSerializer.Serialize(data) };
            }
            if (action == "session_messages")
            {
                string src = q.TryGetValue("source", out var s) ? s : "";
                string sid = q.TryGetValue("id", out var i) ? i : "";
                int lim = q.TryGetValue("limit", out var l) && int.TryParse(l, out var lv) ? lv : 80;
                var data = await GetSessionMessagesAsync(src, sid, lim);
                return new RpcTunnelResponse { StatusCode = 200, JsonBody = JsonSerializer.Serialize(data) };
            }
            if (action == "media")
            {
                string mid = q.TryGetValue("id", out var i) ? i : "";
                var (ok, bytes, mime, err) = GetCompressedMedia(mid);
                if (!ok || bytes == null)
                {
                    return new RpcTunnelResponse
                    {
                        StatusCode = 404,
                        JsonBody = JsonSerializer.Serialize(new { ok = false, error = err })
                    };
                }
                return new RpcTunnelResponse
                {
                    StatusCode = 200,
                    ContentType = mime,
                    BinaryBody = bytes
                };
            }
            return new RpcTunnelResponse
            {
                StatusCode = 404,
                JsonBody = JsonSerializer.Serialize(new { ok = false, error = $"Unknown RPC action: {action}" })
            };
        }
        catch (Exception ex)
        {
            return new RpcTunnelResponse
            {
                StatusCode = 500,
                JsonBody = JsonSerializer.Serialize(new { ok = false, error = ex.Message })
            };
        }
    }

    public RemoteReplyCapability GetRemoteReplyCapability()
        // 关闭远程回复的合成测试不探测用户的插件或 CLI。
        => _isolated && !Config.AllowRemoteReply
            ? new RemoteReplyCapability()
            : _replyService.GetCapability(Config.AllowRemoteReply, channelReady: !IsCloudMode || _cloudRelay.IsCommandStreamConnected);

    public (bool Ok, string Message) InstallOrRepairAntigravityPlugin()
        => _replyService.InstallOrRepairAntigravityPlugin();

    public void SetAllowRemoteReply(bool enabled)
    {
        Config.AllowRemoteReply = enabled;
        Store.SaveConfig(Config);
        var cap = GetRemoteReplyCapability();
        EmitLog(enabled
            ? $"已开启「允许手机远程回复」（反重力桥接：{(cap.AntigravityReady ? "就绪" : "未运行")} | Codex CLI：{(cap.CodexReady ? "就绪" : "未找到")}）"
            : "已关闭「允许手机远程回复」开关。");

        if (_isRunning)
        {
            var active = GetCombinedActiveSessions();
            var sources = BuildSourcesObject();
            if (_httpServer.IsRunning)
            {
                _httpServer.BroadcastSse("active_update", new
                {
                    activeSessions = active,
                    sources,
                    remoteReply = cap,
                    serverTime = MonitorHelpers.NowIso()
                });
            }
            if (IsCloudMode)
            {
                _ = _cloudRelay.PushStateAsync(active, sources, Store.LatestSeq, cap);
            }
        }
        StateUpdated?.Invoke();
    }

    public Task<(bool Ok, ReplyAttachmentItem? Attachment, string Error)> SaveUploadedAttachmentAsync(
        string fileName,
        string mime,
        Func<Stream, CancellationToken, Task<long>> writeBodyToStreamAsync,
        CancellationToken ct = default)
        => _replyService.SaveUploadedAttachmentAsync(fileName, mime, writeBodyToStreamAsync, ct);

    public Task<SessionControlResult> HandleSessionControlAsync(SessionControlRequest req)
        => _replyService.ExecuteControlAsync(req, Config.AllowRemoteReply);

    public async Task<SessionControlResult> HandleSessionControlFromBodyAsync(string jsonBody)
    {
        SessionControlRequest? req = null;
        try
        {
            req = JsonSerializer.Deserialize<SessionControlRequest>(
                string.IsNullOrWhiteSpace(jsonBody) ? "{}" : jsonBody,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch { }

        if (req == null)
        {
            return new SessionControlResult
            {
                Ok = false,
                StatusCode = 400,
                Error = "控制请求 JSON 格式无效"
            };
        }
        return await HandleSessionControlAsync(req);
    }

    private void BroadcastLiveStateNow()
    {
        if (!_isRunning) return;
        var active = GetCombinedActiveSessions();
        var sources = BuildSourcesObject();
        var rrCap = GetRemoteReplyCapability();
        if (_httpServer.IsRunning)
        {
            _httpServer.BroadcastSse("active_update", new
            {
                activeSessions = active,
                sources,
                remoteReply = rrCap,
                serverTime = MonitorHelpers.NowIso()
            });
        }
        if (IsCloudMode)
        {
            _ = _cloudRelay.PushStateAsync(active, sources, Store.LatestSeq, rrCap);
        }
        StateUpdated?.Invoke();
    }

    public Task<ReplyExecutionResult> HandleRemoteReplyAsync(ReplyCommandRequest req)
        => _replyService.ExecuteReplyAsync(
            req,
            Config.AllowRemoteReply,
            downloadCloudUploadAsync: _cloudRelay.DownloadStagedUploadToStreamAsync);

    public async Task<ReplyExecutionResult> HandleRemoteReplyFromBodyAsync(string jsonBody)
    {
        ReplyCommandRequest? req = null;
        try
        {
            req = JsonSerializer.Deserialize<ReplyCommandRequest>(
                string.IsNullOrWhiteSpace(jsonBody) ? "{}" : jsonBody,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch { }

        if (req == null)
        {
            return new ReplyExecutionResult
            {
                Ok = false,
                StatusCode = 400,
                Error = "回复请求 JSON 格式无效"
            };
        }
        return await HandleRemoteReplyAsync(req);
    }

    public Task<TokenCheckResult> CheckCloudTokenAsync(string url, string token, CancellationToken ct = default)
        => _cloudRelay.CheckTokenAvailabilityAsync(url, token, ct);

    public Task ReleaseOldCloudTokenAsync(string url, string oldToken)
        => _cloudRelay.ReleaseTokenQuietlyAsync(url, oldToken);

    public void EmitLog(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        LogAppended?.Invoke(line);
    }

    public async Task StartAsync(AppConfig updatedConfig, bool forceStartLocalHttp = false)
    {
        Stop();

        bool isCloud = string.Equals(updatedConfig.PushMode, "cloud", StringComparison.OrdinalIgnoreCase);
        updatedConfig.PushMode = isCloud ? "cloud" : "lan";
        updatedConfig.CloudRelay ??= new CloudRelayConfig();
        updatedConfig.CloudRelay.Url = MonitorHelpers.NormalizeCloudRelayUrl(updatedConfig.CloudRelay.Url);
        updatedConfig.CloudRelay.Enabled = isCloud && !string.IsNullOrEmpty(updatedConfig.CloudRelay.Url);

        Store.SaveConfig(updatedConfig);
        _cloudRelay.Configure(Config.CloudRelay);

        _startedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _lastActiveFingerprint = "";
        _agWatcher.ResetBaseline();
        _codexWatcher.ResetBaseline();

        // 先完成首轮双端基线扫描，确保首帧状态立即可见
        await RunPollCycleAsync();

        // 局域网模式（或自动化测试模式）开启本地 HTTP + UDP 自动发现；纯云推送模式无需占端口也无需防火墙
        if (!isCloud || forceStartLocalHttp)
        {
            _httpServer.Start(Config.Port, Config.UdpPort, loopbackOnly: _isolated);
        }

        _isRunning = true;

        if (isCloud)
        {
            EmitLog($"云推送模式已启动（云配对码：{Config.CloudRelay.Token}）");
            await _cloudRelay.PushStateAsync(GetCombinedActiveSessions(), BuildSourcesObject(), Store.LatestSeq, GetRemoteReplyCapability());
            _cloudRelay.StartHeartbeat(() => (GetCombinedActiveSessions(), BuildSourcesObject(), Store.LatestSeq, GetRemoteReplyCapability()));
            _cloudRelay.StartCommandStream(HandleRemoteReplyAsync, HandleRpcTunnelRequestAsync, () => StateUpdated?.Invoke(), HandleSessionControlAsync);
        }
        else
        {
            var ips = MonitorHelpers.GetLanIPs();
            var primaryIp = ips.Count > 0 ? ips[0] : "127.0.0.1";
            EmitLog($"局域网模式已启动：{primaryIp}:{Config.Port}（配对码：{Config.Pin}）");
        }

        var agSt = _agWatcher.GetSourceStatus();
        var cdxSt = _codexWatcher.GetSourceStatus();
        var rrCap = GetRemoteReplyCapability();
        EmitLog($"反重力：{agSt.Mode}（运行中 {agSt.ActiveCount}） | Codex：{cdxSt.Mode}（运行中 {cdxSt.ActiveCount}） | 手机远程回复：{(rrCap.Enabled ? "已开启" : "已关闭")}");

        _pollTimer = new System.Threading.Timer(_ => _ = RunPollCycleAsync(), null, 2000, 2000);
        StateUpdated?.Invoke();
    }

    public void Stop()
    {
        _pollTimer?.Dispose();
        _pollTimer = null;
        _cloudRelay.StopHeartbeat();
        bool wasCloud = IsCloudMode && _isRunning;
        if (wasCloud)
        {
            _cloudRelay.NotifyOfflineBestEffort();
        }
        _cloudRelay.StopCommandStream();

        bool wasRunning = _isRunning || _httpServer.IsRunning;
        _isRunning = false;
        _httpServer.Stop();

        if (wasRunning)
        {
            EmitLog("监听服务已停止。");
            StateUpdated?.Invoke();
        }
    }

    public void RequestStopFromApi()
    {
        StopRequestedByApi?.Invoke();
    }

    public bool CheckPin(MonitorHttpServer.HttpReqContext req)
    {
        var pin = (Config.Pin ?? "").Trim();
        if (string.IsNullOrEmpty(pin)) return true;

        if (req.Headers.TryGetValue("x-monitor-pin", out var hPin) && hPin.Trim() == pin) return true;
        if (req.Query.TryGetValue("pin", out var qPin) && qPin.Trim() == pin) return true;
        return false;
    }

    public SourceStatus GetAntigravityStatus() => _agWatcher.GetSourceStatus();
    public SourceStatus GetCodexStatus() => _codexWatcher.GetSourceStatus();
    public CloudRelayStatus GetCloudStatus() => _cloudRelay.GetStatus();

    public List<ActiveSession> GetCombinedActiveSessions()
    {
        var list = new List<ActiveSession>(_agWatcher.ActiveSessions.Count + _codexWatcher.ActiveSessions.Count);
        list.AddRange(_agWatcher.ActiveSessions);
        list.AddRange(_codexWatcher.ActiveSessions);
        return list.OrderByDescending(x => x.StartedAt, StringComparer.Ordinal).ToList();
    }

    public List<TaskEvent> GetMissedEvents(long sinceSeq) => Store.GetMissedEventsSince(sinceSeq);

    public object BuildSourcesObject() => new
    {
        antigravity = _agWatcher.GetSourceStatus(),
        codex = _codexWatcher.GetSourceStatus()
    };

    public object BuildServerInfoObject()
    {
        var ips = MonitorHelpers.GetLanIPs();
        long uptimeSec = _startedAtMs > 0
            ? Math.Max(0, (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _startedAtMs) / 1000)
            : 0;
        return new
        {
            appName = "AI 会话哨兵",
            version = MonitorHelpers.AppVersion,
            hostName = Environment.MachineName,
            lanIps = ips,
            primaryIp = ips.Count > 0 ? ips[0] : "127.0.0.1",
            port = Config.Port,
            udpPort = Config.UdpPort,
            pinRequired = !string.IsNullOrWhiteSpace(Config.Pin),
            uptimeSec,
            connectedClients = _httpServer.ConnectedClientCount,
            cloudRelay = _cloudRelay.GetStatus(),
            remoteReply = GetRemoteReplyCapability()
        };
    }

    public object BuildHealthPayload(bool includeLocalSecrets)
    {
        var ips = MonitorHelpers.GetLanIPs();
        long uptimeSec = _startedAtMs > 0
            ? Math.Max(0, (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _startedAtMs) / 1000)
            : 0;

        if (includeLocalSecrets)
        {
            return new
            {
                ok = true,
                appName = "AI 会话哨兵",
                version = MonitorHelpers.AppVersion,
                hostName = Environment.MachineName,
                lanIps = ips,
                primaryIp = ips.Count > 0 ? ips[0] : "127.0.0.1",
                port = Config.Port,
                udpPort = Config.UdpPort,
                pinRequired = !string.IsNullOrWhiteSpace(Config.Pin),
                pin = Config.Pin,
                pid = Environment.ProcessId,
                uptimeSec,
                connectedClients = _httpServer.ConnectedClientCount,
                cloudRelay = _cloudRelay.GetStatus(),
                sources = BuildSourcesObject(),
                eventCount = Store.EventCount
            };
        }

        return new
        {
            ok = true,
            appName = "AI 会话哨兵",
            version = MonitorHelpers.AppVersion,
            hostName = Environment.MachineName,
            lanIps = ips,
            primaryIp = ips.Count > 0 ? ips[0] : "127.0.0.1",
            port = Config.Port,
            udpPort = Config.UdpPort,
            pinRequired = !string.IsNullOrWhiteSpace(Config.Pin),
            uptimeSec,
            connectedClients = _httpServer.ConnectedClientCount,
            cloudRelay = _cloudRelay.GetStatus(),
            sources = BuildSourcesObject(),
            eventCount = Store.EventCount
        };
    }

    public object BuildFullStatePayload(List<TaskEvent>? missedEvents)
    {
        if (missedEvents != null)
        {
            return new
            {
                ok = true,
                serverInfo = BuildServerInfoObject(),
                sources = BuildSourcesObject(),
                activeSessions = GetCombinedActiveSessions(),
                recentEvents = Store.GetRecentEvents(80),
                missedEvents,
                latestSeq = Store.LatestSeq,
                serverTime = MonitorHelpers.NowIso()
            };
        }

        return new
        {
            ok = true,
            serverInfo = BuildServerInfoObject(),
            sources = BuildSourcesObject(),
            activeSessions = GetCombinedActiveSessions(),
            recentEvents = Store.GetRecentEvents(80),
            latestSeq = Store.LatestSeq,
            serverTime = MonitorHelpers.NowIso()
        };
    }

    public object TriggerTestPush(string source = "antigravity", string? customTitle = null, string? customConclusion = null, string status = "completed")
    {
        bool isCodex = string.Equals(source, "codex", StringComparison.OrdinalIgnoreCase);
        var srcKey = isCodex ? "codex" : "antigravity";
        var srcLabel = isCodex ? "Codex" : "反重力";
        var statusLabel = status switch
        {
            "failed" => "执行异常",
            "cancelled" => "已中止",
            "waiting" => "等待你回复",
            _ => "已完成"
        };

        var ips = MonitorHelpers.GetLanIPs();
        var primaryIp = ips.Count > 0 ? ips[0] : "127.0.0.1";
        var conclusion = customConclusion ??
            $"### 测试推送成功\n\n这是一条来自 **AI 会话哨兵桌面端（{srcLabel}）** 的联调测试提醒。\n\n" +
            $"- 电脑主机：`{Environment.MachineName}`\n" +
            $"- 当前监听地址：`{primaryIp}:{Config.Port}`\n" +
            $"- 如果你的手机收到了顶部横幅弹窗，说明通道与后台保活全部畅通！";

        var evt = HandleNewTaskEvent(new TaskEvent
        {
            DedupKey = $"test:{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}:{Guid.NewGuid():N}",
            Source = srcKey,
            SourceLabel = srcLabel,
            SessionId = $"test-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
            SessionName = customTitle ?? $"{srcLabel} 联调测试任务",
            Status = status,
            StatusLabel = statusLabel,
            Conclusion = conclusion,
            Preview = status == "waiting"
                ? "❓ 等待你回复：这是一条反重力提问弹窗联调测试"
                : MonitorHelpers.ToPlainPreview(conclusion),
            Project = "AI会话哨兵",
            DurationMs = 3600,
            Timestamp = MonitorHelpers.NowIso()
        });

        return new
        {
            ok = true,
            @event = evt,
            clientsNotified = _httpServer.ConnectedClientCount
        };
    }

    public object TriggerTestPushFromBody(string jsonBody)
    {
        string source = "antigravity";
        string? title = null;
        string? conclusion = null;
        string status = "completed";

        if (!string.IsNullOrWhiteSpace(jsonBody))
        {
            try
            {
                using var doc = JsonDocument.Parse(jsonBody);
                var r = doc.RootElement;
                if (r.TryGetProperty("source", out var sEl) && sEl.GetString() is string s && !string.IsNullOrWhiteSpace(s))
                    source = s;
                if (r.TryGetProperty("sessionName", out var nEl) && nEl.GetString() is string n && !string.IsNullOrWhiteSpace(n))
                    title = n;
                if (r.TryGetProperty("conclusion", out var cEl) && cEl.GetString() is string c && !string.IsNullOrWhiteSpace(c))
                    conclusion = c;
                if (r.TryGetProperty("status", out var stEl) && stEl.GetString() is string st && !string.IsNullOrWhiteSpace(st))
                    status = st;
            }
            catch
            {
                // 使用默认值
            }
        }
        return TriggerTestPush(source, title, conclusion, status);
    }

    public async Task<object> HandleInternalRefreshAgAsync(string jsonBody)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(jsonBody) ? "{}" : jsonBody);
            var r = doc.RootElement;
            var ls = r.TryGetProperty("lsAddress", out var lEl) ? lEl.GetString() : null;
            var csrf = r.TryGetProperty("csrfToken", out var cEl) ? cEl.GetString() : null;
            var cid = r.TryGetProperty("monitorConversationId", out var mEl) ? mEl.GetString() : null;
            _agWatcher.UpdateApiCredentials(ls, csrf, cid);
            await RunPollCycleAsync();
        }
        catch (Exception ex)
        {
            EmitLog($"刷新 Antigravity 凭证失败：{ex.Message}");
        }

        return new
        {
            ok = true,
            pin = Config.Pin,
            serverInfo = BuildServerInfoObject(),
            sources = BuildSourcesObject()
        };
    }

    public async Task<object> HandleInternalConfigCloudAsync(string jsonBody)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(jsonBody) ? "{}" : jsonBody);
            var r = doc.RootElement;
            bool enabled = r.TryGetProperty("enabled", out var eEl) && eEl.GetBoolean();
            string url = r.TryGetProperty("url", out var uEl) ? (uEl.GetString() ?? "").Trim().TrimEnd('/') : "";
            string token = r.TryGetProperty("token", out var tEl) ? (tEl.GetString() ?? "").Trim() : "";

            Config.CloudRelay = new CloudRelayConfig
            {
                Enabled = enabled && !string.IsNullOrEmpty(url) && !string.IsNullOrEmpty(token),
                Url = url,
                Token = token
            };
            Store.SaveConfig(Config);
            _cloudRelay.Configure(Config.CloudRelay);

            if (Config.CloudRelay.Enabled)
            {
                await _cloudRelay.PushStateAsync(GetCombinedActiveSessions(), BuildSourcesObject(), Store.LatestSeq, GetRemoteReplyCapability());
                _cloudRelay.StartHeartbeat(() => (GetCombinedActiveSessions(), BuildSourcesObject(), Store.LatestSeq, GetRemoteReplyCapability()));
                _cloudRelay.StartCommandStream(HandleRemoteReplyAsync, HandleRpcTunnelRequestAsync, () => StateUpdated?.Invoke(), HandleSessionControlAsync);
            }
            else
            {
                _cloudRelay.StopHeartbeat();
                _cloudRelay.StopCommandStream();
            }
            StateUpdated?.Invoke();
        }
        catch (Exception ex)
        {
            EmitLog($"更新云中继配置失败：{ex.Message}");
        }

        return new { ok = true, cloudRelay = _cloudRelay.GetStatus() };
    }

    private TaskEvent? HandleNewTaskEvent(TaskEvent raw)
    {
        var saved = Store.RecordEvent(raw);
        if (saved == null) return null;

        var targetDesc = IsCloudMode
            ? "云推送已投递"
            : $"局域网手机 {_httpServer.ConnectedClientCount} 台";
        EmitLog($"推送 #{saved.Seq} [{saved.SourceLabel} · {saved.StatusLabel}] {saved.SessionName}（{targetDesc}）");

        if (_httpServer.IsRunning)
        {
            _httpServer.BroadcastSse("task_event", saved, saved.Seq);
        }
        _cloudRelay.PushEventWithRetry(saved, GetCombinedActiveSessions(), BuildSourcesObject());
        StateUpdated?.Invoke();
        return saved;
    }

    private async Task RunPollCycleAsync()
    {
        if (Interlocked.Exchange(ref _pollInFlight, 1) != 0) return;
        try
        {
            // 每 6 秒静默通过官方 Sidecar 同步一次反重力精确侧边栏标题与 RUN_STATE
            if ((DateTime.UtcNow - _lastSidecarMetaPollUtc).TotalSeconds >= 6)
            {
                _lastSidecarMetaPollUtc = DateTime.UtcNow;
                var sidecarList = await _historyService.FetchAntigravitySidecarConversationsAsync(120);
                _agWatcher.SyncSidecarMetadata(sidecarList);
            }

            _codexWatcher.Poll();
            await _agWatcher.PollAsync();

            var active = GetCombinedActiveSessions();
            var agSt = _agWatcher.GetSourceStatus();
            var cdxSt = _codexWatcher.GetSourceStatus();
            var sources = new { antigravity = agSt, codex = cdxSt };
            var rrCap = GetRemoteReplyCapability();

            var fp = JsonSerializer.Serialize(new
            {
                a = active.Select(x => $"{x.Source}:{x.Id}:{x.Status}:{x.SessionName}").ToArray(),
                ag = agSt.Connected,
                agm = agSt.Mode,
                cdx = cdxSt.Connected,
                rre = rrCap.Enabled,
                rrag = rrCap.AntigravityReady,
                rrcx = rrCap.CodexReady
            });

            if (fp != _lastActiveFingerprint)
            {
                _lastActiveFingerprint = fp;
                _httpServer.BroadcastSse("active_update", new
                {
                    activeSessions = active,
                    sources,
                    remoteReply = rrCap,
                    serverTime = MonitorHelpers.NowIso()
                });
                _ = _cloudRelay.PushStateAsync(active, sources, Store.LatestSeq, rrCap);
                StateUpdated?.Invoke();
            }
        }
        catch (Exception ex)
        {
            EmitLog($"监听轮询异常：{ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _pollInFlight, 0);
        }
    }

    public string RenderStatusHtml()
    {
        var ips = MonitorHelpers.GetLanIPs();
        var ipsHtml = ips.Count > 0
            ? string.Join(" / ", ips.Select(ip => $"<code>{ip}:{Config.Port}</code>"))
            : "<code>127.0.0.1</code>";
        var ag = _agWatcher.GetSourceStatus();
        var cdx = _codexWatcher.GetSourceStatus();

        return $@"<!doctype html>
<html lang=""zh-CN"">
<head><meta charset=""utf-8"" /><title>AI 会话哨兵 — 电脑端</title>
<style>
body{{margin:0;font-family:-apple-system,Segoe UI,Microsoft YaHei UI,sans-serif;background:#F5F6F8;color:#111827;padding:28px;}}
.card{{max-width:620px;margin:0 auto;background:#FFFFFF;border:1px solid #E5E7EB;border-radius:16px;padding:24px;box-shadow:0 2px 10px rgba(15,23,42,.04);}}
.grid{{display:grid;grid-template-columns:1fr 1fr;gap:12px;margin-top:16px;}}
.box{{background:#F9FAFB;border:1px solid #E5E7EB;border-radius:12px;padding:14px;}}
.lbl{{font-size:12px;color:#6B7280;margin-bottom:6px;}}
.val{{font-size:15px;font-weight:700;color:#111827;}}
.pin{{font-size:26px;color:#2563EB;letter-spacing:4px;font-family:Consolas,monospace;}}
code{{background:#EFF6FF;padding:3px 8px;border-radius:6px;color:#1D4ED8;font-family:Consolas,monospace;}}
</style></head>
<body><div class=""card"">
<h2 style=""margin:0 0 6px;font-size:19px"">AI 会话哨兵 · Windows 桌面端 v{MonitorHelpers.AppVersion}</h2>
<div style=""color:#6B7280;font-size:13px"">主机：{Environment.MachineName} · 已连局域网手机：{_httpServer.ConnectedClientCount} 台</div>
<div class=""grid"">
  <div class=""box""><div class=""lbl"">局域网连接地址</div><div class=""val"">{ipsHtml}</div></div>
  <div class=""box""><div class=""lbl"">手机配对码（PIN）</div><div class=""val pin"">{Config.Pin}</div></div>
  <div class=""box""><div class=""lbl"">反重力监听</div><div class=""val"" style=""color:{(ag.Connected ? "#16A34A" : "#D97706")}"">{ag.Mode}（运行中 {ag.ActiveCount}）</div></div>
  <div class=""box""><div class=""lbl"">Codex 桌面端</div><div class=""val"" style=""color:{(cdx.Connected ? "#16A34A" : "#D97706")}"">{cdx.Mode}（运行中 {cdx.ActiveCount}）</div></div>
</div></div></body></html>";
    }

    public void Dispose()
    {
        Stop();
        _cloudRelay.Dispose();
        _replyService.Dispose();
        _historyService.Dispose();
    }
}
