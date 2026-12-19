namespace DshControl;

internal sealed class ConfigExportOptionsDialog : Form
{
    private readonly CheckBox _includePlugins;
    private readonly CheckBox _includeController;

    public ConfigExportOptions Options { get; private set; } = new();

    public ConfigExportOptionsDialog(string profile, string dshHome)
    {
        Text = "导出选项";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(540, 268);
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
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var info = new Label
        {
            Text = $"将导出 profile “{profile}” 的配置\r\nDSH_HOME：{dshHome}",
            AutoSize = true,
            ForeColor = Color.FromArgb(51, 65, 85),
            BackColor = Color.White,
            Margin = new Padding(0, 0, 0, 10),
        };
        layout.Controls.Add(info, 0, 0);

        _includePlugins = new CheckBox
        {
            Text = "包含已安装插件文件（node_modules）\r\n体积较大，但可在新机器上离线恢复全部插件。",
            Checked = true,
            AutoSize = true,
            ForeColor = Color.FromArgb(15, 23, 42),
            BackColor = Color.White,
            Margin = new Padding(0, 0, 0, 8),
        };
        layout.Controls.Add(_includePlugins, 0, 1);

        _includeController = new CheckBox
        {
            Text = "包含控制器配置（dsh-control.json）\r\n导入时会替换目标机器上的启动配置（工作目录、DshArgs、DshUrl、DshHome 等）。",
            Checked = true,
            AutoSize = true,
            ForeColor = Color.FromArgb(15, 23, 42),
            BackColor = Color.White,
            Margin = new Padding(0, 0, 0, 8),
        };
        layout.Controls.Add(_includeController, 0, 2);

        var note = new Label
        {
            Text = "不包含会话记录、附件、缓存、日志和密钥文件（.env、.credentials.yaml、openai-gateway/api-key 等）；迁移后请重新填写密钥。",
            AutoSize = true,
            MaximumSize = new Size(500, 0),
            ForeColor = Color.FromArgb(100, 116, 139),
            BackColor = Color.White,
            Margin = new Padding(0, 0, 0, 8),
        };
        layout.Controls.Add(note, 0, 3);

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
            Text = "开始导出",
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
            Options = new ConfigExportOptions
            {
                IncludePlugins = _includePlugins.Checked,
                IncludeControllerConfig = _includeController.Checked,
            };
        };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);
        layout.Controls.Add(buttons, 0, 4);

        Controls.Add(layout);
        AcceptButton = ok;
        CancelButton = cancel;
    }
}
