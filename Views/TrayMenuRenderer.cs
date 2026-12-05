using System.Drawing;
using System.Windows.Forms;

namespace GDM.Views;

/// <summary>
/// Menú contextual de bandeja con el estilo claro de GDM: fondo blanco,
/// hover azul grisáceo, texto oscuro y acento #1477D4 — en lugar del
/// aspecto clásico de WinForms.
/// </summary>
public sealed class TrayMenuRenderer : ToolStripProfessionalRenderer
{
    private static readonly Color Bg = Color.FromArgb(0xFF, 0xFF, 0xFF);
    private static readonly Color Hover = Color.FromArgb(0xE6, 0xEE, 0xF5);
    private static readonly Color Pressed = Color.FromArgb(0xD9, 0xE2, 0xEA);
    private static readonly Color Text = Color.FromArgb(0x1C, 0x2A, 0x36);
    private static readonly Color TextDisabled = Color.FromArgb(0x9A, 0xA7, 0xB2);
    private static readonly Color Border = Color.FromArgb(0xD9, 0xE2, 0xEA);
    private static readonly Color Separator = Color.FromArgb(0xEA, 0xF0, 0xF5);
    private static readonly Color Accent = Color.FromArgb(0x14, 0x77, 0xD4);
    private static readonly Color CheckBg = Color.FromArgb(0xE8, 0xF3, 0xFB);

    public TrayMenuRenderer() : base(new TrayMenuColorTable()) { }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Enabled || (!e.Item.Selected && !e.Item.Pressed))
        {
            return;
        }

        Rectangle bounds = new(2, 1, e.Item.Width - 4, e.Item.Height - 2);
        Color fill = e.Item.Pressed ? Pressed : Hover;
        using var brush = new SolidBrush(fill);
        e.Graphics.FillRectangle(brush, bounds);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? Text : TextDisabled;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        using var pen = new Pen(Separator);
        int y = e.Item.Height / 2;
        e.Graphics.DrawLine(pen, 28, y, e.Item.Width - 8, y);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        using var pen = new Pen(Border);
        e.Graphics.DrawRectangle(pen, 0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
    }

    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
    {
        using var brush = new SolidBrush(Bg);
        e.Graphics.FillRectangle(brush, e.AffectedBounds);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = Text;
        base.OnRenderArrow(e);
    }

    private sealed class TrayMenuColorTable : ProfessionalColorTable
    {
        public override Color MenuBorder => Border;
        public override Color MenuItemBorder => Border;
        public override Color MenuItemSelected => Hover;
        public override Color MenuItemSelectedGradientBegin => Hover;
        public override Color MenuItemSelectedGradientEnd => Hover;
        public override Color MenuItemPressedGradientBegin => Pressed;
        public override Color MenuItemPressedGradientMiddle => Pressed;
        public override Color MenuItemPressedGradientEnd => Pressed;
        public override Color ToolStripDropDownBackground => Bg;
        public override Color ImageMarginGradientBegin => Bg;
        public override Color ImageMarginGradientMiddle => Bg;
        public override Color ImageMarginGradientEnd => Bg;
        public override Color SeparatorDark => Separator;
        public override Color SeparatorLight => Separator;
        public override Color MenuStripGradientBegin => Bg;
        public override Color MenuStripGradientEnd => Bg;
        public override Color ToolStripGradientBegin => Bg;
        public override Color ToolStripGradientMiddle => Bg;
        public override Color ToolStripGradientEnd => Bg;
        public override Color OverflowButtonGradientBegin => Bg;
        public override Color OverflowButtonGradientMiddle => Bg;
        public override Color OverflowButtonGradientEnd => Bg;
        public override Color ButtonSelectedGradientBegin => Hover;
        public override Color ButtonSelectedGradientMiddle => Hover;
        public override Color ButtonSelectedGradientEnd => Hover;
        public override Color ButtonPressedGradientBegin => Pressed;
        public override Color ButtonPressedGradientMiddle => Pressed;
        public override Color ButtonPressedGradientEnd => Pressed;
        public override Color CheckBackground => CheckBg;
        public override Color CheckSelectedBackground => Accent;
    }
}
