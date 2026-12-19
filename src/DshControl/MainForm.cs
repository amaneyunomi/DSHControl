using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text;

namespace DshControl;

public sealed class MainForm : Form
{
    private static readonly Color PageColor = Color.FromArgb(241, 245, 249);
    private static readonly Color HeaderColor = Color.FromArgb(15, 23, 42);
    private static readonly Color TextColor = Color.FromArgb(15, 23, 42);
    private static readonly Color MutedColor = Color.FromArgb(100, 116, 139);
    private static readonly Color BorderColor = Color.FromArgb(226, 232, 240);
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private readonly DshConfig _config;
    private readonly string _configPath;
    private readonly string _defaultConfigPath;
    private readonly EventWaitHandle _activateEvent;
    private readonly DshController _controller;
    private readonly Icon _baseIcon;
    private readonly Dictionary<DshState, Icon> _trayIcons = new();
    private readonly string _logFilePath;
    private readonly object _logFileLock = new();

    private NotifyIcon _notifyIcon = null!;
    private ContextMenuStrip _trayMenu = null!;
    private ToolStripMenuItem _trayStart = null!;
    private ToolStripMenuItem _trayStop = null!;
    private ToolStripMenuItem _trayRestart = null!;
    private ToolStripMenuItem _trayAutoStart = null!;
    private ToolStripMenuItem _trayExport = null!;
    private ToolStripMenuItem _trayImport = null!;
    private ToolStripMenuItem _trayDeploy = null!;
    private ToolStripMenuItem _trayMarket = null!;
    private ToolStripMenuItem _trayExit = null!;

    private Button _startButton = null!;
    private Button _stopButton = null!;
    private Button _restartButton = null!;
    private Button _openButton = null!;
    private Button _hideButton = null!;
    private Button _exitButton = null!;
    private Button _clearButton = null!;
    private Button _exportButton = null!;
    private Button _importButton = null!;
    private Button _deployButton = null!;
    private Button _marketButton = null!;
    private CheckBox _autoStartCheck = null!;
    private StatusBadge _statusBadge = null!;
    private Label _urlValue = null!;
    private Label _workdirValue = null!;
    private RichTextBox _logBox = null!;
    private ToolTip _toolTip = null!;

    private System.Windows.Forms.Timer _activateTimer = null!;
    private System.Windows.Forms.Timer? _autoStartTimer;

    private bool _exiting;
    private bool _balloonShown;
    private bool _suppressAutoStartCheck;
    private bool _cleanedUp;
    private bool _busy;

