using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AISessionMonitor;

/// <summary>
/// Antigravity（反重力）双引擎监听器：
///   - 引擎 1（默认开箱即用）：直接增量追踪 %USERPROFILE%\.gemini\antigravity\brain\&lt;id&gt;\.system_generated\logs\transcript.jsonl
///     支持检测：运行中 / 正常完成 / ask_question 等待人工回复 / 已中止 / 执行异常，并自动回查 transcript_full.jsonl 获取完整长文
///   - 引擎 2（可选 API 增强）：若用户通过反重力技能调用 /api/internal/refresh-ag 注入了本机凭证，则同步官方侧边栏自定义标题与精确 RUN_STATE
/// </summary>
public sealed class AntigravityWatcher
{
    private const int ActiveWindowHours = 48;
    private const int DiskRunningStaleMinutes = 20;
    private const int DiskRunningToolStaleMinutes = 180;
    private const int BackgroundTaskStaleMinutes = 45;
    private const int SubagentStaleMinutes = 30;
    private const int SelfMonitorGraceMs = 30000;

    private static readonly Regex UserRequestTagRegex = new(
        @"<USER_REQUEST>\s*([\s\S]*?)\s*</USER_REQUEST>",
        RegexOptions.Compiled);

    private static readonly Regex BgTaskStartRegex = new(
        @"^(?:Created At:[^\r\n]*\r?\n)?Tool is running as a background task with task id:\s*([A-Za-z0-9_./-]+)",
        RegexOptions.Compiled);

    private static readonly Regex BgTaskLogPathRegex = new(
        @"Task logs are available at:\s*file:///([^\r\n]+)",
        RegexOptions.Compiled);

    private static readonly Regex BgTaskDoneRegex = new(
        @"Task id\s+""([^""]+)""\s+(?:finished|was canceled|was cancelled|was killed|stopped|failed|exited|timed out)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SubagentCreatedRegex = new(
        @"^(?:Created At:[^\r\n]*\r?\n)?(?:Completed At:[^\r\n]*\r?\n)?Created the following subagent:\s*\{\s*""conversationId""\s*:\s*""([0-9a-fA-F-]+)""",
        RegexOptions.Compiled);

    private static readonly Regex SysMsgSenderRegex = new(
        @"\[Message\][^\r\n]*\bsender=([A-Za-z0-9_./-]+)",
        RegexOptions.Compiled);

    private readonly Func<string> _getBrainDir;
    private readonly Func<bool> _getNotifyAskQuestion;
    private readonly Func<string, string?>? _getCachedTitle;
    private readonly Func<string, string?>? _getCachedProject;
    private readonly Action<TaskEvent> _onEvent;
    private readonly Action<string> _log;
    private readonly HttpClient _httpClient;

    private string _lsAddress = "";
    private string _csrfToken = "";
    private string _monitorConvId = "";
    private long _monitorRefreshMs;
    private long _startedAtMs;

    private bool _initialized;
    private bool _diskConnected;
    private bool _apiConnected;
    private DateTime _lastSidecarSyncUtc = DateTime.MinValue;
    private string _lastError = "";
    private string? _lastPollAt;

    private readonly Dictionary<string, TranscriptTracker> _diskTrackers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ApiConversationMeta> _apiMeta = new(StringComparer.OrdinalIgnoreCase);

    public List<ActiveSession> ActiveSessions { get; private set; } = new();

