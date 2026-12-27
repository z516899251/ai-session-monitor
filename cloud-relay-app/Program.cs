namespace AISessionCloudRelay;

internal static class Program
{
    private const string MutexName = @"Local\AISessionCloudRelay_Server_Mutex_v1";
    private const string ShowEventName = @"Local\AISessionCloudRelay_ShowWindow_Event_v1";

    [STAThread]
    private static void Main(string[] args)
    {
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
            var capDir = Path.Combine(Path.GetTempPath(), $"aisession-relay-cap-{Environment.ProcessId}");
            using var srv = new CloudRelayServer(capDir);
            using var form = new RelayMainForm(srv, autoStartSilent: false, captureUiPath: captureUiPath);
            Application.Run(form);
            try { Directory.Delete(capDir, recursive: true); } catch { }
            return;
        }

        bool createdNew;
        using var mutex = new Mutex(true, MutexName, out createdNew);
        if (!createdNew)
        {
            try
            {
                using var ev = EventWaitHandle.OpenExisting(ShowEventName);
                ev.Set();
            }
            catch
            {
                MessageBox.Show("AI 会话哨兵云中继已在桌面右下角托盘中运行，请点击托盘图标打开控制台。", "云中继", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            return;
        }

        ApplicationConfiguration.Initialize();
        bool autoStartSilent = args.Any(a => a.Equals("--autostart", StringComparison.OrdinalIgnoreCase));

        using var server = new CloudRelayServer();
        using var mainForm = new RelayMainForm(server, autoStartSilent);

        using var showEv = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        using var wakeCts = new CancellationTokenSource();
        var wakeTask = Task.Run(() =>
        {
            var handles = new WaitHandle[] { showEv, wakeCts.Token.WaitHandle };
            while (WaitHandle.WaitAny(handles) == 0)
            {
                try { mainForm.RestoreFromTray(); } catch { }
            }
        });

        try
        {
            Application.Run(mainForm);
        }
        finally
        {
            wakeCts.Cancel();
            try { wakeTask.Wait(500); } catch { }
        }
    }

    private static void RunSmokeHeadless(int port, string[] args)
    {
        string dataDir = ParseStringArg(args, "--smoke-data-dir", Path.Combine(Path.GetTempPath(), $"aisession-relay-smoke-{Environment.ProcessId}"));
        int durationSec = ParseIntArg(args, "--smoke-seconds", 30);
        int capMB = ParseIntArg(args, "--smoke-cap-mb", 4500);

        using var server = new CloudRelayServer(dataDir);
        server.Start(new RelayConfig
        {
            Port = port,
            MonthlyTrafficCapMB = capMB,
            MinTokenLength = 6
        }, loopbackOnly: true); // 测试中继只接收本机请求。
        Thread.Sleep(Math.Clamp(durationSec, 3, 120) * 1000);
        server.Stop();
    }

    private static int ParseIntArg(string[] args, string flag, int fallback)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase) && int.TryParse(args[i + 1], out int v))
                return v;
        return fallback;
    }

    private static string ParseStringArg(string[] args, string flag, string fallback)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        return fallback;
    }
}
