using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AISessionMonitor;

/// <summary>
/// Codex 桌面端会话增量监听器（零子进程，直接按字节增量读取 ~/.codex）
/// </summary>
public sealed class CodexWatcher
{
    private const double StaleRunningHours = 6.0;
    private static readonly Regex UuidFileRegex = new(
        @"([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\.jsonl$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly Func<string> _getCodexHome;
    private readonly Action<TaskEvent> _onEvent;
    private readonly Action<string> _log;

    private long _startedAtMs;
    private bool _initialized;
    private bool _ready;
    private string _lastError = "";
    private string? _lastPollAt;

    private readonly Dictionary<string, TrackedCodexSession> _trackers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _userStoppedUtc = new(StringComparer.OrdinalIgnoreCase);

    public List<ActiveSession> ActiveSessions { get; private set; } = new();

    public void MarkStoppedByUser(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        _userStoppedUtc[sessionId] = DateTime.UtcNow;
        if (_trackers.TryGetValue(sessionId, out var entry))
        {
            entry.Tracker.ForceMarkCancelledByUser();
        }
        ActiveSessions = ActiveSessions
            .Where(x => !string.Equals(x.Id, sessionId, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public bool WasStoppedByUserAfter(string sessionId, DateTime fileLastWriteUtc)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return false;
        return _userStoppedUtc.TryGetValue(sessionId, out var stoppedAt) &&
               stoppedAt >= fileLastWriteUtc.AddSeconds(-1);
    }

    public CodexWatcher(Func<string> getCodexHome, Action<TaskEvent> onEvent, Action<string> log)
    {
        _getCodexHome = getCodexHome;
        _onEvent = onEvent;
        _log = log;
        _startedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    public void ResetBaseline()
    {
        _initialized = false;
        _startedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _trackers.Clear();
        ActiveSessions = new List<ActiveSession>();
    }

    public SourceStatus GetSourceStatus()
    {
        return new SourceStatus
        {
            Source = "codex",
            Label = "Codex",
            Configured = true,
            Connected = _ready,
            Mode = _ready ? "本地日志直连" : "未就绪",
            LastError = _lastError,
            LastPollAt = _lastPollAt,
            ActiveCount = ActiveSessions.Count
        };
    }

    public void Poll()
    {
        var codexHome = _getCodexHome();
        _lastPollAt = MonitorHelpers.NowIso();

        if (!Directory.Exists(codexHome))
        {
            _ready = false;
            _lastError = $"未找到 Codex 数据目录：{codexHome}";
            ActiveSessions = new List<ActiveSession>();
            return;
        }

        try
        {
            _ready = true;
            _lastError = "";

            var indexFile = Path.Combine(codexHome, "session_index.jsonl");
            var sessionsDir = Path.Combine(codexHome, "sessions");

            var allIndexList = LoadSessionIndex(indexFile);
            var indexMap = allIndexList.ToDictionary(x => x.Id, x => x, StringComparer.OrdinalIgnoreCase);
            var indexList = allIndexList.Take(25).ToList();
            var candidates = new Dictionary<string, (string RolloutPath, string Title)>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in indexList)
            {
                string? rp = _trackers.TryGetValue(item.Id, out var existing)
                    ? existing.Tracker.RolloutPath
                    : FindRolloutFile(sessionsDir, item.Id);

                if (!string.IsNullOrEmpty(rp) && File.Exists(rp))
                {
                    candidates[item.Id] = (rp, item.ThreadName);
                }
            }

            foreach (var recent in ScanRecentRollouts(sessionsDir, 2))
            {
                if (!candidates.ContainsKey(recent.Id))
                {
                    indexMap.TryGetValue(recent.Id, out var idxItem);
                    candidates[recent.Id] = (recent.RolloutPath, idxItem?.ThreadName ?? "");
                }
            }

            var runningNow = new List<ActiveSession>();

            foreach (var (sessionId, meta) in candidates)
            {
                if (!_trackers.TryGetValue(sessionId, out var entry))
                {
                    var tracker = new RolloutTracker(sessionId, meta.RolloutPath);
                    tracker.Refresh();

                    entry = new TrackedCodexSession
                    {
                        Tracker = tracker,
                        Title = meta.Title,
                        PrevCompleted = _initialized ? 0 : tracker.CompletedCount,
                        PrevAborted = _initialized ? 0 : tracker.AbortedCount
                    };

                    if (_initialized)
                    {
                        var evtMs = DateTimeOffset.TryParse(tracker.LastEventAt, out var dto)
                            ? dto.ToUnixTimeMilliseconds()
                            : 0;
                        if (evtMs < _startedAtMs - 3000)
                        {
                            entry.PrevCompleted = tracker.CompletedCount;
                            entry.PrevAborted = tracker.AbortedCount;
                        }
                    }

                    _trackers[sessionId] = entry;
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(meta.Title)) entry.Title = meta.Title;
                    entry.Tracker.Refresh();
                }

                var t = entry.Tracker;
                var project = string.IsNullOrWhiteSpace(t.Cwd) ? "" : Path.GetFileName(t.Cwd.TrimEnd('\\', '/'));
                var displayTitle = !string.IsNullOrWhiteSpace(entry.Title)
                    ? entry.Title
                    : (!string.IsNullOrWhiteSpace(project)
                        ? $"{project} 会话"
                        : $"Codex 会话 {(sessionId.Length > 8 ? sessionId[..8] : sessionId)}");

                if (t.IsRunning())
                {
                    runningNow.Add(new ActiveSession
                    {
                        Id = sessionId,
                        Source = "codex",
                        SourceLabel = "Codex",
                        SessionName = displayTitle,
                        Status = "running",
                        StatusLabel = "运行中",
                        Project = project,
                        StartedAt = t.LastStartedAt ?? MonitorHelpers.NowIso(),
                        UpdatedAt = t.LastEventAt ?? MonitorHelpers.NowIso(),
                        IsSelfMonitor = false
                    });
                }

                if (!_initialized) continue;

                if (t.CompletedCount > entry.PrevCompleted)
                {
                    entry.PrevCompleted = t.CompletedCount;
                    var conclusion = MonitorHelpers.ClampConclusion(
                        string.IsNullOrWhiteSpace(t.GetLatestConclusion())
                            ? "Codex 本轮任务已完成，请在桌面端查看详细结果。"
                            : t.GetLatestConclusion());

                    long? durationMs = t.LastCompletedDurationMs;
                    if (durationMs == null &&
                        DateTimeOffset.TryParse(t.LastStartedAt, out var sDto) &&
                        DateTimeOffset.TryParse(t.LastCompletedAt, out var eDto))
                    {
                        var diff = (long)(eDto - sDto).TotalMilliseconds;
                        if (diff >= 0 && diff < 24L * 3600 * 1000) durationMs = diff;
                    }

                    _onEvent(new TaskEvent
                    {
                        DedupKey = $"codex:{sessionId}:done:{t.LastTerminalIndex}",
                        Source = "codex",
                        SourceLabel = "Codex",
                        SessionId = sessionId,
                        SessionName = displayTitle,
                        Status = "completed",
                        StatusLabel = "已完成",
                        Conclusion = conclusion,
                        Preview = MonitorHelpers.ToPlainPreview(conclusion),
                        Project = project,
                        DurationMs = durationMs,
                        Timestamp = MonitorHelpers.NowIso()
                    });
                }

                if (t.AbortedCount > entry.PrevAborted)
                {
                    entry.PrevAborted = t.AbortedCount;
                    bool isFailed = t.LastTerminalType == "task_failed";
                    var reason = string.IsNullOrWhiteSpace(t.LastAbortedReason)
                        ? (t.LastTerminalType ?? "未知原因")
                        : t.LastAbortedReason;
                    var partial = string.IsNullOrWhiteSpace(t.LastAssistantText)
                        ? ""
                        : $"\n\n已输出内容：\n{t.LastAssistantText}";
                    var conclusion = MonitorHelpers.ClampConclusion(
                        $"{(isFailed ? "Codex 任务执行异常" : "Codex 会话已中止")}（{reason}）。{partial}");

                    _onEvent(new TaskEvent
                    {
                        DedupKey = $"codex:{sessionId}:abort:{t.LastTerminalIndex}",
                        Source = "codex",
                        SourceLabel = "Codex",
                        SessionId = sessionId,
                        SessionName = displayTitle,
                        Status = isFailed ? "failed" : "cancelled",
                        StatusLabel = isFailed ? "执行异常" : "已中止",
                        Conclusion = conclusion,
                        Preview = MonitorHelpers.ToPlainPreview(conclusion),
                        Project = project,
                        DurationMs = null,
                        Timestamp = MonitorHelpers.NowIso()
                    });
                }
            }

            if (_trackers.Count > 60)
            {
                foreach (var k in _trackers.Keys.Where(id => !candidates.ContainsKey(id)).ToList())
                {
                    _trackers.Remove(k);
                    if (_trackers.Count <= 40) break;
                }
            }

            _initialized = true;
            ActiveSessions = runningNow;
        }
        catch (Exception ex)
        {
            _lastError = $"Codex 扫描异常：{ex.Message}";
            _log(_lastError);
        }
    }

    private sealed record IndexEntry(string Id, string ThreadName, string UpdatedAt);

    private static List<IndexEntry> LoadSessionIndex(string indexPath)
    {
        if (!File.Exists(indexPath)) return new List<IndexEntry>();
        var byId = new Dictionary<string, IndexEntry>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var fs = new FileStream(indexPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                var t = line.Trim();
                if (string.IsNullOrEmpty(t)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(t);
                    var r = doc.RootElement;
                    var id = r.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                    if (string.IsNullOrEmpty(id)) continue;
                    var name = r.TryGetProperty("thread_name", out var nEl) ? (nEl.GetString() ?? "") : "";
                    var upd = r.TryGetProperty("updated_at", out var uEl) ? (uEl.GetString() ?? "") : "";
                    byId[id] = new IndexEntry(id, name, upd);
                }
                catch
                {
                    // 忽略正在追加的半行
                }
            }
        }
        catch
        {
            return new List<IndexEntry>();
        }

        return byId.Values
            .OrderByDescending(x => x.UpdatedAt, StringComparer.Ordinal)
            .ToList();
    }

    private static string? FindRolloutFile(string sessionsDir, string sessionId)
    {
        if (!Directory.Exists(sessionsDir)) return null;

        string? ScanDesc(string dir)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*.jsonl").OrderByDescending(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    if (Path.GetFileName(file).Contains(sessionId, StringComparison.OrdinalIgnoreCase))
                    {
                        return file;
                    }
                }
                foreach (var sub in Directory.EnumerateDirectories(dir).OrderByDescending(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    var hit = ScanDesc(sub);
                    if (hit != null) return hit;
                }
            }
            catch
            {
                // 忽略不可访问子目录
            }
            return null;
        }

