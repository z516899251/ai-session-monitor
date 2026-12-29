using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AISessionMonitor;

public sealed class CloudRelayConfig
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("url")]
    public string Url { get; set; } = "";

    [JsonPropertyName("token")]
    public string Token { get; set; } = "";
}

public sealed class AppConfig
{
    /// <summary>二选一推送模式：lan（局域网直连） | cloud（云推送）</summary>
    [JsonPropertyName("pushMode")]
    public string PushMode { get; set; } = "";

    [JsonPropertyName("port")]
    public int Port { get; set; } = 18765;

    [JsonPropertyName("udpPort")]
    public int UdpPort { get; set; } = 18766;

    [JsonPropertyName("pin")]
    public string Pin { get; set; } = "";

    /// <summary>本机持久化唯一标识（用于云中继防多机识别码冲突校验，本机重启不误报冲突）</summary>
    [JsonPropertyName("pcId")]
    public string PcId { get; set; } = "";

    /// <summary>留空表示自动检测 %USERPROFILE%\.gemini\antigravity\brain</summary>
    [JsonPropertyName("antigravityBrainDir")]
    public string AntigravityBrainDir { get; set; } = "";

    /// <summary>留空表示自动检测 %CODEX_HOME% 或 %USERPROFILE%\.codex</summary>
    [JsonPropertyName("codexHomeDir")]
    public string CodexHomeDir { get; set; } = "";

    [JsonPropertyName("autoStartWithWindows")]
    public bool AutoStartWithWindows { get; set; } = false;

    [JsonPropertyName("notifyAskQuestion")]
    public bool NotifyAskQuestion { get; set; } = true;

    [JsonPropertyName("minimizeOnStart")]
    public bool MinimizeOnStart { get; set; } = true;

    /// <summary>安全总开关：是否允许手机 App 远程回复本机反重力 / Codex 会话</summary>
    [JsonPropertyName("allowRemoteReply")]
    public bool AllowRemoteReply { get; set; } = false;

    [JsonPropertyName("cloudRelay")]
    public CloudRelayConfig CloudRelay { get; set; } = new();
}

public sealed class RemoteReplyCapability
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("antigravityReady")]
    public bool AntigravityReady { get; set; }

    [JsonPropertyName("codexReady")]
    public bool CodexReady { get; set; }

    [JsonPropertyName("channelReady")]
    public bool ChannelReady { get; set; } = true;

    [JsonPropertyName("attachmentsSupported")]
    public bool AttachmentsSupported { get; set; } = true;

    [JsonPropertyName("controlSupported")]
    public bool ControlSupported { get; set; } = true;
}

public sealed class ReplyAttachmentItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("uploadId")]
    public string UploadId { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("mime")]
    public string Mime { get; set; } = "";

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("isImage")]
    public bool IsImage { get; set; }
}

public sealed class ReplyCommandRequest
{
    [JsonPropertyName("replyId")]
    public string ReplyId { get; set; } = "";

    [JsonPropertyName("source")]
    public string Source { get; set; } = "";

    [JsonPropertyName("sessionId")]
    public string SessionId { get; set; } = "";

    [JsonPropertyName("sessionName")]
    public string SessionName { get; set; } = "";

    [JsonPropertyName("message")]
    public string Message { get; set; } = "";

    [JsonPropertyName("attachments")]
    public List<ReplyAttachmentItem>? Attachments { get; set; }

    [JsonPropertyName("steer")]
    public bool Steer { get; set; }
}

public sealed class SessionControlRequest
{
    [JsonPropertyName("controlId")]
    public string ControlId { get; set; } = "";

    [JsonPropertyName("source")]
    public string Source { get; set; } = "";

    [JsonPropertyName("sessionId")]
    public string SessionId { get; set; } = "";

    [JsonPropertyName("sessionName")]
    public string SessionName { get; set; } = "";

    /// <summary>stop</summary>
    [JsonPropertyName("action")]
    public string Action { get; set; } = "";
}

public sealed class SessionControlResult
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("statusCode")]
    public int StatusCode { get; set; } = 200;

    [JsonPropertyName("source")]
    public string Source { get; set; } = "";

    [JsonPropertyName("sessionId")]
    public string SessionId { get; set; } = "";

    [JsonPropertyName("action")]
    public string Action { get; set; } = "";

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "";

    [JsonPropertyName("status")]
    public string Status { get; set; } = "";

    [JsonPropertyName("message")]
    public string Message { get; set; } = "";

    [JsonPropertyName("error")]
    public string Error { get; set; } = "";
}

