using System.Net;
using System.Text;
using System.Text.Json;

namespace AISessionMonitor;

public sealed record TokenCheckResult(
    bool Reachable,
    bool Available,
    bool Conflict,
    bool OwnedBySelf,
    string OwnerHost,
    string Message);

/// <summary>
/// 外出云服务器超省流上行同步客户端（支持多用户识别码冲突校验、旧码自动释放与 5GB/月 省流同步）
/// </summary>
public sealed class CloudRelayUplink : IDisposable
{
    private const int CloudMaxConclusionChars = 12000;
    private readonly HttpClient _http;
    private readonly HttpClient _streamHttp;
    private readonly Func<string> _getPcId;
    private readonly Action<string> _log;

    private bool _enabled;
    private string _url = "";
    private string _token = "";
    private bool _connected;
    private bool _commandStreamConnected;
    private int _remoteClients;
    private string? _lastPushAt;
    private string _lastError = "";
    private long _trafficKB;

    private System.Threading.Timer? _heartbeatTimer;
    private CancellationTokenSource? _cmdStreamCts;

    public bool IsCommandStreamConnected => _commandStreamConnected;

    public CloudRelayUplink(CloudRelayConfig initialCfg, Func<string> getPcId, Action<string> log)
    {
        _getPcId = getPcId;
        _log = log;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _streamHttp = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        Configure(initialCfg);
    }

    public void Configure(CloudRelayConfig cfg)
    {
        _url = (cfg.Url ?? "").Trim().TrimEnd('/');
        _token = (cfg.Token ?? "").Trim();
        _enabled = cfg.Enabled && !string.IsNullOrEmpty(_url) && !string.IsNullOrEmpty(_token);
        _connected = false;
        _lastError = "";
        if (!_enabled)
        {
            _remoteClients = 0;
        }
    }

    public CloudRelayStatus GetStatus() => new()
    {
        Enabled = _enabled,
        Url = _url,
        Connected = _connected,
        RemoteClients = _remoteClients,
        LastPushAt = _lastPushAt,
        LastError = _lastError,
        TrafficKB = _trafficKB,
        CommandStreamConnected = _commandStreamConnected
    };