    public MainForm(
        DshConfig config,
        string configPath,
        string defaultConfigPath,
        bool autoStartDsh,
        EventWaitHandle activateEvent)
    {
        _config = config;
        _configPath = Path.GetFullPath(configPath);
        _defaultConfigPath = Path.GetFullPath(defaultConfigPath);
        _activateEvent = activateEvent;
        _controller = new DshController(config);
        _baseIcon = Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? Application.ExecutablePath)
                    ?? SystemIcons.Application;
        _logFilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DshControl",
            "logs",
            $"dsh-control-{DateTime.Now:yyyyMMdd}.log");

        InitializeForm();
        BuildUi();
        BuildTray();
        CreateTrayIcons();

        _controller.LogReceived += OnControllerLog;
        _controller.StateChanged += OnControllerStateChanged;

        // Create the window handle even when starting hidden in the tray, so BeginInvoke works.
        _ = Handle;

        _controller.StartMonitoring();

        _activateTimer = new System.Windows.Forms.Timer { Interval = 250 };
        _activateTimer.Tick += (_, _) =>
        {
            if (_activateEvent.WaitOne(0))
            {
                ShowFromTray();
            }
        };
        _activateTimer.Start();

        RefreshAutoStartUi();
        try
        {
            if (AutoStartManager.IsEnabled())
            {
                // Refresh the stored command in case the executable or config was moved.
                AutoStartManager.SetEnabled(true, ExecutablePath, _configPath, _defaultConfigPath);
            }
        }
        catch
        {
            // A registry problem should not prevent the controller from starting.
        }

        UpdateUi(DshState.Stopped);
        UiLog(LogLevel.App, "控制程序已启动。");
        UiLog(LogLevel.App, $"配置文件：{_configPath}");
        UiLog(LogLevel.App, $"工作目录：{_config.WorkingDirectory}");
        UiLog(LogLevel.App, $"服务地址：{_config.DshUrl}");

        if (autoStartDsh)
        {
            _autoStartTimer = new System.Windows.Forms.Timer { Interval = 400 };
            _autoStartTimer.Tick += async (_, _) =>
            {
                _autoStartTimer.Stop();
                await StartDshAsync();
            };
            _autoStartTimer.Start();
        }
    }

    private string ExecutablePath => Environment.ProcessPath ?? Application.ExecutablePath;

    private void InitializeForm()
    {
        Text = "DSH 控制器";
        Icon = _baseIcon;
        ClientSize = new Size(940, 680);
        MinimumSize = new Size(860, 600);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = PageColor;
        Font = new Font("Microsoft YaHei UI", 9.5f);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = true;
        KeyPreview = true;
    }

    private void BuildUi()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = PageColor,
            Margin = new Padding(0),
            Padding = new Padding(0),
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 92F));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        var header = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = HeaderColor,
            Margin = new Padding(0),
        };

        var title = new Label
        {
            Text = "DSH 控制器",
            ForeColor = Color.White,
            Font = new Font("Microsoft YaHei UI", 18F, FontStyle.Bold),
            AutoSize = true,
            BackColor = Color.Transparent,
            Location = new Point(24, 14),
        };
        var subtitle = new Label
        {
            Text = "DeepSeek Harness 本地服务管理",
            ForeColor = Color.FromArgb(186, 200, 220),
            Font = new Font("Microsoft YaHei UI", 9.5F),
            AutoSize = true,
            BackColor = Color.Transparent,
            Location = new Point(27, 54),
        };
        _statusBadge = new StatusBadge
        {
            Anchor = AnchorStyles.Top | AnchorStyles.Right,
        };
        header.Controls.Add(title);
        header.Controls.Add(subtitle);
        header.Controls.Add(_statusBadge);

        var accent = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 3,
            BackColor = Color.FromArgb(59, 130, 246),
        };
        header.Controls.Add(accent);
        accent.BringToFront();

        header.Resize += (_, _) =>
        {
            _statusBadge.Left = header.ClientSize.Width - _statusBadge.Width - 24;
            _statusBadge.Top = (header.ClientSize.Height - _statusBadge.Height) / 2;
        };

        var contentHost = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = PageColor,
            Padding = new Padding(20, 18, 20, 18),
            Margin = new Padding(0),
        };

        var content = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 5,
            BackColor = PageColor,
            Margin = new Padding(0),
            Padding = new Padding(0),
        };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, 14F));
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, 34F));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        TableLayoutPanel card = BuildCard();
        content.Controls.Add(card, 0, 0);

        var logHeader = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = PageColor,
            Margin = new Padding(0),
            Padding = new Padding(0),
        };
        logHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        logHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var logTitle = new Label
        {
            Text = "运行日志",
            AutoSize = true,
            Font = new Font("Microsoft YaHei UI", 11F, FontStyle.Bold),
            ForeColor = TextColor,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(2, 4, 0, 0),
        };
        _clearButton = MakeLinkButton("清空日志");
        _clearButton.Anchor = AnchorStyles.Right;
        _clearButton.Click += (_, _) => ClearLog();
        logHeader.Controls.Add(logTitle, 0, 0);
        logHeader.Controls.Add(_clearButton, 1, 0);
        content.Controls.Add(logHeader, 0, 2);

        var logPanel = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(11, 18, 32),
            Padding = new Padding(12, 10, 12, 10),
            Margin = new Padding(0),
        };
        _logBox = new RichTextBox
        {
            Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.None,
            BackColor = Color.FromArgb(11, 18, 32),
            ForeColor = Color.FromArgb(226, 232, 240),
            Font = new Font("Consolas", 9.5F),
            ReadOnly = true,
            DetectUrls = false,
            WordWrap = true,
            ScrollBars = RichTextBoxScrollBars.ForcedVertical,
            HideSelection = false,
            MaxLength = int.MaxValue,
            TabStop = false,
            ShortcutsEnabled = true,
        };
        logPanel.Controls.Add(_logBox);
        content.Controls.Add(logPanel, 0, 3);

        contentHost.Controls.Add(content);
        root.Controls.Add(header, 0, 0);
        root.Controls.Add(contentHost, 0, 1);
        Controls.Add(root);
    }

    private TableLayoutPanel BuildCard()
    {
        var card = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 4,
            BackColor = Color.White,
            Padding = new Padding(20, 14, 20, 14),
            Margin = new Padding(0),
        };
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        card.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        card.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        card.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        card.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        card.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        card.Paint += (_, e) =>
        {
            using var pen = new Pen(BorderColor);
            e.Graphics.DrawRectangle(pen, 0, 0, card.Width - 1, card.Height - 1);
        };

        var infoGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 2,
            BackColor = Color.White,
            Margin = new Padding(0),
            Padding = new Padding(0),
        };
        infoGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 96F));
        infoGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        infoGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 26F));
        infoGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 26F));

        var urlCaption = MakeCaption("服务地址");
        _urlValue = MakeValue(_config.DshUrl);
        var workdirCaption = MakeCaption("工作目录");
        _workdirValue = MakeValue(_config.WorkingDirectory);

        infoGrid.Controls.Add(urlCaption, 0, 0);
        infoGrid.Controls.Add(_urlValue, 1, 0);
        infoGrid.Controls.Add(workdirCaption, 0, 1);
        infoGrid.Controls.Add(_workdirValue, 1, 1);
        card.Controls.Add(infoGrid, 0, 0);

        _autoStartCheck = new CheckBox
        {
            Text = "开机时自动启动 DSH（同时自启本程序）",
            AutoSize = true,
            ForeColor = Color.FromArgb(30, 41, 59),
            BackColor = Color.White,
            Margin = new Padding(0, 8, 0, 0),
            Cursor = Cursors.Hand,
        };
        _autoStartCheck.CheckedChanged += (_, _) =>
        {
            if (!_suppressAutoStartCheck)
            {
                ApplyAutoStart(_autoStartCheck.Checked);
            }
        };
        card.Controls.Add(_autoStartCheck, 0, 1);

        var configBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.White,
            Margin = new Padding(0, 8, 0, 0),
            Padding = new Padding(0),
        };
        var configCaption = new Label
        {
            Text = "配置迁移",
            AutoSize = true,
            ForeColor = MutedColor,
            Font = new Font("Microsoft YaHei UI", 9.5F),
            BackColor = Color.White,
            Margin = new Padding(0, 11, 12, 0),
        };
        _exportButton = MakeButton("导出配置…", Color.FromArgb(248, 250, 252), Color.FromArgb(15, 23, 42),
            Color.FromArgb(203, 213, 225), 112);
        _importButton = MakeButton("导入配置…", Color.FromArgb(248, 250, 252), Color.FromArgb(15, 23, 42),
            Color.FromArgb(203, 213, 225), 112);
        configBar.Controls.Add(configCaption);
        configBar.Controls.Add(_exportButton);
        configBar.Controls.Add(_importButton);
        card.Controls.Add(configBar, 0, 2);

        var deployBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.White,
            Margin = new Padding(0, 8, 0, 0),
            Padding = new Padding(0),
        };
        var deployCaption = new Label
        {
            Text = "一键部署",
            AutoSize = true,
            ForeColor = MutedColor,
            Font = new Font("Microsoft YaHei UI", 9.5F),
            BackColor = Color.White,
            Margin = new Padding(0, 11, 12, 0),
        };
        _deployButton = MakeButton("一键部署 DSH…", Color.FromArgb(239, 246, 255), Color.FromArgb(29, 78, 216),
            Color.FromArgb(191, 219, 254), 128);
        _marketButton = MakeButton("安装插件市场…", Color.FromArgb(248, 250, 252), Color.FromArgb(15, 23, 42),
            Color.FromArgb(203, 213, 225), 128);
        deployBar.Controls.Add(deployCaption);
        deployBar.Controls.Add(_deployButton);
        deployBar.Controls.Add(_marketButton);
        card.Controls.Add(deployBar, 0, 3);

        var buttonBar = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Color.White,
            Margin = new Padding(0, 10, 0, 0),
            Padding = new Padding(0),
        };
        buttonBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        buttonBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.White,
            Margin = new Padding(0),
            Padding = new Padding(0),
        };

        _startButton = MakeButton("开启 DSH", Color.FromArgb(37, 99, 235), Color.White,
            Color.FromArgb(37, 99, 235), 108, bold: true);
        _stopButton = MakeButton("关闭 DSH", Color.White, Color.FromArgb(185, 28, 28),
            Color.FromArgb(254, 202, 202), 108);
        _restartButton = MakeButton("重启 DSH", Color.White, Color.FromArgb(15, 23, 42),
            Color.FromArgb(203, 213, 225), 108);
        _openButton = MakeButton("打开页面", Color.FromArgb(239, 246, 255), Color.FromArgb(29, 78, 216),
            Color.FromArgb(191, 219, 254), 98);
        actions.Controls.Add(_startButton);
        actions.Controls.Add(_stopButton);
        actions.Controls.Add(_restartButton);
        actions.Controls.Add(_openButton);

        var secondary = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.White,
            Margin = new Padding(0),
            Padding = new Padding(0),
        };
        _hideButton = MakeButton("隐藏到托盘", Color.FromArgb(248, 250, 252), Color.FromArgb(51, 65, 85),
            Color.FromArgb(203, 213, 225), 106);
        _exitButton = MakeButton("退出并关闭 DSH", Color.White, Color.FromArgb(185, 28, 28),
            Color.FromArgb(254, 202, 202), 156);
        _exitButton.Margin = new Padding(0);
        secondary.Controls.Add(_hideButton);
        secondary.Controls.Add(_exitButton);

        buttonBar.Controls.Add(actions, 0, 0);
        buttonBar.Controls.Add(secondary, 1, 0);
        card.Controls.Add(buttonBar, 0, 4);

        _startButton.Click += async (_, _) => await StartDshAsync();
        _stopButton.Click += async (_, _) => await StopDshAsync();
        _restartButton.Click += async (_, _) => await RestartDshAsync();
        _openButton.Click += (_, _) => OpenDshPage();
        _hideButton.Click += (_, _) => HideToTray();
        _exitButton.Click += async (_, _) => await ExitAsync();
        _exportButton.Click += async (_, _) => await ExportConfigAsync();
        _importButton.Click += async (_, _) => await ImportConfigAsync();
        _deployButton.Click += async (_, _) => await DeployDshAsync();
        _marketButton.Click += async (_, _) => await InstallPluginMarketAsync();

        _toolTip = new ToolTip();
        _toolTip.SetToolTip(_urlValue, _config.DshUrl);
        _toolTip.SetToolTip(_workdirValue, _config.WorkingDirectory);
        _toolTip.SetToolTip(_autoStartCheck, "勾选后，登录 Windows 时会自动启动本控制程序，并由它启动 DSH。");
        _toolTip.SetToolTip(_hideButton, "关闭窗口或点击此按钮时，程序会留在系统托盘。");
        _toolTip.SetToolTip(_exportButton, "把当前 profile 配置、已安装插件和控制器配置导出为一个 zip 配置包。");
        _toolTip.SetToolTip(_importButton, "从配置包恢复配置。导入前会自动停止并备份当前配置。");
        _toolTip.SetToolTip(_deployButton, "自动安装 Node.js、最新版 DSH 和 pnpm 到本机托管运行时，可选同时安装插件市场。");
        _toolTip.SetToolTip(_marketButton, "在当前 profile 中安装 DSH 插件市场（dshmarket）。");

        return card;
    }

    private static Label MakeCaption(string text)
    {
        return new Label
        {
            Text = text,
            ForeColor = MutedColor,
            Font = new Font("Microsoft YaHei UI", 9.5F),
            AutoSize = false,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            BackColor = Color.White,
            Margin = new Padding(0),
        };
    }

    private static Label MakeValue(string text)
    {
        return new Label
        {
            Text = text,
            ForeColor = TextColor,
            Font = new Font("Microsoft YaHei UI", 9.5F),
            AutoSize = false,
            Dock = DockStyle.Fill,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            BackColor = Color.White,
            Margin = new Padding(0),
        };
    }

    private static Button MakeButton(
        string text,
        Color background,
        Color foreground,
        Color border,
        int width,
        bool bold = false)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(width, 38),
            FlatStyle = FlatStyle.Flat,
            BackColor = background,
            ForeColor = foreground,
            Font = new Font("Microsoft YaHei UI", 9.5F, bold ? FontStyle.Bold : FontStyle.Regular),
            UseVisualStyleBackColor = false,
            Cursor = Cursors.Hand,
            Margin = new Padding(0, 0, 8, 0),
            TabStop = true,
        };
        button.FlatAppearance.BorderSize = 1;
        button.FlatAppearance.BorderColor = border;
        button.FlatAppearance.MouseOverBackColor = ControlPaint.Light(background, 0.06f);
        button.FlatAppearance.MouseDownBackColor = ControlPaint.Dark(background, 0.04f);
        return button;
    }

    private static Button MakeLinkButton(string text)
    {
        var button = new Button
        {
            Text = text,
            Width = 78,
            Height = 26,
            FlatStyle = FlatStyle.Flat,
            BackColor = PageColor,
            ForeColor = Color.FromArgb(37, 99, 235),
            Font = new Font("Microsoft YaHei UI", 9F),
            UseVisualStyleBackColor = false,
            Cursor = Cursors.Hand,
            Margin = new Padding(0),
            TabStop = false,
        };
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = Color.FromArgb(226, 232, 240);
        return button;
    }

    private void BuildTray()
    {
        _trayMenu = new ContextMenuStrip
        {
            ShowImageMargin = false,
            ShowCheckMargin = true,
            Font = new Font("Microsoft YaHei UI", 9.5F),
        };
        _trayStart = new ToolStripMenuItem("开启 DSH");
        _trayStop = new ToolStripMenuItem("关闭 DSH");
        _trayRestart = new ToolStripMenuItem("重启 DSH");
        _trayAutoStart = new ToolStripMenuItem("开机自启（同时自启本程序）")
        {
            ToolTipText = "勾选后，登录 Windows 时自动启动本程序和 DSH。",
        };
        _trayExport = new ToolStripMenuItem("导出配置…");
        _trayImport = new ToolStripMenuItem("导入配置…");
        _trayDeploy = new ToolStripMenuItem("一键部署 DSH…");
        _trayMarket = new ToolStripMenuItem("安装插件市场…");
        _trayExit = new ToolStripMenuItem("退出控制程序并关闭 DSH");

        _trayStart.Click += async (_, _) => await StartDshAsync();
        _trayStop.Click += async (_, _) => await StopDshAsync();
        _trayRestart.Click += async (_, _) => await RestartDshAsync();
        _trayAutoStart.Click += (_, _) => ApplyAutoStart(!SafeAutoStartEnabled());
        _trayExport.Click += async (_, _) => await ExportConfigAsync();
        _trayImport.Click += async (_, _) => await ImportConfigAsync();
        _trayDeploy.Click += async (_, _) => await DeployDshAsync();
        _trayMarket.Click += async (_, _) => await InstallPluginMarketAsync();
        _trayExit.Click += async (_, _) => await ExitAsync();
        _trayMenu.Opening += (_, _) => RefreshTrayMenu();

        _trayMenu.Items.Add(_trayStart);
        _trayMenu.Items.Add(_trayStop);
        _trayMenu.Items.Add(_trayRestart);
        _trayMenu.Items.Add(new ToolStripSeparator());
        _trayMenu.Items.Add(_trayAutoStart);
        _trayMenu.Items.Add(new ToolStripSeparator());
        _trayMenu.Items.Add(_trayExport);
        _trayMenu.Items.Add(_trayImport);
        _trayMenu.Items.Add(new ToolStripSeparator());
        _trayMenu.Items.Add(_trayDeploy);
        _trayMenu.Items.Add(_trayMarket);
        _trayMenu.Items.Add(new ToolStripSeparator());
        _trayMenu.Items.Add(_trayExit);

        _notifyIcon = new NotifyIcon
        {
            Icon = _baseIcon,
            Text = "DSH 控制器",
            ContextMenuStrip = _trayMenu,
            Visible = true,
        };
        _notifyIcon.DoubleClick += (_, _) => ShowFromTray();
        _notifyIcon.BalloonTipClicked += (_, _) => ShowFromTray();
    }

    private void CreateTrayIcons()
    {
        _trayIcons[DshState.Stopped] = MakeTrayIcon(Color.FromArgb(148, 163, 184));
        _trayIcons[DshState.Starting] = MakeTrayIcon(Color.FromArgb(245, 158, 11));
        _trayIcons[DshState.Running] = MakeTrayIcon(Color.FromArgb(34, 197, 94));
        _trayIcons[DshState.Stopping] = MakeTrayIcon(Color.FromArgb(245, 158, 11));
        _trayIcons[DshState.Restarting] = MakeTrayIcon(Color.FromArgb(245, 158, 11));
        _trayIcons[DshState.External] = MakeTrayIcon(Color.FromArgb(59, 130, 246));
    }

    private Icon MakeTrayIcon(Color dotColor)
    {
        using var bitmap = new Bitmap(32, 32);
        using (Graphics g = Graphics.FromImage(bitmap))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            using Bitmap baseBitmap = _baseIcon.ToBitmap();
            g.DrawImage(baseBitmap, new Rectangle(0, 0, 32, 32));
            using var white = new SolidBrush(Color.White);
            g.FillEllipse(white, 18, 18, 14, 14);
            using var dot = new SolidBrush(dotColor);
            g.FillEllipse(dot, 21, 21, 8, 8);
        }

        IntPtr handle = bitmap.GetHicon();
        try
        {
            using Icon temporary = Icon.FromHandle(handle);
            return (Icon)temporary.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    private void OnControllerLog(DshLogEntry entry)
    {
        if (IsDisposed || Disposing)
        {
            return;
        }
        if (InvokeRequired)
        {
            if (!IsHandleCreated)
            {
                return;
            }
            try
            {
                BeginInvoke(new Action<DshLogEntry>(OnControllerLog), entry);
            }
            catch (InvalidOperationException)
            {
                // The window is closing.
            }
            return;
        }
        AppendLog(entry);
    }

    private void OnControllerStateChanged(DshState state)
    {
        if (IsDisposed || Disposing)
        {
            return;
        }
        if (InvokeRequired)
        {
            if (!IsHandleCreated)
            {
                return;
            }
            try
            {
                BeginInvoke(new Action<DshState>(OnControllerStateChanged), state);
            }
            catch (InvalidOperationException)
            {
                // The window is closing.
            }
            return;
        }
        UpdateUi(state);
    }

    private void UpdateUi(DshState state)
    {
        (string badgeText, Color accent, Color fill) = state switch
        {
            DshState.Stopped => ("已停止", Color.FromArgb(100, 116, 139), Color.FromArgb(226, 232, 240)),
            DshState.Starting => ("正在启动…", Color.FromArgb(217, 119, 6), Color.FromArgb(254, 243, 199)),
            DshState.Running => ("运行中", Color.FromArgb(22, 163, 74), Color.FromArgb(220, 252, 231)),
            DshState.Stopping => ("正在停止…", Color.FromArgb(217, 119, 6), Color.FromArgb(254, 243, 199)),
            DshState.Restarting => ("正在重启…", Color.FromArgb(217, 119, 6), Color.FromArgb(254, 243, 199)),
            DshState.External => ("运行中（外部）", Color.FromArgb(37, 99, 235), Color.FromArgb(219, 234, 254)),
            _ => ("已停止", Color.FromArgb(100, 116, 139), Color.FromArgb(226, 232, 240)),
        };
        _statusBadge.SetStatus(badgeText, accent, fill);

        bool idle = !_exiting && !_busy;
        bool canStart = idle && state == DshState.Stopped;
        bool canStop = idle && state is DshState.Starting or DshState.Running;
        bool canRestart = idle && state is DshState.Starting or DshState.Running;
        bool canOpen = !_exiting && state is DshState.Running or DshState.External;

        _startButton.Enabled = canStart;
        _stopButton.Enabled = canStop;
        _restartButton.Enabled = canRestart;
        _openButton.Enabled = canOpen;
        _hideButton.Enabled = !_exiting;
        _exitButton.Enabled = !_exiting && !_busy;
        _clearButton.Enabled = !_exiting;
        _autoStartCheck.Enabled = idle;
        _exportButton.Enabled = idle;
        _importButton.Enabled = idle;
        _deployButton.Enabled = idle;
        _marketButton.Enabled = idle;

        if (_trayIcons.TryGetValue(state, out Icon? icon))
        {
            _notifyIcon.Icon = icon;
        }
        _notifyIcon.Text = state switch
        {
            DshState.Stopped => "DSH 控制器 - 已停止",
            DshState.Starting => "DSH 控制器 - 正在启动",
            DshState.Running => "DSH 控制器 - 运行中",
            DshState.Stopping => "DSH 控制器 - 正在停止",
            DshState.Restarting => "DSH 控制器 - 正在重启",
            DshState.External => "DSH 控制器 - 外部运行中",
            _ => "DSH 控制器",
        };
    }

    private void RefreshTrayMenu()
    {
        DshState state = _controller.State;
        bool idle = !_exiting && !_busy;
        _trayStart.Enabled = idle && state == DshState.Stopped;
        _trayStop.Enabled = idle && state is DshState.Starting or DshState.Running;
        _trayRestart.Enabled = idle && state is DshState.Starting or DshState.Running;
        _trayAutoStart.Enabled = idle;
        _trayExport.Enabled = idle;
        _trayImport.Enabled = idle;
        _trayDeploy.Enabled = idle;
        _trayMarket.Enabled = idle;
        _trayExit.Enabled = !_exiting && !_busy;
        _trayAutoStart.Checked = SafeAutoStartEnabled();
    }

    private bool SafeAutoStartEnabled()
    {
        try
        {
            return AutoStartManager.IsEnabled();
        }
        catch
        {
            return false;
        }
    }

    private void RefreshAutoStartUi()
    {
        bool enabled = SafeAutoStartEnabled();
        _suppressAutoStartCheck = true;
        _autoStartCheck.Checked = enabled;
        _suppressAutoStartCheck = false;
        _trayAutoStart.Checked = enabled;
    }

    private void ApplyAutoStart(bool enabled)
    {
        try
        {
            AutoStartManager.SetEnabled(enabled, ExecutablePath, _configPath, _defaultConfigPath);
            UiLog(LogLevel.Success, enabled
                ? "已开启开机自启：登录 Windows 后将自动启动本程序，并由本程序启动 DSH。"
                : "已关闭开机自启。");
        }
        catch (Exception ex)
        {
            UiLog(LogLevel.Error, $"设置开机自启失败：{ex.Message}");
        }
        RefreshAutoStartUi();
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        if (IsDisposed)
        {
            return;
        }
        Cursor = busy ? Cursors.WaitCursor : Cursors.Default;
        UpdateUi(_controller.State);
        RefreshTrayMenu();
    }

    private async Task ExportConfigAsync()
    {
        if (_exiting || _busy)
        {
            return;
        }

        string profile = ConfigTransfer.GetProfileName(_config);
        string dshHome = ConfigTransfer.GetDshHome(_config);
        using var dialog = new SaveFileDialog
        {
            Title = "导出 DSH 配置",
            Filter = "DSH 配置包 (*.zip)|*.zip",
            DefaultExt = "zip",
            AddExtension = true,
            OverwritePrompt = true,
            FileName = $"dsh-config-{profile}-{DateTime.Now:yyyyMMdd-HHmmss}.zip",
        };
        string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (Directory.Exists(documents))
        {
            dialog.InitialDirectory = documents;
        }
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        using var optionsDialog = new ConfigExportOptionsDialog(profile, dshHome);
        if (optionsDialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        ConfigExportOptions options = optionsDialog.Options;
        string zipPath = dialog.FileName;
        var progress = new Progress<string>(message => UiLog(LogLevel.App, message));
        SetBusy(true);
        try
        {
            UiLog(LogLevel.App, $"开始导出配置：{zipPath}");
            ConfigExportResult result = await Task.Run(() => ConfigTransfer.Export(
                _config,
                _configPath,
                zipPath,
                options,
                progress));

            UiLog(LogLevel.Success, $"配置已导出：{result.Path}");
            UiLog(LogLevel.App,
                $"profile “{result.Profile}”，{result.FileCount} 个文件，" +
                $"{(result.IncludesPlugins ? "含已安装插件" : "不含插件文件")}" +
                $"{(result.IncludesControllerConfig ? "，含控制器配置" : "")}，大小 {FormatSize(result.Bytes)}。");
            foreach (string warning in result.Warnings)
            {
                UiLog(LogLevel.Warning, warning);
            }

            DialogResult openFolder = MessageBox.Show(
                this,
                $"配置已导出：\n{result.Path}\n\n包含 {result.FileCount} 个文件，大小 {FormatSize(result.Bytes)}。\n是否打开所在文件夹？",
                "导出完成",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Information);
            if (openFolder == DialogResult.Yes)
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{result.Path}\"")
                {
                    UseShellExecute = true,
                });
            }
        }
        catch (Exception ex)
        {
            UiLog(LogLevel.Error, $"导出配置失败：{ex.Message}");
            MessageBox.Show(this, $"导出配置失败：\n{ex.Message}", "导出配置",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task ImportConfigAsync()
    {
        if (_exiting || _busy)
        {
            return;
        }

        using var dialog = new OpenFileDialog
        {
            Title = "导入 DSH 配置",
            Filter = "DSH 配置包 (*.zip)|*.zip|所有文件 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        string archivePath = dialog.FileName;
        string currentProfile = ConfigTransfer.GetProfileName(_config);
        ConfigImportPlan plan;
        try
        {
            plan = ConfigTransfer.Inspect(archivePath, currentProfile);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法读取配置包：\n{ex.Message}", "导入配置",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        string targetHome = plan.DshHome ?? ConfigTransfer.GetDshHome(_config);
        string summary = BuildImportSummary(plan, currentProfile, targetHome);
        if (MessageBox.Show(
                this,
                summary + "\n导入前会自动备份当前配置。是否继续？",
                "确认导入",
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Question) != DialogResult.OK)
        {
            return;
        }

        if (_controller.State == DshState.External)
        {
            MessageBox.Show(
                this,
                "当前 DSH 正在由外部进程运行，控制程序无法安全地停止它。\n请先手动停止该 DSH 进程，然后再导入配置。",
                "无法导入",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        SetBusy(true);
        bool stoppedByUs = false;
        try
        {
            if (_controller.State is DshState.Starting or DshState.Running or DshState.Restarting)
            {
                UiLog(LogLevel.App, "导入配置前先停止 DSH…");
                await _controller.StopAsync();
                stoppedByUs = true;
                if (_controller.State != DshState.Stopped)
                {
                    UiLog(LogLevel.Error, "DSH 未能停止，已取消导入。");
                    return;
                }
            }

            string backupDirectory = ConfigTransfer.GetBackupDirectory();
            var progress = new Progress<string>(message => UiLog(LogLevel.App, message));
            UiLog(LogLevel.App, $"开始导入配置：{archivePath}");
            ConfigImportResult result = await Task.Run(() => ConfigTransfer.Import(
                _config,
                _configPath,
                archivePath,
                backupDirectory,
                progress));

            _urlValue.Text = _config.DshUrl;
            _workdirValue.Text = _config.WorkingDirectory;
            _toolTip.SetToolTip(_urlValue, _config.DshUrl);
            _toolTip.SetToolTip(_workdirValue, _config.WorkingDirectory);

            UiLog(LogLevel.Success, $"配置已导入：{result.FilesRestored} 个文件，profile “{result.Profile}”。");
            UiLog(LogLevel.App, $"DSH_HOME：{result.DshHome}");
            if (result.RestoredPlugins)
            {
                UiLog(LogLevel.Success, "已恢复已安装插件文件（node_modules）。");
            }
            if (result.ControllerConfigApplied)
            {
                UiLog(LogLevel.App, "控制器配置（dsh-control.json）已更新。");
            }
            if (result.BackupPath is not null)
            {
                UiLog(LogLevel.App, $"导入前备份：{result.BackupPath}");
            }
            foreach (string warning in result.Warnings)
            {
                UiLog(LogLevel.Warning, warning);
            }

            string completionMessage =
                $"配置导入完成：已恢复 {result.FilesRestored} 个文件，profile “{result.Profile}”。" +
                (result.BackupPath is not null ? $"\n\n导入前备份：{result.BackupPath}" : "");
            bool restart = false;
            if (stoppedByUs)
            {
                restart = MessageBox.Show(
                    this,
                    completionMessage + "\n\n是否立即启动 DSH？",
                    "导入完成",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question) == DialogResult.Yes;
            }
            else
            {
                MessageBox.Show(this, completionMessage, "导入完成",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }

            if (restart)
            {
                try
                {
                    await _controller.StartAsync();
                }
                catch (Exception ex)
                {
                    UiLog(LogLevel.Error, $"导入后启动 DSH 失败：{ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            UiLog(LogLevel.Error, $"导入配置失败：{ex.Message}");
            string extra = stoppedByUs ? "\n\nDSH 当前保持停止状态，可稍后手动开启。" : "";
            MessageBox.Show(this, $"导入配置失败：\n{ex.Message}{extra}", "导入配置",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task DeployDshAsync()
    {
        if (_exiting || _busy)
        {
            return;
        }

        string profile = ConfigTransfer.GetProfileName(_config);
        using var dialog = new DeployOptionsDialog(profile, DshDeployer.GetRuntimeRoot());
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        if (_controller.State == DshState.External)
        {
            MessageBox.Show(
                this,
                "当前 DSH 正在由外部进程运行，控制程序无法安全地停止它。\n请先手动停止该 DSH 进程，然后再部署。",
                "无法部署",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        bool includeMarket = dialog.IncludePluginMarket;
        SetBusy(true);
        try
        {
            if (_controller.State is DshState.Starting or DshState.Running or DshState.Restarting)
            {
                UiLog(LogLevel.App, "部署前先停止 DSH…");
                await _controller.StopAsync();
                if (_controller.State != DshState.Stopped)
                {
                    UiLog(LogLevel.Error, "DSH 未能停止，已取消部署。");
                    return;
                }
            }

            var progress = new Progress<string>(message => UiLog(LogLevel.App, message));
            UiLog(LogLevel.App, "开始一键部署 DSH…");
            var options = new DeployOptions { InstallPluginMarket = includeMarket };
            DeployResult result = await Task.Run(() => DshDeployer.Deploy(_config, options, progress));

            _config.NodePath = result.NodePath;
            _config.DshScriptPath = result.DshPath;
            _config.Save(_configPath);

            UiLog(LogLevel.Success, $"DSH 部署完成：Node {result.NodeVersion}，DSH {result.DshVersion}。");
            UiLog(LogLevel.App, $"运行时目录：{result.RuntimeRoot}");
            UiLog(LogLevel.App, $"Node 路径：{result.NodePath}");
            UiLog(LogLevel.App, $"DSH 脚本：{result.DshPath}");
            UiLog(LogLevel.App, $"pnpm 路径：{result.PnpmPath}");
            UiLog(
                LogLevel.Success,
                result.PluginMarketInstalled
                    ? $"插件市场 {DshDeployer.MarketPackage} 已安装到 profile “{profile}”。"
                    : "未安装插件市场，可稍后使用“安装插件市场…”单独安装。");
            UiLog(LogLevel.App, "控制器配置已更新，后续启动将使用该托管运行时。");
            foreach (string warning in result.Warnings)
            {
                UiLog(LogLevel.Warning, warning);
            }

            bool start = MessageBox.Show(
                this,
                $"DSH 部署完成。\n\nNode：{result.NodeVersion}\nDSH：{result.DshVersion}\nProfile：{profile}\n运行时目录：{result.RuntimeRoot}\n\n是否立即启动 DSH？",
                "部署完成",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Information) == DialogResult.Yes;
            if (start)
            {
                try
                {
                    await _controller.StartAsync();
                }
                catch (Exception ex)
                {
                    UiLog(LogLevel.Error, $"部署后启动 DSH 失败：{ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            UiLog(LogLevel.Error, $"一键部署失败：{ex.Message}");
            MessageBox.Show(this, $"一键部署失败：\n{ex.Message}", "一键部署 DSH",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task InstallPluginMarketAsync()
    {
        if (_exiting || _busy)
        {
            return;
        }

        if (_controller.State == DshState.External)
        {
            MessageBox.Show(
                this,
                "当前 DSH 正在由外部进程运行，控制程序无法安全地停止它。\n请先手动停止该 DSH 进程，然后再安装插件市场。",
                "无法安装",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        string profile = ConfigTransfer.GetProfileName(_config);
        if (MessageBox.Show(
                this,
                $"将在 profile “{profile}” 中安装 DSH 插件市场（{DshDeployer.MarketPackage}）。\n\n安装前会停止正在运行的 DSH。是否继续？",
                "安装插件市场",
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Question) != DialogResult.OK)
        {
            return;
        }

        SetBusy(true);
        try
        {
            if (_controller.State is DshState.Starting or DshState.Running or DshState.Restarting)
            {
                UiLog(LogLevel.App, "安装插件市场前先停止 DSH…");
                await _controller.StopAsync();
                if (_controller.State != DshState.Stopped)
                {
                    UiLog(LogLevel.Error, "DSH 未能停止，已取消安装。");
                    return;
                }
            }

            var progress = new Progress<string>(message => UiLog(LogLevel.App, message));
            UiLog(LogLevel.App, $"开始安装 DSH 插件市场 {DshDeployer.MarketPackage}…");
            PluginInstallResult result = await Task.Run(() => DshDeployer.InstallPluginMarket(_config, progress));

            UiLog(LogLevel.Success, $"插件市场 {result.MarketPackage} 已安装到 profile “{result.Profile}”。");
            UiLog(LogLevel.App, $"DSH：{result.DshPath}");
            UiLog(LogLevel.App, $"pnpm：{result.PnpmPath}");

            bool start = MessageBox.Show(
                this,
                $"DSH 插件市场 {result.MarketPackage} 已安装到 profile “{result.Profile}”。\n\n是否立即启动 DSH？",
                "安装完成",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Information) == DialogResult.Yes;
            if (start)
            {
                try
                {
                    await _controller.StartAsync();
                }
                catch (Exception ex)
                {
                    UiLog(LogLevel.Error, $"安装后启动 DSH 失败：{ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            UiLog(LogLevel.Error, $"安装插件市场失败：{ex.Message}");
            MessageBox.Show(this, $"安装插件市场失败：\n{ex.Message}", "安装插件市场",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private static string BuildImportSummary(ConfigImportPlan plan, string currentProfile, string targetHome)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"配置包：{plan.ArchivePath}");
        sb.AppendLine($"Profile：{plan.Profile}");
        sb.AppendLine($"目标 DSH_HOME：{targetHome}");
        if (!string.IsNullOrEmpty(plan.DshVersion))
        {
            sb.AppendLine($"DSH 版本：{plan.DshVersion}");
        }
        if (!string.IsNullOrEmpty(plan.ExportedAt))
        {
            sb.AppendLine($"导出时间：{plan.ExportedAt}");
        }
        sb.AppendLine($"文件数：{plan.FileCount}（解压后约 {FormatSize(plan.UncompressedBytes)}）");
        sb.AppendLine(plan.IncludesPlugins
            ? $"包含插件文件（node_modules），清单中的依赖数：{plan.PluginCount}"
            : $"不含插件文件，清单中的依赖数：{plan.PluginCount}");
        sb.AppendLine(plan.IncludesControllerConfig
            ? "包含控制器配置（dsh-control.json），导入后会更新本程序的启动配置。"
            : "不含控制器配置，将保留本程序当前的启动配置。");
        if (plan.Layout == "legacy-profile")
        {
            sb.AppendLine("检测到旧格式配置包（profile 文件位于压缩包根目录），将按兼容模式导入。");
        }
        if (!plan.IncludesControllerConfig &&
            !string.Equals(plan.Profile, currentProfile, StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine($"注意：配置包的 profile 为 “{plan.Profile}”，当前控制器使用的是 “{currentProfile}”，导入将无法进行，请先调整控制器配置。");
        }
        return sb.ToString();
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }
        if (bytes < 1024L * 1024)
        {
            return $"{bytes / 1024.0:0.0} KB";
        }
        if (bytes < 1024L * 1024 * 1024)
        {
            return $"{bytes / (1024.0 * 1024):0.0} MB";
        }
        return $"{bytes / (1024.0 * 1024 * 1024):0.00} GB";
    }

    private async Task StartDshAsync()
    {
        if (_exiting)
        {
            return;
        }
        try
        {
            await _controller.StartAsync();
        }
        catch (Exception ex)
        {
            UiLog(LogLevel.Error, $"启动操作失败：{ex.Message}");
        }
    }

    private async Task StopDshAsync()
    {
        if (_exiting)
        {
            return;
        }
        try
        {
            await _controller.StopAsync();
        }
        catch (Exception ex)
        {
            UiLog(LogLevel.Error, $"关闭操作失败：{ex.Message}");
        }
    }

    private async Task RestartDshAsync()
    {
        if (_exiting)
        {
            return;
        }
        try
        {
            await _controller.RestartAsync();
        }
        catch (Exception ex)
        {
            UiLog(LogLevel.Error, $"重启操作失败：{ex.Message}");
        }
    }

    private void OpenDshPage()
    {
        try
        {
            string url = _controller.ActiveUrl ?? _config.DshUrl;
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true,
            });
            UiLog(LogLevel.App, $"已打开 DSH 页面：{url}");
        }
        catch (Exception ex)
        {
            UiLog(LogLevel.Error, $"打开 DSH 页面失败：{ex.Message}");
        }
    }

    private void ClearLog()
    {
        _logBox.Clear();
        UiLog(LogLevel.App, "日志显示已清空（日志文件保留）。");
    }

    private void HideToTray()
    {
        if (!Visible)
        {
            return;
        }
        Hide();
        if (!_balloonShown)
        {
            _balloonShown = true;
            _notifyIcon.ShowBalloonTip(
                2500,
                "DSH 控制器",
                "程序已隐藏到系统托盘。右键托盘图标可开启、关闭或重启 DSH。",
                ToolTipIcon.Info);
        }
    }

    private void ShowFromTray()
    {
        if (_exiting || IsDisposed)
        {
            return;
        }
        if (!Visible)
        {
            Show();
        }
        if (WindowState == FormWindowState.Minimized)
        {
            WindowState = FormWindowState.Normal;
        }
        Activate();
        BringToFront();
    }

    private async Task ExitAsync()
    {
        if (_exiting)
        {
            return;
        }
        _exiting = true;
        UiLog(LogLevel.App, "正在退出控制程序并关闭 DSH...");
        UpdateUi(_controller.State);
        try
        {
            await _controller.StopAsync();
        }
        catch (Exception ex)
        {
            UiLog(LogLevel.Warning, $"退出时关闭 DSH 出现问题：{ex.Message}");
        }

        _notifyIcon.Visible = false;
        try
        {
            Close();
        }
        catch
        {
            // Best effort.
        }
        Cleanup();
        Application.ExitThread();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        Cleanup();
        base.OnFormClosed(e);
    }

    private void Cleanup()
    {
        if (_cleanedUp)
        {
            return;
        }
        _cleanedUp = true;

        try
        {
            _activateTimer?.Stop();
            _activateTimer?.Dispose();
            _autoStartTimer?.Stop();
            _autoStartTimer?.Dispose();
        }
        catch
        {
            // Ignore.
        }

        _controller.LogReceived -= OnControllerLog;
        _controller.StateChanged -= OnControllerStateChanged;
        try
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
        }
        catch
        {
            // Ignore.
        }
        _trayMenu?.Dispose();
        _controller.Dispose();
        foreach (Icon icon in _trayIcons.Values)
        {
            icon.Dispose();
        }
        _trayIcons.Clear();
        _toolTip?.Dispose();
        if (!ReferenceEquals(_baseIcon, SystemIcons.Application))
        {
            _baseIcon.Dispose();
        }
    }

    private void UiLog(LogLevel level, string message)
    {
        AppendLog(new DshLogEntry(level, message));
    }

    private void AppendLog(DshLogEntry entry)
    {
        string message = (entry.Message ?? "")
            .Replace("\r\n", "\n")
            .Replace('\r', '\n');
        string[] lines = message.Split('\n');
        string source = entry.Level is LogLevel.Output or LogLevel.ErrorOutput ? "[DSH] " : "[控制] ";
        Color color = entry.Level switch
        {
            LogLevel.Success => Color.FromArgb(134, 239, 172),
            LogLevel.Warning => Color.FromArgb(252, 211, 77),
            LogLevel.Error => Color.FromArgb(252, 165, 165),
            LogLevel.Output => Color.FromArgb(226, 232, 240),
            LogLevel.ErrorOutput => Color.FromArgb(252, 165, 165),
            _ => Color.FromArgb(147, 197, 253),
        };

        for (int i = 0; i < lines.Length; i++)
        {
            string prefix = i == 0
                ? $"[{entry.Time:HH:mm:ss}] {source}"
                : new string(' ', 17);
            string line = prefix + lines[i] + Environment.NewLine;
            AppendColoredText(line, color);
            WriteLogFile(line);
        }
        _logBox.SelectionStart = _logBox.TextLength;
        _logBox.SelectionLength = 0;
        _logBox.ScrollToCaret();
    }

    private void AppendColoredText(string text, Color color)
    {
        if (_logBox.TextLength > 300_000)
        {
            TrimLog();
        }
        _logBox.SelectionStart = _logBox.TextLength;
        _logBox.SelectionLength = 0;
        _logBox.SelectionColor = color;
        _logBox.AppendText(text);
        _logBox.SelectionColor = _logBox.ForeColor;
    }

    private void TrimLog()
    {
        int cut = _logBox.TextLength / 4;
        int newline = _logBox.Text.IndexOf('\n', Math.Min(cut, Math.Max(0, _logBox.TextLength - 1)));
        if (newline < 0)
        {
            newline = cut;
        }
        _logBox.ReadOnly = false;
        _logBox.Select(0, Math.Min(newline + 1, _logBox.TextLength));
        _logBox.SelectedText = string.Empty;
        _logBox.ReadOnly = true;
    }

    private void WriteLogFile(string line)
    {
        try
        {
            lock (_logFileLock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_logFilePath)!);
                File.AppendAllText(_logFilePath, line, Utf8NoBom);
            }
        }
        catch
        {
            // File logging is optional.
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr handle);
}