public sealed class ReplyExecutionResult
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("statusCode")]
    public int StatusCode { get; set; } = 200;

    [JsonPropertyName("source")]
    public string Source { get; set; } = "";

    [JsonPropertyName("sessionId")]
    public string SessionId { get; set; } = "";

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "";

    [JsonPropertyName("message")]
    public string Message { get; set; } = "";

    [JsonPropertyName("error")]
    public string Error { get; set; } = "";
}

public sealed class SessionListItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("source")]
    public string Source { get; set; } = "";

    [JsonPropertyName("sourceLabel")]
    public string SourceLabel { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    /// <summary>running | waiting | cancelling | idle</summary>
    [JsonPropertyName("status")]
    public string Status { get; set; } = "idle";

    [JsonPropertyName("statusLabel")]
    public string StatusLabel { get; set; } = "空闲";

    [JsonPropertyName("project")]
    public string Project { get; set; } = "";

    [JsonPropertyName("updatedAt")]
    public string UpdatedAt { get; set; } = "";

    /// <summary>最新一条消息的发送者角色：user | assistant | ""</summary>
    [JsonPropertyName("lastMessageRole")]
    public string LastMessageRole { get; set; } = "";

    /// <summary>最新一条消息正文摘要（用于会话列表第二行展示）</summary>
    [JsonPropertyName("lastMessageText")]
    public string LastMessageText { get; set; } = "";

    [JsonPropertyName("preview")]
    public string Preview { get; set; } = "";
}

public sealed class ChatImageRef
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("mime")]
    public string Mime { get; set; } = "image/jpeg";
}

public sealed class ChatFileRef
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("sizeText")]
    public string SizeText { get; set; } = "";

    [JsonPropertyName("mime")]
    public string Mime { get; set; } = "";
}

public sealed class ChatProcessStep
{
    [JsonPropertyName("label")]
    public string Label { get; set; } = "";

    [JsonPropertyName("note")]
    public string Note { get; set; } = "";
}

public sealed class ChatMessageItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    /// <summary>user | assistant</summary>
    [JsonPropertyName("role")]
    public string Role { get; set; } = "assistant";

    [JsonPropertyName("turnIndex")]
    public int TurnIndex { get; set; }

    [JsonPropertyName("timestamp")]
    public string Timestamp { get; set; } = "";

    [JsonPropertyName("text")]
    public string Text { get; set; } = "";

    [JsonPropertyName("preview")]
    public string Preview { get; set; } = "";

    /// <summary>normal | running | waiting | error | cancelled</summary>
    [JsonPropertyName("status")]
    public string Status { get; set; } = "normal";

    [JsonPropertyName("images")]
    public List<ChatImageRef> Images { get; set; } = new();

    [JsonPropertyName("files")]
    public List<ChatFileRef> Files { get; set; } = new();

    [JsonPropertyName("processSteps")]
    public List<ChatProcessStep> ProcessSteps { get; set; } = new();
}

public sealed class RpcTunnelRequest
{
    [JsonPropertyName("reqId")]
    public string ReqId { get; set; } = "";

    [JsonPropertyName("action")]
    public string Action { get; set; } = "";

    [JsonPropertyName("query")]
    public Dictionary<string, string>? Query { get; set; }
}

public sealed class RpcTunnelResponse
{
    public int StatusCode { get; init; } = 200;
    public string ContentType { get; init; } = "application/json; charset=utf-8";
    public string? JsonBody { get; init; }
    public byte[]? BinaryBody { get; init; }
}

public sealed class TaskEvent
{
    [JsonPropertyName("seq")]
    public long Seq { get; set; }

    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("dedupKey")]
    public string DedupKey { get; set; } = "";

    [JsonPropertyName("source")]
    public string Source { get; set; } = "antigravity";

    [JsonPropertyName("sourceLabel")]
    public string SourceLabel { get; set; } = "反重力";

    [JsonPropertyName("sessionId")]
    public string SessionId { get; set; } = "";

    [JsonPropertyName("sessionName")]
    public string SessionName { get; set; } = "";

    /// <summary>completed | waiting | cancelled | failed</summary>
    [JsonPropertyName("status")]
    public string Status { get; set; } = "completed";

    [JsonPropertyName("statusLabel")]
    public string StatusLabel { get; set; } = "已完成";

    [JsonPropertyName("conclusion")]
    public string Conclusion { get; set; } = "";

    [JsonPropertyName("preview")]
    public string Preview { get; set; } = "";

    [JsonPropertyName("project")]
    public string Project { get; set; } = "";

    [JsonPropertyName("durationMs")]
    public long? DurationMs { get; set; }

    [JsonPropertyName("timestamp")]
    public string Timestamp { get; set; } = "";
}

