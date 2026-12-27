using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace AISessionMonitor;

/// <summary>
/// Windows 11 浅色 Fluent 极简主控界面 + 右下角系统托盘（v2.6.0 开源版）
/// 采用「局域网模式 / 云推送模式」二选一切换，云推送支持自由配置自建云中继服务器地址。
/// </summary>
public sealed class MainForm : Form
{
    private static readonly Color BgCanvas = Color.FromArgb(245, 246, 248);       // #F5F6F8
    private static readonly Color SurfaceWhite = Color.White;                      // #FFFFFF
    private static readonly Color SurfaceSubtle = Color.FromArgb(249, 250, 251);  // #F9FAFB
    private static readonly Color SurfaceDisabled = Color.FromArgb(243, 244, 246);// #F3F4F6
    private static readonly Color SegTrackBg = Color.FromArgb(234, 237, 242);     // #EAEDF2
    private static readonly Color BorderHairline = Color.FromArgb(229, 231, 235); // #E5E7EB
    private static readonly Color BorderInput = Color.FromArgb(209, 213, 219);    // #D1D5DB
    private static readonly Color TextPrimary = Color.FromArgb(17, 24, 39);       // #111827
    private static readonly Color TextSecondary = Color.FromArgb(55, 65, 81);     // #374151
    private static readonly Color TextMuted = Color.FromArgb(107, 114, 128);      // #6B7280
    private static readonly Color TextFaint = Color.FromArgb(156, 163, 175);      // #9CA3AF

    private static readonly Color AccentCobalt = Color.FromArgb(37, 99, 235);     // #2563EB
    private static readonly Color AccentCobaltHover = Color.FromArgb(29, 78, 216);// #1D4ED8
    private static readonly Color AccentCobaltSoft = Color.FromArgb(239, 246, 255);
    private static readonly Color AccentCobaltBorder = Color.FromArgb(219, 234, 254);
    private static readonly Color AccentGreenText = Color.FromArgb(21, 128, 61);  // #15803D
    private static readonly Color AccentGreenSoft = Color.FromArgb(240, 253, 244);// #F0FDF4
    private static readonly Color AccentGreenBorder = Color.FromArgb(187, 247, 208);
    private static readonly Color AccentAmberText = Color.FromArgb(180, 83, 9);   // #B45309
    private static readonly Color AccentAmberSoft = Color.FromArgb(255, 251, 235);// #FFFBEB
    private static readonly Color AccentAmberBorder = Color.FromArgb(253, 230, 138);
    private static readonly Color AccentRed = Color.FromArgb(220, 38, 38);        // #DC2626

    private readonly MonitorEngine _engine;
    private readonly bool _autoStartSilent;
    private readonly string? _captureUiPath;
    private bool _exiting;
    private bool _suppressAutoStartEvent;
    private bool _hasShownMinimizeTip;
    private string _selectedMode = "lan"; // "lan" | "cloud"

    // 托盘与动态图标
    private readonly NotifyIcon _trayIcon;
    private readonly ContextMenuStrip _trayMenu;
    private readonly Icon _appIcon;
    private readonly Icon _trayRunningIcon;
    private readonly Icon _trayStoppedIcon;
    private ToolStripMenuItem _miSummary = null!;
    private ToolStripMenuItem _miStartStop = null!;

    // 顶部总览栏
    private PillBadge _statusPill = null!;
    private Label _lblHeadline = null!;
    private Label _lblSub = null!;
    private Label _lblTopAg = null!;
    private Label _lblTopCodex = null!;
    private Label _lblTopExtra = null!;

    // 卡片 1：推送模式与配对设置
    private ModeSegmentedControl _modeSwitch = null!;
    private Label _lblModeHint = null!;

    // 局域网模式行
    private TableLayoutPanel _lanRow = null!;
    private RoundedNumericBox _numPort = null!;
    private RoundedTextBox _txtPin = null!;
    private RoundedButton _btnRandomPin = null!;
    private RoundedButton _btnLanStart = null!;
    private RoundedButton _btnLanStop = null!;
    private RoundedButton _btnLanTest = null!;
    private RoundedButton _btnFirewall = null!;

    // 云推送模式行
    private TableLayoutPanel _cloudRow = null!;
    private RoundedTextBox _txtCloudUrl = null!;
    private RoundedTextBox _txtCloudToken = null!;
    private RoundedButton _btnCloudRandom = null!;
    private RoundedButton _btnCloudCheck = null!;
    private RoundedButton _btnCloudStart = null!;
    private RoundedButton _btnCloudStop = null!;
    private RoundedButton _btnCloudTest = null!;
    private CancellationTokenSource? _tokenCheckCts;

    // 通用复选框与远程回复控制
    private CheckBox _chkAutoStart = null!;
    private CheckBox _chkMinimizeOnStart = null!;
    private CheckBox _chkNotifyAsk = null!;
    private CheckBox _chkAllowRemoteReply = null!;
    private PillBadge _badgeReplyStatus = null!;
    private RoundedButton _btnInstallAgPlugin = null!;
    private bool _suppressRemoteReplyEvent;

    // 卡片 2：数据目录
    private RoundedTextBox _txtAgPath = null!;
    private PillBadge _badgeAgPath = null!;
    private RoundedButton _btnAgBrowse = null!;
    private RoundedButton _btnAgReset = null!;
    private RoundedTextBox _txtCodexPath = null!;
    private PillBadge _badgeCodexPath = null!;
    private RoundedButton _btnCodexBrowse = null!;
    private RoundedButton _btnCodexReset = null!;

    // 卡片 3：运行日志
    private TextBox _txtLog = null!;

    private readonly Queue<string> _logLines = new();
    private const int MaxLogLines = 150;

    private int S(int px96) => (int)Math.Round(px96 * (DeviceDpi / 96.0));

    public MainForm(MonitorEngine engine, bool autoStartSilent, string? captureUiPath = null)
    {
        _engine = engine;
        _autoStartSilent = autoStartSilent;
        _captureUiPath = captureUiPath;

        _appIcon = BrandIconFactory.CreateIcon(64, active: true, drawBadge: false);
        _trayRunningIcon = BrandIconFactory.CreateIcon(32, active: true, drawBadge: true);
        _trayStoppedIcon = BrandIconFactory.CreateIcon(32, active: false, drawBadge: true);

        AutoScaleMode = AutoScaleMode.None;
        Text = $"AI 会话哨兵 v{MonitorHelpers.AppVersion}";
        Icon = _appIcon;
        BackColor = BgCanvas;
        ForeColor = TextPrimary;
        Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular);
        StartPosition = FormStartPosition.CenterScreen;
        DoubleBuffered = true;

        var workArea = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        int initW = Math.Min(S(920), (int)(workArea.Width * 0.92));
        int initH = Math.Min(S(685), (int)(workArea.Height * 0.92));
        Size = new Size(initW, initH);
        MinimumSize = new Size(Math.Min(S(840), workArea.Width - 40), Math.Min(S(615), workArea.Height - 40));

