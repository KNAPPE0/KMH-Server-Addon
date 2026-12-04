using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace ColonyNexusSetup
{
    // The Colony Nexus mark from the website's geometry (32-unit box): a world, a ring tilted -22 degrees whose far half passes behind it, a moon.
    internal sealed class MarkControl : Control
    {
        public MarkControl(int size)
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
            Size = new Size(size, size);
            BackColor = Color.Transparent;
            TabStop = false;
            AccessibleRole = AccessibleRole.Graphic;
            AccessibleName = "Colony Nexus";
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Draw(e.Graphics, new RectangleF(0, 0, Width, Height));
        }

        public static void Draw(Graphics g, RectangleF box)
        {
            GraphicsState saved = g.Save();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            float k = Math.Min(box.Width, box.Height) / 32f;
            g.TranslateTransform(box.X, box.Y);
            g.ScaleTransform(k, k);
            Color ring = Theme.Styled ? Theme.P.Ring : SystemColors.ControlText;
            using (var pen = new Pen(ring, 1.6f))
            {
                Ring(g, pen, 180, 180);
                var world = new RectangleF(8, 9, 16, 16);
                using (var b = new LinearGradientBrush(world, Color.White, Color.Black, 45f))
                {
                    b.InterpolationColors = new ColorBlend
                    {
                        Colors = new[] { Color.FromArgb(0xff, 0xd7, 0xa3), Color.FromArgb(0xf0, 0xa2, 0x4a), Color.FromArgb(0xb4, 0x56, 0x0f) },
                        Positions = new[] { 0f, 0.5f, 1f },
                    };
                    g.FillEllipse(b, world);
                }
                Ring(g, pen, 0, 180);
                using (var moon = new SolidBrush(ring)) g.FillEllipse(moon, 25f, 4.5f, 4f, 4f);
            }
            g.Restore(saved);
        }

        private static void Ring(Graphics g, Pen pen, float start, float sweep)
        {
            GraphicsState s = g.Save();
            g.TranslateTransform(16, 17);
            g.RotateTransform(-22);
            g.DrawArc(pen, -14f, -4.6f, 28f, 9.2f, start, sweep);
            g.Restore(s);
        }
    }

    // The band at the top of the main window: mark, name, what this program is, and Help / Appearance.
    internal sealed class BrandHeader : Panel
    {
        public readonly LinkLabel Help = new LinkLabel { Text = "Help", AutoSize = true, Margin = new Padding(12, 0, 0, 0), AccessibleName = "Help and troubleshooting" };
        public readonly LinkLabel Appearance = new LinkLabel { Text = "Appearance", AutoSize = true, Margin = new Padding(12, 0, 0, 0), AccessibleName = "Appearance: match Windows, light or dark" };

        public BrandHeader(string subtitle)
        {
            Dock = DockStyle.Top;
            AutoSize = true;
            Padding = new Padding(16, 12, 16, 12);
            var t = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, RowCount = 1, Margin = Padding.Empty };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var mark = new MarkControl(40) { Margin = new Padding(0, 0, 12, 0) };
            var names = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Margin = Padding.Empty };
            names.Controls.Add(new Label { Text = "Colony Nexus", AutoSize = true, Font = Ui.Sized(15f, FontStyle.Bold), Margin = Padding.Empty, UseMnemonic = false });
            names.Controls.Add(Theme.Muted(new Label { Text = subtitle, AutoSize = true, Margin = new Padding(1, 0, 0, 0), UseMnemonic = false }));
            var links = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Right, Margin = Padding.Empty };
            links.Controls.Add(Help);
            links.Controls.Add(Appearance);
            t.Controls.Add(mark, 0, 0);
            t.Controls.Add(names, 1, 0);
            t.Controls.Add(links, 2, 0);
            Controls.Add(t);
            Tag = "header";
            Paint += (s, e) =>
            {
                if (!Theme.Styled) return;
                using (var pen = new Pen(Theme.P.Line)) e.Graphics.DrawLine(pen, 0, Height - 1, Width, Height - 1);
            };
            if (Theme.Styled) BackColor = Theme.P.Surface;
        }
    }

    // Legal and help documents, one click away and never in the way of installing.
    internal sealed class BrandFooter : Panel
    {
        public BrandFooter(IWin32Window owner)
        {
            Dock = DockStyle.Bottom;
            AutoSize = true;
            Padding = new Padding(16, 6, 16, 8);
            var t = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Margin = Padding.Empty };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            // One row: a row that may wrap is measured by the table as one link per line, which made the footer three times its height.
            var links = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty, Dock = DockStyle.Fill };
            foreach (Doc d in new[] { Doc.Privacy, Doc.License, Doc.Notices, Doc.Security })
            {
                var l = new LinkLabel { Text = Docs.Title(d), AutoSize = true, Margin = new Padding(0, 0, 14, 0) };
                Doc doc = d;
                l.LinkClicked += (s, e) => Docs.Show(owner, doc);
                links.Controls.Add(l);
            }
            t.Controls.Add(links, 0, 0);
            t.Controls.Add(Theme.Muted(new Label { Text = "Developed by KNAPPE0 & Esa — World Splice Studios", AutoSize = true, Anchor = AnchorStyles.Right, Margin = Padding.Empty, UseMnemonic = false }), 1, 0);
            Controls.Add(t);
            Paint += (s, e) =>
            {
                if (!Theme.Styled) return;
                using (var pen = new Pen(Theme.P.Line)) e.Graphics.DrawLine(pen, 0, 0, Width, 0);
            };
        }
    }
}