    public AntigravityWatcher(
        Func<string> getBrainDir,
        Func<bool> getNotifyAskQuestion,
        Action<TaskEvent> onEvent,
        Action<string> log,
        Func<string, string?>? getCachedTitle = null,
        Func<string, string?>? getCachedProject = null)
    {
        _getBrainDir = getBrainDir;
        _getNotifyAskQuestion = getNotifyAskQuestion;
        _getCachedTitle = getCachedTitle;
        _getCachedProject = getCachedProject;
        _onEvent = onEvent;
        _log = log;
        _startedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _httpClient = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(4)
        };
    }

    public void SyncSidecarMetadata(List<SessionHistoryService.SidecarConversationMeta>? items)
    {
        if (items == null || items.Count == 0) return;
        foreach (var c in items)
        {
            if (string.IsNullOrEmpty(c.Id)) continue;
            _apiMeta[c.Id] = new ApiConversationMeta(c.Title, c.RunState);
        }
        _lastSidecarSyncUtc = DateTime.UtcNow;
        _apiConnected = true;
    }

    public void ResetBaseline()
    {
        _initialized = false;
        _startedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _diskTrackers.Clear();
        ActiveSessions = new List<ActiveSession>();
    }

    public void UpdateApiCredentials(string? lsAddress, string? csrfToken, string? monitorConversationId)
    {
        if (!string.IsNullOrWhiteSpace(lsAddress)) _lsAddress = lsAddress.Trim();
        if (!string.IsNullOrWhiteSpace(csrfToken)) _csrfToken = csrfToken.Trim();
        if (!string.IsNullOrWhiteSpace(monitorConversationId))
        {
            _monitorConvId = monitorConversationId.Trim();
            _monitorRefreshMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }
        _log($"已接入 Antigravity API 标题增强凭证 ({_lsAddress})");
    }

    public SourceStatus GetSourceStatus()
    {
        var connected = _diskConnected || _apiConnected;
        var mode = _apiConnected && _diskConnected
            ? "日志直连 + API标题增强"
            : (_diskConnected ? "本地日志直连" : (_apiConnected ? "API直连" : "未就绪"));

        return new SourceStatus
        {
            Source = "antigravity",
            Label = "反重力",
            Configured = true,
            Connected = connected,
            Mode = mode,
            LastError = connected ? "" : _lastError,
            LastPollAt = _lastPollAt,
            ActiveCount = ActiveSessions.Count
        };
    }

    public async Task PollAsync()
    {
        var brainDir = _getBrainDir();
        _lastPollAt = MonitorHelpers.NowIso();

        // 1. 可选 API 标题与精确运行态同步（静默容错，不可用时无缝回退纯磁盘模式）
        await PollApiOptionalAsync();

        // 2. 主引擎：扫描 brain 目录下的近期会话 transcript.jsonl
        if (!Directory.Exists(brainDir))
        {
            _diskConnected = false;
            _lastError = $"未找到反重力数据目录：{brainDir}";
            if (!_apiConnected)
            {
                ActiveSessions = new List<ActiveSession>();
            }
            return;
        }

        _diskConnected = true;
        _lastError = "";

        var cutoffUtc = DateTime.UtcNow.AddHours(-ActiveWindowHours);
        var activeList = new List<ActiveSession>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            // 按 transcript.jsonl 的真实最后写入时间筛选（Windows NTFS 追加深层日志文件不会更新父目录 mtime），
            // 同时无条件纳入 Sidecar 报告运行中以及已在追踪的会话，彻底杜绝旧会话恢复运行时漏监听！
            var candidates = new List<(string ConvId, string TranscriptPath, DateTime MtimeUtc, bool ForceInclude)>();
            foreach (var convDir in new DirectoryInfo(brainDir).EnumerateDirectories())
            {
                var convId = convDir.Name;
                var tp = Path.Combine(convDir.FullName, ".system_generated", "logs", "transcript.jsonl");
                if (!File.Exists(tp)) continue;
                DateTime mtimeUtc;
                try { mtimeUtc = File.GetLastWriteTimeUtc(tp); } catch { continue; }

                bool forceInclude = _diskTrackers.ContainsKey(convId) ||
                                    (_apiMeta.TryGetValue(convId, out var m) && m.RunState is "RUN_STATE_RUNNING" or "RUN_STATE_CANCELLING");
                if (mtimeUtc < cutoffUtc && !forceInclude) continue;
                candidates.Add((convId, tp, mtimeUtc, forceInclude));
            }

            var orderedCandidates = candidates
                .OrderByDescending(x => x.ForceInclude ? 1 : 0)
                .ThenByDescending(x => x.MtimeUtc)
                .Take(45)
                .ToList();

            foreach (var cand in orderedCandidates)
            {
                var convId = cand.ConvId;
                var transcriptPath = cand.TranscriptPath;
                var fi = new FileInfo(transcriptPath);

                seenIds.Add(convId);

                if (!_diskTrackers.TryGetValue(convId, out var tracker))
                {
                    tracker = new TranscriptTracker(convId, transcriptPath);
                    tracker.Refresh();

                    // 跳过非用户直接发起的纯内部子会话（首步不是 USER_EXPLICIT）
                    if (!tracker.IsUserConversation)
                    {
                        continue;
                    }

                    if (!_initialized)
                    {
                        // 启动基线：标记现有已完成与等待项为已通知，避免开机/启动时旧消息刷屏
                        tracker.SyncBaselineToCurrent();
                    }
                    else
                    {
                        // 运行期间新出现的目录：如果最后修改时间早于启动前，则同步基线；否则允许触发新完成事件
                        var mtimeMs = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                        if (mtimeMs < _startedAtMs - 5000)
                        {
                            tracker.SyncBaselineToCurrent();
                        }
                    }
                    _diskTrackers[convId] = tracker;
                }
                else
                {
                    tracker.Refresh();
                    if (!tracker.IsUserConversation) continue;
                }

                var title = ResolveConversationTitle(convId, tracker);
                var project = _getCachedProject?.Invoke(convId) ?? "";
                var apiState = _apiMeta.TryGetValue(convId, out var meta) ? meta : null;

                // 综合判断运行态：
                // 即使官方 runState 在等待后台命令/子代理回调期间暂时回落为 RUN_STATE_IDLE，
                // 只要当前会话仍有未结束的非守护后台任务或刚收到任务结束唤醒等待模型收尾，仍必须判定为「执行中」
                bool hasBgWork = tracker.HasActiveBackgroundWork() || tracker.IsAwaitingPostWakeupResponse();
                bool isRunning;
                bool isCancelling = false;
                if (_apiConnected && apiState != null)
                {
                    isRunning = apiState.RunState is "RUN_STATE_RUNNING" or "RUN_STATE_CANCELLING" || hasBgWork;
                    isCancelling = apiState.RunState == "RUN_STATE_CANCELLING";
                }
                else
                {
                    isRunning = tracker.IsDiskRunning() || hasBgWork;
                }

                if (isRunning && !tracker.IsWaitingAskQuestion)
                {
                    activeList.Add(new ActiveSession
                    {
                        Id = convId,
                        Source = "antigravity",
                        SourceLabel = "反重力",
                        SessionName = title,
                        Status = isCancelling ? "cancelling" : "running",
                        StatusLabel = isCancelling ? "正在中止" : "运行中",
                        Project = project,
                        StartedAt = tracker.CurrentTurnStartedAtIso ?? MonitorHelpers.NowIso(),
                        UpdatedAt = tracker.LastEventAtIso ?? MonitorHelpers.NowIso(),
                        IsSelfMonitor = IsSelfMonitorInGrace(convId)
                    });
                }

                if (!_initialized) continue;

                // 情况 A：检测到 ask_question 等待用户回复
                if (_getNotifyAskQuestion() &&
                    tracker.IsWaitingAskQuestion &&
                    tracker.LastAskQuestionStep > tracker.NotifiedAskQuestionStep &&
                    !IsSelfMonitorInGrace(convId))
                {
                    tracker.NotifiedAskQuestionStep = tracker.LastAskQuestionStep;
                    var fullText = tracker.BuildAskQuestionConclusion();
                    var firstQ = string.IsNullOrWhiteSpace(tracker.LastAskFirstQuestion)
                        ? "反重力正在等待你确认选项或回复问题"
                        : tracker.LastAskFirstQuestion;

                    EmitEvent(
                        dedupKey: $"ag:{convId}:ask:{tracker.LastAskQuestionStep}",
                        convId: convId,
                        title: title,
                        status: "waiting",
                        statusLabel: "等待你回复",
                        conclusion: fullText,
                        preview: $"❓ 等待你回复：{firstQ}",
                        durationMs: tracker.ComputeTurnDurationMs());
                }

                // 情况 B：检测到正常完成（新的无 tool_calls 且带正文的 PLANNER_RESPONSE）
                if (tracker.LastCompletedStep > tracker.NotifiedCompletedStep)
                {
                    // 如果仍在运行（含官方 RUNNING、有未结束后台命令/子代理、或刚收到唤醒正等待模型生成最终回复），绝不提前误报「已完成」
                    if (isRunning || tracker.LastCompletedStep < tracker.LastWakeupStep)
                    {
                        continue;
                    }

                    tracker.NotifiedCompletedStep = tracker.LastCompletedStep;
                    if (IsSelfMonitorInGrace(convId)) continue;

                    var fullConclusion = tracker.ReadFullCompletedContent();
                    var conclusion = MonitorHelpers.ClampConclusion(
                        string.IsNullOrWhiteSpace(fullConclusion)
                            ? "反重力本轮任务已完成，请在电脑端查看详情。"
                            : fullConclusion);

                    EmitEvent(
                        dedupKey: $"ag:{convId}:done:{tracker.LastCompletedStep}",
                        convId: convId,
                        title: title,
                        status: "completed",
                        statusLabel: "已完成",
                        conclusion: conclusion,
                        preview: MonitorHelpers.ToPlainPreview(conclusion),
                        durationMs: tracker.ComputeTurnDurationMs());
                }

                // 情况 C：检测到取消或异常终止
                if (tracker.LastTerminalErrorStep > tracker.NotifiedTerminalErrorStep && !isRunning)
                {
                    tracker.NotifiedTerminalErrorStep = tracker.LastTerminalErrorStep;
                    if (IsSelfMonitorInGrace(convId)) continue;

                    bool isCancel = tracker.LastTerminalErrorStatus.Contains("CANCEL", StringComparison.OrdinalIgnoreCase);
                    var conclusion = isCancel
                        ? "该反重力会话已被中止。"
                        : $"该反重力会话执行异常（{tracker.LastTerminalErrorStatus}），请在电脑端反重力窗口查看详情。";

                    EmitEvent(
                        dedupKey: $"ag:{convId}:err:{tracker.LastTerminalErrorStep}",
                        convId: convId,
                        title: title,
                        status: isCancel ? "cancelled" : "failed",
                        statusLabel: isCancel ? "已中止" : "执行异常",
                        conclusion: conclusion,
                        preview: conclusion,
                        durationMs: tracker.ComputeTurnDurationMs());
                }
            }

            // 清理过期追踪器，防止内存增长
            if (_diskTrackers.Count > 60)
            {
                foreach (var oldKey in _diskTrackers.Keys.Where(k => !seenIds.Contains(k)).ToList())
                {
                    _diskTrackers.Remove(oldKey);
                    if (_diskTrackers.Count <= 40) break;
                }
            }
        }
        catch (Exception ex)
        {
            _lastError = $"扫描反重力日志异常：{ex.Message}";
            _log(_lastError);
        }

        _initialized = true;
        ActiveSessions = activeList;
    }

    private bool IsSelfMonitorInGrace(string convId)
    {
        return !string.IsNullOrEmpty(_monitorConvId)
               && string.Equals(convId, _monitorConvId, StringComparison.OrdinalIgnoreCase)
               && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _monitorRefreshMs < SelfMonitorGraceMs;
    }

    private string ResolveConversationTitle(string convId, TranscriptTracker tracker)
    {
        if (_apiMeta.TryGetValue(convId, out var api) && !string.IsNullOrWhiteSpace(api.Title))
        {
            return api.Title;
        }
        var cached = _getCachedTitle?.Invoke(convId);
        if (!string.IsNullOrWhiteSpace(cached))
        {
            return cached;
        }
        if (!string.IsNullOrWhiteSpace(tracker.InferredTitle))
        {
            return tracker.InferredTitle;
        }
        return $"反重力会话 {(convId.Length > 8 ? convId[..8] : convId)}";
    }

    private void EmitEvent(
        string dedupKey,
        string convId,
        string title,
        string status,
        string statusLabel,
        string conclusion,
        string preview,
        long? durationMs)
    {
        _onEvent(new TaskEvent
        {
            DedupKey = dedupKey,
            Source = "antigravity",
            SourceLabel = "反重力",
            SessionId = convId,
            SessionName = title,
            Status = status,
            StatusLabel = statusLabel,
            Conclusion = conclusion,
            Preview = preview,
            Project = _getCachedProject?.Invoke(convId) ?? "",
            DurationMs = durationMs,
            Timestamp = MonitorHelpers.NowIso()
        });
    }

    private async Task PollApiOptionalAsync()
    {
        if (string.IsNullOrWhiteSpace(_lsAddress) || string.IsNullOrWhiteSpace(_csrfToken))
        {
            // 若官方 Sidecar 最近 30 秒内有同步标题和运行态，则保持 _apiConnected = true
            _apiConnected = (DateTime.UtcNow - _lastSidecarSyncUtc).TotalSeconds < 30;
            return;
        }

        try
        {
            var hostPort = _lsAddress.Replace("http://", "", StringComparison.OrdinalIgnoreCase)
                                     .Replace("https://", "", StringComparison.OrdinalIgnoreCase)
                                     .Replace("localhost:", "127.0.0.1:", StringComparison.OrdinalIgnoreCase);

            using var req = new HttpRequestMessage(
                HttpMethod.Post,
                $"http://{hostPort}/product.v1.ConversationService/ListConversations");
            req.Headers.Add("Connect-Protocol-Version", "1");
            req.Headers.Add("x-antigravity-csrf-token", _csrfToken);
            req.Content = new StringContent(
                "{\"pageSize\":50,\"includeArchived\":false}",
                Encoding.UTF8,
                "application/json");

            using var resp = await _httpClient.SendAsync(req);
            if (!resp.IsSuccessStatusCode)
            {
                _apiConnected = false;
                return;
            }

            var text = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("conversations", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var conv in arr.EnumerateArray())
                {
                    if (!conv.TryGetProperty("id", out var idEl)) continue;
                    var id = idEl.GetString();
                    if (string.IsNullOrEmpty(id)) continue;

                    string title = "";
                    if (conv.TryGetProperty("annotations", out var ann) &&
                        ann.TryGetProperty("title", out var tEl))
                    {
                        title = tEl.GetString()?.Trim() ?? "";
                    }
                    if (string.IsNullOrEmpty(title) &&
                        conv.TryGetProperty("state", out var st1) &&
                        st1.TryGetProperty("summary", out var sumEl))
                    {
                        title = MonitorHelpers.FirstLine(sumEl.GetString(), 52);
                    }

                    string runState = "RUN_STATE_IDLE";
                    if (conv.TryGetProperty("state", out var st2) &&
                        st2.TryGetProperty("runState", out var rsEl))
                    {
                        runState = rsEl.GetString() ?? "RUN_STATE_IDLE";
                    }

                    _apiMeta[id] = new ApiConversationMeta(title, runState);
                }
            }
            _apiConnected = true;
        }
        catch
        {
            _apiConnected = false;
        }
    }

    private sealed record ApiConversationMeta(string Title, string RunState);

    /// <summary>
    /// 单个反重力会话 transcript.jsonl 的字节增量追踪器
    /// </summary>
    private sealed class TranscriptTracker
    {
        private readonly string _convId;
        private readonly string _transcriptPath;
        private readonly string _fullTranscriptPath;
        private readonly string _brainDir;

        private long _byteOffset;
        private string _pendingFragment = "";
        private DateTime _fileMtimeUtc;

        private readonly Dictionary<string, (DateTime StartedUtc, string LogPath)> _pendingBgTasks = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _pendingSubagents = new(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<string> _recentDaemonCmdPrefixes = new();

        public bool IsUserConversation { get; private set; }
        public string InferredTitle { get; private set; } = "";

        public int LastStepIndex { get; private set; } = -1;
        public string LastStepSource { get; private set; } = "";
        public string LastStepType { get; private set; } = "";
        public string LastStepStatus { get; private set; } = "";
        public bool LastStepHadToolCalls { get; private set; }
        public bool LastStepHadLongRunningTool { get; private set; }
        public string? LastEventAtIso { get; private set; }
        public int LastWakeupStep { get; private set; } = -1;

        public string? CurrentTurnStartedAtIso { get; private set; }
        public DateTimeOffset? CurrentTurnStartedAt { get; private set; }

        public int LastCompletedStep { get; private set; } = -1;
        public int NotifiedCompletedStep { get; set; } = -1;
        public string LastCompletedContent { get; private set; } = "";
        public bool LastCompletedTruncated { get; private set; }
        public DateTimeOffset? LastCompletedAt { get; private set; }

        public int LastAskQuestionStep { get; private set; } = -1;
        public int NotifiedAskQuestionStep { get; set; } = -1;
        public string LastAskContent { get; private set; } = "";
        public string LastAskQuestionsFormatted { get; private set; } = "";
        public string LastAskFirstQuestion { get; private set; } = "";
        public bool IsWaitingAskQuestion => LastAskQuestionStep >= 0 && LastStepIndex == LastAskQuestionStep;

        public int LastTerminalErrorStep { get; private set; } = -1;
        public int NotifiedTerminalErrorStep { get; set; } = -1;
        public string LastTerminalErrorStatus { get; private set; } = "";

        public TranscriptTracker(string convId, string transcriptPath)
        {
            _convId = convId;
            _transcriptPath = transcriptPath;
            _fullTranscriptPath = Path.Combine(Path.GetDirectoryName(transcriptPath) ?? "", "transcript_full.jsonl");
            var logsDir = Path.GetDirectoryName(transcriptPath) ?? "";
            var sysGenDir = Path.GetDirectoryName(logsDir) ?? "";
            var convDir = Path.GetDirectoryName(sysGenDir) ?? "";
            _brainDir = Path.GetDirectoryName(convDir) ?? "";
        }

        public bool HasActiveBackgroundWork()
        {
            var nowUtc = DateTime.UtcNow;

            if (_pendingBgTasks.Count > 0)
            {
                List<string>? expired = null;
                bool hasLive = false;
                foreach (var kv in _pendingBgTasks)
                {
                    var lastActivityUtc = kv.Value.StartedUtc;
                    if (!string.IsNullOrEmpty(kv.Value.LogPath) && File.Exists(kv.Value.LogPath))
                    {
                        try
                        {
                            var logMtime = File.GetLastWriteTimeUtc(kv.Value.LogPath);
                            if (logMtime > lastActivityUtc) lastActivityUtc = logMtime;
                        }
                        catch { }
                    }

                    if ((nowUtc - lastActivityUtc).TotalMinutes <= BackgroundTaskStaleMinutes)
                    {
                        hasLive = true;
                    }
                    else
                    {
                        expired ??= new List<string>();
                        expired.Add(kv.Key);
                    }
                }
                if (expired != null)
                {
                    foreach (var k in expired) _pendingBgTasks.Remove(k);
                }
                if (hasLive) return true;
            }

            if (_pendingSubagents.Count > 0)
            {
                List<string>? expired = null;
                bool hasLive = false;
                foreach (var kv in _pendingSubagents)
                {
                    var lastActivityUtc = kv.Value;
                    if (!string.IsNullOrEmpty(_brainDir))
                    {
                        var subTranscript = Path.Combine(_brainDir, kv.Key, ".system_generated", "logs", "transcript.jsonl");
                        if (File.Exists(subTranscript))
                        {
                            try
                            {
                                var sm = File.GetLastWriteTimeUtc(subTranscript);
                                if (sm > lastActivityUtc) lastActivityUtc = sm;
                            }
                            catch { }
                        }
                    }

                    if ((nowUtc - lastActivityUtc).TotalMinutes <= SubagentStaleMinutes)
                    {
                        hasLive = true;
                    }
                    else
                    {
                        expired ??= new List<string>();
                        expired.Add(kv.Key);
                    }
                }
                if (expired != null)
                {
                    foreach (var k in expired) _pendingSubagents.Remove(k);
                }
                if (hasLive) return true;
            }

            return false;
        }

        public bool IsAwaitingPostWakeupResponse()
        {
            return LastWakeupStep > LastCompletedStep &&
                   LastWakeupStep == LastStepIndex &&
                   (DateTime.UtcNow - _fileMtimeUtc).TotalMinutes <= 3;
        }

        public void SyncBaselineToCurrent()
        {
            NotifiedCompletedStep = LastCompletedStep;
            NotifiedAskQuestionStep = LastAskQuestionStep;
            NotifiedTerminalErrorStep = LastTerminalErrorStep;
        }

        public bool IsDiskRunning()
        {
            if (LastStepIndex < 0) return false;
            if (IsWaitingAskQuestion) return false;

            // 已经出现无 tool_calls 且带正文的 PLANNER_RESPONSE，说明本轮已结束
            if (LastStepType == "PLANNER_RESPONSE" && !LastStepHadToolCalls)
            {
                return false;
            }
            if (LastStepStatus.Contains("CANCEL", StringComparison.OrdinalIgnoreCase) ||
                LastStepStatus.Contains("ERROR", StringComparison.OrdinalIgnoreCase) ||
                LastStepStatus.Contains("FAIL", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // 防止历史异常退出残留导致的永久“运行中”假象
            var maxIdleMinutes = (LastStepStatus == "RUNNING" || LastStepHadLongRunningTool)
                ? DiskRunningToolStaleMinutes
                : DiskRunningStaleMinutes;

            if ((DateTime.UtcNow - _fileMtimeUtc).TotalMinutes > maxIdleMinutes)
            {
                return false;
            }

            return true;
        }

        public long? ComputeTurnDurationMs()
        {
            if (CurrentTurnStartedAt == null) return null;
            var end = LastCompletedAt ?? DateTimeOffset.UtcNow;
            var diff = (long)(end - CurrentTurnStartedAt.Value).TotalMilliseconds;
            return diff >= 0 && diff < 24L * 3600 * 1000 ? diff : null;
        }

        public void Refresh()
        {
            FileInfo fi;
            try
            {
                fi = new FileInfo(_transcriptPath);
                if (!fi.Exists) return;
            }
            catch
            {
                return;
            }

            _fileMtimeUtc = fi.LastWriteTimeUtc;
            if (fi.Length < _byteOffset)
            {
                Reset();
            }
            if (fi.Length == _byteOffset) return;

            try
            {
                using var fs = new FileStream(_transcriptPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                fs.Seek(_byteOffset, SeekOrigin.Begin);
                int toRead = (int)Math.Min(fs.Length - _byteOffset, 16 * 1024 * 1024);
                var buf = new byte[toRead];
                int read = fs.Read(buf, 0, toRead);
                if (read <= 0) return;
                _byteOffset += read;

                var chunk = _pendingFragment + Encoding.UTF8.GetString(buf, 0, read);
                var lines = chunk.Split('\n');
                _pendingFragment = lines[^1];

                for (int i = 0; i < lines.Length - 1; i++)
                {
                    ConsumeLine(lines[i]);
                }

                if (_pendingFragment.TrimEnd().EndsWith('}'))
                {
                    try
                    {
                        using var _ = JsonDocument.Parse(_pendingFragment);
                        var ready = _pendingFragment;
                        _pendingFragment = "";
                        ConsumeLine(ready);
                    }
                    catch
                    {
                        // 未写完的半行留待下次合并
                    }
                }
            }
            catch
            {
                // 文件正被替换或瞬态锁定时跳过本轮
            }
        }

        private void Reset()
        {
            _byteOffset = 0;
            _pendingFragment = "";
            LastStepIndex = -1;
            LastCompletedStep = -1;
            LastAskQuestionStep = -1;
            LastTerminalErrorStep = -1;
            LastWakeupStep = -1;
            _pendingBgTasks.Clear();
            _pendingSubagents.Clear();
            _recentDaemonCmdPrefixes.Clear();
        }

        private void ConsumeLine(string rawLine)
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed)) return;

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(trimmed);
            }
            catch
            {
                return;
            }

            using (doc)
            {
                var root = doc.RootElement;
                int stepIdx = root.TryGetProperty("step_index", out var siEl) && siEl.TryGetInt32(out var si) ? si : LastStepIndex + 1;
                string source = root.TryGetProperty("source", out var srcEl) ? (srcEl.GetString() ?? "") : "";
                string type = root.TryGetProperty("type", out var typEl) ? (typEl.GetString() ?? "") : "";
                string status = root.TryGetProperty("status", out var stEl) ? (stEl.GetString() ?? "") : "";
                string createdAt = root.TryGetProperty("created_at", out var caEl) ? (caEl.GetString() ?? "") : "";
                string content = root.TryGetProperty("content", out var ctEl) ? (ctEl.GetString() ?? "") : "";

                if (stepIdx == 0 && source == "USER_EXPLICIT" && type == "USER_INPUT")
                {
                    IsUserConversation = true;
                }
                else if (!IsUserConversation && source == "USER_EXPLICIT" && type == "USER_INPUT")
                {
                    IsUserConversation = true;
                }

                LastStepIndex = stepIdx;
                LastStepSource = source;
                LastStepType = type;
                LastStepStatus = status;
                if (!string.IsNullOrEmpty(createdAt)) LastEventAtIso = createdAt;

                if (source == "USER_EXPLICIT" && type == "USER_INPUT")
                {
                    LastStepHadToolCalls = false;
                    LastStepHadLongRunningTool = false;
                    if (DateTimeOffset.TryParse(createdAt, out var dto))
                    {
                        CurrentTurnStartedAt = dto;
                        CurrentTurnStartedAtIso = dto.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                    }
                    else
                    {
                        CurrentTurnStartedAt = DateTimeOffset.UtcNow;
                        CurrentTurnStartedAtIso = MonitorHelpers.NowIso();
                    }

                    if (string.IsNullOrEmpty(InferredTitle) && !string.IsNullOrWhiteSpace(content))
                    {
                        var m = UserRequestTagRegex.Match(content);
                        var rawReq = m.Success ? m.Groups[1].Value : content;
                        InferredTitle = MonitorHelpers.FirstLine(rawReq, 46);
                    }
                    return;
                }

                if (source == "MODEL" && type == "PLANNER_RESPONSE")
                {
                    var toolNames = new List<string>();
                    string? askQuestionsRaw = null;

                    if (root.TryGetProperty("tool_calls", out var tcEl) && tcEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var tc in tcEl.EnumerateArray())
                        {
                            var name = tc.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                            if (!string.IsNullOrEmpty(name)) toolNames.Add(name);

                            if (name == "ask_question" &&
                                tc.TryGetProperty("args", out var argsEl) &&
                                argsEl.TryGetProperty("questions", out var qEl))
                            {
                                askQuestionsRaw = qEl.ValueKind == JsonValueKind.String
                                    ? qEl.GetString()
                                    : qEl.GetRawText();
                            }
                            else if (name is "run_command" or "schedule" &&
                                     tc.TryGetProperty("args", out var cmdArgs))
                            {
                                bool isDaemon = false;
                                if (cmdArgs.TryGetProperty("IsDaemon", out var dEl))
                                {
                                    isDaemon = dEl.ValueKind == JsonValueKind.True ||
                                               string.Equals(dEl.GetString(), "true", StringComparison.OrdinalIgnoreCase);
                                }
                                if (name == "schedule" && cmdArgs.TryGetProperty("CronExpression", out var crEl) &&
                                    !string.IsNullOrWhiteSpace(crEl.GetString()))
                                {
                                    isDaemon = true;
                                }
                                if (isDaemon)
                                {
                                    string snippet = "";
                                    if (cmdArgs.TryGetProperty("CommandLine", out var clEl))
                                        snippet = (clEl.GetString() ?? "").Trim().Trim('"');
                                    _recentDaemonCmdPrefixes.Enqueue(snippet.Length > 24 ? snippet[..24] : snippet);
                                    while (_recentDaemonCmdPrefixes.Count > 12) _recentDaemonCmdPrefixes.Dequeue();
                                }
                            }
                            else if (name == "manage_task" && tc.TryGetProperty("args", out var mtArgs))
                            {
                                var act = mtArgs.TryGetProperty("Action", out var aEl) ? (aEl.GetString() ?? "").Trim('"') : "";
                                var tid = mtArgs.TryGetProperty("TaskId", out var tEl) ? (tEl.GetString() ?? "").Trim('"') : "";
                                if (act.Equals("kill", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(tid))
                                {
                                    _pendingBgTasks.Remove(tid);
                                }
                            }
                            else if (name == "manage_subagents" && tc.TryGetProperty("args", out var msArgs))
                            {
                                var act = msArgs.TryGetProperty("Action", out var aEl) ? (aEl.GetString() ?? "").Trim('"') : "";
                                if (act.Equals("kill_all", StringComparison.OrdinalIgnoreCase))
                                {
                                    _pendingSubagents.Clear();
                                }
                                else if (act.Equals("kill", StringComparison.OrdinalIgnoreCase) &&
                                         msArgs.TryGetProperty("ConversationIds", out var idsEl))
                                {
                                    var rawIds = idsEl.ValueKind == JsonValueKind.String ? (idsEl.GetString() ?? "") : idsEl.GetRawText();
                                    foreach (var sid in _pendingSubagents.Keys.ToList())
                                    {
                                        if (rawIds.Contains(sid, StringComparison.OrdinalIgnoreCase))
                                            _pendingSubagents.Remove(sid);
                                    }
                                }
                            }
                        }
                    }

                    LastStepHadToolCalls = toolNames.Count > 0;
                    LastStepHadLongRunningTool = toolNames.Any(n =>
                        n is "run_command" or "invoke_subagent" or "run_workflow");

                    if (toolNames.Contains("ask_question"))
                    {
                        LastAskQuestionStep = stepIdx;
                        LastAskContent = content.Trim();
                        (LastAskFirstQuestion, LastAskQuestionsFormatted) = FormatAskQuestions(askQuestionsRaw);
                        if (DateTimeOffset.TryParse(createdAt, out var askDto)) LastCompletedAt = askDto;
                        return;
                    }

                    bool isContentTruncated = false;
                    if (root.TryGetProperty("truncated_fields", out var tfEl) && tfEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var f in tfEl.EnumerateArray())
                        {
                            if (f.GetString() == "content")
                            {
                                isContentTruncated = true;
                                break;
                            }
                        }
                    }

                    if (status == "DONE" && toolNames.Count == 0 && (!string.IsNullOrWhiteSpace(content) || isContentTruncated))
                    {
                        LastCompletedStep = stepIdx;
                        LastCompletedContent = content.Trim();
                        LastCompletedTruncated = isContentTruncated;
                        LastCompletedAt = DateTimeOffset.TryParse(createdAt, out var doneDto)
                            ? doneDto
                            : DateTimeOffset.UtcNow;
                        return;
                    }
                }
                else
                {
                    LastStepHadToolCalls = false;

                    var stepUtc = DateTimeOffset.TryParse(createdAt, out var stepDto)
                        ? stepDto.UtcDateTime
                        : DateTime.UtcNow;

                    // 追踪异步后台命令与子代理生命周期（严格锚定行首且校验 status，杜绝把命令行 stdout/源码文本误判为新任务）
                    if (source == "MODEL" && type == "GENERIC" && !string.IsNullOrEmpty(content))
                    {
                        if (status == "RUNNING")
                        {
                            var bgMatch = BgTaskStartRegex.Match(content);
                            if (bgMatch.Success)
                            {
                                var taskId = bgMatch.Groups[1].Value.Trim();
                                bool belongsToConv = taskId.StartsWith(_convId + "/", StringComparison.OrdinalIgnoreCase);
                                bool isDaemon = false;
                                if (_recentDaemonCmdPrefixes.Count > 0)
                                {
                                    var prefix = _recentDaemonCmdPrefixes.Peek();
                                    if (string.IsNullOrEmpty(prefix) || content.Contains(prefix, StringComparison.OrdinalIgnoreCase))
                                    {
                                        isDaemon = true;
                                        _recentDaemonCmdPrefixes.Dequeue();
                                    }
                                }
                                if (belongsToConv && !isDaemon && !string.IsNullOrEmpty(taskId))
                                {
                                    string logPath = "";
                                    var lm = BgTaskLogPathRegex.Match(content);
                                    if (lm.Success)
                                    {
                                        logPath = Uri.UnescapeDataString(lm.Groups[1].Value.Trim()).Replace('/', Path.DirectorySeparatorChar);
                                    }
                                    _pendingBgTasks[taskId] = (stepUtc, logPath);
                                }
                            }
                        }
                        else if (status == "DONE" && content.Contains("Created the following subagent:", StringComparison.Ordinal))
                        {
                            var sm = SubagentCreatedRegex.Match(content);
                            if (sm.Success)
                            {
                                var subId = sm.Groups[1].Value.Trim();
                                if (!string.IsNullOrEmpty(subId))
                                {
                                    _pendingSubagents[subId] = stepUtc;
                                }
                            }
                        }
                    }
                    else if (source == "SYSTEM" && type == "SYSTEM_MESSAGE" && !string.IsNullOrEmpty(content))
                    {
                        if (content.Contains("All your subagents and background tasks have been stopped", StringComparison.OrdinalIgnoreCase))
                        {
                            _pendingBgTasks.Clear();
                            _pendingSubagents.Clear();
                        }
                        else
                        {
                            bool wokeUp = false;
                            foreach (Match dm in BgTaskDoneRegex.Matches(content))
                            {
                                var tid = dm.Groups[1].Value.Trim();
                                if (_pendingBgTasks.Remove(tid)) wokeUp = true;
                                else if (!string.IsNullOrEmpty(tid)) wokeUp = true;
                            }
                            foreach (Match sm in SysMsgSenderRegex.Matches(content))
                            {
                                var senderId = sm.Groups[1].Value.Trim();
                                if (_pendingSubagents.Remove(senderId))
                                {
                                    wokeUp = true;
                                }
                                else if (_pendingBgTasks.ContainsKey(senderId) &&
                                         !content.Contains("still running", StringComparison.OrdinalIgnoreCase) &&
                                         (content.Contains("finished", StringComparison.OrdinalIgnoreCase) ||
                                          content.Contains("exited", StringComparison.OrdinalIgnoreCase) ||
                                          content.Contains("canceled", StringComparison.OrdinalIgnoreCase) ||
                                          content.Contains("cancelled", StringComparison.OrdinalIgnoreCase) ||
                                          content.Contains("killed", StringComparison.OrdinalIgnoreCase) ||
                                          content.Contains("failed", StringComparison.OrdinalIgnoreCase)))
                                {
                                    _pendingBgTasks.Remove(senderId);
                                    wokeUp = true;
                                }
                            }
                            if (wokeUp)
                            {
                                LastWakeupStep = stepIdx;
                            }
                        }
                    }
                }

                if (status.Contains("CANCEL", StringComparison.OrdinalIgnoreCase) ||
                    status.Contains("ERROR", StringComparison.OrdinalIgnoreCase) ||
                    status.Contains("FAIL", StringComparison.OrdinalIgnoreCase))
                {
                    LastTerminalErrorStep = stepIdx;
                    LastTerminalErrorStatus = status;
                }
            }
        }

        public string BuildAskQuestionConclusion()
        {
            var sb = new StringBuilder();
            sb.AppendLine("### ❓ 反重力正在等待你的确认与回复");
            sb.AppendLine();
            if (!string.IsNullOrWhiteSpace(LastAskQuestionsFormatted))
            {
                sb.AppendLine(LastAskQuestionsFormatted);
                sb.AppendLine();
            }
            if (!string.IsNullOrWhiteSpace(LastAskContent))
            {
                sb.AppendLine("---");
                sb.AppendLine();
                sb.AppendLine(LastAskContent);
            }
            return MonitorHelpers.ClampConclusion(sb.ToString());
        }

        public string ReadFullCompletedContent()
        {
            if (!LastCompletedTruncated || !File.Exists(_fullTranscriptPath))
            {
                return LastCompletedContent;
            }

            try
            {
                var needle = $"\"step_index\":{LastCompletedStep}";
                var lines = File.ReadAllLines(_fullTranscriptPath, Encoding.UTF8);
                for (int i = lines.Length - 1; i >= 0; i--)
                {
                    var line = lines[i].Trim();
                    if (string.IsNullOrEmpty(line) || !line.Contains(needle, StringComparison.Ordinal)) continue;
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("step_index", out var siEl) &&
                        siEl.TryGetInt32(out var si) &&
                        si == LastCompletedStep &&
                        root.TryGetProperty("content", out var ctEl))
                    {
                        var full = ctEl.GetString()?.Trim();
                        if (!string.IsNullOrEmpty(full)) return full;
                    }
                }
            }
            catch
            {
                // 回退到 compact 正文
            }
            return LastCompletedContent;
        }

        private static (string FirstQuestion, string Markdown) FormatAskQuestions(string? rawJson)
        {
            if (string.IsNullOrWhiteSpace(rawJson)) return ("", "");
            try
            {
                using var doc = JsonDocument.Parse(rawJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) return ("", "");

                var sb = new StringBuilder();
                string firstQ = "";
                int idx = 1;
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    var q = item.TryGetProperty("question", out var qEl) ? (qEl.GetString()?.Trim() ?? "") : "";
                    if (string.IsNullOrEmpty(q)) continue;
                    if (string.IsNullOrEmpty(firstQ)) firstQ = q;

                    sb.AppendLine($"**{idx}. {q}**");
                    if (item.TryGetProperty("options", out var optEl) && optEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var opt in optEl.EnumerateArray())
                        {
                            var optText = opt.GetString()?.Trim();
                            if (!string.IsNullOrEmpty(optText))
                            {
                                sb.AppendLine($"- {optText}");
                            }
                        }
                    }
                    sb.AppendLine();
                    idx++;
                }
                return (firstQ, sb.ToString().Trim());
            }
            catch
            {
                return ("", "");
            }
        }
    }
}