        _trayMenu = BuildTrayMenu();
        _trayIcon = new NotifyIcon
        {
            Icon = _trayStoppedIcon,
            Text = "AI 会话哨兵 - 未启动监听",
            ContextMenuStrip = _trayMenu,
            Visible = string.IsNullOrEmpty(_captureUiPath)
        };
        _trayIcon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) RestoreFromTray(); };
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();

        BuildLayout();
        LoadConfigToUi();

        _engine.LogAppended += AppendLogThreadSafe;
        _engine.StateUpdated += RefreshLiveUiThreadSafe;
        _engine.StopRequestedByApi += () => BeginInvoke(StopMonitoring);

        Shown += OnFormShownAsync;
        Resize += (_, _) =>
        {
            if (WindowState == FormWindowState.Minimized && _engine.IsRunning)
                HideToTray(showBalloon: false);
        };
    }

    private async void OnFormShownAsync(object? sender, EventArgs e)
    {
        RefreshPathIndicators();
        RefreshLiveUi();

        if (!string.IsNullOrEmpty(_captureUiPath))
        {
            AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] 演示模式，图中配对码、地址和路径均为示例。");
            AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] 推送模式支持「局域网模式 / 云推送模式」二选一，支持自建云中继服务器");
            await Task.Delay(350);
            try
            {
                using var bmp = new Bitmap(Width, Height);
                DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height));
                Directory.CreateDirectory(Path.GetDirectoryName(_captureUiPath)!);
                bmp.Save(_captureUiPath, System.Drawing.Imaging.ImageFormat.Png);
            }
            catch { }
            ExitApplication();
            return;
        }

        if (_autoStartSilent)
        {
            await StartMonitoringAsync(minimizeAfterStart: true, showBalloon: false);
        }
    }

    protected override void SetVisibleCore(bool value)
    {
        if (_autoStartSilent && string.IsNullOrEmpty(_captureUiPath) && !IsHandleCreated && value)
        {
            CreateHandle();
            value = false;
            _ = BeginInvoke(async () =>
            {
                RefreshPathIndicators();
                await StartMonitoringAsync(minimizeAfterStart: true, showBalloon: false);
            });
        }
        base.SetVisibleCore(value);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_exiting && e.CloseReason == CloseReason.UserClosing && _engine.IsRunning)
        {
            e.Cancel = true;
            HideToTray(showBalloon: !_hasShownMinimizeTip);
            return;
        }

        _exiting = true;
        _tokenCheckCts?.Cancel();
        _tokenCheckCts?.Dispose();
        _engine.Stop();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _trayMenu.Dispose();
        _appIcon.Dispose();
        _trayRunningIcon.Dispose();
        _trayStoppedIcon.Dispose();
        base.OnFormClosing(e);
    }

    public void RestoreFromTray()
    {
        if (InvokeRequired) { BeginInvoke(RestoreFromTray); return; }
        ShowInTaskbar = true;
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
        RefreshLiveUi();
    }

    private void HideToTray(bool showBalloon)
    {
        ShowInTaskbar = false;
        Hide();
        if (showBalloon)
        {
            _hasShownMinimizeTip = true;
            string detail = _engine.IsCloudMode
                ? $"云推送模式已开启 · 云配对码：{_engine.Config.CloudRelay.Token}\n点击右下角图标可随时打开主界面。"
                : $"局域网模式已开启 · 配对码：{_engine.Config.Pin}（手机扫描局域网即可自动连上）\n点击右下角图标可随时打开主界面。";
            _trayIcon.ShowBalloonTip(3000, "AI 会话哨兵已在后台开启监听", detail, ToolTipIcon.Info);
        }
    }

    private void ExitApplication()
    {
        _exiting = true;
        _engine.Stop();
        Close();
        Application.Exit();
    }

    /* ========================================================================
     * 浅色 Fluent 系统托盘右键菜单
     * ======================================================================== */

    private ContextMenuStrip BuildTrayMenu()
    {
        var menu = new ContextMenuStrip
        {
            BackColor = SurfaceWhite,
            ForeColor = TextPrimary,
            ShowImageMargin = false,
            Padding = new Padding(4),
            Renderer = new LightMenuRenderer()
        };

        var miOpen = new ToolStripMenuItem("打开主界面") { Font = new Font(Font, FontStyle.Bold) };
        miOpen.Click += (_, _) => RestoreFromTray();

        _miSummary = new ToolStripMenuItem("未启动监听（点击复制配对码）") { ForeColor = TextMuted };
        _miSummary.Click += (_, _) => CopyCurrentPairingInfo();

        _miStartStop = new ToolStripMenuItem("开启监听");
        _miStartStop.Click += async (_, _) =>
        {
            if (_engine.IsRunning) StopMonitoring();
            else await StartMonitoringAsync(minimizeAfterStart: true, showBalloon: true);
        };

        var miTestRoot = new ToolStripMenuItem("发送手机测试通知");
        var miTestAg = new ToolStripMenuItem("反重力完成提醒");
        miTestAg.Click += (_, _) => SendTestPushFromUi("antigravity", "completed");
        var miTestAsk = new ToolStripMenuItem("反重力等待回复（ask_question）");
        miTestAsk.Click += (_, _) => SendTestPushFromUi("antigravity", "waiting");
        var miTestCodex = new ToolStripMenuItem("Codex 完成提醒");
        miTestCodex.Click += (_, _) => SendTestPushFromUi("codex", "completed");
        miTestRoot.DropDownItems.AddRange(new ToolStripItem[] { miTestAg, miTestAsk, miTestCodex });

        var miFirewall = new ToolStripMenuItem("放行局域网防火墙端口");
        miFirewall.Click += (_, _) => RunFirewallAllow();

        var miExit = new ToolStripMenuItem("退出程序") { ForeColor = AccentRed };
        miExit.Click += (_, _) => ExitApplication();

        menu.Items.AddRange(new ToolStripItem[]
        {
            miOpen, _miSummary, new ToolStripSeparator(),
            _miStartStop, miTestRoot, miFirewall, new ToolStripSeparator(), miExit
        });
        return menu;
    }

    /* ========================================================================
     * 极简 3 卡片浅色 Fluent 布局
     * ======================================================================== */

    private void BuildLayout()
    {
        var banner = BuildTopBanner();

        var scrollHost = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            BackColor = BgCanvas,
            Padding = new Padding(S(20), S(16), S(20), S(16))
        };

        var mainGrid = new TableLayoutPanel
        {
            ColumnCount = 1,
            RowCount = 3,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = BgCanvas,
            Margin = new Padding(0)
        };
        mainGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        mainGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        mainGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        mainGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        mainGrid.Controls.Add(BuildModeAndServiceCard(), 0, 0);
        mainGrid.Controls.Add(BuildPathsCard(), 0, 1);
        mainGrid.Controls.Add(BuildLogCard(), 0, 2);

        scrollHost.Controls.Add(mainGrid);
        Controls.Add(scrollHost);
        Controls.Add(banner);
    }

    private Control BuildTopBanner()
    {
        var host = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = SurfaceWhite,
            Padding = new Padding(S(20), S(12), S(20), S(13))
        };
        host.Paint += (_, e) =>
        {
            using var pen = new Pen(BorderHairline);
            e.Graphics.DrawLine(pen, 0, host.Height - 1, host.Width, host.Height - 1);
        };

        var tbl = new TableLayoutPanel
        {
            ColumnCount = 4,
            RowCount = 1,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = SurfaceWhite,
            Margin = new Padding(0)
        };
        tbl.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        tbl.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        tbl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        tbl.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        tbl.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var picBrand = new PictureBox
        {
            Image = BrandIconFactory.CreateBitmap(S(40), active: true, drawBadge: false),
            SizeMode = PictureBoxSizeMode.Zoom,
            Size = new Size(S(38), S(38)),
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 0, S(12), 0)
        };

        _statusPill = new PillBadge(S(14), S(6))
        {
            Text = "● 未启动",
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 0, S(14), 0)
        };
        _statusPill.SetStyle(SurfaceSubtle, BorderHairline, TextMuted);

        var infoStack = new TableLayoutPanel
        {
            ColumnCount = 1,
            RowCount = 2,
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = SurfaceWhite,
            Margin = new Padding(0, 0, S(12), 0)
        };
        infoStack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        infoStack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        infoStack.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _lblHeadline = new Label
        {
            Text = "局域网模式  |  配对码 000000",
            Font = new Font("Consolas", 10.2f, FontStyle.Bold),
            ForeColor = TextPrimary,
            AutoSize = true,
            AutoEllipsis = true,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, S(1), 0, S(2))
        };
        _lblSub = new Label
        {
            Text = "选择推送模式后点击开启，软件将自动常驻右下角托盘",
            Font = new Font("Microsoft YaHei UI", 8.3f),
            ForeColor = TextMuted,
            AutoSize = true,
            AutoEllipsis = true,
            Dock = DockStyle.Fill,
            Margin = new Padding(0)
        };
        infoStack.Controls.Add(_lblHeadline, 0, 0);
        infoStack.Controls.Add(_lblSub, 0, 1);

        var rightStats = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = SurfaceWhite,
            Anchor = AnchorStyles.Right,
            Margin = new Padding(0)
        };
        _lblTopAg = new Label { Text = "● 反重力 未启动", Font = new Font("Microsoft YaHei UI", 8.5f), ForeColor = TextMuted, AutoSize = true, Margin = new Padding(0, S(7), S(12), 0) };
        _lblTopCodex = new Label { Text = "● Codex 未启动", Font = new Font("Microsoft YaHei UI", 8.5f), ForeColor = TextMuted, AutoSize = true, Margin = new Padding(0, S(7), S(12), 0) };
        _lblTopExtra = new Label { Text = "已连手机 0 台", Font = new Font("Microsoft YaHei UI", 8.6f, FontStyle.Bold), ForeColor = AccentCobalt, AutoSize = true, Margin = new Padding(0, S(7), S(12), 0) };
        var btnCopy = CreateSecondaryButton("复制配对码", S(30));
        btnCopy.Margin = new Padding(0, S(3), 0, 0);
        btnCopy.Click += (_, _) => CopyCurrentPairingInfo();

        rightStats.Controls.AddRange(new Control[] { _lblTopAg, _lblTopCodex, _lblTopExtra, btnCopy });

        tbl.Controls.Add(picBrand, 0, 0);
        tbl.Controls.Add(_statusPill, 1, 0);
        tbl.Controls.Add(infoStack, 2, 0);
        tbl.Controls.Add(rightStats, 3, 0);
        host.Controls.Add(tbl);
        return host;
    }

    private RoundedCardPanel CreateCardShell(string title, string hint, out TableLayoutPanel contentGrid, out Label rightHintLabel)
    {
        var card = new RoundedCardPanel(S(11))
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(S(18), S(14), S(18), S(15)),
            Margin = new Padding(0, 0, 0, S(12))
        };

        contentGrid = new TableLayoutPanel
        {
            ColumnCount = 1,
            RowCount = 2,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = SurfaceWhite,
            Margin = new Padding(0)
        };
        contentGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        contentGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var headerRow = new TableLayoutPanel
        {
            ColumnCount = 2,
            RowCount = 1,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = SurfaceWhite,
            Margin = new Padding(0, 0, 0, S(11))
        };
        headerRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        headerRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        headerRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        headerRow.Controls.Add(new Label
        {
            Text = title,
            Font = new Font("Microsoft YaHei UI", 9.8f, FontStyle.Bold),
            ForeColor = TextPrimary,
            AutoSize = true,
            Margin = new Padding(0, 0, S(12), 0)
        }, 0, 0);

        rightHintLabel = new Label
        {
            Text = hint,
            Font = new Font("Microsoft YaHei UI", 8.4f),
            ForeColor = TextFaint,
            AutoSize = false,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleRight,
            AutoEllipsis = true,
            Margin = new Padding(0)
        };
        headerRow.Controls.Add(rightHintLabel, 1, 0);

        contentGrid.Controls.Add(headerRow, 0, 0);
        card.Controls.Add(contentGrid);
        return card;
    }

    private Control BuildModeAndServiceCard()
    {
        var card = CreateCardShell("推送模式与配对设置", "同 Wi-Fi 下手机自动扫描 IP 与端口，0 云流量", out var grid, out var hintLbl);
        _lblModeHint = hintLbl;

        grid.RowCount = 6;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 二选一切换栏
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 局域网行 / 云推送行容器
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 分隔线
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 复选框行
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 远程回复安全总开关行

        // 第 1 行：局域网模式 / 云推送模式 二选一切换器
        var modeBar = new TableLayoutPanel
        {
            ColumnCount = 2,
            RowCount = 1,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = SurfaceWhite,
            Margin = new Padding(0, 0, 0, S(13))
        };
        modeBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        modeBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        modeBar.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _modeSwitch = new ModeSegmentedControl(S(244), S(34), "局域网模式", "云推送模式")
        {
            Margin = new Padding(0, 0, S(14), 0)
        };
        _modeSwitch.SelectedIndexChanged += (_, _) =>
        {
            ApplyModeUi(_modeSwitch.SelectedIndex == 1 ? "cloud" : "lan");
            if (_selectedMode == "cloud") ScheduleAutoTokenCheck();
        };

        var modeNote = new Label
        {
            Text = "局域网模式：手机扫描自动直连（0 流量）   |   云推送模式：填写自建云中继地址与云配对码，外出 4G/5G 实时推送",
            Font = new Font("Microsoft YaHei UI", 8.2f),
            ForeColor = TextMuted,
            AutoSize = false,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true,
            Margin = new Padding(0)
        };
        modeBar.Controls.Add(_modeSwitch, 0, 0);
        modeBar.Controls.Add(modeNote, 1, 0);
        grid.Controls.Add(modeBar, 0, 1);

        // 第 2 行：两种模式的专属输入行（互斥显示）
        var modeHost = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = SurfaceWhite,
            Margin = new Padding(0)
        };

        _lanRow = BuildLanFormRow();
        _cloudRow = BuildCloudFormRow();
        _cloudRow.Visible = false;

        modeHost.Controls.Add(_cloudRow);
        modeHost.Controls.Add(_lanRow);
        grid.Controls.Add(modeHost, 0, 2);

        // 分隔线
        var divider = new Panel
        {
            Height = 1,
            Dock = DockStyle.Top,
            BackColor = Color.FromArgb(243, 244, 246),
            Margin = new Padding(0, S(13), 0, S(10))
        };
        grid.Controls.Add(divider, 0, 3);

        // 复选框行
        var checkFlow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Top,
            BackColor = SurfaceWhite,
            Margin = new Padding(0)
        };

        _chkAutoStart = new CheckBox
        {
            Text = "开机自动静默托盘监听",
            AutoSize = true,
            ForeColor = TextSecondary,
            BackColor = SurfaceWhite,
            Margin = new Padding(0, 0, S(22), 0),
            Cursor = Cursors.Hand
        };
        _chkAutoStart.CheckedChanged += (_, _) =>
        {
            if (_suppressAutoStartEvent) return;
            try
            {
                ConfigAndStore.SetAutoStartWithWindows(_chkAutoStart.Checked);
                _engine.Config.AutoStartWithWindows = _chkAutoStart.Checked;
                _engine.Store.SaveConfig(_engine.Config);
                AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] 已{(_chkAutoStart.Checked ? "开启" : "关闭")} Windows 开机静默托盘自启");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"设置开机自启失败：{ex.Message}", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };

        _chkMinimizeOnStart = new CheckBox
        {
            Text = "开启后自动隐藏到右下角",
            AutoSize = true,
            Checked = true,
            ForeColor = TextSecondary,
            BackColor = SurfaceWhite,
            Margin = new Padding(0, 0, S(22), 0),
            Cursor = Cursors.Hand
        };

        _chkNotifyAsk = new CheckBox
        {
            Text = "反重力提问等待（ask_question）时弹窗提醒手机",
            AutoSize = true,
            Checked = true,
            ForeColor = TextSecondary,
            BackColor = SurfaceWhite,
            Margin = new Padding(0),
            Cursor = Cursors.Hand
        };
        _chkNotifyAsk.CheckedChanged += (_, _) =>
        {
            _engine.Config.NotifyAskQuestion = _chkNotifyAsk.Checked;
            _engine.Store.SaveConfig(_engine.Config);
        };

        checkFlow.Controls.AddRange(new Control[] { _chkAutoStart, _chkMinimizeOnStart, _chkNotifyAsk });
        grid.Controls.Add(checkFlow, 0, 4);

        // 手机远程回复总开关行（运行中可随时热切换，无需重启监听）
        var replyRow = new TableLayoutPanel
        {
            ColumnCount = 3,
            RowCount = 1,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = SurfaceSubtle,
            Padding = new Padding(S(10), S(7), S(10), S(7)),
            Margin = new Padding(0, S(9), 0, 0)
        };
        replyRow.Paint += (_, e) =>
        {
            using var pen = new Pen(BorderHairline);
            e.Graphics.DrawRectangle(pen, 0, 0, replyRow.Width - 1, replyRow.Height - 1);
        };
        replyRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        replyRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        replyRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        replyRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _chkAllowRemoteReply = new CheckBox
        {
            Text = "允许手机远程回复会话（支持反重力与 Codex，云模式建议用 10 位以上云配对码）",
            AutoSize = true,
            Font = new Font("Microsoft YaHei UI", 8.6f, FontStyle.Bold),
            ForeColor = TextPrimary,
            BackColor = SurfaceSubtle,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, S(3), S(10), 0),
            Cursor = Cursors.Hand
        };
        _chkAllowRemoteReply.CheckedChanged += (_, _) =>
        {
            if (_suppressRemoteReplyEvent) return;
            _engine.SetAllowRemoteReply(_chkAllowRemoteReply.Checked);
            RefreshLiveUi();
        };

        _badgeReplyStatus = new PillBadge(S(11), S(5))
        {
            Text = "已关闭",
            Anchor = AnchorStyles.Right,
            Margin = new Padding(0, S(1), S(8), 0)
        };
        _badgeReplyStatus.SetStyle(SurfaceWhite, BorderHairline, TextMuted);

        _btnInstallAgPlugin = CreateSecondaryButton("部署反重力插件", S(28));
        _btnInstallAgPlugin.Anchor = AnchorStyles.Right;
        _btnInstallAgPlugin.Margin = new Padding(0);
        _btnInstallAgPlugin.Click += (_, _) =>
        {
            var (ok, msg) = _engine.InstallOrRepairAntigravityPlugin();
            RefreshLiveUi();
            MessageBox.Show(this, msg, ok ? "反重力回复插件已部署" : "部署失败",
                MessageBoxButtons.OK, ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        };

        replyRow.Controls.Add(_chkAllowRemoteReply, 0, 0);
        replyRow.Controls.Add(_badgeReplyStatus, 1, 0);
        replyRow.Controls.Add(_btnInstallAgPlugin, 2, 0);
        grid.Controls.Add(replyRow, 0, 5);

        return card;
    }

    private TableLayoutPanel BuildLanFormRow()
    {
        var formRow = new TableLayoutPanel
        {
            ColumnCount = 3,
            RowCount = 1,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = SurfaceWhite,
            Margin = new Padding(0)
        };
        formRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        formRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        formRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        formRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var portCol = CreateLabeledField("监听端口 (TCP)");
        _numPort = new RoundedNumericBox(S(102), S(34), 1024, 65535, 18765);
        portCol.Controls.Add(_numPort, 0, 1);
        portCol.Margin = new Padding(0, 0, S(14), 0);

        var pinCol = CreateLabeledField("局域网配对码");
        var pinRow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = SurfaceWhite,
            Margin = new Padding(0)
        };
        _txtPin = new RoundedTextBox(S(34), monospace: true)
        {
            Width = S(104),
            MaxLength = 12,
            Margin = new Padding(0, 0, S(6), 0)
        };
        _btnRandomPin = CreateSecondaryButton("随机", S(34));
        _btnRandomPin.Margin = new Padding(0);
        _btnRandomPin.Click += (_, _) => { _txtPin.Text = ConfigAndStore.GenerateRandomPin(); RefreshLiveUi(); };
        pinRow.Controls.AddRange(new Control[] { _txtPin, _btnRandomPin });
        pinCol.Controls.Add(pinRow, 0, 1);
        pinCol.Margin = new Padding(0, 0, S(16), 0);

        var btnCol = CreateLabeledField(" ");
        var btnFlow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = SurfaceWhite,
            Margin = new Padding(0)
        };

        _btnLanStart = CreatePrimaryButton("开启监听并最小化到托盘", S(34));
        _btnLanStart.Margin = new Padding(0, 0, S(8), 0);
        _btnLanStart.Click += async (_, _) => await StartMonitoringAsync(minimizeAfterStart: _chkMinimizeOnStart.Checked, showBalloon: true);

        _btnLanStop = CreateSecondaryButton("停止", S(34));
        _btnLanStop.Enabled = false;
        _btnLanStop.Margin = new Padding(0, 0, S(8), 0);
        _btnLanStop.Click += (_, _) => StopMonitoring();

        _btnLanTest = CreateSecondaryButton("测试弹窗", S(34));
        _btnLanTest.Margin = new Padding(0, 0, S(8), 0);
        _btnLanTest.Click += (_, _) => SendTestPushFromUi("antigravity", "completed");

        _btnFirewall = CreateSecondaryButton("放行防火墙", S(34));
        _btnFirewall.Margin = new Padding(0);
        _btnFirewall.Click += (_, _) => RunFirewallAllow();

        btnFlow.Controls.AddRange(new Control[] { _btnLanStart, _btnLanStop, _btnLanTest, _btnFirewall });
        btnCol.Controls.Add(btnFlow, 0, 1);

        formRow.Controls.Add(portCol, 0, 0);
        formRow.Controls.Add(pinCol, 1, 0);
        formRow.Controls.Add(btnCol, 2, 0);
        return formRow;
    }

    private TableLayoutPanel BuildCloudFormRow()
    {
        var formRow = new TableLayoutPanel
        {
            ColumnCount = 3,
            RowCount = 1,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = SurfaceWhite,
            Margin = new Padding(0)
        };
        formRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        formRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        formRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        formRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var urlCol = CreateLabeledField("自建云中继服务器地址");
        urlCol.Dock = DockStyle.Fill;
        _txtCloudUrl = new RoundedTextBox(S(34), monospace: false)
        {
            Dock = DockStyle.Fill,
            MinimumSize = new Size(S(180), S(34)),
            MaxLength = 240,
            PlaceholderText = "例如 http://你的服务器IP:18767",
            Margin = new Padding(0)
        };
        _txtCloudUrl.TextChanged += (_, _) => ScheduleAutoTokenCheck();
        urlCol.Controls.Add(_txtCloudUrl, 0, 1);
        urlCol.Margin = new Padding(0, 0, S(12), 0);

        var codeCol = CreateLabeledField("云配对码（与手机一致）");
        var codeRow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = SurfaceWhite,
            Margin = new Padding(0)
        };

        _txtCloudToken = new RoundedTextBox(S(34), monospace: true)
        {
            Width = S(132),
            MaxLength = 64,
            PlaceholderText = "6 位以上密钥",
            Margin = new Padding(0, 0, S(6), 0)
        };
        _txtCloudToken.TextChanged += (_, _) => ScheduleAutoTokenCheck();

        _btnCloudRandom = CreateSecondaryButton("随机", S(34));
        _btnCloudRandom.Margin = new Padding(0, 0, S(6), 0);
        _btnCloudRandom.Click += (_, _) =>
        {
            _txtCloudToken.Text = ConfigAndStore.GenerateRandomRelayCode(10);
            _ = VerifyCloudTokenNowAsync(showPopupOnConflict: false);
        };

        _btnCloudCheck = CreateSecondaryButton("校验", S(34));
        _btnCloudCheck.Margin = new Padding(0);
        _btnCloudCheck.Click += async (_, _) => await VerifyCloudTokenNowAsync(showPopupOnConflict: true);

        codeRow.Controls.AddRange(new Control[] { _txtCloudToken, _btnCloudRandom, _btnCloudCheck });
        codeCol.Controls.Add(codeRow, 0, 1);
        codeCol.Margin = new Padding(0, 0, S(12), 0);

        var btnCol = CreateLabeledField(" ");
        var btnFlow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = SurfaceWhite,
            Margin = new Padding(0)
        };

        _btnCloudStart = CreatePrimaryButton("开启云推送", S(34));
        _btnCloudStart.Margin = new Padding(0, 0, S(6), 0);
        _btnCloudStart.Click += async (_, _) => await StartMonitoringAsync(minimizeAfterStart: _chkMinimizeOnStart.Checked, showBalloon: true);

        _btnCloudStop = CreateSecondaryButton("停止", S(34));
        _btnCloudStop.Enabled = false;
        _btnCloudStop.Margin = new Padding(0, 0, S(6), 0);
        _btnCloudStop.Click += (_, _) => StopMonitoring();

        _btnCloudTest = CreateSecondaryButton("测试弹窗", S(34));
        _btnCloudTest.Margin = new Padding(0);
        _btnCloudTest.Click += (_, _) => SendTestPushFromUi("antigravity", "completed");

        btnFlow.Controls.AddRange(new Control[] { _btnCloudStart, _btnCloudStop, _btnCloudTest });
        btnCol.Controls.Add(btnFlow, 0, 1);

        formRow.Controls.Add(urlCol, 0, 0);
        formRow.Controls.Add(codeCol, 1, 0);
        formRow.Controls.Add(btnCol, 2, 0);
        return formRow;
    }

    private Control BuildPathsCard()
    {
        var card = CreateCardShell("数据目录", "换电脑自动识别当前系统用户目录，仅迁移过路径时需手动修改", out var grid, out _);
        grid.RowCount = 2;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var tbl = new TableLayoutPanel
        {
            ColumnCount = 5,
            RowCount = 2,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = SurfaceWhite,
            Margin = new Padding(0)
        };
        tbl.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        tbl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        tbl.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        tbl.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        tbl.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        tbl.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        tbl.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var lblAg = new Label { Text = "反重力目录", Font = new Font("Microsoft YaHei UI", 8.8f, FontStyle.Bold), ForeColor = TextSecondary, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, S(12), S(10)) };
        _txtAgPath = new RoundedTextBox(S(34), monospace: false) { Dock = DockStyle.Fill, Margin = new Padding(0, 0, S(8), S(10)) };
        _txtAgPath.TextChanged += (_, _) => RefreshPathIndicators();
        _badgeAgPath = new PillBadge(S(11), S(5)) { Text = "自动识别", Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, S(8), S(10)) };
        _btnAgBrowse = CreateSecondaryButton("浏览", S(34));
        _btnAgBrowse.Margin = new Padding(0, 0, S(6), S(10));
        _btnAgBrowse.Click += (_, _) => BrowseFolderInto(_txtAgPath, "选择反重力 brain 数据目录");
        _btnAgReset = CreateSecondaryButton("重置", S(34));
        _btnAgReset.Margin = new Padding(0, 0, 0, S(10));
        _btnAgReset.Click += (_, _) => _txtAgPath.Text = "";

        var lblCdx = new Label { Text = "Codex 目录", Font = new Font("Microsoft YaHei UI", 8.8f, FontStyle.Bold), ForeColor = TextSecondary, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, S(12), 0) };
        _txtCodexPath = new RoundedTextBox(S(34), monospace: false) { Dock = DockStyle.Fill, Margin = new Padding(0, 0, S(8), 0) };
        _txtCodexPath.TextChanged += (_, _) => RefreshPathIndicators();
        _badgeCodexPath = new PillBadge(S(11), S(5)) { Text = "自动识别", Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, S(8), 0) };
        _btnCodexBrowse = CreateSecondaryButton("浏览", S(34));
        _btnCodexBrowse.Margin = new Padding(0, 0, S(6), 0);
        _btnCodexBrowse.Click += (_, _) => BrowseFolderInto(_txtCodexPath, "选择 Codex 数据目录（.codex）");
        _btnCodexReset = CreateSecondaryButton("重置", S(34));
        _btnCodexReset.Margin = new Padding(0);
        _btnCodexReset.Click += (_, _) => _txtCodexPath.Text = "";

        tbl.Controls.Add(lblAg, 0, 0);
        tbl.Controls.Add(_txtAgPath, 1, 0);
        tbl.Controls.Add(_badgeAgPath, 2, 0);
        tbl.Controls.Add(_btnAgBrowse, 3, 0);
        tbl.Controls.Add(_btnAgReset, 4, 0);

        tbl.Controls.Add(lblCdx, 0, 1);
        tbl.Controls.Add(_txtCodexPath, 1, 1);
        tbl.Controls.Add(_badgeCodexPath, 2, 1);
        tbl.Controls.Add(_btnCodexBrowse, 3, 1);
        tbl.Controls.Add(_btnCodexReset, 4, 1);

        grid.Controls.Add(tbl, 0, 1);
        return card;
    }

    private Control BuildLogCard()
    {
        var card = CreateCardShell("运行日志", "仅保留最近 150 条", out var grid, out _);
        grid.RowCount = 2;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var logWrap = new RoundedContainerPanel(S(8), SurfaceSubtle, BorderHairline)
        {
            Dock = DockStyle.Top,
            Height = S(116),
            Padding = new Padding(S(10), S(8), S(8), S(8)),
            Margin = new Padding(0)
        };
        _txtLog = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BorderStyle = BorderStyle.None,
            Dock = DockStyle.Fill,
            BackColor = SurfaceSubtle,
            ForeColor = TextSecondary,
            Font = new Font("Consolas", 8.8f)
        };
        logWrap.Controls.Add(_txtLog);
        grid.Controls.Add(logWrap, 0, 1);
        return card;
    }

    private TableLayoutPanel CreateLabeledField(string labelText)
    {
        var col = new TableLayoutPanel
        {
            ColumnCount = 1,
            RowCount = 2,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = SurfaceWhite,
            Margin = new Padding(0)
        };
        col.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        col.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        col.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        col.Controls.Add(new Label
        {
            Text = labelText,
            AutoSize = true,
            ForeColor = TextMuted,
            Font = new Font("Microsoft YaHei UI", 8.2f),
            Margin = new Padding(0, 0, 0, S(5))
        }, 0, 0);
        return col;
    }

    private RoundedButton CreatePrimaryButton(string text, int height)
    {
        var font = new Font("Microsoft YaHei UI", 8.8f, FontStyle.Bold);
        var measured = TextRenderer.MeasureText(text, font);
        return new RoundedButton(S(8))
        {
            Text = text,
            Font = font,
            Size = new Size(measured.Width + S(26), height),
            FillColor = AccentCobalt,
            HoverColor = AccentCobaltHover,
            BorderColor = AccentCobalt,
            TextColor = Color.White
        };
    }

    private RoundedButton CreateSecondaryButton(string text, int height)
    {
        var font = new Font("Microsoft YaHei UI", 8.6f, FontStyle.Regular);
        var measured = TextRenderer.MeasureText(text, font);
        return new RoundedButton(S(8))
        {
            Text = text,
            Font = font,
            Size = new Size(Math.Max(S(54), measured.Width + S(20)), height),
            FillColor = SurfaceWhite,
            HoverColor = SurfaceDisabled,
            BorderColor = BorderInput,
            TextColor = TextSecondary
        };
    }

    /* ========================================================================
     * 业务交互逻辑
     * ======================================================================== */

    private void ApplyModeUi(string mode)
    {
        _selectedMode = string.Equals(mode, "cloud", StringComparison.OrdinalIgnoreCase) ? "cloud" : "lan";
        bool isCloud = _selectedMode == "cloud";
        _modeSwitch.SelectedIndex = isCloud ? 1 : 0;
        _lanRow.Visible = !isCloud;
        _cloudRow.Visible = isCloud;

        if (!_engine.IsRunning)
        {
            _lblModeHint.Text = isCloud
                ? "请填写您自建的云中继地址与云配对码（支持多用户防重校验）"
                : "同 Wi-Fi 下手机扫描局域网即可自动获取 IP 与端口";
            _lblModeHint.ForeColor = TextFaint;
        }
        RefreshLiveUi();
    }

    private void LoadConfigToUi()
    {
        var cfg = _engine.Config;
        _numPort.Value = Math.Clamp(cfg.Port, 1024, 65535);
        _txtPin.Text = cfg.Pin;
        _txtCloudUrl.Text = cfg.CloudRelay.Url;
        _txtCloudToken.Text = cfg.CloudRelay.Token;

        // 公开预览只显示示例路径，不带出本机用户名或自定义目录。
        bool preview = !string.IsNullOrEmpty(_captureUiPath);
        _txtAgPath.PlaceholderText = preview ? @"C:\Users\Demo\.gemini\antigravity\brain" : MonitorHelpers.DefaultAntigravityBrainDir();
        _txtAgPath.Text = cfg.AntigravityBrainDir;

        _txtCodexPath.PlaceholderText = preview ? @"C:\Users\Demo\.codex" : MonitorHelpers.DefaultCodexHomeDir();
        _txtCodexPath.Text = cfg.CodexHomeDir;

        _suppressAutoStartEvent = true;
        _chkAutoStart.Checked = !preview && ConfigAndStore.IsAutoStartRegistered();
        _suppressAutoStartEvent = false;

        _chkMinimizeOnStart.Checked = cfg.MinimizeOnStart;
        _chkNotifyAsk.Checked = cfg.NotifyAskQuestion;

        _suppressRemoteReplyEvent = true;
        _chkAllowRemoteReply.Checked = cfg.AllowRemoteReply;
        _suppressRemoteReplyEvent = false;

        ApplyModeUi(cfg.PushMode);
        RefreshPathIndicators();
    }

    private AppConfig ReadConfigFromUi() => new()
    {
        PushMode = _selectedMode,
        Port = (int)_numPort.Value,
        UdpPort = _engine.Config.UdpPort > 0 ? _engine.Config.UdpPort : 18766,
        Pin = _txtPin.Text.Trim(),
        PcId = string.IsNullOrWhiteSpace(_engine.Config.PcId) ? Guid.NewGuid().ToString("N") : _engine.Config.PcId,
        AntigravityBrainDir = _txtAgPath.Text.Trim(),
        CodexHomeDir = _txtCodexPath.Text.Trim(),
        AutoStartWithWindows = _chkAutoStart.Checked,
        NotifyAskQuestion = _chkNotifyAsk.Checked,
        MinimizeOnStart = _chkMinimizeOnStart.Checked,
        AllowRemoteReply = _chkAllowRemoteReply.Checked,
        CloudRelay = new CloudRelayConfig
        {
            Enabled = _selectedMode == "cloud",
            Url = MonitorHelpers.NormalizeCloudRelayUrl(_txtCloudUrl.Text),
            Token = _txtCloudToken.Text.Trim()
        }
    };

    private void ScheduleAutoTokenCheck()
    {
        _tokenCheckCts?.Cancel();
        _tokenCheckCts?.Dispose();
        _tokenCheckCts = null;

        if (_engine.IsRunning || _selectedMode != "cloud") return;
        var url = MonitorHelpers.NormalizeCloudRelayUrl(_txtCloudUrl.Text);
        var token = _txtCloudToken.Text.Trim();
        if (!MonitorHelpers.IsValidHttpUrl(url) || string.IsNullOrEmpty(token)) return;

        var cts = new CancellationTokenSource();
        _tokenCheckCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(600, cts.Token);
                if (IsDisposed || cts.IsCancellationRequested) return;
                BeginInvoke(() =>
                {
                    if (!_engine.IsRunning && _selectedMode == "cloud")
                    {
                        _lblModeHint.Text = "● 正在校验云配对码是否重复…";
                        _lblModeHint.ForeColor = AccentCobalt;
                    }
                });
                var result = await _engine.CheckCloudTokenAsync(url, token, cts.Token);
                if (IsDisposed || cts.IsCancellationRequested) return;
                BeginInvoke(() => ApplyTokenCheckFeedback(result));
            }
            catch (OperationCanceledException) { }
        });
    }

    private async Task<TokenCheckResult?> VerifyCloudTokenNowAsync(bool showPopupOnConflict)
    {
        if (_selectedMode != "cloud") return null;
        var url = MonitorHelpers.NormalizeCloudRelayUrl(_txtCloudUrl.Text);
        var token = _txtCloudToken.Text.Trim();
        if (!MonitorHelpers.IsValidHttpUrl(url))
        {
            _lblModeHint.Text = "● 请先填写有效的自建云中继地址（例如 http://IP:18767）";
            _lblModeHint.ForeColor = AccentAmberText;
            if (showPopupOnConflict)
            {
                MessageBox.Show(this, "请先填写有效的云中继服务器地址（例如 http://你的服务器IP:18767 或 https://relay.example.com）。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            return null;
        }

        _lblModeHint.Text = "● 正在校验云配对码…";
        _lblModeHint.ForeColor = AccentCobalt;
        var result = await _engine.CheckCloudTokenAsync(url, token);
        ApplyTokenCheckFeedback(result);

        if (showPopupOnConflict && result.Conflict)
        {
            MessageBox.Show(
                this,
                $"{result.Message}\n\n请修改云配对码，或点击「随机」生成一个新的专属云配对码。",
                "云配对码重复冲突",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
        return result;
    }

    private void ApplyTokenCheckFeedback(TokenCheckResult result)
    {
        if (_engine.IsRunning || _selectedMode != "cloud") return;
        if (result.Conflict)
        {
            _lblModeHint.Text = string.IsNullOrEmpty(result.OwnerHost)
                ? "● 云配对码重复！已被其他电脑占用，请修改"
                : $"● 云配对码重复！已被「{result.OwnerHost}」占用，请修改";
            _lblModeHint.ForeColor = AccentRed;
        }
        else if (result.Available)
        {
            _lblModeHint.Text = result.OwnedBySelf
                ? "● 云配对码已绑定本机，可使用"
                : "● 云配对码未被占用，可使用";
            _lblModeHint.ForeColor = AccentGreenText;
        }
        else
        {
            _lblModeHint.Text = $"● {MonitorHelpers.FirstLine(result.Message, 30)}";
            _lblModeHint.ForeColor = AccentAmberText;
        }
    }

    private void RefreshPathIndicators()
    {
        var agDir = string.IsNullOrWhiteSpace(_txtAgPath.Text)
            ? MonitorHelpers.DefaultAntigravityBrainDir()
            : _txtAgPath.Text.Trim();
        bool agOk = !string.IsNullOrEmpty(_captureUiPath) || Directory.Exists(agDir);
        _badgeAgPath.Text = agOk ? (string.IsNullOrWhiteSpace(_txtAgPath.Text) ? "自动识别" : "路径有效") : "未找到";
        _badgeAgPath.SetStyle(
            agOk ? AccentGreenSoft : AccentAmberSoft,
            agOk ? AccentGreenBorder : AccentAmberBorder,
            agOk ? AccentGreenText : AccentAmberText);

        var cdxDir = string.IsNullOrWhiteSpace(_txtCodexPath.Text)
            ? MonitorHelpers.DefaultCodexHomeDir()
            : _txtCodexPath.Text.Trim();
        bool cdxOk = !string.IsNullOrEmpty(_captureUiPath) || Directory.Exists(cdxDir);
        _badgeCodexPath.Text = cdxOk ? (string.IsNullOrWhiteSpace(_txtCodexPath.Text) ? "自动识别" : "路径有效") : "未找到";
        _badgeCodexPath.SetStyle(
            cdxOk ? AccentGreenSoft : AccentAmberSoft,
            cdxOk ? AccentGreenBorder : AccentAmberBorder,
            cdxOk ? AccentGreenText : AccentAmberText);
    }

    private void BrowseFolderInto(RoundedTextBox target, string description)
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = description,
            UseDescriptionForTitle = true,
            InitialDirectory = Directory.Exists(target.Text)
                ? target.Text
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
            target.Text = dlg.SelectedPath;
    }

    private async Task StartMonitoringAsync(bool minimizeAfterStart, bool showBalloon)
    {
        var prevCloudUrl = _engine.Config.CloudRelay.Url;
        var prevCloudToken = _engine.Config.CloudRelay.Token;
        var prevCloudEnabled = _engine.Config.CloudRelay.Enabled;
        var cfg = ReadConfigFromUi();

        if (cfg.PushMode == "cloud")
        {
            if (!MonitorHelpers.IsValidHttpUrl(cfg.CloudRelay.Url))
            {
                MessageBox.Show(
                    this,
                    "请先填写您自建的云中继服务器地址（例如 http://你的服务器IP:18767 或 https://relay.example.com）。\n\n如果手机和电脑在同一个 Wi-Fi 下，可直接切回「局域网模式」，无需云服务器。",
                    "请填写云中继地址",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return;
            }
            if (string.IsNullOrEmpty(cfg.CloudRelay.Token) || cfg.CloudRelay.Token.Length < 6)
            {
                MessageBox.Show(this, "请填写至少 6 位的云配对码（或点击「随机」生成）。", "云配对码无效", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            _txtCloudUrl.Text = cfg.CloudRelay.Url;
            _btnCloudStart.Enabled = false;
            var check = await VerifyCloudTokenNowAsync(showPopupOnConflict: false);
            if (check != null && check.Conflict)
            {
                _btnCloudStart.Enabled = true;
                MessageBox.Show(
                    this,
                    $"无法开启云推送：{check.Message}\n\n请修改为其他云配对码（或点击「随机」重新生成）后再开启。",
                    "云配对码已被占用",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return;
            }
            if (check != null && check.Reachable && !check.Available)
            {
                _btnCloudStart.Enabled = true;
                MessageBox.Show(this, $"云配对码校验未通过：{check.Message}", "校验失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
        }

        _btnLanStart.Enabled = false;
        _btnCloudStart.Enabled = false;

        try
        {
            // 若更换了云配对码/服务器或切回局域网模式，自动释放旧云配对码占用
            if (prevCloudEnabled && !string.IsNullOrEmpty(prevCloudUrl) && !string.IsNullOrEmpty(prevCloudToken) &&
                (cfg.PushMode != "cloud" ||
                 !string.Equals(prevCloudToken, cfg.CloudRelay.Token, StringComparison.Ordinal) ||
                 !string.Equals(prevCloudUrl, cfg.CloudRelay.Url, StringComparison.OrdinalIgnoreCase)))
            {
                _ = _engine.ReleaseOldCloudTokenAsync(prevCloudUrl, prevCloudToken);
            }

            await _engine.StartAsync(cfg);
            RefreshLiveUi();
            if (minimizeAfterStart)
            {
                HideToTray(showBalloon: showBalloon);
            }
        }
        catch (Exception ex)
        {
            RefreshLiveUi();
            MessageBox.Show(
                this,
                $"启动监听失败（端口 {cfg.Port} 可能被占用）：\n\n{ex.Message}\n\n请更换端口或关闭占用进程后重试。",
                "启动失败",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }

    private void StopMonitoring()
    {
        _engine.Stop();
        RefreshLiveUi();
    }

    private void SendTestPushFromUi(string source, string status)
    {
        if (!_engine.IsRunning)
        {
            MessageBox.Show(this, "请先开启监听后再发送测试通知。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        _engine.TriggerTestPush(source, status: status);
    }

    private void RunFirewallAllow()
    {
        int tcpPort = (int)_numPort.Value;
        int udpPort = _engine.Config.UdpPort > 0 ? _engine.Config.UdpPort : 18766;
        var (ok, msg) = ConfigAndStore.AllowFirewallPortsElevated(tcpPort, udpPort);
        AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] {msg}");
        MessageBox.Show(
            this,
            ok ? msg + "\n（若电脑安装了火绒/360，如弹窗请允许本程序局域网通信）" : msg,
            ok ? "防火墙已放行" : "防火墙设置",
            MessageBoxButtons.OK,
            ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }

    private void CopyCurrentPairingInfo()
    {
        bool isCloud = _engine.IsRunning ? _engine.IsCloudMode : (_selectedMode == "cloud");
        string code = isCloud
            ? (_engine.IsRunning ? _engine.Config.CloudRelay.Token : _txtCloudToken.Text.Trim())
            : (_engine.IsRunning ? _engine.Config.Pin : _txtPin.Text.Trim());
        if (string.IsNullOrEmpty(code)) return;
        try
        {
            Clipboard.SetText(code);
            AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] 已复制{(isCloud ? "云配对码" : "局域网配对码")}：{code}");
        }
        catch { }
    }

    private void AppendLogThreadSafe(string line)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(() => AppendLogThreadSafe(line)); return; }
        _logLines.Enqueue(line);
        while (_logLines.Count > MaxLogLines) _logLines.Dequeue();
        _txtLog.Text = string.Join(Environment.NewLine, _logLines);
        _txtLog.SelectionStart = _txtLog.TextLength;
        _txtLog.ScrollToCaret();
    }

    private void RefreshLiveUiThreadSafe()
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(RefreshLiveUi); return; }
        RefreshLiveUi();
    }

    private void RefreshLiveUi()
    {
        bool running = _engine.IsRunning;
        bool isCloud = running ? _engine.IsCloudMode : (_selectedMode == "cloud");
        var ips = MonitorHelpers.GetLanIPs();
        // 文档截图使用保留示例地址，正常运行仍使用当前网卡。
        var primaryIp = !string.IsNullOrEmpty(_captureUiPath) ? "192.0.2.10" : ips.Count > 0 ? ips[0] : "127.0.0.1";
        int port = running ? _engine.Config.Port : (int)_numPort.Value;
        string lanPin = running ? _engine.Config.Pin : _txtPin.Text.Trim();
        string cloudCode = running ? _engine.Config.CloudRelay.Token : _txtCloudToken.Text.Trim();

        // 运行期间锁定配置，停止后可任意切换模式与修改
        _modeSwitch.Enabled = !running;
        _numPort.Enabled = !running;
        _txtPin.Enabled = !running;
        _btnRandomPin.Enabled = !running;
        _txtCloudUrl.Enabled = !running;
        _txtCloudToken.Enabled = !running;
        _btnCloudRandom.Enabled = !running;
        _btnCloudCheck.Enabled = !running;
        _txtAgPath.Enabled = !running;
        _btnAgBrowse.Enabled = !running;
        _btnAgReset.Enabled = !running;
        _txtCodexPath.Enabled = !running;
        _btnCodexBrowse.Enabled = !running;
        _btnCodexReset.Enabled = !running;

        _btnLanStart.Enabled = !running;
        _btnLanStop.Enabled = running;
        _btnLanTest.Enabled = running;
        _btnCloudStart.Enabled = !running;
        _btnCloudStop.Enabled = running;
        _btnCloudTest.Enabled = running;

        // 更新手机远程回复状态徽章
        var rrCap = _engine.GetRemoteReplyCapability();
        if (!rrCap.Enabled)
        {
            _badgeReplyStatus.Text = "回复已关闭";
            _badgeReplyStatus.SetStyle(SurfaceWhite, BorderHairline, TextMuted);
        }
        else if (rrCap.AntigravityReady && rrCap.CodexReady)
        {
            _badgeReplyStatus.Text = "反重力 + Codex 均就绪";
            _badgeReplyStatus.SetStyle(AccentGreenSoft, AccentGreenBorder, AccentGreenText);
        }
        else if (rrCap.AntigravityReady)
        {
            _badgeReplyStatus.Text = "仅反重力就绪";
            _badgeReplyStatus.SetStyle(AccentAmberSoft, AccentAmberBorder, AccentAmberText);
        }
        else if (rrCap.CodexReady)
        {
            _badgeReplyStatus.Text = "仅 Codex 就绪（反重力未连）";
            _badgeReplyStatus.SetStyle(AccentAmberSoft, AccentAmberBorder, AccentAmberText);
        }
        else
        {
            _badgeReplyStatus.Text = "通道未就绪";
            _badgeReplyStatus.SetStyle(AccentAmberSoft, AccentAmberBorder, AccentAmberText);
        }

        if (isCloud)
        {
            _lblHeadline.Text = $"云推送模式  |  云配对码 {cloudCode}";
        }
        else
        {
            _lblHeadline.Text = $"{primaryIp} : {port}  |  配对码 {lanPin}";
        }

        if (running)
        {
            var ag = _engine.GetAntigravityStatus();
            var cdx = _engine.GetCodexStatus();
            var cloud = _engine.GetCloudStatus();

            _lblTopAg.Text = ag.Connected ? $"● 反重力 在线 ({ag.ActiveCount})" : "● 反重力 未就绪";
            _lblTopAg.ForeColor = ag.Connected ? AccentGreenText : AccentAmberText;

            _lblTopCodex.Text = cdx.Connected ? $"● Codex 在线 ({cdx.ActiveCount})" : "● Codex 未就绪";
            _lblTopCodex.ForeColor = cdx.Connected ? AccentGreenText : AccentAmberText;

            if (isCloud)
            {
                _statusPill.Text = "● 云推送中";
                _statusPill.SetStyle(AccentCobaltSoft, AccentCobaltBorder, AccentCobalt);
                _lblSub.Text = "外出 4G/5G 实时推送已开启 · 手机端填相同自建云中继地址与云配对码即可";
                _lblTopExtra.Text = cloud.Connected ? $"云端已同步 · {cloud.TrafficKB} KB" : "正在同步云端…";
                _lblTopExtra.ForeColor = cloud.Connected ? AccentGreenText : AccentAmberText;

                _lblModeHint.Text = cloud.Connected
                    ? $"● 云推送已在线 · 手机 {cloud.RemoteClients} 台 · 累计 {cloud.TrafficKB} KB"
                    : (string.IsNullOrEmpty(cloud.LastError) ? "● 正在连接云推送服务…" : $"● 异常：{MonitorHelpers.FirstLine(cloud.LastError, 26)}");
                _lblModeHint.ForeColor = cloud.Connected ? AccentGreenText : AccentAmberText;

                _miSummary.Text = $"云推送 · 云配对码 {cloudCode}（点击复制）";
                var tip = $"AI会话哨兵 · 云推送中\n云配对码:{cloudCode} 累计:{cloud.TrafficKB}KB";
                _trayIcon.Text = tip.Length > 63 ? tip[..63] : tip;
            }
            else
            {
                _statusPill.Text = "● 局域网监听中";
                _statusPill.SetStyle(AccentGreenSoft, AccentGreenBorder, AccentGreenText);
                _lblSub.Text = $"同 Wi-Fi 直连已就绪（0 云流量）· 手机扫描局域网自动获取 IP 与端口";
                _lblTopExtra.Text = $"已连手机 {_engine.ConnectedClients} 台";
                _lblTopExtra.ForeColor = AccentCobalt;

                _lblModeHint.Text = $"● 局域网监听中 · 已连手机 {_engine.ConnectedClients} 台（0 云流量）";
                _lblModeHint.ForeColor = AccentGreenText;

                _miSummary.Text = $"局域网 · 配对码 {lanPin}（点击复制）";
                var tip = $"AI会话哨兵 · 局域网监听中\n{primaryIp}:{port} 配对码:{lanPin}";
                _trayIcon.Text = tip.Length > 63 ? tip[..63] : tip;
            }

            _trayIcon.Icon = _trayRunningIcon;
            _miStartStop.Text = "停止监听";
        }
        else
        {
            _statusPill.Text = "● 未启动";
            _statusPill.SetStyle(SurfaceSubtle, BorderHairline, TextMuted);
            _lblSub.Text = isCloud
                ? "请填写自建云中继地址与云配对码，开启后自动常驻右下角托盘"
                : "点击「开启监听」后自动常驻右下角托盘，手机端扫描局域网自动连上";

            _lblTopAg.Text = "● 反重力 未启动";
            _lblTopAg.ForeColor = TextMuted;
            _lblTopCodex.Text = "● Codex 未启动";
            _lblTopCodex.ForeColor = TextMuted;
            _lblTopExtra.Text = isCloud ? "云推送待启动" : "已连手机 0 台";
            _lblTopExtra.ForeColor = TextMuted;

            _trayIcon.Icon = _trayStoppedIcon;
            _trayIcon.Text = "AI 会话哨兵 - 未启动监听";
            _miSummary.Text = isCloud ? $"未启动（云配对码 {cloudCode}）" : $"未启动（局域网配对码 {lanPin}）";
            _miStartStop.Text = "开启监听";
        }
    }

    /* ========================================================================
     * 自绘 Fluent 浅色圆角组件（分段切换器 / 卡片 / 输入框 / 胶囊 / 按钮 / 菜单）
     * ======================================================================== */

    private sealed class ModeSegmentedControl : Control
    {
        private readonly string _leftText;
        private readonly string _rightText;
        private int _selectedIndex;

        public event EventHandler? SelectedIndexChanged;

        public int SelectedIndex
        {
            get => _selectedIndex;
            set
            {
                int next = value == 1 ? 1 : 0;
                if (_selectedIndex == next) return;
                _selectedIndex = next;
                Invalidate();
                SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public ModeSegmentedControl(int width, int height, string leftText, string rightText)
        {
            _leftText = leftText;
            _rightText = rightText;
            Size = new Size(width, height);
            DoubleBuffered = true;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.Selectable, true);
            BackColor = SurfaceWhite;
            Font = new Font("Microsoft YaHei UI", 8.8f, FontStyle.Bold);
            Cursor = Cursors.Hand;
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            Invalidate();
            base.OnEnabledChanged(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (Enabled && e.Button == MouseButtons.Left)
            {
                SelectedIndex = e.X < Width / 2 ? 0 : 1;
            }
            base.OnMouseDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.Clear(SurfaceWhite);

            var outer = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            using var trackPath = BrandIconFactory.CreateRoundedRect(outer.X, outer.Y, outer.Width, outer.Height, 9f);
            using var trackBrush = new SolidBrush(SegTrackBg);
            e.Graphics.FillPath(trackBrush, trackPath);

            float pad = 3f;
            float halfW = (Width - pad * 2f) / 2f;
            float segX = _selectedIndex == 0 ? pad : pad + halfW;
            var activeRect = new RectangleF(segX, pad, halfW, Height - pad * 2f);
            using var activePath = BrandIconFactory.CreateRoundedRect(activeRect.X, activeRect.Y, activeRect.Width, activeRect.Height, 7f);
            using var activeBrush = new SolidBrush(SurfaceWhite);
            using var activePen = new Pen(BorderHairline, 1f);
            e.Graphics.FillPath(activeBrush, activePath);
            e.Graphics.DrawPath(activePen, activePath);

            var leftRect = new Rectangle((int)pad, (int)pad, (int)halfW, Height - (int)(pad * 2));
            var rightRect = new Rectangle((int)(pad + halfW), (int)pad, (int)halfW, Height - (int)(pad * 2));

            Color activeFg = Enabled ? AccentCobalt : TextMuted;
            Color idleFg = Enabled ? TextMuted : TextFaint;

            TextRenderer.DrawText(e.Graphics, _leftText, Font, leftRect, _selectedIndex == 0 ? activeFg : idleFg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            TextRenderer.DrawText(e.Graphics, _rightText, Font, rightRect, _selectedIndex == 1 ? activeFg : idleFg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }
    }

    private sealed class RoundedCardPanel : Panel
    {
        private readonly float _radius;
        public RoundedCardPanel(float radius) { _radius = radius; DoubleBuffered = true; BackColor = SurfaceWhite; }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.Clear(BgCanvas);
            using var path = BrandIconFactory.CreateRoundedRect(0.5f, 0.5f, Width - 1.5f, Height - 1.5f, _radius);
            using var fill = new SolidBrush(SurfaceWhite);
            using var border = new Pen(BorderHairline, 1f);
            e.Graphics.FillPath(fill, path);
            e.Graphics.DrawPath(border, path);
        }
    }

    private sealed class RoundedContainerPanel : Panel
    {
        private readonly float _radius;
        private readonly Color _fill, _border;
        public RoundedContainerPanel(float radius, Color fill, Color border) { _radius = radius; _fill = fill; _border = border; DoubleBuffered = true; BackColor = fill; }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.Clear(SurfaceWhite);
            using var path = BrandIconFactory.CreateRoundedRect(0.5f, 0.5f, Width - 1.5f, Height - 1.5f, _radius);
            using var fb = new SolidBrush(_fill);
            using var pen = new Pen(_border, 1f);
            e.Graphics.FillPath(fb, path);
            e.Graphics.DrawPath(pen, path);
        }
    }

    private sealed class RoundedTextBox : Panel
    {
        private readonly TextBox _inner;
        private string _placeholder = "";
        private bool _focused;

        public RoundedTextBox(int height, bool monospace)
        {
            DoubleBuffered = true;
            Height = height;
            BackColor = SurfaceWhite;
            Cursor = Cursors.IBeam;

            var font = monospace
                ? new Font("Consolas", 10.2f, FontStyle.Bold)
                : new Font("Microsoft YaHei UI", 8.8f, FontStyle.Regular);

            _inner = new TextBox
            {
                BorderStyle = BorderStyle.None,
                BackColor = SurfaceSubtle,
                ForeColor = TextPrimary,
                Font = font
            };
            _inner.TextChanged += (_, e) => { SyncInnerVisibility(); OnTextChanged(e); };
            _inner.GotFocus += (_, _) => { _focused = true; SyncInnerVisibility(); SyncInnerColors(); Invalidate(); };
            _inner.LostFocus += (_, _) => { _focused = false; SyncInnerVisibility(); SyncInnerColors(); Invalidate(); };

            Controls.Add(_inner);
            Click += (_, _) => FocusInput();
            MouseDown += (_, _) => FocusInput();
            Resize += (_, _) => PositionInner();
            EnabledChanged += (_, _) => { _inner.Enabled = Enabled; SyncInnerVisibility(); SyncInnerColors(); Invalidate(); };
            PositionInner();
            SyncInnerVisibility();
        }

        private void FocusInput() { if (!Enabled) return; _inner.Visible = true; _inner.Focus(); }

        [AllowNull]
        public override string Text
        {
            get => _inner.Text;
            set { _inner.Text = value ?? ""; SyncInnerVisibility(); Invalidate(); }
        }

        public string PlaceholderText
        {
            get => _placeholder;
            set { _placeholder = value ?? ""; SyncInnerVisibility(); Invalidate(); }
        }

        public int MaxLength { get => _inner.MaxLength; set => _inner.MaxLength = value; }

        private bool ShouldShowPlaceholder() => string.IsNullOrEmpty(_inner.Text) && !string.IsNullOrEmpty(_placeholder) && !_focused;
        private void SyncInnerVisibility() => _inner.Visible = !ShouldShowPlaceholder();

        private void SyncInnerColors()
        {
            var bg = !Enabled ? SurfaceDisabled : (_focused ? SurfaceWhite : SurfaceSubtle);
            _inner.BackColor = bg;
            _inner.ForeColor = Enabled ? TextPrimary : TextMuted;
        }

        private void PositionInner()
        {
            int padX = Math.Max(9, Height / 3);
            int innerH = _inner.PreferredHeight;
            _inner.SetBounds(padX, Math.Max(4, (Height - innerH) / 2), Math.Max(20, Width - padX * 2), innerH);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.Clear(SurfaceWhite);
            using var path = BrandIconFactory.CreateRoundedRect(0.5f, 0.5f, Width - 1.5f, Height - 1.5f, 7.5f);
            using var fill = new SolidBrush(!Enabled ? SurfaceDisabled : (_focused ? SurfaceWhite : SurfaceSubtle));
            using var pen = new Pen(_focused ? AccentCobalt : (Enabled ? BorderInput : BorderHairline), _focused ? 1.5f : 1f);
            e.Graphics.FillPath(fill, path);
            e.Graphics.DrawPath(pen, path);

            if (ShouldShowPlaceholder())
            {
                int padX = Math.Max(9, Height / 3);
                var textRect = new Rectangle(padX, 0, Math.Max(20, Width - padX * 2), Height);
                TextRenderer.DrawText(e.Graphics, _placeholder, _inner.Font, textRect, Enabled ? TextMuted : TextFaint,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
        }
    }

    private sealed class RoundedNumericBox : Panel
    {
        private readonly NumericUpDown _inner;
        private bool _focused;

        public RoundedNumericBox(int width, int height, decimal min, decimal max, decimal initial)
        {
            DoubleBuffered = true;
            Size = new Size(width, height);
            BackColor = SurfaceWhite;
            _inner = new NumericUpDown
            {
                Minimum = min,
                Maximum = max,
                Value = initial,
                BorderStyle = BorderStyle.None,
                BackColor = SurfaceSubtle,
                ForeColor = TextPrimary,
                Font = new Font("Consolas", 10.2f, FontStyle.Bold)
            };
            _inner.GotFocus += (_, _) => { _focused = true; SyncColors(); Invalidate(); };
            _inner.LostFocus += (_, _) => { _focused = false; SyncColors(); Invalidate(); };
            Controls.Add(_inner);
            Resize += (_, _) => PositionInner();
            EnabledChanged += (_, _) => { _inner.Enabled = Enabled; SyncColors(); Invalidate(); };
            PositionInner();
        }

        public decimal Value { get => _inner.Value; set => _inner.Value = Math.Clamp(value, _inner.Minimum, _inner.Maximum); }
        private void SyncColors() { _inner.BackColor = !Enabled ? SurfaceDisabled : (_focused ? SurfaceWhite : SurfaceSubtle); _inner.ForeColor = Enabled ? TextPrimary : TextMuted; }
        private void PositionInner() { int padX = Math.Max(8, Height / 3); int ih = _inner.PreferredHeight; _inner.SetBounds(padX, Math.Max(4, (Height - ih) / 2), Math.Max(30, Width - padX - 4), ih); }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.Clear(SurfaceWhite);
            using var path = BrandIconFactory.CreateRoundedRect(0.5f, 0.5f, Width - 1.5f, Height - 1.5f, 7.5f);
            using var fill = new SolidBrush(!Enabled ? SurfaceDisabled : (_focused ? SurfaceWhite : SurfaceSubtle));
            using var pen = new Pen(_focused ? AccentCobalt : (Enabled ? BorderInput : BorderHairline), _focused ? 1.5f : 1f);
            e.Graphics.FillPath(fill, path);
            e.Graphics.DrawPath(pen, path);
        }
    }

    private sealed class PillBadge : Control
    {
        private readonly int _padX, _padY;
        private Color _bg = SurfaceSubtle, _border = BorderHairline, _fg = TextMuted;

        public PillBadge(int padX, int padY)
        {
            _padX = padX; _padY = padY;
            DoubleBuffered = true;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);
            BackColor = SurfaceWhite;
            Font = new Font("Microsoft YaHei UI", 8.2f, FontStyle.Bold);
        }

        public void SetStyle(Color bg, Color border, Color fg) { _bg = bg; _border = border; _fg = fg; RecalcSize(); Invalidate(); }
        protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); RecalcSize(); Invalidate(); }
        private void RecalcSize() { var sz = TextRenderer.MeasureText(string.IsNullOrEmpty(Text) ? "状态" : Text, Font); Size = new Size(sz.Width + _padX * 2, sz.Height + _padY * 2); }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.Clear(SurfaceWhite);
            using var path = BrandIconFactory.CreateRoundedRect(0.5f, 0.5f, Width - 1.5f, Height - 1.5f, (Height - 1.5f) / 2f);
            using var fill = new SolidBrush(_bg);
            using var pen = new Pen(_border, 1f);
            e.Graphics.FillPath(fill, path);
            e.Graphics.DrawPath(pen, path);
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, _fg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }
    }

    private sealed class RoundedButton : Control
    {
        private readonly float _radius;
        public Color FillColor { get; set; } = AccentCobalt;
        public Color HoverColor { get; set; } = AccentCobaltHover;
        public Color BorderColor { get; set; } = AccentCobalt;
        public Color TextColor { get; set; } = Color.White;
        private bool _hovered;

        public RoundedButton(float radius)
        {
            _radius = radius;
            DoubleBuffered = true;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.Selectable, true);
            BackColor = SurfaceWhite;
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseEnter(EventArgs e) { _hovered = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hovered = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnEnabledChanged(EventArgs e) { Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); base.OnEnabledChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.Clear(SurfaceWhite);
            using var path = BrandIconFactory.CreateRoundedRect(0.5f, 0.5f, Width - 1.5f, Height - 1.5f, _radius);
            Color bg = !Enabled ? SurfaceDisabled : (_hovered ? HoverColor : FillColor);
            Color bd = !Enabled ? BorderHairline : (_hovered && BorderColor == FillColor ? HoverColor : BorderColor);
            Color fg = !Enabled ? TextFaint : TextColor;
            using var fill = new SolidBrush(bg);
            using var pen = new Pen(bd, 1f);
            e.Graphics.FillPath(fill, path);
            e.Graphics.DrawPath(pen, path);
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, fg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }
    }

    private sealed class LightMenuRenderer : ToolStripProfessionalRenderer
    {
        public LightMenuRenderer() : base(new LightColorTable()) { }
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.ForeColor == AccentRed ? AccentRed : (e.Item.ForeColor == TextMuted ? TextMuted : TextPrimary);
            base.OnRenderItemText(e);
        }
    }

    private sealed class LightColorTable : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => SurfaceWhite;
        public override Color MenuBorder => Color.FromArgb(217, 223, 232);
        public override Color MenuItemBorder => Color.FromArgb(226, 232, 240);
        public override Color MenuItemSelected => Color.FromArgb(243, 246, 251);
        public override Color SeparatorDark => Color.FromArgb(238, 240, 244);
        public override Color SeparatorLight => SurfaceWhite;
    }
}
