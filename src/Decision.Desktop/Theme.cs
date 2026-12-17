namespace Decision.Desktop;

internal static class Theme
{
    public static readonly Color Shell = Color.FromArgb(12, 13, 16);
    public static readonly Color Panel = Color.FromArgb(22, 23, 27);
    public static readonly Color Raised = Color.FromArgb(31, 32, 38);
    public static readonly Color Hover = Color.FromArgb(37, 38, 45);
    public static readonly Color Border = Color.FromArgb(42, 43, 50);
    public static readonly Color Text = Color.FromArgb(236, 236, 239);
    public static readonly Color Muted = Color.FromArgb(160, 161, 170);
    public static readonly Color Accent = Color.FromArgb(91, 99, 255);
}

internal sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
{
    public DarkMenuRenderer() : base(new DarkColorTable())
    {
        RoundedEdges = false;
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        var isShortcut = e.Item is ToolStripMenuItem item && e.Text == item.ShortcutKeyDisplayString;
        e.TextColor = !e.Item.Enabled || isShortcut ? Theme.Muted : Theme.Text;

        base.OnRenderItemText(e);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = Theme.Muted;
        base.OnRenderArrow(e);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var r = new Rectangle(e.ImageRectangle.X + 3, e.ImageRectangle.Y + 3, e.ImageRectangle.Width - 6, e.ImageRectangle.Height - 6);
        using var brush = new SolidBrush(Theme.Accent);
        e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        e.Graphics.FillEllipse(brush, r);
    }

    private sealed class DarkColorTable : ProfessionalColorTable
    {
        public override Color MenuStripGradientBegin => Theme.Shell;
        public override Color MenuStripGradientEnd => Theme.Shell;
        public override Color ToolStripDropDownBackground => Theme.Panel;
        public override Color ImageMarginGradientBegin => Theme.Panel;
        public override Color ImageMarginGradientMiddle => Theme.Panel;
        public override Color ImageMarginGradientEnd => Theme.Panel;
        public override Color MenuBorder => Theme.Border;
        public override Color MenuItemBorder => Theme.Hover;
        public override Color MenuItemSelected => Theme.Hover;
        public override Color MenuItemSelectedGradientBegin => Theme.Hover;
        public override Color MenuItemSelectedGradientEnd => Theme.Hover;
        public override Color MenuItemPressedGradientBegin => Theme.Raised;
        public override Color MenuItemPressedGradientMiddle => Theme.Raised;
        public override Color MenuItemPressedGradientEnd => Theme.Raised;
        public override Color SeparatorDark => Theme.Border;
        public override Color SeparatorLight => Theme.Panel;
        public override Color CheckBackground => Theme.Panel;
        public override Color CheckSelectedBackground => Theme.Hover;
        public override Color CheckPressedBackground => Theme.Hover;
    }
}