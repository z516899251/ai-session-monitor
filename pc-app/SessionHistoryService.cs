using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AISessionMonitor;

/// <summary>
/// 全量会话列表、完整聊天时间线解析与安全压缩图片服务（支持反重力 + Codex）
///
/// 核心能力：
///   1. 精确标题对齐：反重力优先经官方 Sidecar /conversations 获取侧边栏真实标题并落盘缓存；
///      Codex 读取 ~/.codex/session_index.jsonl 精确 thread_name；
///   2. 完整对话时间线：按「用户 → AI」时间顺序还原多轮对话，自动回查 transcript_full.jsonl，
///      并将 AI 中间步骤/工具调用折叠归类到 processSteps；
///   3. 安全按需看图：只允许访问对话日志中显式登记的 mediaId（防路径穿越），
///      并在本机按最大边长 1280px + JPEG 质量 78 压缩，大幅节省 5GB/月 云服务器流量。
/// </summary>
public sealed class SessionHistoryService : IDisposable
{
    private const int MaxImageEdgePx = 1280;
    private const long JpegQuality = 78L;
    private const int MaxMediaRegistryEntries = 1800;
    private const int MaxMessageTextChars = 24000;

    private static readonly Regex UserRequestTagRegex = new(
        @"<USER_REQUEST>\s*([\s\S]*?)\s*</USER_REQUEST>",
        RegexOptions.Compiled);

    private static readonly Regex AdditionalMetadataRegex = new(
        @"<ADDITIONAL_METADATA>[\s\S]*?</ADDITIONAL_METADATA>",
        RegexOptions.Compiled);

    private static readonly Regex ContextSummaryRegex = new(
        @"<CONTEXT_SUMMARY>[\s\S]*?</CONTEXT_SUMMARY>",
        RegexOptions.Compiled);

