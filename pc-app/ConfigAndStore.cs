using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;

namespace AISessionMonitor;

/// <summary>
/// 便携式配置与事件存储、Windows 开机自启注册表、一键防火墙放行助手
/// </summary>
public sealed class ConfigAndStore
{
    private const string StartupRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "AISessionMonitor";
    private const int MaxStoredEvents = 200;
    private const int MaxDedupKeys = 600;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _eventLock = new();

    public string DataDir { get; }
    public string ConfigPath => Path.Combine(DataDir, "config.json");
    public string EventsPath => Path.Combine(DataDir, "events.json");

    public AppConfig Config { get; private set; }
    private EventStoreData _store;
    private readonly HashSet<string> _dedupSet;

    public ConfigAndStore(string? overrideDataDir = null)
    {
        DataDir = !string.IsNullOrWhiteSpace(overrideDataDir)
            ? overrideDataDir
            : ResolveWritableDataDir();
        Directory.CreateDirectory(DataDir);

        Config = LoadOrInitConfig();
        _store = LoadEventStore();
        _dedupSet = new HashSet<string>(_store.DedupKeys, StringComparer.Ordinal);
    }

    /// <summary>
    /// 优先使用 EXE 同目录下的 data 文件夹（绿色便携），若无写权限则自动回退到 LocalAppData
    /// </summary>
    private static string ResolveWritableDataDir()
    {
        var baseDir = AppContext.BaseDirectory;
        var portableDir = Path.Combine(baseDir, "data");
        try
        {
            Directory.CreateDirectory(portableDir);
            var probe = Path.Combine(portableDir, ".write_test");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return portableDir;
        }
        catch
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var fallback = Path.Combine(local, "AISessionMonitor", "data");
            Directory.CreateDirectory(fallback);
            return fallback;
        }
    }

    private AppConfig LoadOrInitConfig()
    {
        AppConfig? cfg = null;
        if (File.Exists(ConfigPath))
        {
            try
            {
                cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigPath), JsonOpts);
            }
            catch
            {
                cfg = null;
            }
        }

        cfg ??= new AppConfig();
        cfg.CloudRelay ??= new CloudRelayConfig();

        bool dirty = !File.Exists(ConfigPath);
        if (cfg.Port < 1024 || cfg.Port > 65535)
        {
            cfg.Port = 18765;
            dirty = true;
        }
        if (cfg.UdpPort < 1024 || cfg.UdpPort > 65535)
        {
            cfg.UdpPort = 18766;
            dirty = true;
        }
        if (string.IsNullOrWhiteSpace(cfg.Pin))
        {
            cfg.Pin = GenerateRandomPin();
            dirty = true;
        }
        if (string.IsNullOrWhiteSpace(cfg.PcId))
        {
            cfg.PcId = Guid.NewGuid().ToString("N");
            dirty = true;
        }
        if (string.IsNullOrWhiteSpace(cfg.PushMode))
        {
            cfg.PushMode = cfg.CloudRelay.Enabled &&
                           !string.IsNullOrWhiteSpace(cfg.CloudRelay.Url) &&
                           !string.IsNullOrWhiteSpace(cfg.CloudRelay.Token)
                ? "cloud"
                : "lan";
            dirty = true;
        }
        if (cfg.CloudRelay.Url == null)
        {
            cfg.CloudRelay.Url = "";
            dirty = true;
        }
        if (string.IsNullOrWhiteSpace(cfg.CloudRelay.Token))
        {
            cfg.CloudRelay.Token = GenerateRandomPin();
            dirty = true;
        }

        // 同步检测真实注册表自启状态
        cfg.AutoStartWithWindows = IsAutoStartRegistered();

        if (dirty) SaveConfig(cfg);
        return cfg;
    }

    public static string GenerateRandomPin()
    {
        return RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
    }

    public static string GenerateRandomRelayCode(int length = 12)
    {
        const string alphabet = "abcdefghjkmnpqrstuvwxyz23456789";
        var chars = new char[length];
        for (int i = 0; i < length; i++)
        {
            chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        }
        return new string(chars);
    }

    public void SaveConfig(AppConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(cfg.PcId))
        {
            cfg.PcId = !string.IsNullOrWhiteSpace(Config?.PcId)
                ? Config.PcId
                : Guid.NewGuid().ToString("N");
        }
        Config = cfg;
        var json = JsonSerializer.Serialize(cfg, JsonOpts);
        var tmp = ConfigPath + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, ConfigPath, overwrite: true);
    }

    private EventStoreData LoadEventStore()
    {
        if (!File.Exists(EventsPath))
        {
            return new EventStoreData();
        }
        try
        {
            var data = JsonSerializer.Deserialize<EventStoreData>(File.ReadAllText(EventsPath), JsonOpts);
            if (data != null)
            {
                data.Events ??= new List<TaskEvent>();
                data.DedupKeys ??= new List<string>();
                if (data.NextSeq < 1) data.NextSeq = 1;
                if (data.Events.Count > MaxStoredEvents)
                {
                    data.Events = data.Events.Take(MaxStoredEvents).ToList();
                }
                return data;
            }
        }
        catch
        {
            // 损坏时重建
        }
        return new EventStoreData();
    }

    private void SaveEventStoreLocked()
    {
        try
        {
            if (_store.Events.Count > MaxStoredEvents)
            {
                _store.Events = _store.Events.Take(MaxStoredEvents).ToList();
            }
            if (_store.DedupKeys.Count > MaxDedupKeys)
            {
                _store.DedupKeys = _store.DedupKeys.Skip(_store.DedupKeys.Count - MaxDedupKeys).ToList();
            }
            var tmp = EventsPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_store, JsonOpts));
            File.Move(tmp, EventsPath, overwrite: true);
        }
        catch
        {
            // 落盘失败不影响内存广播
        }
    }

    public TaskEvent? RecordEvent(TaskEvent raw)
    {
        lock (_eventLock)
        {
            if (!string.IsNullOrEmpty(raw.DedupKey) && _dedupSet.Contains(raw.DedupKey))
            {
                return null;
            }

            long seq = _store.NextSeq++;
            raw.Seq = seq;
            raw.Id = $"evt_{seq}_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
            if (string.IsNullOrEmpty(raw.Timestamp))
            {
                raw.Timestamp = MonitorHelpers.NowIso();
            }

            if (!string.IsNullOrEmpty(raw.DedupKey))
            {
                _dedupSet.Add(raw.DedupKey);
                _store.DedupKeys.Add(raw.DedupKey);
            }

            _store.Events.Insert(0, raw);
            if (_store.Events.Count > MaxStoredEvents)
            {
                _store.Events.RemoveRange(MaxStoredEvents, _store.Events.Count - MaxStoredEvents);
            }

            SaveEventStoreLocked();
            return raw;
        }
    }

    public long LatestSeq
    {
        get
        {
            lock (_eventLock)
            {
                return Math.Max(0, _store.NextSeq - 1);
            }
        }
    }

    public int EventCount
    {
        get
        {
            lock (_eventLock)
            {
                return _store.Events.Count;
            }
        }
    }

    public List<TaskEvent> GetRecentEvents(int maxCount = 80)
    {
        lock (_eventLock)
        {
            return _store.Events.Take(maxCount).ToList();
        }
    }

    public List<TaskEvent> GetMissedEventsSince(long sinceSeq)
    {
        if (sinceSeq <= 0) return new List<TaskEvent>();
        lock (_eventLock)
        {
            return _store.Events
                .Where(e => e.Seq > sinceSeq)
                .OrderBy(e => e.Seq)
                .ToList();
        }
    }

    public static bool IsAutoStartRegistered()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRunKeyPath, writable: false);
            var val = key?.GetValue(StartupValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static void SetAutoStartWithWindows(bool enabled)
    {
        using var key = Registry.CurrentUser.OpenSubKey(StartupRunKeyPath, writable: true)
                        ?? Registry.CurrentUser.CreateSubKey(StartupRunKeyPath);
        if (enabled)
        {
            var exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "";
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                key.SetValue(StartupValueName, $"\"{exePath}\" --autostart");
            }
        }
        else
        {
            key.DeleteValue(StartupValueName, throwOnMissingValue: false);
        }
    }

    /// <summary>
    /// 请求 UAC 管理员提权，一键清理旧规则并放行当前 TCP 端口与 UDP 发现端口
    /// </summary>
    public static (bool Ok, string Message) AllowFirewallPortsElevated(int tcpPort, int udpPort)
    {
        try
        {
            var psCmd =
                $"Remove-NetFirewallRule -DisplayName 'AI会话哨兵-TCP-*','AI会话哨兵-UDP-*' -ErrorAction SilentlyContinue; " +
                $"New-NetFirewallRule -DisplayName 'AI会话哨兵-TCP-{tcpPort}' -Direction Inbound -Protocol TCP -LocalPort {tcpPort} -Action Allow -Profile Private,Domain,Public | Out-Null; " +
                $"New-NetFirewallRule -DisplayName 'AI会话哨兵-UDP-{udpPort}' -Direction Inbound -Protocol UDP -LocalPort {udpPort} -Action Allow -Profile Private,Domain,Public | Out-Null";

            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command \"{psCmd}\"",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                return (false, "未能启动防火墙配置进程");
            }
            proc.WaitForExit(15000);
            return proc.ExitCode == 0
                ? (true, $"已放行 Windows 防火墙入站端口：TCP {tcpPort} 与 UDP {udpPort}")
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
