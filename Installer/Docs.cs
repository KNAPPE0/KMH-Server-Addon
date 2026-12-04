using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace ColonyNexusSetup
{
    internal enum Doc { Privacy, License, Notices, Security, Help }

    // The documents shipped inside this program, so they open offline and match the release they came with.
    internal static class Docs
    {
        public static string Title(Doc d)
        {
            switch (d)
            {
                case Doc.Privacy: return "Privacy";
                case Doc.License: return "License";
                case Doc.Notices: return "Third-party notices";
                case Doc.Security: return "Security";
                default: return "Help and troubleshooting";
            }
        }

        private static string Resource(Doc d)
        {
            switch (d)
            {
                case Doc.Privacy: return "PRIVACY.md";
                case Doc.License: return "LICENSE.txt";
                case Doc.Notices: return "THIRD-PARTY-NOTICES.txt";
                case Doc.Security: return "SECURITY.md";
                default: return "HELP.md";
            }
        }

        public static string Text(Doc d)
        {
            using (Stream s = typeof(Docs).Assembly.GetManifestResourceStream(Resource(d)))
            {
                if (s == null) return null;
                using (var r = new StreamReader(s, Encoding.UTF8)) return r.ReadToEnd().Replace("\r\n", "\n");
            }
        }

        public static void Show(IWin32Window owner, Doc d)
        {
            using (var f = new DocForm(d)) f.ShowDialog(owner);
        }

        // Only web addresses open, in the default browser; nothing else in a document can start a program.
        public static void OpenLink(string url)
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out Uri u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp))
                try { Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); } catch { }
        }
    }

    internal sealed class DocForm : Form
    {
        private readonly RichTextBox _box = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true, DetectUrls = true, BorderStyle = BorderStyle.None, ScrollBars = RichTextBoxScrollBars.Vertical, ShortcutsEnabled = true };

        public DocForm(Doc d)
        {
            Text = $"{Docs.Title(d)} - Colony Nexus Server Setup";
            Ui.Begin(this);
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(760, 560);
            MinimumSize = new Size(480, 320);
            MinimizeBox = false;
            ShowInTaskbar = false;
            _box.AccessibleName = Docs.Title(d);
            var card = new Panel { Dock = DockStyle.Fill, Padding = new Padding(16, 12, 8, 12), Tag = Theme.CardTag };
            card.Controls.Add(_box);
            var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(14, 12, 14, 0) };
            body.Controls.Add(card);
            var close = new Button { Text = "Close", Width = 100, Height = 30, DialogResult = DialogResult.Cancel };
            var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(10) };
            bottom.Controls.Add(close);
            Controls.Add(body);
            Controls.Add(bottom);
            CancelButton = close;
            _box.LinkClicked += (s, e) => Docs.OpenLink(e.LinkText);
            Ui.End(this);
            Render(Docs.Text(d) ?? "This document is missing from this build of setup. Every release also publishes it next to the download.");
            _box.SelectionStart = 0;
        }

        // Headings, lists, emphasis and links of the Markdown files, drawn as text; plain files are shown as they are.
        private void Render(string text)
        {
            Color fg = Theme.Styled ? Theme.P.Text : SystemColors.WindowText, muted = Theme.Styled ? Theme.P.Muted : SystemColors.GrayText;
            Font body = _box.Font, bold = new Font(body, FontStyle.Bold), h1 = Ui.Sized(14f, FontStyle.Bold), h2 = Ui.Sized(11.5f, FontStyle.Bold);
            bool fence = false;
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.TrimEnd();
                if (line.StartsWith("```", StringComparison.Ordinal)) { fence = !fence; continue; }
                if (fence) { Add("    " + line + "\n", Ui.Mono, fg); continue; }
                if (line.StartsWith("# ", StringComparison.Ordinal)) { Add(Plain(line.Substring(2)) + "\n", h1, fg); continue; }
                if (line.StartsWith("## ", StringComparison.Ordinal)) { Add("\n" + Plain(line.Substring(3)) + "\n", h2, fg); continue; }
                if (line.StartsWith("### ", StringComparison.Ordinal)) { Add(Plain(line.Substring(4)) + "\n", bold, fg); continue; }
                if (Regex.IsMatch(line, @"^\|?\s*:?-{3,}")) continue;
                if (line.StartsWith("|", StringComparison.Ordinal)) { Add(Plain(string.Join("  ·  ", line.Trim('|').Split('|')).Trim()) + "\n", body, fg); continue; }
                Match bullet = Regex.Match(line, @"^(\s*)[-*] (.*)$");
                if (bullet.Success) { Add(new string(' ', bullet.Groups[1].Length) + "•  " + Plain(bullet.Groups[2].Value) + "\n", body, fg); continue; }
                if (line.StartsWith("> ", StringComparison.Ordinal)) { Add(Plain(line.Substring(2)) + "\n", body, muted); continue; }
                Add(Plain(line) + "\n", body, fg);
            }
        }

        private static string Plain(string s)
        {
            s = Regex.Replace(s, @"\[([^\]]+)\]\((https?://[^)\s]+)\)", "$1 ($2)");
            s = Regex.Replace(s, @"\[([^\]]+)\]\(([^)\s]+)\)", "$1");
            s = Regex.Replace(s, @"\*\*([^*]+)\*\*", "$1");
            s = Regex.Replace(s, @"`([^`]+)`", "$1");
            return s;
        }

        private void Add(string text, Font font, Color color)
        {
            _box.SelectionStart = _box.TextLength;
            _box.SelectionLength = 0;
            _box.SelectionFont = font;
            _box.SelectionColor = color;
            _box.AppendText(text);
        }
    }
}