        return ScanDesc(sessionsDir);
    }

    private static List<(string Id, string RolloutPath)> ScanRecentRollouts(string sessionsDir, int days)
    {
        var list = new List<(string, string)>();
        if (!Directory.Exists(sessionsDir)) return list;

        var now = DateTime.Now;
        for (int d = 0; d < days; d++)
        {
            var dt = now.AddDays(-d);
            var dayDir = Path.Combine(sessionsDir, dt.ToString("yyyy"), dt.ToString("MM"), dt.ToString("dd"));
            if (!Directory.Exists(dayDir)) continue;
            try
            {
                foreach (var file in Directory.EnumerateFiles(dayDir, "*.jsonl"))
                {
                    var m = UuidFileRegex.Match(Path.GetFileName(file));
                    if (m.Success)
                    {
                        list.Add((m.Groups[1].Value, file));
                    }
                }
            }
            catch
            {
                // 忽略瞬态异常
            }
        }
        return list;
    }

    private sealed class TrackedCodexSession
    {
        public required RolloutTracker Tracker { get; init; }
        public string Title { get; set; } = "";
        public int PrevCompleted { get; set; }
        public int PrevAborted { get; set; }
    }

    private sealed class RolloutTracker
    {
        public string SessionId { get; }
        public string RolloutPath { get; }

        private long _byteOffset;
        private string _pendingFragment = "";
        private int _lineIndex;
        private DateTime _fileMtimeUtc;

        public string Cwd { get; private set; } = "";
        public int CompletedCount { get; private set; }
        public int AbortedCount { get; private set; }
        public int LastStartIndex { get; private set; } = -1;
        public int LastTerminalIndex { get; private set; } = -1;
        public string? LastTerminalType { get; private set; }
        public string? LastStartedAt { get; private set; }
        public string? LastCompletedAt { get; private set; }
        public long? LastCompletedDurationMs { get; private set; }
        public string LastCompletedAgentMessage { get; private set; } = "";
        public string LastAbortedReason { get; private set; } = "";
        public string LastFinalAnswerText { get; private set; } = "";
        public string LastAssistantText { get; private set; } = "";
        public string? LastEventAt { get; private set; }

        public RolloutTracker(string sessionId, string rolloutPath)
        {
            SessionId = sessionId;
            RolloutPath = rolloutPath;
        }

        public bool IsRunning()
        {
            if (LastStartIndex <= LastTerminalIndex) return false;
            if ((DateTime.UtcNow - _fileMtimeUtc).TotalHours > StaleRunningHours) return false;
            return true;
        }

        public string GetLatestConclusion()
        {
            if (!string.IsNullOrWhiteSpace(LastCompletedAgentMessage)) return LastCompletedAgentMessage;
            if (!string.IsNullOrWhiteSpace(LastFinalAnswerText)) return LastFinalAnswerText;
            return LastAssistantText;
        }

        public void Refresh()
        {
            FileInfo fi;
            try
            {
                fi = new FileInfo(RolloutPath);
                if (!fi.Exists) return;
            }
            catch
            {
                return;
            }

            _fileMtimeUtc = fi.LastWriteTimeUtc;
            if (fi.Length < _byteOffset) Reset();
            if (fi.Length == _byteOffset) return;

            try
            {
                using var fs = new FileStream(RolloutPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                fs.Seek(_byteOffset, SeekOrigin.Begin);
                int toRead = (int)Math.Min(fs.Length - _byteOffset, 32 * 1024 * 1024);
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
                        // 未写完半行留待下次
                    }
                }
            }
            catch
            {
                // 忽略瞬态读写竞争
            }
        }

        public void ForceMarkCancelledByUser()
        {
            if (LastStartIndex > LastTerminalIndex)
            {
                LastTerminalIndex = LastStartIndex;
                LastTerminalType = "turn_aborted";
                LastAbortedReason = "手机远程停止";
            }
        }

        private void Reset()
        {
            _byteOffset = 0;
            _pendingFragment = "";
            _lineIndex = 0;
            CompletedCount = 0;
            AbortedCount = 0;
            LastStartIndex = -1;
            LastTerminalIndex = -1;
            LastTerminalType = null;
            LastCompletedAgentMessage = "";
            LastFinalAnswerText = "";
            LastAssistantText = "";
        }

        private void ConsumeLine(string rawLine)
        {
            var trimmed = rawLine.Trim();
            int idx = _lineIndex++;
            if (string.IsNullOrEmpty(trimmed)) return;

            // 轻量预过滤，避免对超大工具日志执行无效 JSON 解析
            bool relevant =
                trimmed.Contains("\"session_meta\"", StringComparison.Ordinal) ||
                trimmed.Contains("\"task_started\"", StringComparison.Ordinal) ||
                trimmed.Contains("\"task_complete\"", StringComparison.Ordinal) ||
                trimmed.Contains("\"turn_aborted\"", StringComparison.Ordinal) ||
                trimmed.Contains("\"task_aborted\"", StringComparison.Ordinal) ||
                trimmed.Contains("\"turn_cancelled\"", StringComparison.Ordinal) ||
                trimmed.Contains("\"task_failed\"", StringComparison.Ordinal) ||
                (trimmed.Contains("\"response_item\"", StringComparison.Ordinal) &&
                 trimmed.Contains("\"assistant\"", StringComparison.Ordinal));

            if (!relevant) return;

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
                var entry = doc.RootElement;
                if (entry.TryGetProperty("timestamp", out var tsEl))
                {
                    var ts = tsEl.GetString();
                    if (!string.IsNullOrEmpty(ts)) LastEventAt = ts;
                }

                var entryType = entry.TryGetProperty("type", out var etEl) ? (etEl.GetString() ?? "") : "";
                if (!entry.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
                {
                    return;
                }
                var payloadType = payload.TryGetProperty("type", out var ptEl) ? (ptEl.GetString() ?? "") : "";

                if (entryType == "session_meta")
                {
                    if (payload.TryGetProperty("cwd", out var cwdEl))
                    {
                        var cwd = cwdEl.GetString();
                        if (!string.IsNullOrEmpty(cwd)) Cwd = cwd;
                    }
                    return;
                }

                if (entryType == "response_item" && payloadType == "message" &&
                    payload.TryGetProperty("role", out var roleEl) && roleEl.GetString() == "assistant")
                {
                    var text = ExtractAssistantText(payload);
                    if (!string.IsNullOrEmpty(text))
                    {
                        LastAssistantText = text;
                        if (payload.TryGetProperty("phase", out var phEl) && phEl.GetString() == "final_answer")
                        {
                            LastFinalAnswerText = text;
                        }
                    }
                    return;
                }

                if (entryType == "event_msg")
                {
                    if (payloadType == "task_started")
                    {
                        LastStartIndex = idx;
                        LastStartedAt = LastEventAt ?? MonitorHelpers.NowIso();
                        LastFinalAnswerText = "";
                    }
                    else if (payloadType == "task_complete")
                    {
                        CompletedCount++;
                        LastTerminalIndex = idx;
                        LastTerminalType = "task_complete";
                        LastCompletedAt = LastEventAt ?? MonitorHelpers.NowIso();
                        LastCompletedDurationMs = payload.TryGetProperty("duration_ms", out var dmEl) && dmEl.TryGetInt64(out var dm)
                            ? dm
                            : null;
                        LastCompletedAgentMessage = payload.TryGetProperty("last_agent_message", out var msgEl)
                            ? (msgEl.GetString()?.Trim() ?? "")
                            : "";
                    }
                    else if (payloadType is "turn_aborted" or "task_aborted" or "turn_cancelled" or "task_failed")
                    {
                        AbortedCount++;
                        LastTerminalIndex = idx;
                        LastTerminalType = payloadType;
                        LastAbortedReason =
                            (payload.TryGetProperty("reason", out var rEl) ? rEl.GetString() : null) ??
                            (payload.TryGetProperty("message", out var mEl) ? mEl.GetString() : null) ??
                            payloadType;
                    }
                }
            }
        }

        private static string ExtractAssistantText(JsonElement payload)
        {
            if (!payload.TryGetProperty("content", out var contentArr) || contentArr.ValueKind != JsonValueKind.Array)
            {
                return "";
            }
            var parts = new List<string>();
            foreach (var item in contentArr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object &&
                    item.TryGetProperty("text", out var tEl) &&
                    tEl.ValueKind == JsonValueKind.String)
                {
                    var s = tEl.GetString();
                    if (!string.IsNullOrEmpty(s)) parts.Add(s);
                }
            }
            return string.Join("\n", parts).Trim();
        }
    }
}
