using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace AISessionCloudRelay;

public sealed class RelayConfig
{
    [JsonPropertyName("port")]
    public int Port { get; set; } = 18767;

    /// <summary>每月流量保护上限（MB），默认 4500 MB 适配 5GB/月 服务器；0 表示不限制</summary>
    [JsonPropertyName("monthlyTrafficCapMB")]
    public int MonthlyTrafficCapMB { get; set; } = 4500;

    [JsonPropertyName("minTokenLength")]
    public int MinTokenLength { get; set; } = 6;

    [JsonPropertyName("autoStartWithWindows")]
    public bool AutoStartWithWindows { get; set; } = false;

    [JsonPropertyName("minimizeOnStart")]
    public bool MinimizeOnStart { get; set; } = true;
}

public sealed class PersistedChannelData
{
    [JsonPropertyName("token")]
    public string Token { get; set; } = "";

    [JsonPropertyName("ownerPcId")]
    public string OwnerPcId { get; set; } = "";

    [JsonPropertyName("pcHostName")]
    public string PcHostName { get; set; } = "";

    [JsonPropertyName("pcLastSeenMs")]
    public long PcLastSeenMs { get; set; }

    [JsonPropertyName("latestSeq")]
    public long LatestSeq { get; set; }

    [JsonPropertyName("eventsRelayed")]
    public long EventsRelayed { get; set; }

    [JsonPropertyName("bytesIn")]
    public long BytesIn { get; set; }

    [JsonPropertyName("bytesOut")]
    public long BytesOut { get; set; }

    [JsonPropertyName("recentEvents")]
    public List<JsonElement> RecentEvents { get; set; } = new();
}

public sealed class PersistedRelayState
{
    [JsonPropertyName("trafficMonth")]
    public string TrafficMonth { get; set; } = DateTime.Now.ToString("yyyy-MM");

    [JsonPropertyName("monthlyBytesIn")]
    public long MonthlyBytesIn { get; set; }

    [JsonPropertyName("monthlyBytesOut")]
    public long MonthlyBytesOut { get; set; }

    [JsonPropertyName("channels")]
    public List<PersistedChannelData> Channels { get; set; } = new();
}

public sealed class ChannelSummaryDto
{
    public string Token { get; init; } = "";
    public string MaskedToken { get; init; } = "";
    public string OwnerPcId { get; init; } = "";
    public string PcHostName { get; init; } = "";
    public bool PcOnline { get; init; }
    public int MobileClients { get; init; }
    public long EventsRelayed { get; init; }
    public long TotalKB { get; init; }
    public long PcLastSeenMs { get; init; }
}

public static class RelayHelpers
{
    public const string AppVersion = "2.6.0";
    private const string StartupRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "AISessionCloudRelay";

    public static string NowIso() => DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
    public static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public static string MaskToken(string token)
    {
        if (string.IsNullOrEmpty(token)) return "";
        if (token.Length <= 4) return new string('*', token.Length);
        if (token.Length <= 8) return token[..2] + new string('*', token.Length - 4) + token[^2..];
        return token[..3] + "***" + token[^3..];
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.0} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:0.00} MB";
        return $"{mb / 1024.0:0.00} GB";
    }

    public static string ResolveWritableDataDir(string? overrideDir = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideDir))
        {
            Directory.CreateDirectory(overrideDir);
            return overrideDir;
        }
        var portable = Path.Combine(AppContext.BaseDirectory, "relay-data");
        try
        {
            Directory.CreateDirectory(portable);
            var probe = Path.Combine(portable, ".write_test");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return portable;
        }
        catch
        {
            var local = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AISessionCloudRelay", "relay-data");
            Directory.CreateDirectory(local);
            return local;
        }
    }

    public static bool IsAutoStartRegistered()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRunKeyPath, writable: false);
            return !string.IsNullOrWhiteSpace(key?.GetValue(StartupValueName) as string);
        }
        catch { return false; }
    }

    public static void SetAutoStartWithWindows(bool enabled)
    {
        using var key = Registry.CurrentUser.OpenSubKey(StartupRunKeyPath, writable: true)
                        ?? Registry.CurrentUser.CreateSubKey(StartupRunKeyPath);
        if (enabled)
        {
            var exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "";
            if (!string.IsNullOrWhiteSpace(exePath))
                key.SetValue(StartupValueName, $"\"{exePath}\" --autostart");
        }
        else
        {
            key.DeleteValue(StartupValueName, throwOnMissingValue: false);
        }
    }

    public static (bool Ok, string Message) AllowFirewallPortElevated(int tcpPort)
    {
        try
        {
            var psCmd =
                $"Remove-NetFirewallRule -DisplayName 'AI会话哨兵云中继-TCP-*' -ErrorAction SilentlyContinue; " +
                $"New-NetFirewallRule -DisplayName 'AI会话哨兵云中继-TCP-{tcpPort}' -Direction Inbound -Protocol TCP -LocalPort {tcpPort} -Action Allow -Profile Private,Domain,Public | Out-Null";

            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command \"{psCmd}\"",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var proc = Process.Start(psi);
            if (proc == null) return (false, "未能启动防火墙配置进程");
            proc.WaitForExit(15000);
            return proc.ExitCode == 0
                ? (true, $"已放行 Windows 防火墙入站端口 TCP {tcpPort}（请在云厂商控制台安全组同步放行 TCP {tcpPort}）")
                : (false, $"防火墙配置返回退出码 {proc.ExitCode}");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, "已取消管理员授权");
        }
        catch (Exception ex)
        {
            return (false, $"配置防火墙失败：{ex.Message}");
        }
    }
}
