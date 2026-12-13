using System.Drawing;

namespace ScoStudio.App;

/// <summary>Neutral greys with a single amber accent, used only to mark what is active.</summary>
internal static class Theme
{
    public static readonly Color
        Editor = Color.FromArgb(0x1C, 0x1C, 0x1B), Panel = Color.FromArgb(0x26, 0x26, 0x25), Bar = Color.FromArgb(0x2E, 0x2E, 0x2C),
        Hover = Color.FromArgb(0x3A, 0x3A, 0x38), Line = Color.FromArgb(0x3D, 0x3D, 0x3A), Input = Color.FromArgb(0x1C, 0x1C, 0x1B),
        Text = Color.FromArgb(0xD6, 0xD3, 0xCB), Muted = Color.FromArgb(0x9A, 0x97, 0x8E), Faint = Color.FromArgb(0x62, 0x60, 0x5A),
        Accent = Color.FromArgb(0xD9, 0xA0, 0x3F), Error = Color.FromArgb(0xE0, 0x6C, 0x5A), Warning = Color.FromArgb(0xD9, 0xA0, 0x3F),
        Selection = Color.FromArgb(0x46, 0x44, 0x3C), CurrentLine = Color.FromArgb(0x24, 0x24, 0x22),
        Keyword = Color.FromArgb(0xC9, 0x8B, 0x6B), Native = Color.FromArgb(0x8F, 0xB5, 0xC4), Function = Color.FromArgb(0xDD, 0xC7, 0x8C),
        String = Color.FromArgb(0x9F, 0xB3, 0x7C), Number = Color.FromArgb(0xB7, 0xA3, 0xC9), Comment = Color.FromArgb(0x7A, 0x78, 0x70);

    public static Button Button(string text, EventHandler click)
    {
        var b = new Button
        {
            Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlatStyle = FlatStyle.Flat, BackColor = Bar, ForeColor = Text,
            Padding = new Padding(6, 1, 6, 1), Margin = new Padding(0, 0, 6, 0), UseVisualStyleBackColor = false, TabStop = false,
        };
        b.FlatAppearance.BorderColor = Line;
        b.FlatAppearance.MouseOverBackColor = Hover;
        b.FlatAppearance.MouseDownBackColor = Line;
        b.Click += click;
        return b;
    }

    public sealed class MenuRenderer() : ToolStripProfessionalRenderer(new MenuColours())
    {
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = !e.Item.Enabled ? Faint : e.Item is ToolStripMenuItem && e.Text == (e.Item as ToolStripMenuItem)!.ShortcutKeyDisplayString ? Muted : Text;
            base.OnRenderItemText(e);
        }
        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e) { e.ArrowColor = Muted; base.OnRenderArrow(e); }
        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e) { if (e.ToolStrip is ToolStripDropDown) base.OnRenderToolStripBorder(e); }
    }

    private sealed class MenuColours : ProfessionalColorTable
    {
        public override Color MenuStripGradientBegin => Bar;
        public override Color MenuStripGradientEnd => Bar;
        public override Color MenuItemSelected => Hover;
        public override Color MenuItemSelectedGradientBegin => Hover;
        public override Color MenuItemSelectedGradientEnd => Hover;
        public override Color MenuItemPressedGradientBegin => Panel;
        public override Color MenuItemPressedGradientMiddle => Panel;
        public override Color MenuItemPressedGradientEnd => Panel;
        public override Color MenuItemBorder => Hover;
        public override Color MenuBorder => Line;
        public override Color ToolStripDropDownBackground => Panel;
        public override Color ImageMarginGradientBegin => Panel;
        public override Color ImageMarginGradientMiddle => Panel;
        public override Color ImageMarginGradientEnd => Panel;
        public override Color SeparatorDark => Line;
        public override Color SeparatorLight => Panel;
        public override Color CheckBackground => Hover;
        public override Color CheckSelectedBackground => Hover;
        public override Color CheckPressedBackground => Hover;
        public override Color ButtonSelectedBorder => Line;
    }
}

/// <summary>A list that marks the selected row with a plain bar instead of a bright system colour.</summary>
internal sealed class FlatList : ListBox
{
    public Func<object, Color>? ColourOf { get; init; }

