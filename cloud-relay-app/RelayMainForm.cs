using System.Drawing;
using System.Drawing.Drawing2D;

namespace AISessionCloudRelay;

/// <summary>
/// AI 会话哨兵 · 云中继服务器 Windows 浅色 Fluent 主界面 + 右下角系统托盘
/// </summary>
public sealed class RelayMainForm : Form
{
    private static readonly Color BgCanvas = Color.FromArgb(245, 246, 248);
    private static readonly Color SurfaceWhite = Color.White;
    private static readonly Color SurfaceSubtle = Color.FromArgb(249, 250, 251);
    private static readonly Color SurfaceDisabled = Color.FromArgb(243, 244, 246);
    private static readonly Color BorderHairline = Color.FromArgb(229, 231, 235);
    private static readonly Color BorderInput = Color.FromArgb(209, 213, 219);
    private static readonly Color TextPrimary = Color.FromArgb(17, 24, 39);
    private static readonly Color TextSecondary = Color.FromArgb(55, 65, 81);
    private static readonly Color TextMuted = Color.FromArgb(107, 114, 128);
    private static readonly Color TextFaint = Color.FromArgb(156, 163, 175);

    private static readonly Color AccentCobalt = Color.FromArgb(37, 99, 235);
    private static readonly Color AccentCobaltHover = Color.FromArgb(29, 78, 216);
    private static readonly Color AccentGreenText = Color.FromArgb(21, 128, 61);
    private static readonly Color AccentGreenSoft = Color.FromArgb(240, 253, 244);
    private static readonly Color AccentGreenBorder = Color.FromArgb(187, 247, 208);
    private static readonly Color AccentRed = Color.FromArgb(220, 38, 38);

    private readonly CloudRelayServer _server;
    private readonly bool _autoStartSilent;
    private readonly string? _captureUiPath;
    private bool _exiting;
    private bool _suppressAutoStart;
    private bool _shownMinimizeTip;

    private readonly NotifyIcon _trayIcon;
    private readonly ContextMenuStrip _trayMenu;
    private readonly Icon _appIcon;
    private readonly Icon _trayRunningIcon;
    private readonly Icon _trayStoppedIcon;
    private ToolStripMenuItem _miSummary = null!;
    private ToolStripMenuItem _miStartStop = null!;

    private PillBadge _statusPill = null!;
    private Label _lblHeadline = null!;
    private Label _lblSub = null!;
    private Label _lblStatPcs = null!;
    private Label _lblStatPhones = null!;
    private Label _lblStatTraffic = null!;

    private RoundedNumericBox _numPort = null!;
    private RoundedNumericBox _numCapMB = null!;
    private RoundedNumericBox _numMinLen = null!;
    private RoundedButton _btnStart = null!;
    private RoundedButton _btnStop = null!;
    private RoundedButton _btnFirewall = null!;
    private RoundedButton _btnResetTraffic = null!;
    private CheckBox _chkAutoStart = null!;
    private CheckBox _chkMinimize = null!;

    private DataGridView _gridChannels = null!;
    private RoundedButton _btnReleaseChannel = null!;
    private Label _lblChannelCount = null!;
    private TextBox _txtLog = null!;

    private List<ChannelSummaryDto> _currentChannels = new();
    private readonly Queue<string> _logLines = new();
    private const int MaxLogLines = 150;

    private int S(int px96) => (int)Math.Round(px96 * (DeviceDpi / 96.0));