    /// <summary>
    /// 向云中继服务器校验识别码是否已被其他电脑占用
    /// </summary>
    public async Task<TokenCheckResult> CheckTokenAvailabilityAsync(string rawUrl, string rawToken, CancellationToken ct = default)
    {
        var url = (rawUrl ?? "").Trim().TrimEnd('/');
        var token = (rawToken ?? "").Trim();

        if (string.IsNullOrEmpty(url))
            return new TokenCheckResult(false, false, false, false, "", "请先填写云中继服务器地址");
        if (string.IsNullOrEmpty(token))
            return new TokenCheckResult(false, false, false, false, "", "请填写专属识别码");
        if (token.Length < 6)
            return new TokenCheckResult(true, false, false, false, "", "识别码长度建议至少 6 位");

        try
        {
            var payload = new
            {
                token,
                pcId = _getPcId(),
                hostName = Environment.MachineName
            };
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{url}/relay/check-token");
            req.Headers.Add("X-Relay-Token", token);
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var resp = await _http.SendAsync(req, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);

            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                // 兼容旧版单用户 relay.mjs（无 check-token 接口）
                return new TokenCheckResult(true, true, false, false, "", "已连接旧版云中继（未开启多用户冲突校验）");
            }

            using var doc = JsonDocument.Parse(text);
            var r = doc.RootElement;
            bool available = r.TryGetProperty("available", out var av) && av.ValueKind == JsonValueKind.True;
            bool conflict = r.TryGetProperty("conflict", out var cf) && cf.ValueKind == JsonValueKind.True;
            bool ownedBySelf = r.TryGetProperty("ownedBySelf", out var own) && own.ValueKind == JsonValueKind.True;
            string ownerHost = r.TryGetProperty("ownerHost", out var oh) ? (oh.GetString() ?? "") : "";
            string msg = r.TryGetProperty("message", out var m)
                ? (m.GetString() ?? "")
                : (r.TryGetProperty("error", out var err) ? (err.GetString() ?? "") : "");

            return new TokenCheckResult(true, available, conflict, ownedBySelf, ownerHost, msg);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new TokenCheckResult(false, false, false, false, "", $"无法连接云中继：{ex.Message}");
        }
    }

    /// <summary>
    /// 更换识别码时礼貌通知云服务器释放旧识别码绑定
    /// </summary>
    public async Task ReleaseTokenQuietlyAsync(string rawUrl, string oldToken)
    {
        var url = (rawUrl ?? "").Trim().TrimEnd('/');
        var token = (oldToken ?? "").Trim();
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(token)) return;
        try
        {
            var payload = new { token, pcId = _getPcId() };
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{url}/relay/release-token");
            req.Headers.Add("X-Relay-Token", token);
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var _ = await _http.SendAsync(req);
        }
        catch
        {
            // 释放失败不影响主流程
        }
    }

    /// <summary>
    /// 电脑停止监听或切换回局域网模式时，主动通知云中继立即将本机标记为离线（秒级同步给手机）
    /// </summary>
    public void NotifyOfflineBestEffort()
    {
        if (!_enabled || string.IsNullOrEmpty(_url) || string.IsNullOrEmpty(_token)) return;
        try
        {
            var payload = new { pcId = _getPcId(), hostName = Environment.MachineName };
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{_url}/relay/pc-offline");
            req.Headers.Add("X-Relay-Token", _token);
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
            using var _ = _http.SendAsync(req, cts.Token).GetAwaiter().GetResult();
        }
        catch
        {
            // 离线通知超时或失败不影响本地停止流程
        }
    }

    public void StartHeartbeat(Func<(List<ActiveSession> Active, object Sources, long LatestSeq, RemoteReplyCapability RemoteReply)> getSnapshot)
    {
        StopHeartbeat();
        _heartbeatTimer = new System.Threading.Timer(async _ =>
        {
            if (!_enabled) return;
            var snap = getSnapshot();
            await PushStateAsync(snap.Active, snap.Sources, snap.LatestSeq, snap.RemoteReply, heartbeatOnly: true);
        }, null, TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(3));
    }

    public void StopHeartbeat()
    {
        _heartbeatTimer?.Dispose();
        _heartbeatTimer = null;
    }

    /// <summary>
    /// 建立低流量反向 SSE 指令通道（GET /relay/pc-stream），实时接收外出手机发来的远程回复与按需数据拉取（会话列表/对话内容/压缩图片）
    /// </summary>
    public void StartCommandStream(
        Func<ReplyCommandRequest, Task<ReplyExecutionResult>> onReplyCommand,
        Func<RpcTunnelRequest, Task<RpcTunnelResponse>>? onRpcRequest = null,
        Action? onConnectionChanged = null,
        Func<SessionControlRequest, Task<SessionControlResult>>? onControlCommand = null)
    {
        StopCommandStream();
        if (!_enabled) return;

        var cts = new CancellationTokenSource();
        _cmdStreamCts = cts;
        _ = Task.Run(() => RunCommandStreamLoopAsync(onReplyCommand, onRpcRequest, onConnectionChanged, onControlCommand, cts.Token));
    }

    public void StopCommandStream()
    {
        try { _cmdStreamCts?.Cancel(); } catch { }
        _cmdStreamCts?.Dispose();
        _cmdStreamCts = null;
        _commandStreamConnected = false;
    }

    private async Task RunCommandStreamLoopAsync(
        Func<ReplyCommandRequest, Task<ReplyExecutionResult>> onReplyCommand,
        Func<RpcTunnelRequest, Task<RpcTunnelResponse>>? onRpcRequest,
        Action? onConnectionChanged,
        Func<SessionControlRequest, Task<SessionControlResult>>? onControlCommand,
        CancellationToken ct)
    {
        int backoffMs = 2000;

        while (!ct.IsCancellationRequested && _enabled)
        {
            try
            {
                var pcId = Uri.EscapeDataString(_getPcId());
                var hostName = Uri.EscapeDataString(Environment.MachineName);
                var streamUrl = $"{_url}/relay/pc-stream?pcId={pcId}&hostName={hostName}";

                using var req = new HttpRequestMessage(HttpMethod.Get, streamUrl);
                req.Headers.Add("X-Relay-Token", _token);
                req.Headers.Add("Accept", "text/event-stream");

                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(TimeSpan.FromSeconds(10));
                using var resp = await _streamHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, connectCts.Token);

                if (resp.StatusCode == HttpStatusCode.NotFound)
                {
                    // 兼容旧版云中继（尚未升级到 v2.2.0）：降频重试，不影响单向推送
                    _commandStreamConnected = false;
                    onConnectionChanged?.Invoke();
                    await Task.Delay(TimeSpan.FromMinutes(2), ct);
                    continue;
                }

                if (resp.StatusCode == HttpStatusCode.Conflict)
                {
                    _commandStreamConnected = false;
                    onConnectionChanged?.Invoke();
                    _log("云中继双向指令通道拒绝接入（识别码冲突 HTTP 409），已停止重连。");
                    return;
                }

                if (!resp.IsSuccessStatusCode)
                {
                    throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}");
                }

                _commandStreamConnected = true;
                backoffMs = 2000;
                onConnectionChanged?.Invoke();

                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var reader = new StreamReader(stream, Encoding.UTF8);

                string eventType = "message";
                var dataBuf = new StringBuilder();

                while (!ct.IsCancellationRequested && _enabled)
                {
                    // 65 秒读超时（兼容云中继 45 秒极简心跳，自动识别半开断线）
                    using var lineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    lineCts.CancelAfter(TimeSpan.FromSeconds(65));
                    string? line = await reader.ReadLineAsync(lineCts.Token);
                    if (line == null) break;

                    if (line.Length == 0)
                    {
                        if (dataBuf.Length > 0)
                        {
                            var ev = eventType;
                            var payload = dataBuf.ToString();
                            dataBuf.Clear();
                            if (ev == "reply_command")
                            {
                                _ = HandleIncomingReplyCommandAsync(payload, onReplyCommand);
                            }
                            else if (ev == "control_command" && onControlCommand != null)
                            {
                                _ = HandleIncomingControlCommandAsync(payload, onControlCommand);
                            }
                            else if (ev == "rpc_request" && onRpcRequest != null)
                            {
                                _ = HandleIncomingRpcRequestAsync(payload, onRpcRequest);
                            }
                        }
                        eventType = "message";
                        continue;
                    }
                    if (line.StartsWith(':')) continue;
                    if (line.StartsWith("event:", StringComparison.Ordinal))
                    {
                        eventType = line[6..].Trim();
                    }
                    else if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        if (dataBuf.Length > 0) dataBuf.Append('\n');
                        dataBuf.Append(line[5..].Trim());
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // 静默重连（退避 2s -> 15s）
            }

            if (_commandStreamConnected)
            {
                _commandStreamConnected = false;
                onConnectionChanged?.Invoke();
            }

            try
            {
                await Task.Delay(backoffMs, ct);
                backoffMs = Math.Min(backoffMs * 2, 15000);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task HandleIncomingReplyCommandAsync(
        string jsonPayload,
        Func<ReplyCommandRequest, Task<ReplyExecutionResult>> onReplyCommand)
    {
        ReplyCommandRequest? cmd = null;
        try
        {
            cmd = JsonSerializer.Deserialize<ReplyCommandRequest>(jsonPayload, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
        }
        catch { }

        if (cmd == null || string.IsNullOrWhiteSpace(cmd.ReplyId)) return;

        ReplyExecutionResult result;
        try
        {
            result = await onReplyCommand(cmd);
        }
        catch (Exception ex)
        {
            result = new ReplyExecutionResult
            {
                Ok = false,
                StatusCode = 500,
                Source = cmd.Source,
                SessionId = cmd.SessionId,
                Error = $"本地执行回复异常：{ex.Message}"
            };
        }

        try
        {
            await PostJsonAsync("/relay/reply-ack", new
            {
                pcId = _getPcId(),
                replyId = cmd.ReplyId,
                ok = result.Ok,
                statusCode = result.StatusCode,
                mode = result.Mode,
                message = result.Message,
                error = result.Error
            });
        }
        catch (Exception ex)
        {
            _log($"回传云中继回复结果失败：{ex.Message}");
        }
    }

    private async Task HandleIncomingControlCommandAsync(
        string jsonPayload,
        Func<SessionControlRequest, Task<SessionControlResult>> onControlCommand)
    {
        SessionControlRequest? cmd = null;
        try
        {
            cmd = JsonSerializer.Deserialize<SessionControlRequest>(jsonPayload, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
        }
        catch { }

        if (cmd == null || string.IsNullOrWhiteSpace(cmd.ControlId)) return;

        SessionControlResult result;
        try
        {
            result = await onControlCommand(cmd);
        }
        catch (Exception ex)
        {
            result = new SessionControlResult
            {
                Ok = false,
                StatusCode = 500,
                Source = cmd.Source,
                SessionId = cmd.SessionId,
                Action = cmd.Action,
                Error = $"本地执行会话控制异常：{ex.Message}"
            };
        }

        try
        {
            await PostJsonAsync("/relay/control-ack", new
            {
                pcId = _getPcId(),
                controlId = cmd.ControlId,
                ok = result.Ok,
                statusCode = result.StatusCode,
                action = result.Action,
                mode = result.Mode,
                status = result.Status,
                message = result.Message,
                error = result.Error
            });
        }
        catch (Exception ex)
        {
            _log($"回传云中继控制结果失败：{ex.Message}");
        }
    }

    private async Task HandleIncomingRpcRequestAsync(
        string jsonPayload,
        Func<RpcTunnelRequest, Task<RpcTunnelResponse>> onRpcRequest)
    {
        RpcTunnelRequest? rpcReq = null;
        try
        {
            rpcReq = JsonSerializer.Deserialize<RpcTunnelRequest>(jsonPayload, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
        }
        catch { }

        if (rpcReq == null || string.IsNullOrWhiteSpace(rpcReq.ReqId)) return;

        RpcTunnelResponse resp;
        try
        {
            resp = await onRpcRequest(rpcReq);
        }
        catch (Exception ex)
        {
            resp = new RpcTunnelResponse
            {
                StatusCode = 500,
                ContentType = "application/json; charset=utf-8",
                JsonBody = JsonSerializer.Serialize(new { ok = false, error = ex.Message })
            };
        }

        try
        {
            bool isBinary = resp.BinaryBody != null;
            string bodyPayload = isBinary
                ? Convert.ToBase64String(resp.BinaryBody!)
                : (resp.JsonBody ?? "{}");

            await PostJsonAsync("/relay/rpc-response", new
            {
                pcId = _getPcId(),
                reqId = rpcReq.ReqId,
                statusCode = resp.StatusCode,
                contentType = resp.ContentType,
                isBase64 = isBinary,
                body = bodyPayload
            });
        }
        catch (Exception ex)
        {
            _log($"回传云中继按需拉取数据失败（{rpcReq.Action}）：{ex.Message}");
        }
    }

    /// <summary>
    /// 流式下载云中继暂存的手机附件（64 KB 缓冲区、无大小上限、60 秒单次读超时，零整文件驻留内存）
    /// </summary>
    public async Task<(bool Ok, long BytesCopied, string Error)> DownloadStagedUploadToStreamAsync(
        string uploadId,
        Stream destination,
        CancellationToken ct = default)
    {
        if (!_enabled || string.IsNullOrEmpty(_url) || string.IsNullOrEmpty(_token))
        {
            return (false, 0, "云中继未启用或地址为空");
        }
        if (string.IsNullOrWhiteSpace(uploadId))
        {
            return (false, 0, "附件 ID 为空");
        }

        try
        {
            var pcId = Uri.EscapeDataString(_getPcId());
            var dlUrl = $"{_url}/relay/upload?id={Uri.EscapeDataString(uploadId.Trim())}&pcId={pcId}";
            using var req = new HttpRequestMessage(HttpMethod.Get, dlUrl);
            req.Headers.Add("X-Relay-Token", _token);

            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(30));
            using var resp = await _streamHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, connectCts.Token);

            if (!resp.IsSuccessStatusCode)
            {
                var errBody = await resp.Content.ReadAsStringAsync(ct);
                string detail = $"HTTP {(int)resp.StatusCode}";
                try
                {
                    using var doc = JsonDocument.Parse(errBody);
                    if (doc.RootElement.TryGetProperty("error", out var eEl) && eEl.GetString() is string es && !string.IsNullOrWhiteSpace(es))
                    {
                        detail = es;
                    }
                }
                catch { }
                return (false, 0, detail);
            }

            long? expectedLen = resp.Content.Headers.ContentLength;
            await using var respStream = await resp.Content.ReadAsStreamAsync(ct);
            var buf = new byte[65536];
            long total = 0;

            while (true)
            {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(TimeSpan.FromSeconds(60));
                int n = await respStream.ReadAsync(buf, 0, buf.Length, readCts.Token);
                if (n <= 0) break;
                await destination.WriteAsync(buf, 0, n, ct);
                total += n;
            }
            await destination.FlushAsync(ct);

            if (expectedLen.HasValue && expectedLen.Value > 0 && total != expectedLen.Value)
            {
                return (false, total, $"云端附件下载不完整（预期 {expectedLen.Value} 字节，实收 {total} 字节）");
            }
            return (true, total, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (false, 0, "附件下载已取消");
        }
        catch (Exception ex)
        {
            return (false, 0, $"云端附件下载异常：{ex.Message}");
        }
    }

    public async Task PushStateAsync(
        List<ActiveSession> activeSessions,
        object sources,
        long latestSeq,
        RemoteReplyCapability? remoteReply = null,
        bool heartbeatOnly = false)
    {
        if (!_enabled) return;
        try
        {
            var payload = new
            {
                pcId = _getPcId(),
                hostName = Environment.MachineName,
                activeSessions,
                sources,
                latestSeq,
                remoteReply,
                heartbeatOnly
            };
            var res = await PostJsonAsync("/relay/push-state", payload);
            _connected = true;
            _lastError = "";
            _lastPushAt = MonitorHelpers.NowIso();
            if (res.HasValue)
            {
                if (res.Value.TryGetProperty("remoteClients", out var rc) && rc.TryGetInt32(out var rcVal))
                    _remoteClients = rcVal;
                if (res.Value.TryGetProperty("trafficKB", out var kb) && kb.TryGetInt64(out var kbVal))
                    _trafficKB = kbVal;
            }
        }
        catch (Exception ex)
        {
            _connected = false;
            _lastError = ex.Message;
        }
    }

    public void PushEventWithRetry(TaskEvent evt, List<ActiveSession> activeSessions, object sources)
    {
        if (!_enabled) return;

        var compactEvt = new TaskEvent
        {
            Seq = evt.Seq,
            Id = evt.Id,
            DedupKey = evt.DedupKey,
            Source = evt.Source,
            SourceLabel = evt.SourceLabel,
            SessionId = evt.SessionId,
            SessionName = evt.SessionName,
            Status = evt.Status,
            StatusLabel = evt.StatusLabel,
            Conclusion = evt.Conclusion.Length > CloudMaxConclusionChars
                ? evt.Conclusion[..CloudMaxConclusionChars] + "\n\n…（云端省流截断，回家连局域网可看完整长文）"
                : evt.Conclusion,
            Preview = evt.Preview,
            Project = evt.Project,
            DurationMs = evt.DurationMs,
            Timestamp = evt.Timestamp
        };

        _ = Task.Run(async () =>
        {
            int[] delays = { 0, 3000, 10000 };
            for (int i = 0; i < delays.Length; i++)
            {
                if (delays[i] > 0) await Task.Delay(delays[i]);
                if (!_enabled) return;
                try
                {
                    var res = await PostJsonAsync("/relay/push-event", new
                    {
                        pcId = _getPcId(),
                        hostName = Environment.MachineName,
                        @event = compactEvt,
                        activeSessions,
                        sources
                    });
                    _connected = true;
                    _lastError = "";
                    _lastPushAt = MonitorHelpers.NowIso();
                    if (res.HasValue && res.Value.TryGetProperty("remoteClients", out var rc) && rc.TryGetInt32(out var rcVal))
                        _remoteClients = rcVal;
                    return;
                }
                catch (Exception ex)
                {
                    _connected = false;
                    _lastError = ex.Message;
                    _log($"云中继事件上报失败（第 {i + 1} 次）：{ex.Message}");
                    if (ex.Message.Contains("409", StringComparison.Ordinal)) return;
                }
            }
        });
    }

    private async Task<JsonElement?> PostJsonAsync(string endpointPath, object payload)
    {
        var fullUrl = $"{_url}{endpointPath}";
        var json = JsonSerializer.Serialize(payload);
        using var req = new HttpRequestMessage(HttpMethod.Post, fullUrl);
        req.Headers.Add("X-Relay-Token", _token);
        req.Content = new StringContent(json, Encoding.UTF8, "application/json");

        using var resp = await _http.SendAsync(req);
        var text = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
        {
            string detail = text.Length > 140 ? text[..140] : text;
            try
            {
                using var errDoc = JsonDocument.Parse(text);
                if (errDoc.RootElement.TryGetProperty("error", out var eEl) && eEl.GetString() is string es)
                    detail = es;
            }
            catch { }
            throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}: {detail}");
        }
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.Clone();
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        StopHeartbeat();
        StopCommandStream();
        _http.Dispose();
        _streamHttp.Dispose();
    }
}