public sealed class ActiveSession
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("source")]
    public string Source { get; set; } = "";

    [JsonPropertyName("sourceLabel")]
    public string SourceLabel { get; set; } = "";

    [JsonPropertyName("sessionName")]
    public string SessionName { get; set; } = "";

    [JsonPropertyName("status")]
    public string Status { get; set; } = "running";

    [JsonPropertyName("statusLabel")]
    public string StatusLabel { get; set; } = "运行中";

    [JsonPropertyName("project")]
    public string Project { get; set; } = "";

    [JsonPropertyName("startedAt")]
    public string StartedAt { get; set; } = "";

    [JsonPropertyName("updatedAt")]
    public string UpdatedAt { get; set; } = "";

    [JsonPropertyName("isSelfMonitor")]
    public bool IsSelfMonitor { get; set; }
}

public sealed class SourceStatus
{
    [JsonPropertyName("source")]
    public string Source { get; set; } = "";

    [JsonPropertyName("label")]
    public string Label { get; set; } = "";

    [JsonPropertyName("configured")]
    public bool Configured { get; set; }

    [JsonPropertyName("connected")]
    public bool Connected { get; set; }

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "";

    [JsonPropertyName("lastError")]
    public string LastError { get; set; } = "";

    [JsonPropertyName("lastPollAt")]
    public string? LastPollAt { get; set; }

    [JsonPropertyName("activeCount")]
    public int ActiveCount { get; set; }
}

public sealed class CloudRelayStatus
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("url")]
    public string Url { get; set; } = "";

    [JsonPropertyName("connected")]
    public bool Connected { get; set; }

    [JsonPropertyName("remoteClients")]
    public int RemoteClients { get; set; }

    [JsonPropertyName("lastPushAt")]
    public string? LastPushAt { get; set; }

    [JsonPropertyName("lastError")]
    public string LastError { get; set; } = "";

    [JsonPropertyName("trafficKB")]
    public long TrafficKB { get; set; }

    [JsonPropertyName("commandStreamConnected")]
    public bool CommandStreamConnected { get; set; }
}

public sealed class EventStoreData
{
    [JsonPropertyName("nextSeq")]
    public long NextSeq { get; set; } = 1;

    [JsonPropertyName("events")]
    public List<TaskEvent> Events { get; set; } = new();

    [JsonPropertyName("dedupKeys")]
    public List<string> DedupKeys { get; set; } = new();
}

public static partial class MonitorHelpers
{
    public const string AppVersion = "2.8.0";
    public const int MaxConclusionChars = 24000;
    public const int MaxPreviewChars = 260;

