using System;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace ColonyNexusSetup
{
    // Every window is laid out at 100 % (Segoe UI 9 pt, 96 DPI) and scaled from there by WinForms' font scaling, which
    // follows both the display scale and Windows' "Make text bigger". A test run (KMH_SELFTEST=1) can enlarge the base font
    // with CN_SETUP_UI_SCALE, which is what WinForms sees at that display scale.
    internal static class Ui
    {
        private static readonly SizeF Design = new SizeF(7F, 15F);
        public static readonly Font Base = MakeBase();
        public static readonly Font Bold = new Font(Base, FontStyle.Bold);
        public static readonly Font Mono = new Font("Consolas", Base.SizeInPoints);
        public static readonly float Factor = MeasureFactor();
        public static bool KeepPosition;

        private static Font MakeBase()
        {
            Font f = SystemFonts.MessageBoxFont;
            if (Environment.GetEnvironmentVariable("KMH_SELFTEST") != "1") return f;
            string s = Environment.GetEnvironmentVariable("CN_SETUP_UI_SCALE");
            return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float k) && k >= 0.5f && k <= 4f && k != 1f
                ? new Font(f.FontFamily, f.SizeInPoints * k, f.Style) : f;
        }

        private static float MeasureFactor()
        {
            using (var f = new Form { Font = Base, AutoScaleMode = AutoScaleMode.Font }) return f.CurrentAutoScaleDimensions.Height / Design.Height;
        }

        public static Font Sized(float points, FontStyle style) => new Font(Base.FontFamily, Base.SizeInPoints * points / 9f, style);

        public static int Px(int designPixels) => (int)Math.Round(designPixels * Factor);

        public static void Begin(Form f)
        {
            f.SuspendLayout();
            f.Font = Base;
        }

        // Everything is scaled from 100 %; then a button keeps its scaled size and grows only when its text needs more.
        public static void End(Form f)
        {
            f.AutoScaleDimensions = Design;
            f.AutoScaleMode = AutoScaleMode.Font;
            f.ResumeLayout(false);
            f.PerformLayout();
            foreach (Button b in All(f).OfType<Button>()) { b.AutoSize = true; b.AutoSizeMode = AutoSizeMode.GrowOnly; }
            Theme.Apply(f);
            f.Load += (s, e) => FitToScreen(f);
        }

        public static System.Collections.Generic.IEnumerable<Control> All(Control c)
        {
            foreach (Control x in c.Controls)
            {
                yield return x;
                foreach (Control y in All(x)) yield return y;
            }
        }

        public static void ScaleColumns(ListView list)
        {
            foreach (ColumnHeader h in list.Columns) h.Width = Px(h.Width);
        }

        // The screen's working area; a test run (KMH_SELFTEST=1) can stand in a smaller one with CN_SETUP_SCREEN=<width>x<height>.
        public static Rectangle WorkArea(Control c)
        {
            Rectangle real = Screen.FromControl(c).WorkingArea;
            if (Environment.GetEnvironmentVariable("KMH_SELFTEST") != "1") return real;
            string[] s = (Environment.GetEnvironmentVariable("CN_SETUP_SCREEN") ?? "").Split('x');
            return s.Length == 2 && int.TryParse(s[0], out int w) && int.TryParse(s[1], out int h) && w >= 640 && h >= 400
                ? new Rectangle(real.Location, new Size(w, h)) : real;
        }

        // A window scaled past the screen (a large display scale on a small screen) is fitted to it and scrolls, so its
        // buttons stay reachable; Windows would otherwise cut a self-sizing dialog off at the screen's height.
        private static void FitToScreen(Form f)
        {
            Rectangle wa = WorkArea(f);
            Size want = f.AutoSize ? f.PreferredSize : f.Size;
            if (want.Width <= wa.Width && want.Height <= wa.Height) return;
            f.AutoSize = false;
            f.AutoScroll = true;
            f.MinimumSize = new Size(Math.Min(f.MinimumSize.Width, wa.Width), Math.Min(f.MinimumSize.Height, wa.Height));
            f.Size = new Size(Math.Min(want.Width, wa.Width), Math.Min(want.Height, wa.Height));
            if (!KeepPosition)
                f.Location = new Point(Math.Max(wa.Left, Math.Min(f.Left, wa.Right - f.Width)), Math.Max(wa.Top, Math.Min(f.Top, wa.Bottom - f.Height)));
        }
    }
}
