using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ColonyNexusSetup
{
    internal sealed class Palette
    {
        public bool Dark;
        public Color Bg, Surface, Raised, Hover, Input, Line, Text, Muted, Accent, AccentHover, AccentText, Good, Warn, Bad, Selection, Ring;
    }

    // What this user picked for setup itself: the look, and whether the settings window opens with everything shown.
    internal static class Prefs
    {
        private static string FilePath => Path.Combine(ServerRegistry.DataDir, "preferences.json");
        private static Dictionary<string, object> _d;
        private static Dictionary<string, object> D => _d ?? (_d = Json.Read(FilePath) ?? new Dictionary<string, object>());

        public static string Theme
        {
            get
            {
                string forced = Environment.GetEnvironmentVariable("KMH_SELFTEST") == "1" ? Environment.GetEnvironmentVariable("CN_SETUP_THEME") : null;
                string v = forced ?? Json.Str(D, "theme");
                return v == "light" || v == "dark" ? v : "system";
            }
            set { D["theme"] = value; Save(); }
        }

        public static bool Advanced
        {
            get => Json.Bool(D, "advanced") ?? false;
            set { D["advanced"] = value; Save(); }
        }

        private static void Save()
        {
            try { Directory.CreateDirectory(ServerRegistry.DataDir); File.WriteAllText(FilePath, Json.Write(D)); } catch { }
        }
    }

    // The Colony Nexus colours (the website's palette), a light set with the same accent, and Windows' own colours in high contrast.
    internal static class Theme
    {
        public const string PrimaryTag = "primary";
        public const string MutedTag = "muted";
        public const string CardTag = "card";

        public static readonly Palette DarkSet = new Palette
        {
            Dark = true,
            Bg = Hex("0b0e13"), Surface = Hex("141922"), Raised = Hex("1b2230"), Hover = Hex("252e3f"), Input = Hex("0f131a"), Line = Hex("2b3444"),
            Text = Hex("eceff4"), Muted = Hex("9aa3b2"), Accent = Hex("f0a24a"), AccentHover = Hex("f5b469"), AccentText = Hex("0b0e13"),
            Good = Hex("6fcf8f"), Warn = Hex("f2c14e"), Bad = Hex("ff8a80"), Selection = Hex("2a3446"), Ring = Hex("b9bfca"),
        };

        public static readonly Palette LightSet = new Palette
        {
            Dark = false,
            Bg = Hex("f3f4f6"), Surface = Hex("ffffff"), Raised = Hex("eceef2"), Hover = Hex("e0e4ea"), Input = Hex("ffffff"), Line = Hex("cfd5de"),
            Text = Hex("161a21"), Muted = Hex("566070"), Accent = Hex("b4560f"), AccentHover = Hex("9a480c"), AccentText = Color.White,
            Good = Hex("1e7b3e"), Warn = Hex("865700"), Bad = Hex("b3261e"), Selection = Hex("fbe3cc"), Ring = Hex("7d8696"),
        };

        public static Palette P { get; private set; }
        public static bool Styled { get; private set; }

        static Theme() { Refresh(); }

        // High contrast keeps every control in Windows' colours: the owner chose those, and the brand must not override them.
        // A test run (KMH_SELFTEST=1) takes the high-contrast path with CN_SETUP_THEME=contrast.
        public static bool HighContrast => SystemInformation.HighContrast
            || Environment.GetEnvironmentVariable("KMH_SELFTEST") == "1" && Environment.GetEnvironmentVariable("CN_SETUP_THEME") == "contrast";

        public static void Refresh()
        {
            Styled = !HighContrast;
            string pref = Prefs.Theme;
            bool dark = pref == "dark" || pref == "system" && SystemDark();
            P = !Styled ? SystemSet() : dark ? DarkSet : LightSet;
        }

        public static bool SystemDark()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                    return k?.GetValue("AppsUseLightTheme") is int v && v == 0;
            }
            catch { return false; }
        }

        private static Palette SystemSet() => new Palette
        {
            Dark = false,
            Bg = SystemColors.Control, Surface = SystemColors.Window, Raised = SystemColors.Control, Hover = SystemColors.ControlLight, Input = SystemColors.Window,
            Line = SystemColors.ControlDark, Text = SystemColors.ControlText, Muted = SystemColors.GrayText, Accent = SystemColors.Highlight,
            AccentHover = SystemColors.Highlight, AccentText = SystemColors.HighlightText, Good = SystemColors.ControlText, Warn = SystemColors.ControlText,
            Bad = SystemColors.ControlText, Selection = SystemColors.Highlight, Ring = SystemColors.ControlText,
        };

        private static Color Hex(string h) => Color.FromArgb(Convert.ToInt32(h.Substring(0, 2), 16), Convert.ToInt32(h.Substring(2, 2), 16), Convert.ToInt32(h.Substring(4, 2), 16));

        public static void Primary(Button b) => b.Tag = PrimaryTag;
        public static Label Muted(Label l) { l.Tag = MutedTag; l.ForeColor = P.Muted; return l; }

        // Every control of a window, once it is built; containers take the window's colours unless they are a card.
        public static void Apply(Form f)
        {
            f.HandleCreated += (s, e) => DarkTitleBar(f);
            if (f.IsHandleCreated) DarkTitleBar(f);
            if (!Styled) return;
            f.BackColor = P.Bg;
            f.ForeColor = P.Text;
            foreach (Control c in Ui.All(f)) Style(c);
        }

        public static void Style(Control c)
        {
            if (!Styled) return;
            switch (c)
            {
                case Button b: StyleButton(b, Equals(b.Tag, PrimaryTag)); break;
                case CheckBox cb:
                    cb.FlatStyle = FlatStyle.Flat;
                    cb.FlatAppearance.BorderColor = P.Muted;
                    cb.FlatAppearance.CheckedBackColor = P.Input;
                    cb.FlatAppearance.MouseOverBackColor = P.Hover;
                    cb.ForeColor = P.Text;
                    break;
                case RadioButton rb:
                    rb.FlatStyle = FlatStyle.Flat;
                    rb.FlatAppearance.BorderColor = P.Muted;
                    rb.FlatAppearance.CheckedBackColor = P.Input;
                    rb.FlatAppearance.MouseOverBackColor = P.Hover;
                    rb.ForeColor = P.Text;
                    break;
                case LinkLabel ll:
                    ll.LinkColor = ll.ActiveLinkColor = ll.VisitedLinkColor = P.Accent;
                    ll.LinkBehavior = LinkBehavior.HoverUnderline;
                    break;
                case Label l:
                    if (Equals(l.Tag, MutedTag)) l.ForeColor = P.Muted;
                    break;
                case RichTextBox rt:
                    rt.BackColor = P.Surface; rt.ForeColor = P.Text; rt.BorderStyle = BorderStyle.None;
                    ScrollBars(rt);
                    break;
                case TextBox tb when tb.Parent is UpDownBase:
                    break;
                case TextBox tb:
                    tb.BackColor = tb.ReadOnly && !tb.Multiline ? P.Surface : P.Input;
                    tb.ForeColor = P.Text;
                    tb.BorderStyle = BorderStyle.FixedSingle;
                    if (tb.Multiline) ScrollBars(tb);
                    break;
                case ComboBox co:
                    StyleCombo(co);
                    break;
                case NumericUpDown n:
                    n.BackColor = P.Input; n.ForeColor = P.Text; n.BorderStyle = BorderStyle.FixedSingle;
                    foreach (Control part in n.Controls) { part.BackColor = P.Input; part.ForeColor = P.Text; ScrollBars(part); }
                    break;
                case ListView lv:
                    StyleList(lv);
                    break;
                case Panel p:
                    if (Equals(p.Tag, CardTag)) { p.BackColor = P.Surface; p.Paint -= CardBorder; p.Paint += CardBorder; }
                    if (p.AutoScroll) ScrollBars(p);
                    break;
            }
        }

        // A disabled button is drawn flat on the page with muted text, so it never reads as one that can be pressed.
        public static void StyleButton(Button b, bool primary)
        {
            if (!Styled) return;
            b.FlatStyle = FlatStyle.Flat;
            b.UseVisualStyleBackColor = false;
            b.FlatAppearance.BorderSize = 1;
            b.FlatAppearance.MouseOverBackColor = primary ? P.AccentHover : P.Hover;
            b.FlatAppearance.MouseDownBackColor = primary ? P.AccentHover : P.Line;
            if (primary && b.Font.Style == FontStyle.Regular) b.Font = Ui.Bold;
            void Look()
            {
                b.FlatAppearance.BorderColor = !b.Enabled ? P.Line : primary ? P.Accent : P.Line;
                b.BackColor = !b.Enabled ? P.Bg : primary ? P.Accent : P.Raised;
                b.ForeColor = !b.Enabled ? P.Muted : primary ? P.AccentText : P.Text;
            }
            Look();
            b.EnabledChanged += (s, e) => Look();
            b.Paint += (s, e) =>
            {
                if (b.Enabled) return;
                using (var bg = new SolidBrush(P.Bg)) e.Graphics.FillRectangle(bg, 1, 1, b.Width - 2, b.Height - 2);
                var r = Rectangle.Inflate(b.ClientRectangle, -b.Padding.Left - 4, 0);
                TextFormatFlags align = b.TextAlign == ContentAlignment.MiddleLeft ? TextFormatFlags.Left : TextFormatFlags.HorizontalCenter;
                TextRenderer.DrawText(e.Graphics, b.Text, b.Font, r, P.Muted, align | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.HidePrefix);
            };
        }

        // Windows draws a closed drop-down list in its own light colours, so the items and the closed box are drawn here.
        public static void StyleCombo(ComboBox co)
        {
            if (!Styled) return;
            co.FlatStyle = FlatStyle.Flat;
            co.BackColor = P.Input;
            co.ForeColor = P.Text;
            if (co.DropDownStyle != ComboBoxStyle.DropDownList || co.DrawMode != DrawMode.Normal) return;
            co.DrawMode = DrawMode.OwnerDrawFixed;
            co.ItemHeight = Math.Max(co.ItemHeight, Ui.Px(20));
            co.DrawItem += (s, e) =>
            {
                bool hot = (e.State & DrawItemState.Selected) != 0 && (e.State & DrawItemState.ComboBoxEdit) == 0;
                using (var bg = new SolidBrush(hot ? P.Selection : P.Input)) e.Graphics.FillRectangle(bg, e.Bounds);
                if (e.Index >= 0)
                    TextRenderer.DrawText(e.Graphics, co.GetItemText(co.Items[e.Index]), co.Font, Rectangle.Inflate(e.Bounds, -3, 0), co.Enabled ? P.Text : P.Muted,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                if ((e.State & DrawItemState.Focus) != 0 && (e.State & DrawItemState.NoFocusRect) == 0) ControlPaint.DrawFocusRectangle(e.Graphics, e.Bounds, P.Text, P.Input);
            };
        }

        private static void CardBorder(object sender, PaintEventArgs e)
        {
            var p = (Control)sender;
            using (var pen = new Pen(P.Line)) e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
        }

        // A state's dot always sits next to the state in words, so colour is never the only sign.
        public static void StyleList(ListView lv, Func<ListViewItem, Color?> dot = null, int dotColumn = -1)
        {
            if (!Styled || lv.OwnerDraw) return;
            lv.BackColor = P.Surface;
            lv.ForeColor = P.Text;
            lv.BorderStyle = BorderStyle.FixedSingle;
            lv.OwnerDraw = true;
            if (lv.SmallImageList == null) lv.SmallImageList = new ImageList { ImageSize = new Size(1, Ui.Px(26)) };
            lv.DrawColumnHeader += (s, e) =>
            {
                using (var bg = new SolidBrush(P.Raised)) e.Graphics.FillRectangle(bg, e.Bounds);
                using (var pen = new Pen(P.Line)) e.Graphics.DrawLine(pen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
                var r = Rectangle.Inflate(e.Bounds, -Ui.Px(6), 0);
                TextRenderer.DrawText(e.Graphics, e.Header.Text, Ui.Bold, r, P.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            };
            lv.DrawItem += (s, e) =>
            {
                Color bg = e.Item.Selected ? P.Selection : P.Surface;
                using (var b = new SolidBrush(bg)) e.Graphics.FillRectangle(b, e.Bounds);
                if (e.Item.Selected)
                    using (var a = new SolidBrush(P.Accent)) e.Graphics.FillRectangle(a, e.Bounds.Left, e.Bounds.Top, Math.Max(2, Ui.Px(3)), e.Bounds.Height);
                if (lv.Focused && e.Item.Focused) ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(e.Bounds, -1, -1), P.Text, bg);
            };
            lv.DrawSubItem += (s, e) =>
            {
                var r = e.Bounds;
                int pad = Ui.Px(6) + (e.ColumnIndex == 0 ? Ui.Px(4) : 0);
                r = new Rectangle(r.Left + pad, r.Top, Math.Max(0, r.Width - pad - Ui.Px(2)), r.Height);
                Color? c = e.ColumnIndex == dotColumn ? dot?.Invoke(e.Item) : null;
                if (c.HasValue)
                {
                    int d = Ui.Px(8);
                    var old = e.Graphics.SmoothingMode;
                    e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    using (var b = new SolidBrush(c.Value)) e.Graphics.FillEllipse(b, r.Left, r.Top + (r.Height - d) / 2, d, d);
                    e.Graphics.SmoothingMode = old;
                    r = new Rectangle(r.Left + d + Ui.Px(6), r.Top, Math.Max(0, r.Width - d - Ui.Px(6)), r.Height);
                }
                TextRenderer.DrawText(e.Graphics, e.SubItem.Text, e.ColumnIndex == 0 ? Ui.Bold : lv.Font, r, P.Text,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            };
            // Owner-drawn rows are not repainted on their own when the selection moves with the keyboard.
            lv.SelectedIndexChanged += (s, e) => lv.Invalidate();
            lv.GotFocus += (s, e) => lv.Invalidate();
            lv.LostFocus += (s, e) => lv.Invalidate();
            ScrollBars(lv);
        }

        // A menu (the Appearance choice) in the same colours.
        public static void StyleMenu(ToolStripDropDown menu)
        {
            if (!Styled) return;
            menu.Renderer = new ToolStripProfessionalRenderer(new MenuColors());
            menu.BackColor = P.Surface;
            menu.ForeColor = P.Text;
            foreach (ToolStripItem i in menu.Items) i.ForeColor = P.Text;
        }

        private sealed class MenuColors : ProfessionalColorTable
        {
            public override Color ToolStripDropDownBackground => P.Surface;
            public override Color ImageMarginGradientBegin => P.Surface;
            public override Color ImageMarginGradientMiddle => P.Surface;
            public override Color ImageMarginGradientEnd => P.Surface;
            public override Color MenuBorder => P.Line;
            public override Color MenuItemBorder => P.Line;
            public override Color MenuItemSelected => P.Hover;
            public override Color MenuItemSelectedGradientBegin => P.Hover;
            public override Color MenuItemSelectedGradientEnd => P.Hover;
            public override Color CheckBackground => P.Selection;
            public override Color CheckSelectedBackground => P.Selection;
            public override Color CheckPressedBackground => P.Selection;
            public override Color SeparatorDark => P.Line;
        }

        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] private static extern int SetWindowTheme(IntPtr hwnd, string app, string idList);

        // Windows 10 20H1 and later take attribute 20, earlier builds 19; an older Windows keeps its own title bar.
        private static void DarkTitleBar(Form f)
        {
            if (!Styled) return;
            int on = P.Dark ? 1 : 0;
            try { if (DwmSetWindowAttribute(f.Handle, 20, ref on, 4) != 0) DwmSetWindowAttribute(f.Handle, 19, ref on, 4); } catch { }
        }

        private static void ScrollBars(Control c)
        {
            void Set() { try { SetWindowTheme(c.Handle, P.Dark ? "DarkMode_Explorer" : "Explorer", null); } catch { } }
            if (c.IsHandleCreated) Set();
            c.HandleCreated += (s, e) => Set();
        }
    }
}