    public FlatList()
    {
        DrawMode = DrawMode.OwnerDrawFixed;
        BorderStyle = BorderStyle.None;
        IntegralHeight = false;
        BackColor = Theme.Panel;
        ForeColor = Theme.Text;
        Dock = DockStyle.Fill;
    }

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); ItemHeight = Font.Height + 6; }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= Items.Count) return;
        bool selected = (e.State & DrawItemState.Selected) != 0;
        using var back = new SolidBrush(selected ? Theme.Hover : BackColor);
        e.Graphics.FillRectangle(back, e.Bounds);
        if (selected) { using var bar = new SolidBrush(Theme.Accent); e.Graphics.FillRectangle(bar, e.Bounds.X, e.Bounds.Y, 3, e.Bounds.Height); }
        TextRenderer.DrawText(e.Graphics, Items[e.Index].ToString(), Font, new Rectangle(e.Bounds.X + 10, e.Bounds.Y, e.Bounds.Width - 12, e.Bounds.Height),
            ColourOf?.Invoke(Items[e.Index]) ?? Theme.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
    }
}

/// <summary>The row of open documents.</summary>
internal sealed class DocumentTabs : Control
{
    private const int CloseWidth = 22;
    private readonly List<(Document Document, Rectangle Bounds)> _tabs = [];
    private int _hover = -1;
    private bool _hoverClose;

    public Document? Active { get; private set; }
    public event Action<Document>? Chosen;
    public event Action<Document>? CloseAsked;

    public DocumentTabs()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Dock = DockStyle.Top;
        BackColor = Theme.Panel;
        Height = 30;
    }

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Height = Font.Height + 16; }

    public void Show(IReadOnlyList<Document> documents, Document? active)
    {
        Active = active;
        _tabs.Clear();
        var widths = documents.Select(d => TextRenderer.MeasureText(d.Title, Font).Width + 20 + CloseWidth).ToList();
        // When they do not all fit, every tab gives up the same share.
        double squeeze = Math.Min(1, Width / (double)Math.Max(1, widths.Sum()));
        int x = 0;
        for (int i = 0; i < documents.Count; i++)
        {
            int w = (int)(widths[i] * squeeze);
            _tabs.Add((documents[i], new Rectangle(x, 0, w, Height)));
            x += w;
        }
        Invalidate();
    }

    protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e); Show(_tabs.Select(t => t.Document).ToList(), Active); }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int i = _tabs.FindIndex(t => t.Bounds.Contains(e.Location));
        bool close = i >= 0 && e.X > _tabs[i].Bounds.Right - CloseWidth;
        if (i == _hover && close == _hoverClose) return;
        (_hover, _hoverClose) = (i, close);
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = -1; Invalidate(); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        int i = _tabs.FindIndex(t => t.Bounds.Contains(e.Location));
        if (i < 0) return;
        var document = _tabs[i].Document;
        if (e.Button == MouseButtons.Middle || (e.Button == MouseButtons.Left && e.X > _tabs[i].Bounds.Right - CloseWidth)) CloseAsked?.Invoke(document);
        else if (e.Button == MouseButtons.Left) Chosen?.Invoke(document);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        using var line = new Pen(Theme.Line);
        using var accent = new SolidBrush(Theme.Accent);
        using var open = new SolidBrush(Theme.Editor);
        e.Graphics.DrawLine(line, 0, Height - 1, Width, Height - 1);
        for (int i = 0; i < _tabs.Count; i++)
        {
            var (document, box) = _tabs[i];
            bool active = document == Active;
            if (active)
            {
                e.Graphics.FillRectangle(open, box);
                e.Graphics.FillRectangle(accent, box.X, 0, box.Width, 2);
            }
            e.Graphics.DrawLine(line, box.Right - 1, 0, box.Right - 1, Height);
            TextRenderer.DrawText(e.Graphics, document.Title, Font, new Rectangle(box.X + 8, 1, box.Width - CloseWidth - 6, box.Height - 1), active ? Theme.Text : Theme.Muted,
                TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);

            var c = new Point(box.Right - CloseWidth / 2 - 1, box.Height / 2);
            if (document.IsModified && !(i == _hover && _hoverClose)) e.Graphics.FillRectangle(accent, c.X - 3, c.Y - 3, 6, 6);
            else if (active || i == _hover)
            {
                using var cross = new Pen(i == _hover && _hoverClose ? Theme.Text : Theme.Faint, 1.4f);
                e.Graphics.DrawLine(cross, c.X - 4, c.Y - 4, c.X + 4, c.Y + 4);
                e.Graphics.DrawLine(cross, c.X + 4, c.Y - 4, c.X - 4, c.Y + 4);
            }
        }
    }
}
