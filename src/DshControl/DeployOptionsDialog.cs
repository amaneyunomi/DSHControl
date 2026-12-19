namespace DshControl;

internal sealed class DeployOptionsDialog : Form
{
    private readonly CheckBox _installMarket;

    public bool IncludePluginMarket => _installMarket.Checked;

    public DeployOptionsDialog(string profile, string runtimeRoot)
    {
        Text = "一键部署 DSH";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(560, 292);
        BackColor = Color.White;
        Font = new Font("Microsoft YaHei UI", 9.5F);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 5,
            BackColor = Color.White,
            Padding = new Padding(18, 14, 18, 14),
            Margin = new Padding(0),
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var info = new Label
        {
            Text = $"将部署最新版 DSH 到托管运行时\r\nProfile：{profile}\r\n运行时目录：{runtimeRoot}",
            AutoSize = true,
            ForeColor = Color.FromArgb(51, 65, 85),
            BackColor = Color.White,
            Margin = new Padding(0, 0, 0, 10),
        };
        layout.Controls.Add(info, 0, 0);

        _installMarket = new CheckBox
        {
            Text = "同时安装 DSH 插件市场（dshmarket）\r\n安装到当前 profile，并允许在 DSH 的“插件 → 插件市场”中浏览和安装插件。",
            Checked = true,
            AutoSize = true,
            ForeColor = Color.FromArgb(15, 23, 42),
            BackColor = Color.White,
            Margin = new Padding(0, 0, 0, 8),
        };
        layout.Controls.Add(_installMarket, 0, 1);

        var note = new Label
        {
            Text = "部署内容：自动检测 Node.js 版本要求，必要时下载 Node.js，安装最新版 @deepseek-ai/dsh 与 pnpm，并可同时安装插件市场 dshmarket。需要网络连接；完成后会把控制器配置切换到该托管运行时。部署前会自动停止正在运行的 DSH。",
            AutoSize = true,
            MaximumSize = new Size(520, 0),
            ForeColor = Color.FromArgb(100, 116, 139),
            BackColor = Color.White,
            Margin = new Padding(0, 0, 0, 8),
        };
        layout.Controls.Add(note, 0, 2);

        var hint = new Label
        {
            Text = "安装日志会显示在主窗口的运行日志中。",
            AutoSize = true,
            ForeColor = Color.FromArgb(100, 116, 139),
            BackColor = Color.White,
            Margin = new Padding(0, 0, 0, 8),
        };
        layout.Controls.Add(hint, 0, 3);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            BackColor = Color.White,
            Margin = new Padding(0, 6, 0, 0),
            Padding = new Padding(0),
        };
        var cancel = new Button
        {
            Text = "取消",
            DialogResult = DialogResult.Cancel,
            AutoSize = true,
            MinimumSize = new Size(84, 32),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.White,
            ForeColor = Color.FromArgb(51, 65, 85),
            Margin = new Padding(8, 0, 0, 0),
        };
        var ok = new Button
        {
            Text = "开始部署",
            AutoSize = true,
            MinimumSize = new Size(96, 32),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(37, 99, 235),
            ForeColor = Color.White,
            Margin = new Padding(0),
        };
        ok.FlatAppearance.BorderColor = Color.FromArgb(37, 99, 235);
        cancel.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
        ok.Click += (_, _) =>
        {
            DialogResult = DialogResult.OK;
            Close();
        };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);
        layout.Controls.Add(buttons, 0, 4);

        Controls.Add(layout);
        AcceptButton = ok;
        CancelButton = cancel;
    }
}
