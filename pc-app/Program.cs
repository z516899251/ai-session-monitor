namespace AISessionMonitor;

internal static class Program
{
    private const string SingleInstanceMutexName = @"Local\AISessionMonitor_Desktop_Mutex_v1";
    private const string ShowWindowEventName = @"Local\AISessionMonitor_ShowWindow_Event_v1";

    [STAThread]
    private static void Main(string[] args)
    {
        // 支持自动化 E2E 验证模式（不干扰用户正常运行的托盘实例）
        int smokePort = ParseIntArg(args, "--smoke-port", 0);
        if (smokePort > 0)
        {
            RunSmokeHeadless(smokePort, args);
            return;
        }

        string captureUiPath = ParseStringArg(args, "--capture-ui", "");
        if (!string.IsNullOrEmpty(captureUiPath))
        {
            ApplicationConfiguration.Initialize();
            // 截图使用全新临时目录，避免读取或改写用户的配置与会话缓存。
            var previewDir = Directory.CreateTempSubdirectory("aisession-preview-");
            try
            {
                using var capEngine = new MonitorEngine(previewDir.FullName, isolated: true);
                capEngine.Config.Pin = "123456"; // 仅用于静态演示，不启动网络监听。
                using var capForm = new MainForm(capEngine, autoStartSilent: false, captureUiPath: captureUiPath);
                Application.Run(capForm);
            }
            finally
            {
                // 只清理本次截图产生的临时文件。
                previewDir.Delete(recursive: true);
            }
            return;
        }

        bool createdNew;
        using var mutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out createdNew);

        if (!createdNew)
        {
            // 已有一个实例在托盘运行：唤醒它的主窗口后立即退出
            try
            {
                using var wakeEvent = EventWaitHandle.OpenExisting(ShowWindowEventName);
                wakeEvent.Set();
            }
            catch
            {
                MessageBox.Show(
                    "AI 会话哨兵已在桌面右下角系统托盘中运行，请双击托盘图标打开主窗口。",
                    "AI 会话哨兵",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
            return;
        }

        ApplicationConfiguration.Initialize();

        bool autoStartSilent = args.Any(a => a.Equals("--autostart", StringComparison.OrdinalIgnoreCase));

        using var engine = new MonitorEngine();
        using var form = new MainForm(engine, autoStartSilent);

        // 监听二次启动信号，自动把隐藏在右下角托盘的主窗口拉起
        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName);
        using var wakeCts = new CancellationTokenSource();
        var wakeTask = Task.Run(() =>
        {
            var handles = new WaitHandle[] { showEvent, wakeCts.Token.WaitHandle };
            while (WaitHandle.WaitAny(handles) == 0)
            {
                try
                {
                    form.RestoreFromTray();
                }
                catch
                {
                    // 忽略关闭竞争
                }
            }
        });

        try
        {
            Application.Run(form);
        }
        finally
        {
            wakeCts.Cancel();
            try { wakeTask.Wait(500); } catch { }
        }
    }

    private static void RunSmokeHeadless(int tcpPort, string[] args)
    {
        int udpPort = ParseIntArg(args, "--smoke-udp", tcpPort + 1);
        string pin = ParseStringArg(args, "--smoke-pin", "123456");
        string cloudUrl = ParseStringArg(args, "--smoke-cloud-url", "");
        string cloudToken = ParseStringArg(args, "--smoke-cloud-token", "");
        string dataDir = ParseStringArg(args, "--smoke-data-dir", Path.Combine(Path.GetTempPath(), $"aisession-smoke-{Environment.ProcessId}"));
        string agDir = ParseStringArg(args, "--smoke-ag-dir", "");
        bool allowReply = args.Any(a => a.Equals("--smoke-allow-reply", StringComparison.OrdinalIgnoreCase));
        int durationSec = ParseIntArg(args, "--smoke-seconds", 20);

        // 自动化测试限定在本机和临时会话目录，不访问正在运行的桌面会话。
        using var engine = new MonitorEngine(dataDir, isolated: true);
        bool hasCloud = !string.IsNullOrEmpty(cloudUrl) && !string.IsNullOrEmpty(cloudToken);
        var cfg = new AppConfig
        {
            PushMode = hasCloud ? "cloud" : "lan",
            Port = tcpPort,
            UdpPort = udpPort,
            Pin = pin,
            AntigravityBrainDir = string.IsNullOrWhiteSpace(agDir) ? Path.Combine(dataDir, "brain") : agDir,
            CodexHomeDir = Path.Combine(dataDir, "codex"), // 隔离开发机的真实 Codex 历史。
            NotifyAskQuestion = true,
            AllowRemoteReply = allowReply,
            CloudRelay = new CloudRelayConfig
            {
                Enabled = hasCloud,
                Url = hasCloud ? MonitorHelpers.NormalizeCloudRelayUrl(cloudUrl) : "",
                Token = cloudToken
            }
        };

        engine.StartAsync(cfg, forceStartLocalHttp: true).GetAwaiter().GetResult();
        Thread.Sleep(Math.Clamp(durationSec, 3, 120) * 1000);
        engine.Stop();
    }

    private static int ParseIntArg(string[] args, string flag, int fallback)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase) && int.TryParse(args[i + 1], out int v))
            {
                return v;
            }
        }
        return fallback;
    }

    private static string ParseStringArg(string[] args, string flag, string fallback)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }
        return fallback;
    }
}
