using System.Drawing.Drawing2D;

namespace DshControl;

internal sealed class StatusBadge : Control
{
    private string _text = "已停止";
    private Color _accent = Color.FromArgb(100, 116, 139);
    private Color _fill = Color.FromArgb(226, 232, 240);

    public StatusBadge()
    {
        SetStyle(
            ControlStyles.UserPaint |
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw |
            ControlStyles.SupportsTransparentBackColor,
            true);
        BackColor = Color.Transparent;
        Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
        Size = new Size(142, 34);
    }

    public void SetStatus(string text, Color accent, Color fill)
    {
        _text = text;
        _accent = accent;
        _fill = fill;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        using var path = RoundedRectangle(new Rectangle(0, 0, Width - 1, Height - 1), Height / 2);
        using var fillBrush = new SolidBrush(_fill);
        g.FillPath(fillBrush, path);

        using var dotBrush = new SolidBrush(_accent);
        int dotSize = 8;
        g.FillEllipse(dotBrush, 13, (Height - dotSize) / 2, dotSize, dotSize);

        using var textBrush = new SolidBrush(Color.FromArgb(15, 23, 42));
        using var format = new StringFormat
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap,
        };
        g.DrawString(_text, Font, textBrush, new RectangleF(27, 0, Width - 34, Height), format);
    }

    private static GraphicsPath RoundedRectangle(Rectangle bounds, int radius)
    {
        int diameter = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Y, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }
}