    private static readonly Regex UploadedImageLineRegex = new(
        @"^\s*-\s*([A-Za-z]:[/\\][^\r\n]+?\.(?:png|jpe?g|webp|gif|bmp))\s*$",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MobileAttachmentBlockRegex = new(
        @"(?:\r?\n)*\[来自手机上传的附件\]\r?\n([\s\S]*?)(?:\r?\n（以上文件已保存到本机[^\r\n]*）)?\s*$",
        RegexOptions.Compiled);

    private static readonly Regex MobileAttachmentLineRegex = new(
        @"^\s*-\s*\[(图片|文件)\]\s+(.+?)\s+\(([^)]+)\):\s+(.+?)\s*$",
        RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex MarkdownImageOrFileLinkRegex = new(
        @"!?\[[^\]]*\]\((?:file:///)?([A-Za-z]:[/\\][^)\r\n]+?\.(?:png|jpe?g|webp|gif|bmp)|/[^)\r\n]+?\.(?:png|jpe?g|webp|gif|bmp))\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CodexMyRequestRegex = new(
        @"##\s*My request:\s*\r?\n([\s\S]+)$",
        RegexOptions.Compiled);

    private static readonly Regex SafeIdRegex = new(
        @"^[A-Za-z0-9][A-Za-z0-9_.:-]{3,160}$",
        RegexOptions.Compiled);

    private static readonly Regex CodexRolloutUuidRegex = new(
        @"([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\.jsonl$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AgBgTaskStartRegex = new(
        @"^(?:Created At:[^\r\n]*\r?\n)?Tool is running as a background task with task id:\s*([A-Za-z0-9_./-]+)",
        RegexOptions.Compiled);

    private static readonly Regex AgBgTaskDoneRegex = new(
        @"Task id\s+""([^""]+)""\s+(?:finished|was canceled|was cancelled|was killed|stopped|failed|exited|timed out)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    private sealed record MediaDescriptor(
        string Kind, // "file" | "codex_inline"
        string FilePath,
        int LineIndex,
        int ImageIndex,
        string Name,
        string Mime);

    public sealed record SidecarConversationMeta(
        string Id,
        string Title,
        string Summary,
        string RunState,
        string UpdateTime,
        string CreateTime,
        string ProjectId);

    private readonly Func<string> _getAgBrainDir;
    private readonly Func<string> _getCodexHomeDir;
    private readonly Func<string> _getDataDir;
    private readonly Func<List<ActiveSession>> _getActiveSessions;
    private readonly Action<string> _log;
    private readonly HttpClient _loopbackHttp;

    /// <summary>合成数据回归和预览模式不加载用户的 Sidecar 会话标题或内容。</summary>
    internal bool UseSidecar { get; init; } = true;

    internal Func<string, DateTime, bool>? IsCodexStoppedByUserAfter { get; set; }

    private sealed record CachedTailSummary(
        DateTime MtimeUtc,
        long Length,
        string LastRole,
        string LastText,
        string DiskStatus,
        string Project,
        string UpdatedAtIso);

    private readonly ConcurrentDictionary<string, MediaDescriptor> _mediaRegistry = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _mediaOrder = new();
    private readonly ConcurrentDictionary<string, string> _agTitleCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _agConvProjectCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _agProjectNameById = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _codexRolloutPathCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _codexProjectCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CachedTailSummary> _tailSummaryCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _titlePersistLock = new();
    private readonly object _projectPersistLock = new();
    private List<SidecarConversationMeta> _lastSidecarList = new();
    private DateTime _lastSidecarFetchUtc = DateTime.MinValue;
    private DateTime _lastAgProjectsScanUtc = DateTime.MinValue;

    public SessionHistoryService(
        Func<string> getAgBrainDir,
        Func<string> getCodexHomeDir,
        Func<string> getDataDir,
        Func<List<ActiveSession>> getActiveSessions,
        Action<string> log)
    {
        _getAgBrainDir = getAgBrainDir;
        _getCodexHomeDir = getCodexHomeDir;
        _getDataDir = getDataDir;
        _getActiveSessions = getActiveSessions;
        _log = log;
        _loopbackHttp = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(5)
        };
        LoadAgTitleCache();
        LoadAgProjectCache();
    }

    private string TitleCachePath => Path.Combine(_getDataDir(), "ag-titles-cache.json");
    private string ProjectCachePath => Path.Combine(_getDataDir(), "ag-projects-cache.json");

    private void LoadAgProjectCache()
    {
        try
        {
            if (!File.Exists(ProjectCachePath)) return;
            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(ProjectCachePath), JsonOpts);
            if (map == null) return;
            foreach (var kv in map)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    _agConvProjectCache[kv.Key] = kv.Value;
            }
        }
        catch { }
    }

    private void SaveAgProjectCache()
    {
        lock (_projectPersistLock)
        {
            try
            {
                Directory.CreateDirectory(_getDataDir());
                var snapshot = _agConvProjectCache.ToDictionary(k => k.Key, v => v.Value);
                var tmp = ProjectCachePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot, JsonOpts), Encoding.UTF8);
                File.Move(tmp, ProjectCachePath, overwrite: true);
            }
            catch { }
        }
    }

    private string ResolveAntigravityProjectsDir()
    {
        try
        {
            var brainDir = _getAgBrainDir();
            if (!string.IsNullOrWhiteSpace(brainDir))
            {
                var agDir = Path.GetDirectoryName(brainDir.TrimEnd('\\', '/'));
                var geminiDir = !string.IsNullOrEmpty(agDir) ? Path.GetDirectoryName(agDir) : null;
                if (!string.IsNullOrEmpty(geminiDir))
                {
                    var candidate = Path.Combine(geminiDir, "config", "projects");
                    if (Directory.Exists(candidate)) return candidate;
                }
            }
        }
        catch { }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "config", "projects");
    }

    private void RefreshAntigravityProjectsMapIfNeeded(bool force = false)
    {
        if (!force && (DateTime.UtcNow - _lastAgProjectsScanUtc).TotalSeconds < 10 && _agProjectNameById.Count > 0)
            return;
        _lastAgProjectsScanUtc = DateTime.UtcNow;

        var projectsDir = ResolveAntigravityProjectsDir();
        if (!Directory.Exists(projectsDir)) return;

        try
        {
            foreach (var file in Directory.EnumerateFiles(projectsDir, "*.json"))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file, Encoding.UTF8));
                    var r = doc.RootElement;
                    if (r.TryGetProperty("sidecar", out var scEl) && scEl.ValueKind == JsonValueKind.Object)
                        continue;

                    var id = r.TryGetProperty("id", out var idEl)
                        ? (idEl.GetString()?.Trim() ?? "")
                        : Path.GetFileNameWithoutExtension(file);
                    if (string.IsNullOrEmpty(id) ||
                        string.Equals(id, "outside-of-project", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string name = r.TryGetProperty("name", out var nEl) ? (nEl.GetString()?.Trim() ?? "") : "";
                    if (string.IsNullOrEmpty(name) ||
                        string.Equals(name, "Outside of Project", StringComparison.OrdinalIgnoreCase))
                    {
                        name = ExtractFolderNameFromProjectResources(r);
                    }
                    if (!string.IsNullOrEmpty(name))
                    {
                        _agProjectNameById[id] = name;
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    private static string ExtractFolderNameFromProjectResources(JsonElement projectRoot)
    {
        try
        {
            if (!projectRoot.TryGetProperty("projectResources", out var pr) ||
                !pr.TryGetProperty("resources", out var arr) ||
                arr.ValueKind != JsonValueKind.Array)
            {
                return "";
            }
            foreach (var item in arr.EnumerateArray())
            {
                string? uri = null;
                if (item.TryGetProperty("folderUri", out var fuEl)) uri = fuEl.GetString();
                else if (item.TryGetProperty("gitFolder", out var gfEl) && gfEl.TryGetProperty("folderUri", out var gfuEl))
                    uri = gfuEl.GetString();
                if (string.IsNullOrWhiteSpace(uri)) continue;

                var decoded = Uri.UnescapeDataString(uri).Replace('\\', '/').TrimEnd('/');
                int idx = decoded.LastIndexOf('/');
                var leaf = idx >= 0 ? decoded[(idx + 1)..] : decoded;
                if (!string.IsNullOrWhiteSpace(leaf)) return leaf;
            }
        }
        catch { }
        return "";
    }

    public string ResolveAntigravityProjectName(string? projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId) ||
            string.Equals(projectId, "outside-of-project", StringComparison.OrdinalIgnoreCase))
        {
            return "";
        }
        RefreshAntigravityProjectsMapIfNeeded();
        if (_agProjectNameById.TryGetValue(projectId.Trim(), out var name)) return name;

        // 若是刚新建的工作空间，立即强制重扫一次
        RefreshAntigravityProjectsMapIfNeeded(force: true);
        return _agProjectNameById.TryGetValue(projectId.Trim(), out var refreshed) ? refreshed : "";
    }

    public bool TryGetCachedAntigravityProject(string convId, out string projectName)
    {
        return _agConvProjectCache.TryGetValue(convId, out projectName!) && !string.IsNullOrWhiteSpace(projectName);
    }

    private static long ParseIsoToUtcMs(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return 0;
        if (DateTimeOffset.TryParse(
                iso.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeUniversal,
                out var dto))
        {
            return dto.ToUnixTimeMilliseconds();
        }
        return 0;
    }

    private static string NormalizeUtcIso(string? iso, DateTime? fallbackUtc = null)
    {
        long ms = ParseIsoToUtcMs(iso);
        if (ms > 0)
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(ms).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        }
        if (fallbackUtc.HasValue)
        {
            return new DateTimeOffset(DateTime.SpecifyKind(fallbackUtc.Value, DateTimeKind.Utc))
                .ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        }
        return "";
    }

    private static string MaxIso(params string?[] candidates)
    {
        long bestMs = 0;
        foreach (var c in candidates)
        {
            long ms = ParseIsoToUtcMs(c);
            if (ms > bestMs) bestMs = ms;
        }
        return bestMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(bestMs).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)
            : "";
    }

    private void LoadAgTitleCache()
    {
        try
        {
            if (!File.Exists(TitleCachePath)) return;
            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(TitleCachePath), JsonOpts);
            if (map == null) return;
            foreach (var kv in map)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    _agTitleCache[kv.Key] = kv.Value;
            }
        }
        catch { }
    }

    private void SaveAgTitleCache()
    {
        lock (_titlePersistLock)
        {
            try
            {
                Directory.CreateDirectory(_getDataDir());
                var snapshot = _agTitleCache.ToDictionary(k => k.Key, v => v.Value);
                var tmp = TitleCachePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot, JsonOpts), Encoding.UTF8);
                File.Move(tmp, TitleCachePath, overwrite: true);
            }
            catch { }
        }
    }

    /// <summary>
    /// 从本机反重力官方 Sidecar 插件查询精确侧边栏会话列表（带 2.5 秒短缓存，供列表页和监听器共享）
    /// </summary>
    public async Task<List<SidecarConversationMeta>?> FetchAntigravitySidecarConversationsAsync(int limit = 120, bool forceRefresh = false)
    {
        if (!UseSidecar) return null;
        if (!forceRefresh && (DateTime.UtcNow - _lastSidecarFetchUtc).TotalSeconds < 2.5 && _lastSidecarList.Count > 0)
        {
            return _lastSidecarList;
        }

        var statePath = SessionReplyService.GetBridgeStateFilePath();
        if (!File.Exists(statePath)) return null;

        int port;
        string token;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(statePath));
            var r = doc.RootElement;
            port = r.TryGetProperty("port", out var pEl) && pEl.TryGetInt32(out var pv) ? pv : 0;
            token = r.TryGetProperty("token", out var tEl) ? (tEl.GetString() ?? "") : "";
        }
        catch
        {
            return null;
        }

        if (port <= 0 || string.IsNullOrEmpty(token)) return null;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/conversations?limit={Math.Clamp(limit, 10, 200)}");
            req.Headers.Add("X-Bridge-Token", token);
            using var resp = await _loopbackHttp.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return null;

            var text = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("conversations", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return null;

            var result = new List<SidecarConversationMeta>();
            bool titleChanged = false;
            bool projectChanged = false;
            RefreshAntigravityProjectsMapIfNeeded();
            foreach (var c in arr.EnumerateArray())
            {
                var id = c.TryGetProperty("id", out var idEl) ? (idEl.GetString() ?? "") : "";
                if (string.IsNullOrEmpty(id)) continue;
                var title = c.TryGetProperty("title", out var tEl) ? (tEl.GetString()?.Trim() ?? "") : "";
                var summary = c.TryGetProperty("summary", out var sEl) ? (sEl.GetString()?.Trim() ?? "") : "";
                var runState = c.TryGetProperty("runState", out var rsEl) ? (rsEl.GetString() ?? "RUN_STATE_IDLE") : "RUN_STATE_IDLE";
                var upd = c.TryGetProperty("updateTime", out var uEl) ? (uEl.GetString() ?? "") : "";
                var crt = c.TryGetProperty("createTime", out var crEl) ? (crEl.GetString() ?? "") : "";
                var projId = c.TryGetProperty("projectId", out var prEl) ? (prEl.GetString() ?? "") : "";

                if (!string.IsNullOrEmpty(title))
                {
                    if (!_agTitleCache.TryGetValue(id, out var oldTitle) || oldTitle != title)
                    {
                        _agTitleCache[id] = title;
                        titleChanged = true;
                    }
                }

                var projName = ResolveAntigravityProjectName(projId);
                if (!string.IsNullOrEmpty(projName))
                {
                    if (!_agConvProjectCache.TryGetValue(id, out var oldProj) || oldProj != projName)
                    {
                        _agConvProjectCache[id] = projName;
                        projectChanged = true;
                    }
                }

                result.Add(new SidecarConversationMeta(id, title, summary, runState, upd, crt, projId));
            }

            if (titleChanged) SaveAgTitleCache();
            if (projectChanged) SaveAgProjectCache();
            _lastSidecarList = result;
            _lastSidecarFetchUtc = DateTime.UtcNow;
            return result;
        }
        catch
        {
            return null;
        }
    }

    public bool TryGetCachedAntigravityTitle(string convId, out string title)
    {
        return _agTitleCache.TryGetValue(convId, out title!) && !string.IsNullOrWhiteSpace(title);
    }

    /* ========================================================================
     * 1. 获取反重力 + Codex 全部会话列表（标题与桌面软件 100% 一致）
     * ======================================================================== */

    public async Task<object> GetSessionsListAsync(string sourceFilter = "all", int limit = 100)
    {
        limit = Math.Clamp(limit, 10, 200);
        var filter = (sourceFilter ?? "all").Trim().ToLowerInvariant();
        var activeAll = _getActiveSessions();
        var activeMap = new Dictionary<string, ActiveSession>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in activeAll)
        {
            activeMap[$"{a.Source}:{a.Id}"] = a;
        }

        List<SessionListItem> agList = filter is "all" or "antigravity"
            ? await ListAntigravitySessionsAsync(limit, activeMap)
            : new List<SessionListItem>();

        List<SessionListItem> codexList = filter is "all" or "codex"
            ? ListCodexSessions(limit, activeMap)
            : new List<SessionListItem>();

        return new
        {
            ok = true,
            antigravity = agList,
            codex = codexList,
            counts = new
            {
                antigravity = agList.Count,
                codex = codexList.Count,
                antigravityRunning = agList.Count(x => x.Status is "running" or "cancelling"),
                codexRunning = codexList.Count(x => x.Status is "running" or "cancelling")
            },
            updatedAt = MonitorHelpers.NowIso()
        };
    }

    private async Task<List<SessionListItem>> ListAntigravitySessionsAsync(int limit, Dictionary<string, ActiveSession> activeMap)
    {
        var items = new List<SessionListItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var brainDir = _getAgBrainDir();

        // 优先走反重力官方 Sidecar：精准匹配侧边栏会话顺序、自定义标题与实时 RUN_STATE
        var sidecarList = await FetchAntigravitySidecarConversationsAsync(limit, forceRefresh: true);
        if (sidecarList != null && sidecarList.Count > 0)
        {
            foreach (var c in sidecarList.Take(limit))
            {
                if (!seen.Add(c.Id)) continue;
                activeMap.TryGetValue($"antigravity:{c.Id}", out var act);

                var tPath = Path.Combine(brainDir, c.Id, ".system_generated", "logs", "transcript.jsonl");
                var tail = GetAntigravityTailSummary(c.Id, tPath);

                string status;
                string statusLabel;
                if (c.RunState == "RUN_STATE_RUNNING" || act?.Status == "running" || tail?.DiskStatus == "running")
                {
                    status = "running";
                    statusLabel = "执行中";
                }
                else if (c.RunState == "RUN_STATE_CANCELLING" || act?.Status == "cancelling")
                {
                    status = "cancelling";
                    statusLabel = "中止中";
                }
                else if (act?.Status == "waiting" || tail?.DiskStatus == "waiting")
                {
                    status = "waiting";
                    statusLabel = "等待回复";
                }
                else if (tail?.DiskStatus == "failed")
                {
                    status = "failed";
                    statusLabel = "执行异常";
                }
                else if (tail?.DiskStatus == "cancelled")
                {
                    status = "cancelled";
                    statusLabel = "已中止";
                }
                else if (tail?.LastRole == "assistant")
                {
                    status = "completed";
                    statusLabel = "已完成";
                }
                else
                {
                    status = "idle";
                    statusLabel = "空闲";
                }

                string title = !string.IsNullOrWhiteSpace(c.Title)
                    ? c.Title
                    : (!string.IsNullOrWhiteSpace(c.Summary) ? MonitorHelpers.FirstLine(c.Summary, 48) : $"反重力会话 {c.Id[..Math.Min(8, c.Id.Length)]}");

                string lastRole = tail?.LastRole ?? "";
                string lastText = tail?.LastText ?? "";
                // 仅当本地 transcript 文件确实不存在时才回退到首条 summary，避免把旧会话第一条提问错当成最新消息
                if (string.IsNullOrWhiteSpace(lastText) && tail == null && !string.IsNullOrWhiteSpace(c.Summary))
                {
                    lastRole = "user";
                    lastText = MonitorHelpers.FirstLine(c.Summary, 100);
                }
                string preview = FormatLatestLine(lastRole, lastText);

                string projectName = ResolveAntigravityProjectName(c.ProjectId);
                if (string.IsNullOrEmpty(projectName) && _agConvProjectCache.TryGetValue(c.Id, out var cachedProj))
                {
                    projectName = cachedProj;
                }

                // 精确计算最新回复时间并统一为标准毫秒级 UTC ISO，防止仅改名/打开旧会话或纳秒位数差异破坏排序
                string effectiveUpdatedAt;
                long tailMs = ParseIsoToUtcMs(tail?.UpdatedAtIso);
                long apiMs = ParseIsoToUtcMs(c.UpdateTime);
                if (status is "running" or "cancelling")
                {
                    effectiveUpdatedAt = MaxIso(act?.UpdatedAt, c.UpdateTime, tail?.UpdatedAtIso, c.CreateTime);
                }
                else if (tailMs > 0)
                {
                    // 反重力完成回复时 state.updateTime 通常比 step.created_at 晚几秒~几分钟；
                    // 若 apiUpdateTime 落后或超出 5 分钟（例如仅重命名旧会话），以真实最新消息时间为准
                    effectiveUpdatedAt = (apiMs >= tailMs && (apiMs - tailMs) <= 5 * 60 * 1000L)
                        ? NormalizeUtcIso(c.UpdateTime)
                        : NormalizeUtcIso(tail!.UpdatedAtIso);
                }
                else
                {
                    effectiveUpdatedAt = NormalizeUtcIso(!string.IsNullOrEmpty(c.UpdateTime) ? c.UpdateTime : c.CreateTime);
                }

                items.Add(new SessionListItem
                {
                    Id = c.Id,
                    Source = "antigravity",
                    SourceLabel = "反重力",
                    Title = title,
                    Status = status,
                    StatusLabel = statusLabel,
                    Project = projectName,
                    UpdatedAt = effectiveUpdatedAt,
                    LastMessageRole = lastRole,
                    LastMessageText = lastText,
                    Preview = preview
                });
            }
        }
        else if (Directory.Exists(brainDir))
        {
            // Sidecar 离线兜底：按 transcript.jsonl 真实修改时间排序（NTFS 修改深层日志文件不会更新父目录 mtime）
            try
            {
                var candidates = new List<(string ConvId, string TranscriptPath, DateTime MtimeUtc)>();
                foreach (var dir in new DirectoryInfo(brainDir).EnumerateDirectories())
                {
                    var tp = Path.Combine(dir.FullName, ".system_generated", "logs", "transcript.jsonl");
                    if (!File.Exists(tp)) continue;
                    try { candidates.Add((dir.Name, tp, File.GetLastWriteTimeUtc(tp))); } catch { }
                }

                foreach (var cand in candidates.OrderByDescending(x => x.MtimeUtc).Take(Math.Min(limit * 2, 160)))
                {
                    if (items.Count >= limit) break;
                    var convId = cand.ConvId;
                    var transcriptPath = cand.TranscriptPath;

                    var quick = ReadAntigravityQuickMeta(transcriptPath);
                    if (!quick.IsUserConversation) continue;
                    if (!seen.Add(convId)) continue;

                    activeMap.TryGetValue($"antigravity:{convId}", out var act);
                    var tail = GetAntigravityTailSummary(convId, transcriptPath);
                    string title = _agTitleCache.TryGetValue(convId, out var cached) && !string.IsNullOrWhiteSpace(cached)
                        ? cached
                        : (!string.IsNullOrWhiteSpace(quick.FirstPrompt)
                            ? MonitorHelpers.FirstLine(quick.FirstPrompt, 48)
                            : $"反重力会话 {convId[..Math.Min(8, convId.Length)]}");

                    string status = act?.Status ?? tail?.DiskStatus ?? "idle";
                    string statusLabel = status switch
                    {
                        "running" => "执行中",
                        "cancelling" => "中止中",
                        "waiting" => "等待回复",
                        "failed" => "执行异常",
                        "cancelled" => "已中止",
                        "completed" => "已完成",
                        _ => "空闲"
                    };

                    string lastRole = tail?.LastRole ?? "user";
                    string lastText = !string.IsNullOrWhiteSpace(tail?.LastText) ? tail!.LastText : MonitorHelpers.FirstLine(quick.FirstPrompt, 100);
                    string offlineProj = _agConvProjectCache.TryGetValue(convId, out var cp) ? cp : "";
                    string offlineUpdatedAt = status is "running" or "cancelling"
                        ? MaxIso(act?.UpdatedAt, tail?.UpdatedAtIso, NormalizeUtcIso(null, cand.MtimeUtc))
                        : NormalizeUtcIso(tail?.UpdatedAtIso, cand.MtimeUtc);

                    items.Add(new SessionListItem
                    {
                        Id = convId,
                        Source = "antigravity",
                        SourceLabel = "反重力",
                        Title = title,
                        Status = status,
                        StatusLabel = statusLabel,
                        Project = offlineProj,
                        UpdatedAt = offlineUpdatedAt,
                        LastMessageRole = lastRole,
                        LastMessageText = lastText,
                        Preview = FormatLatestLine(lastRole, lastText)
                    });
                }
            }
            catch { }
        }

        // 将正在执行中的会话置顶，其余严格按最新回复/消息的 UTC 毫秒时间戳倒序排列
        return items
            .OrderByDescending(x => x.Status is "running" or "cancelling" ? 1 : 0)
            .ThenByDescending(x => ParseIsoToUtcMs(x.UpdatedAt))
            .Take(limit)
            .ToList();
    }

    private Dictionary<string, (string Path, DateTime MtimeUtc)> ScanAllCodexRolloutFiles(string sessionsDir)
    {
        var map = new Dictionary<string, (string Path, DateTime MtimeUtc)>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(sessionsDir)) return map;

        void Walk(string dir)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*.jsonl"))
                {
                    var m = CodexRolloutUuidRegex.Match(Path.GetFileName(file));
                    if (!m.Success) continue;
                    var id = m.Groups[1].Value;
                    DateTime mtimeUtc;
                    try { mtimeUtc = File.GetLastWriteTimeUtc(file); } catch { continue; }
                    if (!map.TryGetValue(id, out var existing) || mtimeUtc > existing.MtimeUtc)
                    {
                        map[id] = (file, mtimeUtc);
                        _codexRolloutPathCache[id] = file;
                    }
                }
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    Walk(sub);
                }
            }
            catch { }
        }

        Walk(sessionsDir);
        return map;
    }

    private List<SessionListItem> ListCodexSessions(int limit, Dictionary<string, ActiveSession> activeMap)
    {
        var codexHome = _getCodexHomeDir();
        if (!Directory.Exists(codexHome)) return new List<SessionListItem>();

        var indexPath = Path.Combine(codexHome, "session_index.jsonl");
        var byId = new Dictionary<string, (string Title, string UpdatedAt)>(StringComparer.OrdinalIgnoreCase);

        if (File.Exists(indexPath))
        {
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
                        var name = r.TryGetProperty("thread_name", out var nEl) ? (nEl.GetString()?.Trim() ?? "") : "";
                        var upd = r.TryGetProperty("updated_at", out var uEl) ? (uEl.GetString() ?? "") : "";
                        byId[id] = (name, upd);
                    }
                    catch { }
                }
            }
            catch { }
        }

        // 合并当前正在运行但可能尚未写入 session_index 的最新会话
        foreach (var kv in activeMap)
        {
            if (!kv.Key.StartsWith("codex:", StringComparison.OrdinalIgnoreCase)) continue;
            var act = kv.Value;
            if (!byId.ContainsKey(act.Id))
            {
                byId[act.Id] = (act.SessionName, act.UpdatedAt);
            }
            if (!string.IsNullOrWhiteSpace(act.Project))
            {
                _codexProjectCache[act.Id] = act.Project;
            }
        }

        // 关键修复：Codex 的 session_index.jsonl 仅在创建/改名时写 updated_at，后续续聊不会更新它；
        // 因此先极速扫描 ~/.codex/sessions 下的真实 rollout 文件 mtime，确保按真实最新回复时间排序！
        var sessionsDir = Path.Combine(codexHome, "sessions");
        var rolloutMap = ScanAllCodexRolloutFiles(sessionsDir);

        var orderedEntries = byId
            .Select(kv =>
            {
                activeMap.TryGetValue($"codex:{kv.Key}", out var act);
                rolloutMap.TryGetValue(kv.Key, out var rInfo);
                string rolloutMtimeIso = !string.IsNullOrEmpty(rInfo.Path)
                    ? NormalizeUtcIso(null, rInfo.MtimeUtc)
                    : "";
                string candidateUpd = MaxIso(act?.UpdatedAt, rolloutMtimeIso, kv.Value.UpdatedAt);
                return (Id: kv.Key, Meta: kv.Value, Active: act, RolloutMtimeIso: rolloutMtimeIso, SortMs: ParseIsoToUtcMs(candidateUpd), UpdatedAt: candidateUpd);
            })
            .OrderByDescending(x => x.Active != null ? 1 : 0)
            .ThenByDescending(x => x.SortMs)
            .Take(limit)
            .ToList();

        var items = new List<SessionListItem>(orderedEntries.Count);
        foreach (var entry in orderedEntries)
        {
            var id = entry.Id;
            var meta = entry.Meta;
            var act = entry.Active;
            var tail = GetCodexTailSummary(id, sessionsDir);

            string project = act?.Project
                ?? (!string.IsNullOrWhiteSpace(tail?.Project) ? tail!.Project : (_codexProjectCache.TryGetValue(id, out var cachedProj) ? cachedProj : ""));

            string title = !string.IsNullOrWhiteSpace(meta.Title)
                ? meta.Title
                : (!string.IsNullOrWhiteSpace(act?.SessionName)
                    ? act.SessionName
                    : $"Codex 会话 {id[..Math.Min(8, id.Length)]}");

            string status;
            string statusLabel;
            if (act?.Status is "running" or "cancelling" || tail?.DiskStatus == "running")
            {
                status = act?.Status == "cancelling" ? "cancelling" : "running";
                statusLabel = status == "cancelling" ? "中止中" : "执行中";
            }
            else if (tail?.DiskStatus == "failed")
            {
                status = "failed";
                statusLabel = "执行异常";
            }
            else if (tail?.DiskStatus == "cancelled")
            {
                status = "cancelled";
                statusLabel = "已中止";
            }
            else if (tail?.LastRole == "assistant")
            {
                status = "completed";
                statusLabel = "已完成";
            }
            else
            {
                status = "idle";
                statusLabel = "空闲";
            }

            string lastRole = tail?.LastRole ?? "";
            string lastText = tail?.LastText ?? "";

            string finalUpdatedAt = status is "running" or "cancelling"
                ? MaxIso(act?.UpdatedAt, tail?.UpdatedAtIso, entry.RolloutMtimeIso, entry.UpdatedAt)
                : (!string.IsNullOrEmpty(tail?.UpdatedAtIso)
                    ? NormalizeUtcIso(tail!.UpdatedAtIso)
                    : MaxIso(entry.RolloutMtimeIso, entry.UpdatedAt));

            items.Add(new SessionListItem
            {
                Id = id,
                Source = "codex",
                SourceLabel = "Codex",
                Title = title,
                Status = status,
                StatusLabel = statusLabel,
                Project = project,
                UpdatedAt = finalUpdatedAt,
                LastMessageRole = lastRole,
                LastMessageText = lastText,
                Preview = FormatLatestLine(lastRole, lastText)
            });
        }

        return items
            .OrderByDescending(x => x.Status is "running" or "cancelling" ? 1 : 0)
            .ThenByDescending(x => ParseIsoToUtcMs(x.UpdatedAt))
            .ToList();
    }

    private static string FormatLatestLine(string role, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        return role == "assistant" ? $"已回复：{text}" : text;
    }

    /// <summary>
    /// 极速尾部读取反重力会话最新一条消息（我发或 AI 发）及精确状态，按文件 (mtime, length) 缓存零重复 IO
    /// </summary>
    private CachedTailSummary? GetAntigravityTailSummary(string convId, string transcriptPath)
    {
        if (!File.Exists(transcriptPath)) return null;
        FileInfo fi;
        try { fi = new FileInfo(transcriptPath); } catch { return null; }

        string cacheKey = $"ag:{convId}";
        if (_tailSummaryCache.TryGetValue(cacheKey, out var cached) &&
            cached.MtimeUtc == fi.LastWriteTimeUtc &&
            cached.Length == fi.Length &&
            !(cached.DiskStatus == "running" && (DateTime.UtcNow - fi.LastWriteTimeUtc).TotalMinutes > 45))
        {
            return cached;
        }

        string lastRole = "";
        string lastText = "";
        string diskStatus = "idle";
        string lastTs = new DateTimeOffset(fi.LastWriteTimeUtc).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

        try
        {
            bool inspectedLatestPlanner = false;
            bool sawTerminalDone = false;
            bool sawAskQuestion = false;
            bool sawError = false;
            bool sawCancel = false;
            bool lastWasToolStep = false;

            bool isRecentFile = (DateTime.UtcNow - fi.LastWriteTimeUtc).TotalMinutes <= 45;
            bool sawStopAll = false;
            bool checkedLastNonEmptyStep = false;
            bool lastStepWasWakeup = false;
            var closedBgTasks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var openBgTaskCandidates = new List<string>();
            bool sawDaemonLaunchInTurn = false;
            int linesAfterMessage = 0;

            // 自适应分块逆序扫描：优先读末尾 192KB，若工具调用日志超过 192KB 自动继续向前扩块，
            // 同时向前回溯本轮是否存在未结束的异步后台任务（避免模型等待后台命令期间误判为「已完成」）
            foreach (var rawLine in EnumerateLinesBackwardShared(transcriptPath))
            {
                var line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || !line.StartsWith('{')) continue;

                if (lastRole != "")
                {
                    if (!isRecentFile || sawStopAll || ++linesAfterMessage > 160) break;
                }

                bool isUser = line.Contains("\"USER_INPUT\"", StringComparison.Ordinal) && line.Contains("\"USER_EXPLICIT\"", StringComparison.Ordinal);
                bool isPlanner = line.Contains("\"PLANNER_RESPONSE\"", StringComparison.Ordinal);
                bool isSysMsg = isRecentFile && line.Contains("\"SYSTEM_MESSAGE\"", StringComparison.Ordinal);
                bool isBgStart = isRecentFile && !sawStopAll &&
                                 line.Contains("\"RUNNING\"", StringComparison.Ordinal) &&
                                 line.Contains("Tool is running as a background task with task id:", StringComparison.Ordinal);

                if (!checkedLastNonEmptyStep)
                {
                    checkedLastNonEmptyStep = true;
                    if (isSysMsg && !line.Contains("All your subagents and background tasks have been stopped", StringComparison.OrdinalIgnoreCase) &&
                        (DateTime.UtcNow - fi.LastWriteTimeUtc).TotalMinutes <= 3 &&
                        AgBgTaskDoneRegex.IsMatch(line))
                    {
                        lastStepWasWakeup = true;
                    }
                }

                if (!isUser && !isPlanner && !isSysMsg && !isBgStart) continue;

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var r = doc.RootElement;
                    string src = r.TryGetProperty("source", out var sEl) ? (sEl.GetString() ?? "") : "";
                    string typ = r.TryGetProperty("type", out var tEl) ? (tEl.GetString() ?? "") : "";
                    string st = r.TryGetProperty("status", out var stEl) ? (stEl.GetString() ?? "") : "";
                    string ca = r.TryGetProperty("created_at", out var caEl) ? (caEl.GetString() ?? "") : "";
                    string content = r.TryGetProperty("content", out var ctEl) ? (ctEl.GetString() ?? "") : "";

                    if (!string.IsNullOrEmpty(ca) && lastRole == "" && !inspectedLatestPlanner) lastTs = ca;

                    if (src == "SYSTEM" && typ == "SYSTEM_MESSAGE")
                    {
                        if (content.Contains("All your subagents and background tasks have been stopped", StringComparison.OrdinalIgnoreCase))
                        {
                            sawStopAll = true;
                            if (lastRole != "") break;
                        }
                        else
                        {
                            foreach (Match dm in AgBgTaskDoneRegex.Matches(content))
                            {
                                closedBgTasks.Add(dm.Groups[1].Value.Trim());
                            }
                        }
                        continue;
                    }

                    if (src == "MODEL" && typ == "GENERIC" && st == "RUNNING" && isBgStart)
                    {
                        var bm = AgBgTaskStartRegex.Match(content);
                        if (bm.Success)
                        {
                            var tid = bm.Groups[1].Value.Trim();
                            if (!string.IsNullOrEmpty(tid) &&
                                tid.StartsWith(convId + "/", StringComparison.OrdinalIgnoreCase) &&
                                !closedBgTasks.Contains(tid))
                            {
                                openBgTaskCandidates.Add(tid);
                            }
                        }
                        continue;
                    }

                    if (src == "MODEL" && typ == "PLANNER_RESPONSE")
                    {
                        bool hasTools = false;
                        bool hasAsk = false;
                        if (r.TryGetProperty("tool_calls", out var tcEl) && tcEl.ValueKind == JsonValueKind.Array && tcEl.GetArrayLength() > 0)
                        {
                            hasTools = true;
                            foreach (var tc in tcEl.EnumerateArray())
                            {
                                var tName = tc.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                                if (tName == "ask_question") hasAsk = true;
                                if (isRecentFile && tName is "run_command" or "schedule" && tc.TryGetProperty("args", out var aEl))
                                {
                                    if ((aEl.TryGetProperty("IsDaemon", out var dEl) && (dEl.ValueKind == JsonValueKind.True || string.Equals(dEl.GetString(), "true", StringComparison.OrdinalIgnoreCase))) ||
                                        (tName == "schedule" && aEl.TryGetProperty("CronExpression", out var crEl) && !string.IsNullOrWhiteSpace(crEl.GetString())))
                                    {
                                        sawDaemonLaunchInTurn = true;
                                    }
                                }
                                if (isRecentFile && tName == "manage_task" && tc.TryGetProperty("args", out var mtEl))
                                {
                                    var act = mtEl.TryGetProperty("Action", out var maEl) ? (maEl.GetString() ?? "").Trim('"') : "";
                                    var tid = mtEl.TryGetProperty("TaskId", out var tidEl) ? (tidEl.GetString() ?? "").Trim('"') : "";
                                    if (act.Equals("kill", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(tid))
                                        closedBgTasks.Add(tid);
                                }
                            }
                        }

                        // 仅按最新的一条 PLANNER_RESPONSE 判断当前轮次末尾状态，避免被中途可恢复错误覆盖
                        if (!inspectedLatestPlanner)
                        {
                            inspectedLatestPlanner = true;
                            if (hasAsk) sawAskQuestion = true;
                            else if (st.Contains("CANCEL", StringComparison.OrdinalIgnoreCase)) sawCancel = true;
                            else if (st.Contains("ERROR", StringComparison.OrdinalIgnoreCase) || st.Contains("FAIL", StringComparison.OrdinalIgnoreCase)) sawError = true;
                            else if (!hasTools && st == "DONE") sawTerminalDone = true;
                            else if (hasTools) lastWasToolStep = true;
                        }

                        if (lastRole == "")
                        {
                            // 仅当该步不是纯工具调用中间过场（hasTools == false），才视为 AI 正式回复；
                            // 正在执行工具且尚未给出正式回复时，继续向前命中用户最新发出的消息
                            var trimmed = content.Trim();
                            if (!hasTools && !string.IsNullOrWhiteSpace(trimmed))
                            {
                                lastRole = "assistant";
                                lastText = MonitorHelpers.ToPlainPreview(trimmed, 100);
                                if (!string.IsNullOrEmpty(ca)) lastTs = NormalizeUtcIso(ca, fi.LastWriteTimeUtc);
                                if (!isRecentFile || sawStopAll) break;
                            }
                            else if (hasAsk)
                            {
                                lastRole = "assistant";
                                lastText = "正在等待你的确认与回复";
                                if (!string.IsNullOrEmpty(ca)) lastTs = NormalizeUtcIso(ca, fi.LastWriteTimeUtc);
                                break;
                            }
                        }
                    }
                    else if (src == "USER_EXPLICIT" && typ == "USER_INPUT")
                    {
                        if (lastRole == "")
                        {
                            var rawClean = ExtractCleanAntigravityUserText(content, preferLastRequest: true);
                            var (clean, attPreview) = StripMobileAttachmentBlockForPreview(rawClean);
                            lastRole = "user";
                            lastText = !string.IsNullOrWhiteSpace(clean)
                                ? MonitorHelpers.FirstLine(clean, 100)
                                : (!string.IsNullOrWhiteSpace(attPreview) ? attPreview : "（发送了图片）");
                            if (!string.IsNullOrEmpty(ca)) lastTs = NormalizeUtcIso(ca, fi.LastWriteTimeUtc);
                        }
                        // 回溯至本轮起点即停止，不跨轮误算更早轮次的残留任务
                        break;
                    }
                }
                catch { }
            }

            bool hasUnclosedBgTask = !sawStopAll && !sawDaemonLaunchInTurn &&
                                     openBgTaskCandidates.Any(tid => !closedBgTasks.Contains(tid));

            if (sawAskQuestion) diskStatus = "waiting";
            else if (hasUnclosedBgTask || lastStepWasWakeup) diskStatus = "running";
            else if (sawCancel) diskStatus = "cancelled";
            else if (sawError) diskStatus = "failed";
            else if (sawTerminalDone) diskStatus = "completed";
            else if ((lastRole == "user" || lastWasToolStep) && (DateTime.UtcNow - fi.LastWriteTimeUtc).TotalMinutes < 15)
                diskStatus = "running";
            else if (lastRole == "assistant")
                diskStatus = "completed";
        }
        catch { }

        var summary = new CachedTailSummary(fi.LastWriteTimeUtc, fi.Length, lastRole, lastText, diskStatus, "", lastTs);
        _tailSummaryCache[cacheKey] = summary;
        return summary;
    }

    /// <summary>
    /// 极速尾部读取 Codex 会话最新一条消息（我发或 AI 发）及精确状态，按文件 (mtime, length) 缓存
    /// </summary>
    private CachedTailSummary? GetCodexTailSummary(string sessionId, string sessionsDir)
    {
        if (!_codexRolloutPathCache.TryGetValue(sessionId, out var rolloutPath) || !File.Exists(rolloutPath))
        {
            rolloutPath = FindCodexRolloutFile(sessionsDir, sessionId);
            if (!string.IsNullOrEmpty(rolloutPath)) _codexRolloutPathCache[sessionId] = rolloutPath;
        }
        if (string.IsNullOrEmpty(rolloutPath) || !File.Exists(rolloutPath)) return null;

        FileInfo fi;
        try { fi = new FileInfo(rolloutPath); } catch { return null; }

        string cacheKey = $"codex:{sessionId}";
        if (_tailSummaryCache.TryGetValue(cacheKey, out var cached) &&
            cached.MtimeUtc == fi.LastWriteTimeUtc &&
            cached.Length == fi.Length)
        {
            return cached;
        }

        string lastRole = "";
        string lastText = "";
        string diskStatus = "idle";
        string project = _codexProjectCache.TryGetValue(sessionId, out var cp) ? cp : "";
        string lastTs = new DateTimeOffset(fi.LastWriteTimeUtc).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

        try
        {
            // 若还没缓存项目名，先从文件前 4 行极速读一次 session_meta.cwd
            if (string.IsNullOrEmpty(project))
            {
                using var fsHead = new FileStream(rolloutPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var srHead = new StreamReader(fsHead, Encoding.UTF8);
                for (int h = 0; h < 5; h++)
                {
                    var hl = srHead.ReadLine();
                    if (hl == null) break;
                    if (!hl.Contains("\"session_meta\"", StringComparison.Ordinal)) continue;
                    using var hDoc = JsonDocument.Parse(hl);
                    if (hDoc.RootElement.TryGetProperty("payload", out var hp) &&
                        hp.TryGetProperty("cwd", out var cwdEl) &&
                        cwdEl.GetString() is string cwd && !string.IsNullOrEmpty(cwd))
                    {
                        project = Path.GetFileName(cwd.TrimEnd('\\', '/'));
                        if (!string.IsNullOrEmpty(project)) _codexProjectCache[sessionId] = project;
                    }
                    break;
                }
            }

            string terminalKind = "";

            // 自适应分块逆序扫描：即使工具输出或内嵌图片单行很大，也能可靠命中最新一条用户或助手消息
            foreach (var rawLine in EnumerateLinesBackwardShared(rolloutPath))
            {
                var line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || !line.StartsWith('{')) continue;

                if (line.Contains("\"custom_tool_call_output\"", StringComparison.Ordinal) ||
                    line.Contains("\"function_call_output\"", StringComparison.Ordinal) ||
                    line.Contains("\"token_count\"", StringComparison.Ordinal) ||
                    line.Contains("\"token_usage_record\"", StringComparison.Ordinal) ||
                    line.Contains("\"world_state\"", StringComparison.Ordinal))
                {
                    continue;
                }

                bool relevant =
                    line.Contains("\"task_complete\"", StringComparison.Ordinal) ||
                    line.Contains("\"task_started\"", StringComparison.Ordinal) ||
                    line.Contains("\"turn_aborted\"", StringComparison.Ordinal) ||
                    line.Contains("\"task_failed\"", StringComparison.Ordinal) ||
                    line.Contains("\"response_item\"", StringComparison.Ordinal);
                if (!relevant) continue;

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var entry = doc.RootElement;
                    string entryType = entry.TryGetProperty("type", out var etEl) ? (etEl.GetString() ?? "") : "";
                    string entryTs = entry.TryGetProperty("timestamp", out var tsEl) ? (tsEl.GetString() ?? "") : "";
                    if (!entry.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object) continue;
                    string pType = payload.TryGetProperty("type", out var ptEl) ? (ptEl.GetString() ?? "") : "";

                    if (entryType == "event_msg")
                    {
                        if (pType == "task_complete")
                        {
                            // 若在更靠后的日志里已经遇到了用户新消息，说明该 task_complete 属于上一轮，不可标成已完成
                            if (terminalKind == "" && lastRole != "user") terminalKind = "completed";
                            string msg = payload.TryGetProperty("last_agent_message", out var mEl) ? (mEl.GetString()?.Trim() ?? "") : "";
                            if (lastRole == "" && !string.IsNullOrWhiteSpace(msg))
                            {
                                lastRole = "assistant";
                                lastText = MonitorHelpers.ToPlainPreview(msg, 100);
                                if (!string.IsNullOrEmpty(entryTs)) lastTs = NormalizeUtcIso(entryTs, fi.LastWriteTimeUtc);
                            }
                        }
                        else if (pType is "turn_aborted" or "task_aborted" or "turn_cancelled")
                        {
                            if (terminalKind == "" && lastRole != "user") terminalKind = "cancelled";
                        }
                        else if (pType == "task_failed")
                        {
                            if (terminalKind == "" && lastRole != "user") terminalKind = "failed";
                        }
                        else if (pType == "task_started")
                        {
                            if (terminalKind == "" && (DateTime.UtcNow - fi.LastWriteTimeUtc).TotalHours < 6)
                                terminalKind = "running";
                        }
                    }
                    else if (entryType == "response_item" && pType == "message" && lastRole == "")
                    {
                        string role = payload.TryGetProperty("role", out var rEl) ? (rEl.GetString() ?? "") : "";
                        string phase = payload.TryGetProperty("phase", out var phEl) ? (phEl.GetString() ?? "") : "";
                        if (role == "assistant")
                        {
                            // 正在执行中的 Codex 过场 commentary 不当作正式回复，继续向前显示用户本轮提问
                            if (string.Equals(phase, "commentary", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }
                            string aText = ExtractCodexAssistantText(payload);
                            if (!string.IsNullOrWhiteSpace(aText))
                            {
                                lastRole = "assistant";
                                lastText = MonitorHelpers.ToPlainPreview(aText, 100);
                                if (!string.IsNullOrEmpty(entryTs)) lastTs = NormalizeUtcIso(entryTs, fi.LastWriteTimeUtc);
                            }
                        }
                        else if (role == "user")
                        {
                            var (uTextRaw, uImgs) = ExtractCodexUserContentQuick(payload);
                            var (uText, attPreview) = StripMobileAttachmentBlockForPreview(uTextRaw);
                            if (!string.IsNullOrWhiteSpace(uText) || !string.IsNullOrWhiteSpace(attPreview) || uImgs > 0)
                            {
                                lastRole = "user";
                                lastText = !string.IsNullOrWhiteSpace(uText)
                                    ? MonitorHelpers.FirstLine(uText, 100)
                                    : (!string.IsNullOrWhiteSpace(attPreview) ? attPreview : "（发送了图片）");
                                if (!string.IsNullOrEmpty(entryTs)) lastTs = NormalizeUtcIso(entryTs, fi.LastWriteTimeUtc);
                            }
                        }
                    }

                    if (!string.IsNullOrEmpty(lastRole) && !string.IsNullOrEmpty(terminalKind))
                        break;
                }
                catch { }
            }

            diskStatus = !string.IsNullOrEmpty(terminalKind)
                ? terminalKind
                : (lastRole == "assistant" ? "completed" : "idle");

            if (diskStatus == "running" && IsCodexStoppedByUserAfter != null && IsCodexStoppedByUserAfter(sessionId, fi.LastWriteTimeUtc))
            {
                diskStatus = "cancelled";
            }
        }
        catch { }

        var summary = new CachedTailSummary(fi.LastWriteTimeUtc, fi.Length, lastRole, lastText, diskStatus, project, lastTs);
        _tailSummaryCache[cacheKey] = summary;
        return summary;
    }

    private static (string Text, int ImageCount) ExtractCodexUserContentQuick(JsonElement payload)
    {
        int imgCount = 0;
        var textParts = new List<string>();
        if (!payload.TryGetProperty("content", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return ("", 0);
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var t = item.TryGetProperty("type", out var tEl) ? (tEl.GetString() ?? "") : "";
            if (t == "input_image") { imgCount++; continue; }
            if (t == "input_text" && item.TryGetProperty("text", out var txtEl) && txtEl.ValueKind == JsonValueKind.String)
            {
                var raw = (txtEl.GetString() ?? "").Trim();
                if (string.IsNullOrEmpty(raw)) continue;
                if (raw.StartsWith("# AGENTS.md instructions", StringComparison.OrdinalIgnoreCase) ||
                    raw.StartsWith("<environment_context>", StringComparison.OrdinalIgnoreCase) ||
                    raw.StartsWith("<permissions", StringComparison.OrdinalIgnoreCase) ||
                    raw.StartsWith("<collaboration_mode>", StringComparison.OrdinalIgnoreCase) ||
                    raw.StartsWith("<turn_aborted>", StringComparison.OrdinalIgnoreCase) ||
                    raw.StartsWith("<image ", StringComparison.OrdinalIgnoreCase) ||
                    raw == "</image>") continue;
                var m = CodexMyRequestRegex.Match(raw);
                if (m.Success) raw = m.Groups[1].Value.Trim();
                if (!string.IsNullOrWhiteSpace(raw)) textParts.Add(raw);
            }
        }
        return (string.Join(" ", textParts).Trim(), imgCount);
    }

    /// <summary>
    /// UTF-8 安全自适应逆序分行扫描器：从文件尾部按块向前推进（192KB -> 384KB -> 768KB -> 1MB，单行超长自动扩容至 16MB），
    /// 仅在 ASCII 0x0A ('\n') 处切分，绝不截断多字节中文字符，找到最新消息即刻终止 IO。
    /// </summary>
    private static IEnumerable<string> EnumerateLinesBackwardShared(string path, int initialChunkBytes = 192 * 1024)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long endPos = fs.Length;
        if (endPos <= 0) yield break;

        int chunkSize = Math.Max(32 * 1024, initialChunkBytes);
        const int maxNormalChunk = 1024 * 1024;
        const int maxSingleLineChunk = 16 * 1024 * 1024;

        while (endPos > 0)
        {
            long chunkStart = Math.Max(0, endPos - chunkSize);
            int toRead = (int)(endPos - chunkStart);
            var buf = new byte[toRead];
            fs.Seek(chunkStart, SeekOrigin.Begin);

            int totalRead = 0;
            while (totalRead < toRead)
            {
                int n = fs.Read(buf, totalRead, toRead - totalRead);
                if (n <= 0) break;
                totalRead += n;
            }
            if (totalRead <= 0) yield break;

            if (chunkStart > 0)
            {
                int firstNl = Array.IndexOf(buf, (byte)'\n', 0, totalRead);
                if (firstNl < 0)
                {
                    if (chunkSize < maxSingleLineChunk)
                    {
                        chunkSize = Math.Min(chunkSize * 2, maxSingleLineChunk);
                        continue;
                    }
                    // 极端超长单行兜底跳过，避免死循环
                    var single = Encoding.UTF8.GetString(buf, 0, totalRead).TrimEnd('\r');
                    if (single.Length > 0) yield return single;
                    endPos = chunkStart;
                    continue;
                }

                int sliceOffset = firstNl + 1;
                int sliceLen = totalRead - sliceOffset;
                if (sliceLen > 0)
                {
                    var text = Encoding.UTF8.GetString(buf, sliceOffset, sliceLen);
                    var lines = text.Split('\n');
                    for (int i = lines.Length - 1; i >= 0; i--)
                    {
                        yield return lines[i];
                    }
                }
                endPos = chunkStart + firstNl;
                chunkSize = Math.Min(Math.Max(chunkSize * 2, initialChunkBytes), maxNormalChunk);
            }
            else
            {
                var text = Encoding.UTF8.GetString(buf, 0, totalRead);
                var lines = text.Split('\n');
                for (int i = lines.Length - 1; i >= 0; i--)
                {
                    yield return lines[i];
                }
                endPos = 0;
            }
        }
    }

    /* ========================================================================
     * 2. 获取单个会话的完整聊天时间线（按「我 → AI」顺序 + 可折叠轮次 + 图片）
     * ======================================================================== */

    public async Task<object> GetSessionMessagesAsync(string source, string sessionId, int limit = 80)
    {
        source = (source ?? "").Trim().ToLowerInvariant();
        sessionId = (sessionId ?? "").Trim();
        limit = Math.Clamp(limit, 10, 200);

        if (source is not ("antigravity" or "codex"))
            return new { ok = false, error = "不支持的会话来源类型" };
        if (string.IsNullOrEmpty(sessionId) || !SafeIdRegex.IsMatch(sessionId) || sessionId.Contains(".."))
            return new { ok = false, error = "无效的会话 ID" };

        if (source == "antigravity")
            return await ParseAntigravitySessionMessagesAsync(sessionId, limit);

        return ParseCodexSessionMessages(sessionId, limit);
    }

    private async Task<object> ParseAntigravitySessionMessagesAsync(string convId, int limit)
    {
        var brainDir = _getAgBrainDir();
        var convDir = Path.Combine(brainDir, convId);
        var transcriptPath = Path.Combine(convDir, ".system_generated", "logs", "transcript.jsonl");
        var fullTranscriptPath = Path.Combine(convDir, ".system_generated", "logs", "transcript_full.jsonl");

        // 同步最新官方标题与工作空间名称
        string title = "";
        string projectName = "";
        string runState = "RUN_STATE_IDLE";
        string updatedAt = "";
        var sidecarList = await FetchAntigravitySidecarConversationsAsync(120, forceRefresh: false);
        var matched = sidecarList?.FirstOrDefault(x => string.Equals(x.Id, convId, StringComparison.OrdinalIgnoreCase));
        if (matched != null)
        {
            title = matched.Title;
            runState = matched.RunState;
            updatedAt = matched.UpdateTime;
            projectName = ResolveAntigravityProjectName(matched.ProjectId);
        }
        else if (_agTitleCache.TryGetValue(convId, out var cachedTitle))
        {
            title = cachedTitle;
        }
        if (string.IsNullOrEmpty(projectName) && _agConvProjectCache.TryGetValue(convId, out var cachedProjName))
        {
            projectName = cachedProjName;
        }

        if (!File.Exists(transcriptPath))
        {
            return new
            {
                ok = true,
                session = new SessionListItem
                {
                    Id = convId,
                    Source = "antigravity",
                    SourceLabel = "反重力",
                    Title = string.IsNullOrWhiteSpace(title) ? $"反重力会话 {convId[..Math.Min(8, convId.Length)]}" : title,
                    Status = runState == "RUN_STATE_RUNNING" ? "running" : "idle",
                    StatusLabel = runState == "RUN_STATE_RUNNING" ? "运行中" : "空闲",
                    Project = projectName,
                    UpdatedAt = NormalizeUtcIso(updatedAt)
                },
                totalMessages = 0,
                truncated = false,
                messages = Array.Empty<ChatMessageItem>()
            };
        }

        var rawLines = ReadAllLinesShared(transcriptPath);
        var fullContentStepIds = new HashSet<int>();
        var parsedSteps = new List<(int StepIdx, string Source, string Type, string Status, string CreatedAt, string Content, bool Truncated, List<string> ToolNames, string? AskQuestionsRaw, List<string> MediaUris)>();

        foreach (var raw in rawLines)
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line)) continue;
            // 快速跳过大块工具返回（GENERIC）等不直接呈现为对话气泡的行
            bool isUser = line.Contains("\"USER_INPUT\"", StringComparison.Ordinal) && line.Contains("\"USER_EXPLICIT\"", StringComparison.Ordinal);
            bool isPlanner = line.Contains("\"PLANNER_RESPONSE\"", StringComparison.Ordinal);
            if (!isUser && !isPlanner) continue;

            try
            {
                using var doc = JsonDocument.Parse(line);
                var r = doc.RootElement;
                int stepIdx = r.TryGetProperty("step_index", out var siEl) && siEl.TryGetInt32(out var si) ? si : parsedSteps.Count;
                string src = r.TryGetProperty("source", out var sEl) ? (sEl.GetString() ?? "") : "";
                string typ = r.TryGetProperty("type", out var tEl) ? (tEl.GetString() ?? "") : "";
                string st = r.TryGetProperty("status", out var stEl) ? (stEl.GetString() ?? "") : "";
                string ca = r.TryGetProperty("created_at", out var caEl) ? (caEl.GetString() ?? "") : "";
                string content = r.TryGetProperty("content", out var ctEl) ? (ctEl.GetString() ?? "") : "";

                bool trunc = false;
                if (r.TryGetProperty("truncated_fields", out var tfEl) && tfEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var f in tfEl.EnumerateArray())
                    {
                        if (f.GetString() == "content") { trunc = true; break; }
                    }
                }

                var tools = new List<string>();
                string? askRaw = null;
                if (r.TryGetProperty("tool_calls", out var tcEl) && tcEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tc in tcEl.EnumerateArray())
                    {
                        var tn = tc.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                        if (!string.IsNullOrEmpty(tn)) tools.Add(tn);
                        if (tn == "ask_question" &&
                            tc.TryGetProperty("args", out var argsEl) &&
                            argsEl.TryGetProperty("questions", out var qEl))
                        {
                            askRaw = qEl.ValueKind == JsonValueKind.String ? qEl.GetString() : qEl.GetRawText();
                        }
                    }
                }

                var mediaUris = new List<string>();
                if (r.TryGetProperty("media", out var mEl) && mEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in mEl.EnumerateArray())
                    {
                        if (m.TryGetProperty("uri", out var uEl))
                        {
                            var u = uEl.GetString();
                            if (!string.IsNullOrWhiteSpace(u)) mediaUris.Add(u);
                        }
                    }
                }

                if (trunc) fullContentStepIds.Add(stepIdx);
                parsedSteps.Add((stepIdx, src, typ, st, ca, content, trunc, tools, askRaw, mediaUris));
            }
            catch { }
        }

        // 如存在被 compact 日志截断的正文，按需从 transcript_full.jsonl 一次扫描补齐
        var fullMap = fullContentStepIds.Count > 0 && File.Exists(fullTranscriptPath)
            ? LoadFullTranscriptContents(fullTranscriptPath, fullContentStepIds)
            : new Dictionary<int, string>();

        var messages = new List<ChatMessageItem>();
        int turnIndex = 0;
        string inferredFirstPrompt = "";

        // 按「我 -> AI 整轮回复」聚合
        ChatMessageItem? pendingAi = null;
        int pendingToolCalls = 0;
        var pendingToolNames = new List<string>();
        var pendingFinalParts = new List<string>();
        var pendingProcessNotes = new List<string>();

        void FlushPendingAi()
        {
            if (pendingAi == null) return;
            if (pendingToolCalls > 0)
            {
                var distinctTools = pendingToolNames.Distinct().Take(5).ToList();
                var suffix = pendingToolNames.Distinct().Count() > 5 ? " 等" : "";
                pendingAi.ProcessSteps.Insert(0, new ChatProcessStep
                {
                    Label = $"共执行 {pendingToolCalls} 次工具调用（{string.Join("、", distinctTools)}{suffix}）",
                    Note = ""
                });
            }

            if (pendingFinalParts.Count > 0)
            {
                pendingAi.Text = MonitorHelpers.ClampConclusion(string.Join("\n\n", pendingFinalParts), MaxMessageTextChars);
            }
            else if (pendingProcessNotes.Count > 0)
            {
                pendingAi.Text = MonitorHelpers.ClampConclusion(pendingProcessNotes[^1], MaxMessageTextChars);
            }
            else if (pendingToolCalls > 0)
            {
                pendingAi.Text = "（本轮正在执行工具步骤或无文字回复）";
            }

            if (!string.IsNullOrWhiteSpace(pendingAi.Text))
            {
                foreach (var img in ExtractMarkdownImages(pendingAi.Text, convDir))
                {
                    if (!pendingAi.Images.Any(x => x.Id == img.Id))
                        pendingAi.Images.Add(img);
                }
                pendingAi.Preview = MonitorHelpers.ToPlainPreview(pendingAi.Text, 140);
                messages.Add(pendingAi);
            }

            pendingAi = null;
            pendingToolCalls = 0;
            pendingToolNames.Clear();
            pendingFinalParts.Clear();
            pendingProcessNotes.Clear();
        }

        foreach (var step in parsedSteps)
        {
            var effectiveContent = (step.Truncated && fullMap.TryGetValue(step.StepIdx, out var fullTxt))
                ? fullTxt
                : step.Content;

            if (step.Source == "USER_EXPLICIT" && step.Type == "USER_INPUT")
            {
                FlushPendingAi();
                turnIndex++;

                var rawReq = ExtractCleanAntigravityUserText(effectiveContent);
                var imgs = new List<ChatImageRef>();
                var files = new List<ChatFileRef>();
                var cleanReq = ExtractMobileUploadedAttachments(rawReq, convDir, imgs, files);
                if (string.IsNullOrEmpty(inferredFirstPrompt) && !string.IsNullOrWhiteSpace(cleanReq))
                    inferredFirstPrompt = cleanReq;

                foreach (var uri in step.MediaUris)
                {
                    var imgRef = RegisterFileMedia(uri, convDir);
                    if (imgRef != null && !imgs.Any(x => x.Id == imgRef.Id)) imgs.Add(imgRef);
                }
                foreach (Match m in UploadedImageLineRegex.Matches(effectiveContent))
                {
                    var imgRef = RegisterFileMedia(m.Groups[1].Value, convDir);
                    if (imgRef != null && !imgs.Any(x => x.Id == imgRef.Id)) imgs.Add(imgRef);
                }

                if (string.IsNullOrWhiteSpace(cleanReq) && imgs.Count == 0 && files.Count == 0) continue;

                string fallbackLabel = files.Count > 0 && imgs.Count == 0
                    ? $"[文件] {files[0].Name}"
                    : (imgs.Count > 0 ? "（发送了图片）" : "");
                messages.Add(new ChatMessageItem
                {
                    Id = $"u_{step.StepIdx}",
                    Role = "user",
                    TurnIndex = turnIndex,
                    Timestamp = step.CreatedAt,
                    Text = string.IsNullOrWhiteSpace(cleanReq) ? (imgs.Count > 0 || files.Count > 0 ? "" : fallbackLabel) : MonitorHelpers.ClampConclusion(cleanReq, MaxMessageTextChars),
                    Preview = string.IsNullOrWhiteSpace(cleanReq) ? fallbackLabel : MonitorHelpers.FirstLine(cleanReq, 120),
                    Status = "normal",
                    Images = imgs,
                    Files = files
                });
                continue;
            }

            if (step.Source == "MODEL" && step.Type == "PLANNER_RESPONSE")
            {
                if (turnIndex == 0) turnIndex = 1;
                if (pendingAi == null)
                {
                    pendingAi = new ChatMessageItem
                    {
                        Id = $"a_{turnIndex}_{step.StepIdx}",
                        Role = "assistant",
                        TurnIndex = turnIndex,
                        Timestamp = step.CreatedAt,
                        Status = "normal"
                    };
                }
                if (!string.IsNullOrEmpty(step.CreatedAt)) pendingAi.Timestamp = step.CreatedAt;

                var trimmed = (effectiveContent ?? "").Trim();
                if (step.ToolNames.Count > 0)
                {
                    pendingToolCalls += step.ToolNames.Count;
                    pendingToolNames.AddRange(step.ToolNames);

                    if (step.ToolNames.Contains("ask_question"))
                    {
                        pendingAi.Status = "waiting";
                        var askMd = FormatAskQuestionsMarkdown(step.AskQuestionsRaw);
                        var combined = string.IsNullOrWhiteSpace(trimmed)
                            ? askMd
                            : (string.IsNullOrWhiteSpace(askMd) ? trimmed : $"{trimmed}\n\n{askMd}");
                        if (!string.IsNullOrWhiteSpace(combined)) pendingFinalParts.Add(combined);
                    }
                    else if (!string.IsNullOrWhiteSpace(trimmed))
                    {
                        pendingProcessNotes.Add(trimmed);
                        pendingAi.ProcessSteps.Add(new ChatProcessStep
                        {
                            Label = $"过程进展 · {FormatShortTime(step.CreatedAt)}",
                            Note = MonitorHelpers.ClampConclusion(trimmed, 2000)
                        });
                    }
                }
                else if (!string.IsNullOrWhiteSpace(trimmed))
                {
                    pendingFinalParts.Add(trimmed);
                }

                if (step.Status.Contains("ERROR", StringComparison.OrdinalIgnoreCase) ||
                    step.Status.Contains("FAIL", StringComparison.OrdinalIgnoreCase))
                {
                    pendingAi.Status = "error";
                }
                else if (step.Status.Contains("CANCEL", StringComparison.OrdinalIgnoreCase))
                {
                    pendingAi.Status = "cancelled";
                }
            }
        }
        FlushPendingAi();

        var activeMatch = _getActiveSessions().FirstOrDefault(x =>
            x.Source == "antigravity" && string.Equals(x.Id, convId, StringComparison.OrdinalIgnoreCase));

        string finalStatus = activeMatch?.Status ?? (runState == "RUN_STATE_RUNNING" ? "running" : "idle");
        string finalStatusLabel = activeMatch?.StatusLabel ?? (finalStatus == "running" ? "运行中" : "已完成");
        if (string.IsNullOrWhiteSpace(title))
        {
            title = !string.IsNullOrWhiteSpace(inferredFirstPrompt)
                ? MonitorHelpers.FirstLine(inferredFirstPrompt, 48)
                : $"反重力会话 {convId[..Math.Min(8, convId.Length)]}";
        }
        if (string.IsNullOrEmpty(updatedAt) && messages.Count > 0) updatedAt = messages[^1].Timestamp;

        int totalCount = messages.Count;
        bool isTruncated = totalCount > limit;
        var sliced = isTruncated ? messages.Skip(totalCount - limit).ToList() : messages;

        return new
        {
            ok = true,
            session = new SessionListItem
            {
                Id = convId,
                Source = "antigravity",
                SourceLabel = "反重力",
                Title = title,
                Status = finalStatus,
                StatusLabel = finalStatusLabel,
                Project = projectName,
                UpdatedAt = NormalizeUtcIso(updatedAt)
            },
            totalMessages = totalCount,
            truncated = isTruncated,
            messages = sliced
        };
    }

    private object ParseCodexSessionMessages(string sessionId, int limit)
    {
        var codexHome = _getCodexHomeDir();
        var sessionsDir = Path.Combine(codexHome, "sessions");
        var indexPath = Path.Combine(codexHome, "session_index.jsonl");

        string title = "";
        string updatedAt = "";
        if (File.Exists(indexPath))
        {
            try
            {
                foreach (var raw in ReadAllLinesShared(indexPath))
                {
                    if (!raw.Contains(sessionId, StringComparison.OrdinalIgnoreCase)) continue;
                    using var doc = JsonDocument.Parse(raw);
                    var r = doc.RootElement;
                    if (r.TryGetProperty("id", out var idEl) &&
                        string.Equals(idEl.GetString(), sessionId, StringComparison.OrdinalIgnoreCase))
                    {
                        if (r.TryGetProperty("thread_name", out var nEl)) title = nEl.GetString()?.Trim() ?? title;
                        if (r.TryGetProperty("updated_at", out var uEl)) updatedAt = uEl.GetString() ?? updatedAt;
                    }
                }
            }
            catch { }
        }

        string? rolloutPath = null;
        if (_codexRolloutPathCache.TryGetValue(sessionId, out var cachedPath) && File.Exists(cachedPath))
        {
            rolloutPath = cachedPath;
        }
        else
        {
            rolloutPath = FindCodexRolloutFile(sessionsDir, sessionId);
            if (!string.IsNullOrEmpty(rolloutPath)) _codexRolloutPathCache[sessionId] = rolloutPath;
        }

        var activeMatch = _getActiveSessions().FirstOrDefault(x =>
            x.Source == "codex" && string.Equals(x.Id, sessionId, StringComparison.OrdinalIgnoreCase));

        if (string.IsNullOrEmpty(rolloutPath) || !File.Exists(rolloutPath))
        {
            return new
            {
                ok = true,
                session = new SessionListItem
                {
                    Id = sessionId,
                    Source = "codex",
                    SourceLabel = "Codex",
                    Title = string.IsNullOrWhiteSpace(title) ? $"Codex 会话 {sessionId[..Math.Min(8, sessionId.Length)]}" : title,
                    Status = activeMatch?.Status ?? "idle",
                    StatusLabel = activeMatch?.StatusLabel ?? "空闲",
                    Project = activeMatch?.Project ?? "",
                    UpdatedAt = updatedAt
                },
                totalMessages = 0,
                truncated = false,
                messages = Array.Empty<ChatMessageItem>()
            };
        }

        string cwd = "";
        var messages = new List<ChatMessageItem>();
        int turnIndex = 0;

        ChatMessageItem? pendingAi = null;
        int pendingToolCalls = 0;
        string pendingFinalAnswer = "";
        string pendingLastAssistant = "";
        var pendingCommentary = new List<string>();

        void FlushPendingCodexAi()
        {
            if (pendingAi == null) return;
            if (pendingToolCalls > 0)
            {
                pendingAi.ProcessSteps.Insert(0, new ChatProcessStep
                {
                    Label = $"共执行 {pendingToolCalls} 次工具调用",
                    Note = ""
                });
            }

            string mainText = !string.IsNullOrWhiteSpace(pendingFinalAnswer)
                ? pendingFinalAnswer
                : (!string.IsNullOrWhiteSpace(pendingLastAssistant)
                    ? pendingLastAssistant
                    : (pendingCommentary.Count > 0 ? pendingCommentary[^1] : ""));

            if (!string.IsNullOrWhiteSpace(mainText))
            {
                pendingAi.Text = MonitorHelpers.ClampConclusion(mainText, MaxMessageTextChars);
                foreach (var img in ExtractMarkdownImages(pendingAi.Text, cwd))
                {
                    if (!pendingAi.Images.Any(x => x.Id == img.Id))
                        pendingAi.Images.Add(img);
                }
                pendingAi.Preview = MonitorHelpers.ToPlainPreview(pendingAi.Text, 140);
                messages.Add(pendingAi);
            }

            pendingAi = null;
            pendingToolCalls = 0;
            pendingFinalAnswer = "";
            pendingLastAssistant = "";
            pendingCommentary.Clear();
        }

        void EnsurePendingAi(string ts, int lineIdx)
        {
            if (turnIndex == 0) turnIndex = 1;
            if (pendingAi == null)
            {
                pendingAi = new ChatMessageItem
                {
                    Id = $"a_{turnIndex}_{lineIdx}",
                    Role = "assistant",
                    TurnIndex = turnIndex,
                    Timestamp = ts,
                    Status = "normal"
                };
            }
            if (!string.IsNullOrEmpty(ts)) pendingAi.Timestamp = ts;
        }

        try
        {
            using var fs = new FileStream(rolloutPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            string? rawLine;
            int lineIdx = 0;
            while ((rawLine = sr.ReadLine()) != null)
            {
                int curLine = lineIdx++;
                var line = rawLine.Trim();
                if (string.IsNullOrEmpty(line)) continue;

                // 跳过高频无展示价值的大行（世界状态/token计数/工具大输出）
                if (line.Contains("\"custom_tool_call_output\"", StringComparison.Ordinal) ||
                    line.Contains("\"function_call_output\"", StringComparison.Ordinal) ||
                    line.Contains("\"token_count\"", StringComparison.Ordinal) ||
                    line.Contains("\"token_usage_record\"", StringComparison.Ordinal) ||
                    line.Contains("\"world_state\"", StringComparison.Ordinal) ||
                    line.Contains("\"reasoning\"", StringComparison.Ordinal))
                {
                    continue;
                }

                if (line.Contains("\"custom_tool_call\"", StringComparison.Ordinal) ||
                    line.Contains("\"function_call\"", StringComparison.Ordinal))
                {
                    if (pendingAi != null) pendingToolCalls++;
                    continue;
                }

                bool maybeRelevant =
                    line.Contains("\"session_meta\"", StringComparison.Ordinal) ||
                    line.Contains("\"response_item\"", StringComparison.Ordinal) ||
                    line.Contains("\"task_complete\"", StringComparison.Ordinal) ||
                    line.Contains("\"turn_aborted\"", StringComparison.Ordinal) ||
                    line.Contains("\"task_failed\"", StringComparison.Ordinal) ||
                    line.Contains("\"user_message\"", StringComparison.Ordinal);
                if (!maybeRelevant) continue;

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var entry = doc.RootElement;
                    string ts = entry.TryGetProperty("timestamp", out var tsEl) ? (tsEl.GetString() ?? "") : "";
                    string entryType = entry.TryGetProperty("type", out var etEl) ? (etEl.GetString() ?? "") : "";
                    if (!entry.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object) continue;
                    string pType = payload.TryGetProperty("type", out var ptEl) ? (ptEl.GetString() ?? "") : "";

                    if (entryType == "session_meta")
                    {
                        if (payload.TryGetProperty("cwd", out var cwdEl) && cwdEl.GetString() is string c && !string.IsNullOrEmpty(c))
                        {
                            cwd = c;
                            var proj = Path.GetFileName(c.TrimEnd('\\', '/'));
                            if (!string.IsNullOrEmpty(proj)) _codexProjectCache[sessionId] = proj;
                        }
                        continue;
                    }

                    if (entryType == "response_item" && pType == "message")
                    {
                        string role = payload.TryGetProperty("role", out var rEl) ? (rEl.GetString() ?? "") : "";
                        if (role == "user")
                        {
                            var (rawUserText, userImages) = ExtractCodexUserContent(payload, rolloutPath, curLine);
                            var userFiles = new List<ChatFileRef>();
                            var userText = ExtractMobileUploadedAttachments(rawUserText, cwd, userImages, userFiles);
                            if (string.IsNullOrWhiteSpace(userText) && userImages.Count == 0 && userFiles.Count == 0) continue;

                            FlushPendingCodexAi();
                            turnIndex++;
                            string fallbackLabel = userFiles.Count > 0 && userImages.Count == 0
                                ? $"[文件] {userFiles[0].Name}"
                                : "（发送了图片）";
                            messages.Add(new ChatMessageItem
                            {
                                Id = $"u_{curLine}",
                                Role = "user",
                                TurnIndex = turnIndex,
                                Timestamp = ts,
                                Text = string.IsNullOrWhiteSpace(userText) ? (userImages.Count > 0 || userFiles.Count > 0 ? "" : fallbackLabel) : MonitorHelpers.ClampConclusion(userText, MaxMessageTextChars),
                                Preview = string.IsNullOrWhiteSpace(userText) ? fallbackLabel : MonitorHelpers.FirstLine(userText, 120),
                                Status = "normal",
                                Images = userImages,
                                Files = userFiles
                            });
                            continue;
                        }

                        if (role == "assistant")
                        {
                            string phase = payload.TryGetProperty("phase", out var phEl) ? (phEl.GetString() ?? "") : "";
                            string aText = ExtractCodexAssistantText(payload);
                            if (string.IsNullOrWhiteSpace(aText)) continue;

                            EnsurePendingAi(ts, curLine);
                            if (phase == "commentary")
                            {
                                pendingCommentary.Add(aText);
                                pendingAi!.ProcessSteps.Add(new ChatProcessStep
                                {
                                    Label = $"过程说明 · {FormatShortTime(ts)}",
                                    Note = MonitorHelpers.ClampConclusion(aText, 2000)
                                });
                            }
                            else if (phase == "final_answer")
                            {
                                pendingFinalAnswer = aText;
                                pendingLastAssistant = aText;
                            }
                            else
                            {
                                pendingLastAssistant = aText;
                            }
                            continue;
                        }
                    }

                    if (entryType == "event_msg")
                    {
                        if (pType == "task_complete")
                        {
                            string lastMsg = payload.TryGetProperty("last_agent_message", out var mEl) ? (mEl.GetString()?.Trim() ?? "") : "";
                            if (!string.IsNullOrWhiteSpace(lastMsg))
                            {
                                EnsurePendingAi(ts, curLine);
                                pendingFinalAnswer = lastMsg;
                            }
                            FlushPendingCodexAi();
                        }
                        else if (pType is "turn_aborted" or "task_failed" or "task_aborted" or "turn_cancelled")
                        {
                            EnsurePendingAi(ts, curLine);
                            pendingAi!.Status = pType == "task_failed" ? "error" : "cancelled";
                            if (string.IsNullOrWhiteSpace(pendingFinalAnswer) && string.IsNullOrWhiteSpace(pendingLastAssistant))
                            {
                                pendingLastAssistant = pType == "task_failed" ? "（本轮执行异常）" : "（本轮已中止）";
                            }
                            FlushPendingCodexAi();
                        }
                    }
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            _log($"解析 Codex 对话历史异常：{ex.Message}");
        }

        FlushPendingCodexAi();

        string project = !string.IsNullOrWhiteSpace(cwd)
            ? Path.GetFileName(cwd.TrimEnd('\\', '/'))
            : (activeMatch?.Project ?? "");
        if (string.IsNullOrWhiteSpace(title))
        {
            title = !string.IsNullOrWhiteSpace(activeMatch?.SessionName)
                ? activeMatch.SessionName
                : $"Codex 会话 {sessionId[..Math.Min(8, sessionId.Length)]}";
        }
        if (string.IsNullOrEmpty(updatedAt) && messages.Count > 0) updatedAt = messages[^1].Timestamp;

        int totalCount = messages.Count;
        bool isTruncated = totalCount > limit;
        var sliced = isTruncated ? messages.Skip(totalCount - limit).ToList() : messages;

        return new
        {
            ok = true,
            session = new SessionListItem
            {
                Id = sessionId,
                Source = "codex",
                SourceLabel = "Codex",
                Title = title,
                Status = activeMatch?.Status ?? "idle",
                StatusLabel = activeMatch?.StatusLabel ?? "已完成",
                Project = project,
                UpdatedAt = updatedAt
            },
            totalMessages = totalCount,
            truncated = isTruncated,
            messages = sliced
        };
    }

    /* ========================================================================
     * 3. 安全按需读取与压缩图片（防越权、最大边 1280px、JPEG 质量 78）
     * ======================================================================== */

    public (bool Ok, byte[]? Bytes, string ContentType, string Error) GetCompressedMedia(string mediaId)
    {
        if (string.IsNullOrWhiteSpace(mediaId) || !_mediaRegistry.TryGetValue(mediaId.Trim(), out var desc))
        {
            return (false, null, "application/json", "图片凭证无效或已过期，请刷新会话重试");
        }

        byte[]? rawBytes = null;
        try
        {
            if (desc.Kind == "file")
            {
                if (!File.Exists(desc.FilePath))
                    return (false, null, "application/json", "电脑端原始图片文件已不存在");
                rawBytes = File.ReadAllBytes(desc.FilePath);
            }
            else if (desc.Kind == "codex_inline")
            {
                rawBytes = ReadCodexInlineImageBytes(desc.FilePath, desc.LineIndex, desc.ImageIndex);
                if (rawBytes == null || rawBytes.Length == 0)
                    return (false, null, "application/json", "未能提取 Codex 内嵌图片");
            }
        }
        catch (Exception ex)
        {
            return (false, null, "application/json", $"读取图片失败：{ex.Message}");
        }

        if (rawBytes == null || rawBytes.Length == 0)
            return (false, null, "application/json", "图片数据为空");

        try
        {
            var (outBytes, outMime) = CompressImageForMobile(rawBytes, desc.Mime);
            return (true, outBytes, outMime, "");
        }
        catch
        {
            // 若是特殊格式（如 webp/gif）GDI+ 无法解码，在体积可控（<= 1.4MB）时原样返回
            if (rawBytes.Length <= 1400 * 1024)
            {
                return (true, rawBytes, desc.Mime, "");
            }
            return (false, null, "application/json", "图片格式不受支持且体积过大");
        }
    }

    private static (byte[] Bytes, string ContentType) CompressImageForMobile(byte[] rawBytes, string originalMime)
    {
        using var msIn = new MemoryStream(rawBytes);
        using var img = Image.FromStream(msIn, useEmbeddedColorManagement: false, validateImageData: false);

        int w = img.Width;
        int h = img.Height;
        if (w <= 0 || h <= 0) return (rawBytes, originalMime);

        // 已经很小（< 110 KB 且分辨率 <= 1280）则直接返回原图，免无谓重编码
        if (rawBytes.Length <= 110 * 1024 && Math.Max(w, h) <= MaxImageEdgePx &&
            (originalMime == "image/jpeg" || originalMime == "image/png"))
        {
            return (rawBytes, originalMime);
        }

        int targetW = w;
        int targetH = h;
        int maxEdge = Math.Max(w, h);
        if (maxEdge > MaxImageEdgePx)
        {
            double scale = (double)MaxImageEdgePx / maxEdge;
            targetW = Math.Max(1, (int)Math.Round(w * scale));
            targetH = Math.Max(1, (int)Math.Round(h * scale));
        }

        using var bmp = new Bitmap(targetW, targetH, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.White);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(img, 0, 0, targetW, targetH);
        }

        using var msOut = new MemoryStream();
        var jpegCodec = ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
        if (jpegCodec != null)
        {
            using var encParams = new EncoderParameters(1);
            encParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, JpegQuality);
            bmp.Save(msOut, jpegCodec, encParams);
        }
        else
        {
            bmp.Save(msOut, ImageFormat.Jpeg);
        }
        return (msOut.ToArray(), "image/jpeg");
    }

    private static byte[]? ReadCodexInlineImageBytes(string rolloutPath, int targetLineIdx, int targetImageIdx)
    {
        if (!File.Exists(rolloutPath)) return null;
        using var fs = new FileStream(rolloutPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs, Encoding.UTF8);
        string? line = null;
        for (int i = 0; i <= targetLineIdx; i++)
        {
            line = sr.ReadLine();
            if (line == null) return null;
        }
        if (string.IsNullOrWhiteSpace(line)) return null;

        using var doc = JsonDocument.Parse(line);
        if (!doc.RootElement.TryGetProperty("payload", out var payload)) return null;
        if (!payload.TryGetProperty("content", out var arr) || arr.ValueKind != JsonValueKind.Array) return null;

        int imgSeen = 0;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var t = item.TryGetProperty("type", out var tEl) ? tEl.GetString() : "";
            if (t != "input_image") continue;
            if (imgSeen++ != targetImageIdx) continue;

            var url = item.TryGetProperty("image_url", out var uEl) ? (uEl.GetString() ?? "") : "";
            int comma = url.IndexOf(',');
            if (comma < 0) return null;
            var b64 = url[(comma + 1)..].Trim();
            return Convert.FromBase64String(b64);
        }
        return null;
    }

    /* ========================================================================
     * 解析辅助函数
     * ======================================================================== */

    private ChatImageRef? RegisterFileMedia(string rawPath, string baseDir)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return null;
        var p = rawPath.Trim();
        if (p.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
            p = Uri.UnescapeDataString(p[8..]);
        p = p.Replace('/', Path.DirectorySeparatorChar);
        if (!Path.IsPathRooted(p) && !string.IsNullOrEmpty(baseDir))
            p = Path.Combine(baseDir, p);

        string fullPath;
        try { fullPath = Path.GetFullPath(p); }
        catch { return null; }

        if (!File.Exists(fullPath)) return null;
        string ext = Path.GetExtension(fullPath).ToLowerInvariant();
        string mime = ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            _ => ""
        };
        if (string.IsNullOrEmpty(mime)) return null;

        string key = "m_" + ShortHash("file|" + fullPath.ToLowerInvariant());
        RegisterMediaDescriptor(key, new MediaDescriptor("file", fullPath, -1, -1, Path.GetFileName(fullPath), mime));
        return new ChatImageRef { Id = key, Name = Path.GetFileName(fullPath), Mime = mime };
    }

    private ChatImageRef RegisterCodexInlineMedia(string rolloutPath, int lineIdx, int imgIdx, string mime)
    {
        string key = "m_" + ShortHash($"codex|{rolloutPath.ToLowerInvariant()}|{lineIdx}|{imgIdx}");
        string ext = mime == "image/jpeg" ? "jpg" : (mime == "image/webp" ? "webp" : "png");
        string name = $"图片 #{imgIdx + 1}.{ext}";
        RegisterMediaDescriptor(key, new MediaDescriptor("codex_inline", rolloutPath, lineIdx, imgIdx, name, mime));
        return new ChatImageRef { Id = key, Name = name, Mime = mime };
    }

    private void RegisterMediaDescriptor(string key, MediaDescriptor desc)
    {
        if (_mediaRegistry.TryAdd(key, desc))
        {
            _mediaOrder.Enqueue(key);
            while (_mediaRegistry.Count > MaxMediaRegistryEntries && _mediaOrder.TryDequeue(out var oldest))
            {
                _mediaRegistry.TryRemove(oldest, out _);
            }
        }
    }

    private List<ChatImageRef> ExtractMarkdownImages(string text, string baseDir)
    {
        var list = new List<ChatImageRef>();
        if (string.IsNullOrWhiteSpace(text)) return list;
        foreach (Match m in MarkdownImageOrFileLinkRegex.Matches(text))
        {
            var raw = m.Groups[1].Value;
            var imgRef = RegisterFileMedia(raw, baseDir);
            if (imgRef != null && !list.Any(x => x.Id == imgRef.Id))
            {
                list.Add(imgRef);
            }
        }
        return list;
    }

    private (string Text, List<ChatImageRef> Images) ExtractCodexUserContent(JsonElement payload, string rolloutPath, int lineIdx)
    {
        var imgs = new List<ChatImageRef>();
        var textParts = new List<string>();
        if (!payload.TryGetProperty("content", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return ("", imgs);

        int imgIdx = 0;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var t = item.TryGetProperty("type", out var tEl) ? (tEl.GetString() ?? "") : "";
            if (t == "input_image")
            {
                var url = item.TryGetProperty("image_url", out var uEl) ? (uEl.GetString() ?? "") : "";
                if (url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                {
                    string mime = "image/png";
                    int semi = url.IndexOf(';');
                    if (semi > 5) mime = url[5..semi].ToLowerInvariant();
                    imgs.Add(RegisterCodexInlineMedia(rolloutPath, lineIdx, imgIdx, mime));
                }
                imgIdx++;
                continue;
            }

            if (t == "input_text" && item.TryGetProperty("text", out var txtEl) && txtEl.ValueKind == JsonValueKind.String)
            {
                var raw = (txtEl.GetString() ?? "").Trim();
                if (string.IsNullOrEmpty(raw)) continue;

                // 过滤系统注入模板和图片标签包装行
                if (raw.StartsWith("# AGENTS.md instructions", StringComparison.OrdinalIgnoreCase) ||
                    raw.StartsWith("<environment_context>", StringComparison.OrdinalIgnoreCase) ||
                    raw.StartsWith("<permissions", StringComparison.OrdinalIgnoreCase) ||
                    raw.StartsWith("<collaboration_mode>", StringComparison.OrdinalIgnoreCase) ||
                    raw.StartsWith("<turn_aborted>", StringComparison.OrdinalIgnoreCase) ||
                    raw.StartsWith("<image ", StringComparison.OrdinalIgnoreCase) ||
                    raw == "</image>")
                {
                    continue;
                }

                // 若包含 Codex Desktop 附件头，仅提取 ## My request: 后的真实用户输入
                var m = CodexMyRequestRegex.Match(raw);
                if (m.Success)
                {
                    raw = m.Groups[1].Value.Trim();
                }

                if (!string.IsNullOrWhiteSpace(raw))
                {
                    textParts.Add(raw);
                }
            }
        }

        return (string.Join("\n", textParts).Trim(), imgs);
    }

    private static string ExtractCodexAssistantText(JsonElement payload)
    {
        if (!payload.TryGetProperty("content", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return "";
        var parts = new List<string>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object &&
                item.TryGetProperty("text", out var tEl) &&
                tEl.ValueKind == JsonValueKind.String)
            {
                var s = tEl.GetString();
                if (!string.IsNullOrWhiteSpace(s)) parts.Add(s);
            }
        }
        return string.Join("\n", parts).Trim();
    }

    private string ExtractMobileUploadedAttachments(
        string rawText,
        string baseDir,
        List<ChatImageRef> targetImages,
        List<ChatFileRef> targetFiles)
    {
        if (string.IsNullOrWhiteSpace(rawText) || !rawText.Contains("[来自手机上传的附件]", StringComparison.Ordinal))
            return rawText;

        var blockMatch = MobileAttachmentBlockRegex.Match(rawText);
        if (!blockMatch.Success) return rawText;

        var blockBody = blockMatch.Groups[1].Value;
        foreach (Match lineMatch in MobileAttachmentLineRegex.Matches(blockBody))
        {
            var kind = lineMatch.Groups[1].Value.Trim();
            var name = lineMatch.Groups[2].Value.Trim();
            var sizeText = lineMatch.Groups[3].Value.Trim();
            var path = lineMatch.Groups[4].Value.Trim();

            if (kind == "图片")
            {
                var imgRef = RegisterFileMedia(path, baseDir);
                if (imgRef != null)
                {
                    if (!targetImages.Any(x => x.Id == imgRef.Id))
                    {
                        targetImages.Add(new ChatImageRef
                        {
                            Id = imgRef.Id,
                            Name = string.IsNullOrWhiteSpace(name) ? imgRef.Name : name,
                            Mime = imgRef.Mime
                        });
                    }
                    continue;
                }
            }

            long sizeBytes = 0;
            try
            {
                if (File.Exists(path)) sizeBytes = new FileInfo(path).Length;
            }
            catch { }

            targetFiles.Add(new ChatFileRef
            {
                Name = name,
                Size = sizeBytes,
                SizeText = sizeText,
                Mime = ""
            });
        }

        var cleaned = rawText[..blockMatch.Index].Trim();
        if (cleaned is "请查看我通过手机上传的附件并处理。" or "请查看以下来自手机上传的附件文件并处理。")
        {
            cleaned = "";
        }
        return cleaned;
    }

    private static (string CleanText, string AttachmentPreview) StripMobileAttachmentBlockForPreview(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText) || !rawText.Contains("[来自手机上传的附件]", StringComparison.Ordinal))
            return (rawText, "");

        var blockMatch = MobileAttachmentBlockRegex.Match(rawText);
        if (!blockMatch.Success) return (rawText, "");

        string firstPreview = "";
        int count = 0;
        foreach (Match m in MobileAttachmentLineRegex.Matches(blockMatch.Groups[1].Value))
        {
            count++;
            if (string.IsNullOrEmpty(firstPreview))
            {
                firstPreview = $"[{m.Groups[1].Value.Trim()}] {m.Groups[2].Value.Trim()}";
            }
        }
        if (count > 1 && !string.IsNullOrEmpty(firstPreview))
        {
            firstPreview += $" 等 {count} 个附件";
        }

        var cleaned = rawText[..blockMatch.Index].Trim();
        if (cleaned is "请查看我通过手机上传的附件并处理。" or "请查看以下来自手机上传的附件文件并处理。")
        {
            cleaned = "";
        }
        return (cleaned, firstPreview);
    }

    private static string ExtractCleanAntigravityUserText(string raw, bool preferLastRequest = false)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var matches = UserRequestTagRegex.Matches(raw);
        if (matches.Count > 0)
        {
            if (preferLastRequest)
            {
                for (int i = matches.Count - 1; i >= 0; i--)
                {
                    var v = matches[i].Groups[1].Value.Trim();
                    if (!string.IsNullOrWhiteSpace(v)) return v;
                }
            }
            return matches[0].Groups[1].Value.Trim();
        }
        var cleaned = AdditionalMetadataRegex.Replace(raw, "");
        cleaned = ContextSummaryRegex.Replace(cleaned, "");
        return cleaned.Trim();
    }

    private static (bool IsUserConversation, string FirstPrompt) ReadAntigravityQuickMeta(string transcriptPath)
    {
        try
        {
            using var fs = new FileStream(transcriptPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            for (int i = 0; i < 6; i++)
            {
                var line = sr.ReadLine();
                if (line == null) break;
                if (!line.Contains("\"USER_EXPLICIT\"", StringComparison.Ordinal)) continue;
                using var doc = JsonDocument.Parse(line);
                var r = doc.RootElement;
                if (r.TryGetProperty("source", out var sEl) && sEl.GetString() == "USER_EXPLICIT" &&
                    r.TryGetProperty("type", out var tEl) && tEl.GetString() == "USER_INPUT")
                {
                    var content = r.TryGetProperty("content", out var cEl) ? (cEl.GetString() ?? "") : "";
                    return (true, ExtractCleanAntigravityUserText(content));
                }
            }
        }
        catch { }
        return (false, "");
    }

    private static List<string> ReadAllLinesShared(string path)
    {
        var list = new List<string>();
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            string? line;
            while ((line = sr.ReadLine()) != null) list.Add(line);
        }
        catch { }
        return list;
    }

    private static Dictionary<int, string> LoadFullTranscriptContents(string fullPath, HashSet<int> neededSteps)
    {
        var map = new Dictionary<int, string>();
        try
        {
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            string? line;
            while ((line = sr.ReadLine()) != null && map.Count < neededSteps.Count)
            {
                if (!line.Contains("\"step_index\":", StringComparison.Ordinal)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var r = doc.RootElement;
                    if (r.TryGetProperty("step_index", out var siEl) &&
                        siEl.TryGetInt32(out var si) &&
                        neededSteps.Contains(si) &&
                        r.TryGetProperty("content", out var cEl) &&
                        cEl.GetString() is string full)
                    {
                        map[si] = full;
                    }
                }
                catch { }
            }
        }
        catch { }
        return map;
    }

    private static string? FindCodexRolloutFile(string sessionsDir, string sessionId)
    {
        if (!Directory.Exists(sessionsDir)) return null;
        string? ScanDesc(string dir)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*.jsonl").OrderByDescending(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    if (Path.GetFileName(file).Contains(sessionId, StringComparison.OrdinalIgnoreCase)) return file;
                }
                foreach (var sub in Directory.EnumerateDirectories(dir).OrderByDescending(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    var hit = ScanDesc(sub);
                    if (hit != null) return hit;
                }
            }
            catch { }
            return null;
        }
        return ScanDesc(sessionsDir);
    }

    private static string FormatAskQuestionsMarkdown(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return "";
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return "";
            var sb = new StringBuilder();
            int idx = 1;
            foreach (var q in doc.RootElement.EnumerateArray())
            {
                var qText = q.TryGetProperty("question", out var qEl) ? (qEl.GetString() ?? "") : "";
                if (string.IsNullOrWhiteSpace(qText)) continue;
                sb.AppendLine($"**问题 {idx++}：{qText}**");
                if (q.TryGetProperty("options", out var opts) && opts.ValueKind == JsonValueKind.Array)
                {
                    int oi = 1;
                    foreach (var opt in opts.EnumerateArray())
                    {
                        var oText = opt.GetString();
                        if (!string.IsNullOrWhiteSpace(oText)) sb.AppendLine($"- 选项 {oi++}：{oText}");
                    }
                }
                sb.AppendLine();
            }
            return sb.ToString().Trim();
        }
        catch
        {
            return "";
        }
    }

    private static string FormatShortTime(string iso)
    {
        if (DateTimeOffset.TryParse(iso, out var dto))
            return dto.ToLocalTime().ToString("HH:mm");
        return "";
    }

    private static string ShortHash(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes[..8]).ToLowerInvariant();
    }

    public void Dispose()
    {
        _loopbackHttp.Dispose();
    }
}