    public static string FormatByteSize(long bytes)
    {
        if (bytes < 0) return "0 B";
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024L * 1024L) return $"{bytes / 1024.0:0.#} KB";
        if (bytes < 1024L * 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0):0.##} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.##} GB";
    }

    /// <summary>
    /// 规范化用户填写的自建云中继地址（自动去尾部斜杠；若未写协议头默认补 http://）
    /// </summary>
    public static string NormalizeCloudRelayUrl(string? raw)
    {
        var s = (raw ?? "").Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(s)) return "";
        if (!s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            s = "http://" + s;
        }
        return s.TrimEnd('/');
    }

    public static bool IsValidHttpUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
               (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
                uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) &&
               !string.IsNullOrWhiteSpace(uri.Host);
    }

    private static readonly Regex VirtualNicRegex = new(
        @"clash|flclash|tun|tap|vethernet|wsl|docker|vmware|virtualbox|vbox|zerotier|tailscale|wireguard|mihomo|sing-box|loopback|teredo|isatap|hyper-v",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CodeFenceRegex = new(@"```[\s\S]*?```", RegexOptions.Compiled);
    private static readonly Regex InlineCodeRegex = new(@"`([^`]+)`", RegexOptions.Compiled);
    private static readonly Regex ImageRegex = new(@"!\[([^\]]*)\]\([^)]*\)", RegexOptions.Compiled);
    private static readonly Regex LinkRegex = new(@"\[([^\]]+)\]\([^)]*\)", RegexOptions.Compiled);
    private static readonly Regex HeadingRegex = new(@"^#{1,6}\s+", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex ListBulletRegex = new(@"^\s*[-*+]\s+", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex QuoteRegex = new(@"^\s*>\s?", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex BoldStarRegex = new(@"\*\*([^*]+)\*\*", RegexOptions.Compiled);
    private static readonly Regex BoldUnderRegex = new(@"__([^_]+)__", RegexOptions.Compiled);
    private static readonly Regex ItalicRegex = new(@"\*([^*]+)\*", RegexOptions.Compiled);
    private static readonly Regex MultiNewlineRegex = new(@"\n{2,}", RegexOptions.Compiled);

    public static string NowIso() => DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    public static string DefaultAntigravityBrainDir()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".gemini", "antigravity", "brain");
    }

    public static string DefaultCodexHomeDir()
    {
        var env = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".codex");
    }

    public static string ResolveAntigravityBrainDir(AppConfig cfg)
    {
        return string.IsNullOrWhiteSpace(cfg.AntigravityBrainDir)
            ? DefaultAntigravityBrainDir()
            : cfg.AntigravityBrainDir.Trim();
    }

    public static string ResolveCodexHomeDir(AppConfig cfg)
    {
        return string.IsNullOrWhiteSpace(cfg.CodexHomeDir)
            ? DefaultCodexHomeDir()
            : cfg.CodexHomeDir.Trim();
    }

    public static List<string> GetLanIPs()
    {
        var preferred = new List<(int Score, string Ip)>();
        var fallback = new List<string>();

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                var isVirtual = VirtualNicRegex.IsMatch(ni.Name) || VirtualNicRegex.IsMatch(ni.Description);
                var ipProps = ni.GetIPProperties();
                foreach (var ua in ipProps.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ip = ua.Address.ToString();
                    if (ip.StartsWith("127.") || ip.StartsWith("169.254.") || ip.StartsWith("198.18."))
                    {
                        continue;
                    }

                    bool isPrivate = ip.StartsWith("192.168.") || ip.StartsWith("10.") || Is172Private(ip);
                    if (isPrivate && !isVirtual)
                    {
                        int score = ip.StartsWith("192.168.") ? 0 : (ip.StartsWith("10.") ? 1 : 2);
                        preferred.Add((score, ip));
                    }
                    else if (!isVirtual)
                    {
                        fallback.Add(ip);
                    }
                }
            }
        }
        catch
        {
            // 网卡枚举异常时安全回退
        }

        var result = new List<string>();
        foreach (var item in preferred.OrderBy(x => x.Score))
        {
            if (!result.Contains(item.Ip)) result.Add(item.Ip);
        }
        foreach (var ip in fallback)
        {
            if (!result.Contains(ip)) result.Add(ip);
        }
        return result;
    }

    private static bool Is172Private(string ip)
    {
        var parts = ip.Split('.');
        return parts.Length == 4 && parts[0] == "172" &&
               int.TryParse(parts[1], out var second) && second >= 16 && second <= 31;
    }

    public static string ToPlainPreview(string? markdown, int maxLen = MaxPreviewChars)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return "（无文本结论输出）";

        var text = CodeFenceRegex.Replace(markdown, " [代码片段] ");
        text = InlineCodeRegex.Replace(text, "$1");
        text = ImageRegex.Replace(text, "$1");
        text = LinkRegex.Replace(text, "$1");
        text = HeadingRegex.Replace(text, "");
        text = ListBulletRegex.Replace(text, "• ");
        text = QuoteRegex.Replace(text, "");
        text = BoldStarRegex.Replace(text, "$1");
        text = BoldUnderRegex.Replace(text, "$1");
        text = ItalicRegex.Replace(text, "$1");
        text = text.Replace("\r\n", "\n");
        text = MultiNewlineRegex.Replace(text, "\n").Trim();

        if (string.IsNullOrEmpty(text)) return "（无文本结论输出）";
        if (text.Length > maxLen)
        {
            return text[..(maxLen - 1)].TrimEnd() + "…";
        }
        return text;
    }

    public static string ClampConclusion(string? text, int maxChars = MaxConclusionChars)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var trimmed = text.Trim();
        if (trimmed.Length <= maxChars) return trimmed;
        return trimmed[..maxChars] + "\n\n…（内容过长已截断，完整内容请在电脑端会话中查看）";
    }

    public static string FirstLine(string? text, int maxLen = 52)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var cleaned = text.Replace("\r\n", " ").Replace("\n", " ").Trim();
        cleaned = Regex.Replace(cleaned, @"\s+", " ");
        if (cleaned.Length <= maxLen) return cleaned;
        return cleaned[..(maxLen - 1)].TrimEnd() + "…";
    }
}