    public RelayMainForm(CloudRelayServer server, bool autoStartSilent, string? captureUiPath = null)
    {
        _server = server;
        _autoStartSilent = autoStartSilent;
        _captureUiPath = captureUiPath;

        _appIcon = RelayIconFactory.CreateIcon(64, active: true, drawBadge: false);
        _trayRunningIcon = RelayIconFactory.CreateIcon(32, active: true, drawBadge: true);
        _trayStoppedIcon = RelayIconFactory.CreateIcon(32, active: false, drawBadge: true);

        AutoScaleMode = AutoScaleMode.None;
        Text = $"AI 会话哨兵 · 云中继服务器 v{RelayHelpers.AppVersion}";
        Icon = _appIcon;
        BackColor = BgCanvas;
        ForeColor = TextPrimary;
        Font = new Font("Microsoft YaHei UI", 9f);
        StartPosition = FormStartPosition.CenterScreen;
        DoubleBuffered = true;

        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        Size = new Size(Math.Min(S(920), (int)(wa.Width * 0.92)), Math.Min(S(710), (int)(wa.Height * 0.92)));
        MinimumSize = new Size(Math.Min(S(820), wa.Width - 40), Math.Min(S(620), wa.Height - 40));

        _trayMenu = BuildTrayMenu();
        _trayIcon = new NotifyIcon
        {
            Icon = _trayStoppedIcon,
            Text = "AI 会话哨兵云中继 - 未启动",
            ContextMenuStrip = _trayMenu,
            Visible = string.IsNullOrEmpty(_captureUiPath)
        };
        _trayIcon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) RestoreFromTray(); };
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();

        BuildLayout();
        LoadConfigToUi();

        _server.LogAppended += AppendLogThreadSafe;
        _server.StateUpdated += RefreshUiThreadSafe;

        Shown += OnFormShownAsync;
        Resize += (_, _) =>
        {
            if (WindowState == FormWindowState.Minimized && _server.IsRunning)
                HideToTray(showBalloon: false);
        };
    }

    private async void OnFormShownAsync(object? sender, EventArgs e)
    {
        RefreshUi();

        if (!string.IsNullOrEmpty(_captureUiPath))
        {
            AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] 云中继服务已就绪：按识别码隔离多用户频道并自动拦截重复识别码");
            AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] 45 秒超省流心跳已启用（月流量保护阈值：{_server.Config.MonthlyTrafficCapMB} MB）");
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
            StartRelay(minimizeAfterStart: true, showBalloon: false);
        }
    }

    protected override void SetVisibleCore(bool value)
    {
        if (_autoStartSilent && string.IsNullOrEmpty(_captureUiPath) && !IsHandleCreated && value)
        {
            CreateHandle();
            value = false;
            BeginInvoke(() => StartRelay(minimizeAfterStart: true, showBalloon: false));
        }
        base.SetVisibleCore(value);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_exiting && e.CloseReason == CloseReason.UserClosing && _server.IsRunning)
        {
            e.Cancel = true;
            HideToTray(showBalloon: !_shownMinimizeTip);
            return;
        }
        _exiting = true;
        _server.Stop();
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
        RefreshUi();
    }

    private void HideToTray(bool showBalloon)
    {
        ShowInTaskbar = false;
        Hide();
        if (showBalloon)
        {
            _shownMinimizeTip = true;
            _trayIcon.ShowBalloonTip(
                3000,
                "AI 会话哨兵云中继已在后台运行",
                $"监听端口：TCP {_server.Config.Port} · 多用户按识别码独立隔离。\n点击右下角图标可随时查看频道与流量。",
                ToolTipIcon.Info);
        }
    }

    private void ExitApplication()
    {
        _exiting = true;
        _server.Stop();
        Close();
        Application.Exit();
    }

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

        var miOpen = new ToolStripMenuItem("打开云中继控制台") { Font = new Font(Font, FontStyle.Bold) };
        miOpen.Click += (_, _) => RestoreFromTray();

        _miSummary = new ToolStripMenuItem("未启动（端口 18767）") { ForeColor = TextMuted };
        _miSummary.Click += (_, _) => RestoreFromTray();

        _miStartStop = new ToolStripMenuItem("启动云中继");
        _miStartStop.Click += (_, _) =>
        {
            if (_server.IsRunning) StopRelay();
            else StartRelay(minimizeAfterStart: true, showBalloon: true);
        };

        var miFirewall = new ToolStripMenuItem("放行防火墙端口");
        miFirewall.Click += (_, _) => RunFirewallAllow();

        var miExit = new ToolStripMenuItem("退出程序") { ForeColor = AccentRed };
        miExit.Click += (_, _) => ExitApplication();

        menu.Items.AddRange(new ToolStripItem[]
        {
            miOpen, _miSummary, new ToolStripSeparator(),
            _miStartStop, miFirewall, new ToolStripSeparator(), miExit
        });
        return menu;
    }

    /* ========================================================================
     * 浅色 Fluent 响应式布局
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
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        mainGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        mainGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        mainGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        mainGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        mainGrid.Controls.Add(BuildConfigCard(), 0, 0);
        mainGrid.Controls.Add(BuildChannelsCard(), 0, 1);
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

        var pic = new PictureBox
        {
            Image = RelayIconFactory.CreateBitmap(S(40), active: true, drawBadge: false),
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
            Text = "云中继服务 · TCP 18767（多用户识别码隔离）",
            Font = new Font("Microsoft YaHei UI", 9.8f, FontStyle.Bold),
            ForeColor = TextPrimary,
            AutoSize = true,
            AutoEllipsis = true,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, S(1), 0, S(2))
        };
        _lblSub = new Label
        {
            Text = "放置于云服务器运行 · 客户端按各自识别码自动校验冲突并独立隔离",
            Font = new Font("Microsoft YaHei UI", 8.2f),
            ForeColor = TextMuted,
            AutoSize = true,
            AutoEllipsis = true,
            Dock = DockStyle.Fill,
            Margin = new Padding(0)
        };
        infoStack.Controls.Add(_lblHeadline, 0, 0);
        infoStack.Controls.Add(_lblSub, 0, 1);

        var stats = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = SurfaceWhite,
            Anchor = AnchorStyles.Right,
            Margin = new Padding(0)
        };
        _lblStatPcs = new Label { Text = "在线电脑 0", Font = new Font("Microsoft YaHei UI", 8.5f), ForeColor = TextMuted, AutoSize = true, Margin = new Padding(0, S(8), S(12), 0) };
        _lblStatPhones = new Label { Text = "在线手机 0", Font = new Font("Microsoft YaHei UI", 8.5f), ForeColor = TextMuted, AutoSize = true, Margin = new Padding(0, S(8), S(12), 0) };
        _lblStatTraffic = new Label { Text = "本月 0 B", Font = new Font("Microsoft YaHei UI", 8.6f, FontStyle.Bold), ForeColor = AccentCobalt, AutoSize = true, Margin = new Padding(0, S(8), 0, 0) };
        stats.Controls.AddRange(new Control[] { _lblStatPcs, _lblStatPhones, _lblStatTraffic });

        tbl.Controls.Add(pic, 0, 0);
        tbl.Controls.Add(_statusPill, 1, 0);
        tbl.Controls.Add(infoStack, 2, 0);
        tbl.Controls.Add(stats, 3, 0);
        host.Controls.Add(tbl);
        return host;
    }

    private RoundedCardPanel CreateCardShell(string title, string hint, out TableLayoutPanel grid, out Label rightHint)
    {
        var card = new RoundedCardPanel(S(11))
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(S(18), S(14), S(18), S(15)),
            Margin = new Padding(0, 0, 0, S(12))
        };

        grid = new TableLayoutPanel
        {
            ColumnCount = 1,
            RowCount = 2,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = SurfaceWhite,
            Margin = new Padding(0)
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var hdr = new TableLayoutPanel
        {
            ColumnCount = 2,
            RowCount = 1,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = SurfaceWhite,
            Margin = new Padding(0, 0, 0, S(11))
        };
        hdr.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        hdr.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        hdr.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var lblT = new Label
        {
            Text = title,
            Font = new Font("Microsoft YaHei UI", 9.8f, FontStyle.Bold),
            ForeColor = TextPrimary,
            AutoSize = true,
            Margin = new Padding(0, 0, S(12), 0)
        };
        rightHint = new Label
        {
            Text = hint,
            Font = new Font("Microsoft YaHei UI", 8.2f),
            ForeColor = TextFaint,
            AutoSize = false,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleRight,
            AutoEllipsis = true,
            Margin = new Padding(0)
        };
        hdr.Controls.Add(lblT, 0, 0);
        hdr.Controls.Add(rightHint, 1, 0);
        grid.Controls.Add(hdr, 0, 0);
        card.Controls.Add(grid);
        return card;
    }

    private Control BuildConfigCard()
    {
        var card = CreateCardShell("中继服务配置", "请在云服务器安全组放行下方 TCP 端口", out var grid, out _);
        grid.RowCount = 4;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var row = new TableLayoutPanel
        {
            ColumnCount = 4,
            RowCount = 1,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = SurfaceWhite,
            Margin = new Padding(0)
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        row.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var portCol = CreateFieldCol("监听端口 (TCP)");
        _numPort = new RoundedNumericBox(S(96), S(34), 1024, 65535, 18767);
        portCol.Controls.Add(_numPort, 0, 1);
        portCol.Margin = new Padding(0, 0, S(12), 0);

        var capCol = CreateFieldCol("月流量上限 (MB, 0=不限)");
        _numCapMB = new RoundedNumericBox(S(110), S(34), 0, 1000000, 4500);
        capCol.Controls.Add(_numCapMB, 0, 1);
        capCol.Margin = new Padding(0, 0, S(12), 0);

        var lenCol = CreateFieldCol("最短识别码位数");
        _numMinLen = new RoundedNumericBox(S(82), S(34), 4, 32, 6);
        lenCol.Controls.Add(_numMinLen, 0, 1);
        lenCol.Margin = new Padding(0, 0, S(16), 0);

        var btnCol = CreateFieldCol(" ");
        var btnFlow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = SurfaceWhite,
            Margin = new Padding(0)
        };

        _btnStart = CreatePrimaryButton("启动云中继并最小化到托盘", S(34));
        _btnStart.Margin = new Padding(0, 0, S(8), 0);
        _btnStart.Click += (_, _) => StartRelay(minimizeAfterStart: _chkMinimize.Checked, showBalloon: true);

        _btnStop = CreateSecondaryButton("停止", S(34));
        _btnStop.Enabled = false;
        _btnStop.Margin = new Padding(0, 0, S(8), 0);
        _btnStop.Click += (_, _) => StopRelay();

        _btnFirewall = CreateSecondaryButton("放行防火墙", S(34));
        _btnFirewall.Margin = new Padding(0, 0, S(8), 0);
        _btnFirewall.Click += (_, _) => RunFirewallAllow();

        _btnResetTraffic = CreateSecondaryButton("清零月流量", S(34));
        _btnResetTraffic.Margin = new Padding(0);
        _btnResetTraffic.Click += (_, _) =>
        {
            if (MessageBox.Show(this, "确定清零本月累计流量计数？", "确认", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                _server.ResetMonthlyTraffic();
        };

        btnFlow.Controls.AddRange(new Control[] { _btnStart, _btnStop, _btnFirewall, _btnResetTraffic });
        btnCol.Controls.Add(btnFlow, 0, 1);

        row.Controls.Add(portCol, 0, 0);
        row.Controls.Add(capCol, 1, 0);
        row.Controls.Add(lenCol, 2, 0);
        row.Controls.Add(btnCol, 3, 0);
        grid.Controls.Add(row, 0, 1);

        var div = new Panel { Height = 1, Dock = DockStyle.Top, BackColor = Color.FromArgb(243, 244, 246), Margin = new Padding(0, S(12), 0, S(10)) };
        grid.Controls.Add(div, 0, 2);

        var chkFlow = new FlowLayoutPanel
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
            Text = "开机自动静默启动云中继",
            AutoSize = true,
            ForeColor = TextSecondary,
            BackColor = SurfaceWhite,
            Margin = new Padding(0, 0, S(24), 0),
            Cursor = Cursors.Hand
        };
        _chkAutoStart.CheckedChanged += (_, _) =>
        {
            if (_suppressAutoStart) return;
            try
            {
                RelayHelpers.SetAutoStartWithWindows(_chkAutoStart.Checked);
                _server.Config.AutoStartWithWindows = _chkAutoStart.Checked;
                _server.SaveConfig(_server.Config);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"设置开机自启失败：{ex.Message}", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
        _chkMinimize = new CheckBox
        {
            Text = "启动后自动隐藏到右下角托盘",
            AutoSize = true,
            Checked = true,
            ForeColor = TextSecondary,
            BackColor = SurfaceWhite,
            Margin = new Padding(0),
            Cursor = Cursors.Hand
        };
        chkFlow.Controls.AddRange(new Control[] { _chkAutoStart, _chkMinimize });
        grid.Controls.Add(chkFlow, 0, 3);
        return card;
    }

    private Control BuildChannelsCard()
    {
        var card = CreateCardShell("已注册用户频道（按识别码隔离 · 自动防冲突）", "共 0 个频道", out var grid, out var countLbl);
        _lblChannelCount = countLbl;
        grid.RowCount = 3;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var tableWrap = new RoundedContainerPanel(S(8), SurfaceWhite, BorderHairline)
        {
            Dock = DockStyle.Top,
            Height = S(170),
            Padding = new Padding(1),
            Margin = new Padding(0, 0, 0, S(10))
        };

        _gridChannels = new DataGridView
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            AllowUserToResizeRows = false,
            MultiSelect = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            RowHeadersVisible = false,
            BorderStyle = BorderStyle.None,
            BackgroundColor = SurfaceWhite,
            GridColor = Color.FromArgb(243, 244, 246),
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            EnableHeadersVisualStyles = false,
            ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single,
            ColumnHeadersHeight = S(32),
            RowTemplate = { Height = S(30) }
        };
        _gridChannels.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = SurfaceSubtle,
            ForeColor = TextMuted,
            Font = new Font("Microsoft YaHei UI", 8.3f, FontStyle.Bold),
            Padding = new Padding(6, 0, 6, 0),
            Alignment = DataGridViewContentAlignment.MiddleLeft
        };
        _gridChannels.DefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = SurfaceWhite,
            ForeColor = TextPrimary,
            SelectionBackColor = Color.FromArgb(239, 246, 255),
            SelectionForeColor = TextPrimary,
            Font = new Font("Microsoft YaHei UI", 8.5f),
            Padding = new Padding(6, 0, 6, 0)
        };

        _gridChannels.Columns.Add("colToken", "识别码（脱敏）");
        _gridChannels.Columns.Add("colHost", "绑定电脑");
        _gridChannels.Columns.Add("colState", "电脑状态");
        _gridChannels.Columns.Add("colPhones", "在线手机");
        _gridChannels.Columns.Add("colEvents", "转发事件");
        _gridChannels.Columns.Add("colTraffic", "累计流量");
        _gridChannels.Columns.Add("colSeen", "最后活跃");

        tableWrap.Controls.Add(_gridChannels);
        grid.Controls.Add(tableWrap, 0, 1);

        var bottomBar = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Top,
            BackColor = SurfaceWhite,
            Margin = new Padding(0)
        };

        _btnReleaseChannel = CreateSecondaryButton("释放选中识别码（踢出解绑）", S(30));
        _btnReleaseChannel.Margin = new Padding(0, 0, S(8), 0);
        _btnReleaseChannel.Click += (_, _) => ReleaseSelectedChannel();

        var btnRefresh = CreateSecondaryButton("刷新频道列表", S(30));
        btnRefresh.Margin = new Padding(0);
        btnRefresh.Click += (_, _) => RefreshUi();

        bottomBar.Controls.AddRange(new Control[] { _btnReleaseChannel, btnRefresh });
        grid.Controls.Add(bottomBar, 0, 2);
        return card;
    }

    private Control BuildLogCard()
    {
        var card = CreateCardShell("中继运行日志", "仅保留最近 150 条", out var grid, out _);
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
            Font = new Font("Consolas", 8.7f)
        };
        logWrap.Controls.Add(_txtLog);
        grid.Controls.Add(logWrap, 0, 1);
        return card;
    }

    private TableLayoutPanel CreateFieldCol(string labelText)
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
        var m = TextRenderer.MeasureText(text, font);
        return new RoundedButton(S(8))
        {
            Text = text,
            Font = font,
            Size = new Size(m.Width + S(26), height),
            FillColor = AccentCobalt,
            HoverColor = AccentCobaltHover,
            BorderColor = AccentCobalt,
            TextColor = Color.White
        };
    }

    private RoundedButton CreateSecondaryButton(string text, int height)
    {
        var font = new Font("Microsoft YaHei UI", 8.5f);
        var m = TextRenderer.MeasureText(text, font);
        return new RoundedButton(S(8))
        {
            Text = text,
            Font = font,
            Size = new Size(Math.Max(S(54), m.Width + S(20)), height),
            FillColor = SurfaceWhite,
            HoverColor = SurfaceDisabled,
            BorderColor = BorderInput,
            TextColor = TextSecondary
        };
    }

    private void LoadConfigToUi()
    {
        var cfg = _server.Config;
        _numPort.Value = Math.Clamp(cfg.Port, 1024, 65535);
        _numCapMB.Value = Math.Clamp(cfg.MonthlyTrafficCapMB, 0, 1000000);
        _numMinLen.Value = Math.Clamp(cfg.MinTokenLength, 4, 32);

        _suppressAutoStart = true;
        _chkAutoStart.Checked = RelayHelpers.IsAutoStartRegistered();
        _suppressAutoStart = false;
        _chkMinimize.Checked = cfg.MinimizeOnStart;
    }

    private void StartRelay(bool minimizeAfterStart, bool showBalloon)
    {
        var cfg = new RelayConfig
        {
            Port = (int)_numPort.Value,
            MonthlyTrafficCapMB = (int)_numCapMB.Value,
            MinTokenLength = (int)_numMinLen.Value,
            AutoStartWithWindows = _chkAutoStart.Checked,
            MinimizeOnStart = _chkMinimize.Checked
        };

        try
        {
            _server.Start(cfg);
            RefreshUi();
            if (minimizeAfterStart) HideToTray(showBalloon);
        }
        catch (Exception ex)
        {
            RefreshUi();
            MessageBox.Show(this, $"启动云中继失败（端口 {cfg.Port} 可能被占用）：\n\n{ex.Message}", "启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void StopRelay()
    {
        _server.Stop();
        RefreshUi();
    }

    private void RunFirewallAllow()
    {
        var (ok, msg) = RelayHelpers.AllowFirewallPortElevated((int)_numPort.Value);
        AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] {msg}");
        MessageBox.Show(this, msg, ok ? "防火墙已放行" : "防火墙设置", MessageBoxButtons.OK, ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }

    private void ReleaseSelectedChannel()
    {
        if (_gridChannels.SelectedRows.Count == 0)
        {
            MessageBox.Show(this, "请先在列表中选中一个要释放的识别码频道。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        int idx = _gridChannels.SelectedRows[0].Index;
        if (idx < 0 || idx >= _currentChannels.Count) return;
        var target = _currentChannels[idx];
        if (MessageBox.Show(
                this,
                $"确定释放识别码「{target.MaskedToken}」（绑定电脑：{target.PcHostName}）？\n释放后该识别码可重新被其他电脑使用。",
                "确认释放识别码",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question) == DialogResult.Yes)
        {
            _server.ReleaseChannel(target.Token);
            RefreshUi();
        }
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

    private void RefreshUiThreadSafe()
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(RefreshUi); return; }
        RefreshUi();
    }

    private void RefreshUi()
    {
        bool running = _server.IsRunning;
        int port = running ? _server.Config.Port : (int)_numPort.Value;
        var (onlinePcs, totalChannels, phones) = _server.GetOverviewCounts();
        string trafficStr = RelayHelpers.FormatBytes(_server.MonthlyTotalBytes);
        string capStr = _server.Config.MonthlyTrafficCapMB > 0 ? $" / {_server.Config.MonthlyTrafficCapMB} MB" : "";

        _numPort.Enabled = !running;
        _numCapMB.Enabled = !running;
        _numMinLen.Enabled = !running;
        _btnStart.Enabled = !running;
        _btnStop.Enabled = running;

        _lblHeadline.Text = $"云中继服务 · TCP {port}（多用户识别码隔离）";
        _lblStatPcs.Text = $"在线电脑 {onlinePcs}/{totalChannels}";
        _lblStatPhones.Text = $"在线手机 {phones}";
        _lblStatTraffic.Text = $"本月 {trafficStr}{capStr}";
        _lblChannelCount.Text = $"共 {totalChannels} 个频道（在线 {onlinePcs}）";

        if (running)
        {
            _statusPill.Text = "● 运行中";
            _statusPill.SetStyle(AccentGreenSoft, AccentGreenBorder, AccentGreenText);
            _trayIcon.Icon = _trayRunningIcon;
            var tip = $"云中继运行中 :{port}\n电脑:{onlinePcs} 手机:{phones} 本月:{trafficStr}";
            _trayIcon.Text = tip.Length > 63 ? tip[..63] : tip;
            _miSummary.Text = $"运行中 TCP {port} · 在线 {onlinePcs} 电脑 / {phones} 手机";
            _miStartStop.Text = "停止云中继";
        }
        else
        {
            _statusPill.Text = "● 未启动";
            _statusPill.SetStyle(SurfaceSubtle, BorderHairline, TextMuted);
            _trayIcon.Icon = _trayStoppedIcon;
            _trayIcon.Text = "AI 会话哨兵云中继 - 未启动";
            _miSummary.Text = $"未启动（计划端口 TCP {port}）";
            _miStartStop.Text = "启动云中继";
        }

        // 更新频道表格
        string? selectedToken = null;
        if (_gridChannels.SelectedRows.Count > 0)
        {
            int si = _gridChannels.SelectedRows[0].Index;
            if (si >= 0 && si < _currentChannels.Count) selectedToken = _currentChannels[si].Token;
        }

        _currentChannels = _server.GetChannelSummaries();
        _gridChannels.Rows.Clear();
        int restoreRow = -1;
        for (int i = 0; i < _currentChannels.Count; i++)
        {
            var c = _currentChannels[i];
            var seen = c.PcLastSeenMs > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(c.PcLastSeenMs).ToLocalTime().ToString("MM-dd HH:mm:ss")
                : "-";
            _gridChannels.Rows.Add(
                c.MaskedToken,
                c.PcHostName,
                c.PcOnline ? "在线" : "离线",
                $"{c.MobileClients} 台",
                c.EventsRelayed.ToString(),
                $"{c.TotalKB} KB",
                seen);
            if (selectedToken != null && c.Token == selectedToken) restoreRow = i;
        }
        if (restoreRow >= 0 && restoreRow < _gridChannels.Rows.Count)
        {
            _gridChannels.Rows[restoreRow].Selected = true;
        }
    }

    /* ========================================================================
     * 自绘浅色圆角组件
     * ======================================================================== */

    private sealed class RoundedCardPanel : Panel
    {
        private readonly float _r;
        public RoundedCardPanel(float r) { _r = r; DoubleBuffered = true; BackColor = SurfaceWhite; }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.Clear(BgCanvas);
            using var path = RelayIconFactory.CreateRoundedRect(0.5f, 0.5f, Width - 1.5f, Height - 1.5f, _r);
            using var fill = new SolidBrush(SurfaceWhite);
            using var pen = new Pen(BorderHairline, 1f);
            e.Graphics.FillPath(fill, path);
            e.Graphics.DrawPath(pen, path);
        }
    }

    private sealed class RoundedContainerPanel : Panel
    {
        private readonly float _r;
        private readonly Color _fill;
        private readonly Color _border;
        public RoundedContainerPanel(float r, Color fill, Color border) { _r = r; _fill = fill; _border = border; DoubleBuffered = true; BackColor = fill; }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.Clear(SurfaceWhite);
            using var path = RelayIconFactory.CreateRoundedRect(0.5f, 0.5f, Width - 1.5f, Height - 1.5f, _r);
            using var b = new SolidBrush(_fill);
            using var p = new Pen(_border, 1f);
            e.Graphics.FillPath(b, path);
            e.Graphics.DrawPath(p, path);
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
                Font = new Font("Consolas", 10f, FontStyle.Bold)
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
            using var path = RelayIconFactory.CreateRoundedRect(0.5f, 0.5f, Width - 1.5f, Height - 1.5f, 7.5f);
            using var fill = new SolidBrush(!Enabled ? SurfaceDisabled : (_focused ? SurfaceWhite : SurfaceSubtle));
            using var pen = new Pen(_focused ? AccentCobalt : (Enabled ? BorderInput : BorderHairline), _focused ? 1.5f : 1f);
            e.Graphics.FillPath(fill, path);
            e.Graphics.DrawPath(pen, path);
        }
    }

    private sealed class PillBadge : Control
    {
        private readonly int _px, _py;
        private Color _bg = SurfaceSubtle, _bd = BorderHairline, _fg = TextMuted;
        public PillBadge(int px, int py) { _px = px; _py = py; DoubleBuffered = true; SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true); BackColor = SurfaceWhite; Font = new Font("Microsoft YaHei UI", 8.2f, FontStyle.Bold); }
        public void SetStyle(Color bg, Color bd, Color fg) { _bg = bg; _bd = bd; _fg = fg; Recalc(); Invalidate(); }
        protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Recalc(); Invalidate(); }
        private void Recalc() { var sz = TextRenderer.MeasureText(string.IsNullOrEmpty(Text) ? "状态" : Text, Font); Size = new Size(sz.Width + _px * 2, sz.Height + _py * 2); }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.Clear(SurfaceWhite);
            using var path = RelayIconFactory.CreateRoundedRect(0.5f, 0.5f, Width - 1.5f, Height - 1.5f, (Height - 1.5f) / 2f);
            using var f = new SolidBrush(_bg);
            using var p = new Pen(_bd, 1f);
            e.Graphics.FillPath(f, path);
            e.Graphics.DrawPath(p, path);
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, _fg, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }
    }

    private sealed class RoundedButton : Control
    {
        private readonly float _r;
        public Color FillColor { get; set; } = AccentCobalt;
        public Color HoverColor { get; set; } = AccentCobaltHover;
        public Color BorderColor { get; set; } = AccentCobalt;
        public Color TextColor { get; set; } = Color.White;
        private bool _hovered;
        public RoundedButton(float r) { _r = r; DoubleBuffered = true; SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.Selectable, true); BackColor = SurfaceWhite; Cursor = Cursors.Hand; }
        protected override void OnMouseEnter(EventArgs e) { _hovered = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hovered = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnEnabledChanged(EventArgs e) { Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); base.OnEnabledChanged(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.Clear(SurfaceWhite);
            using var path = RelayIconFactory.CreateRoundedRect(0.5f, 0.5f, Width - 1.5f, Height - 1.5f, _r);
            Color bg = !Enabled ? SurfaceDisabled : (_hovered ? HoverColor : FillColor);
            Color bd = !Enabled ? BorderHairline : (_hovered && BorderColor == FillColor ? HoverColor : BorderColor);
            Color fg = !Enabled ? TextFaint : TextColor;
            using var f = new SolidBrush(bg);
            using var p = new Pen(bd, 1f);
            e.Graphics.FillPath(f, path);
            e.Graphics.DrawPath(p, path);
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, fg, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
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
