using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ColonyNexusSetup
{
    internal sealed class ServiceForm : Form
    {
        private readonly ServerInfo _s;
        private readonly Label _state = new Label { AutoSize = true, MaximumSize = new Size(560, 0) };
        private readonly CheckBox _auto = new CheckBox { Text = "Start the server automatically when Windows starts", AutoSize = true, Checked = true };
        private readonly CheckBox _firewall = new CheckBox { Text = "Allow it through Windows Firewall (players on other computers need this)", AutoSize = true, Checked = true };
        private readonly CheckBox _startNow = new CheckBox { Text = "Start the service now", AutoSize = true, Checked = true };
        private readonly TextBox _command = new TextBox { Width = 380 };
        private readonly TextBox _output = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Height = 150, Width = 560, Font = Ui.Mono };
        private readonly Button _install = new Button { Text = "Install service...", Width = 150, Height = 30 }, _remove = new Button { Text = "Remove service...", Width = 150, Height = 30 };
        private readonly Button _start = new Button { Text = "Start", Width = 90, Height = 30 }, _stop = new Button { Text = "Stop", Width = 90, Height = 30 }, _send = new Button { Text = "Send", Width = 80, Height = 26 };

        public ServiceForm(ServerInfo s)
        {
            _s = s;
            Text = $"Windows service - {s.DisplayName}";
            Ui.Begin(this);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = MaximizeBox = false;
            ShowInTaskbar = false;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            _firewall.Checked = !s.LocalOnly;

            var p = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Padding = new Padding(14), WrapContents = false };
            p.Controls.Add(new Label
            {
                AutoSize = true, MaximumSize = new Size(560, 0),
                Text = "As a Windows service the server runs without a window and without anyone logged in. Stopping the service, or shutting " +
                       "Windows down, saves the world first. If the server stops by itself, Windows starts it again after 15 seconds (up to " +
                       "five times in five minutes). It runs under its own limited account that can change only this server's folder. " +
                       "Installing or removing needs administrator permission once; you can start and stop it without that.",
            });
            p.Controls.Add(_state);
            p.Controls.Add(_auto);
            p.Controls.Add(_firewall);
            p.Controls.Add(Theme.Muted(new Label
            {
                AutoSize = true, MaximumSize = new Size(540, 0), Margin = new Padding(20, 0, 0, 4),
                Text = "One inbound rule for this server's program only, on every network type. It is removed with the service. " +
                       "Your router is never changed: forward the ports yourself to let players join over the internet.",
            }));
            p.Controls.Add(_startNow);
            var buttons = new FlowLayoutPanel { AutoSize = true };
            buttons.Controls.AddRange(new Control[] { _install, _remove, _start, _stop });
            p.Controls.Add(buttons);
            p.Controls.Add(new Label { Text = "Server console (only while the service runs), e.g. kmh status:", AutoSize = true, Margin = new Padding(0, 12, 0, 2) });
            var cmd = new FlowLayoutPanel { AutoSize = true };
            cmd.Controls.AddRange(new Control[] { _command, _send });
            p.Controls.Add(cmd);
            p.Controls.Add(_output);
            var close = new Button { Text = "Close", Width = 90, Height = 30, DialogResult = DialogResult.OK };
            p.Controls.Add(close);
            Controls.Add(p);
            CancelButton = close;

            _install.Click += (o, e) => Install();
            _remove.Click += (o, e) => Remove();
            _start.Click += (o, e) => Do(log => ServiceInstall.Start(_s.ServiceName, log));
            _stop.Click += (o, e) => Do(log => ServiceInstall.Stop(_s.ServiceName, log));
            _send.Click += (o, e) => Send();
            AcceptButton = _send;
            Refresh_();
            Ui.End(this);
        }

        private void Refresh_()
        {
            ServerInfo s = ServerInfo.Read(_s.Dir);
            _s.ServiceName = s.ServiceName;
            _s.Service = s.Service;
            bool installed = s.Service != ServiceState.None;
            _state.Text = installed ? $"Service {s.ServiceName}: {s.Service.ToString().ToLowerInvariant()}." : "No Windows service for this server yet.";
            _state.Font = new Font(Font, FontStyle.Bold);
            _install.Enabled = !installed;
            _auto.Enabled = _firewall.Enabled = _startNow.Enabled = !installed;
            _remove.Enabled = installed;
            _start.Enabled = installed && s.Service == ServiceState.Stopped;
            _stop.Enabled = installed && (s.Service == ServiceState.Running || s.Service == ServiceState.Starting);
            _send.Enabled = _command.Enabled = installed && s.Service == ServiceState.Running;
        }

        private void Install()
        {
            ServerInfo s = ServerInfo.Read(_s.Dir);
            if (s.RunningHere || s.PortsBusy)
            {
                MessageBox.Show(this, "Stop the server first (press Ctrl+C in its window; it saves). Then install the service.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (Shortcuts.Current(s.Dir).Logon)
            {
                if (MessageBox.Show(this, "This server also starts at logon from a shortcut. Remove that shortcut so it does not start twice?", Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
                var st = Shortcuts.Current(s.Dir);
                st.Logon = false;
                Shortcuts.Apply(s, st, null);
            }
            var extra = new List<string>();
            if (_firewall.Checked) extra.Add("--firewall");
            if (!_auto.Checked) extra.Add("--manual-start");
            if (_startNow.Checked) extra.Add("--start");
            RunForm.Run(this, "Install Windows service", log => Operations.Elevated("service-install", s.Dir, extra, log) ? 0 : 1);
            Refresh_();
        }

        private void Remove()
        {
            if (MessageBox.Show(this, "Remove the Windows service? The server is stopped first (it saves). Its folder, world and backups are not touched; you can start it from its window again.",
                    Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            RunForm.Run(this, "Remove Windows service", log => Operations.Elevated("service-remove", _s.Dir, null, log) ? 0 : 1);
            Refresh_();
        }

        private void Do(Action<Action<string>> a)
        {
            RunForm.Run(this, Text, log => { a(log); return 0; });
            Refresh_();
        }

        private void Send()
        {
            string c = _command.Text.Trim();
            if (c.Length == 0) return;
            _output.Clear();
            Cursor = Cursors.WaitCursor;
            var lines = new List<string>();
            ConsoleClient.Send(_s.Dir, c, lines.Add);
            _output.Text = string.Join(Environment.NewLine, lines);
            Cursor = Cursors.Default;
        }
    }

    internal sealed class ShortcutsForm : Form
    {
        public ShortcutsForm(ServerInfo s)
        {
            Text = $"Shortcuts - {s.DisplayName}";
            Ui.Begin(this);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = MaximizeBox = false;
            ShowInTaskbar = false;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Shortcuts.State now = Shortcuts.Current(s.Dir);
            bool service = s.Service != ServiceState.None;
            var desktop = new CheckBox { Text = "Desktop shortcut that starts the server", AutoSize = true, Checked = now.Desktop };
            var menu = new CheckBox { Text = "Start Menu shortcuts (start, and manage with this setup)", AutoSize = true, Checked = now.Menu };
            var logon = new CheckBox { Text = service ? "Start at logon (not with a Windows service: the service already starts with Windows)" : "Start the server in its window when I log in to Windows", AutoSize = true, Checked = now.Logon, Enabled = !service };
            var ok = new Button { Text = "Apply", Width = 90, Height = 30 };
            var cancel = new Button { Text = "Cancel", Width = 90, Height = 30, DialogResult = DialogResult.Cancel };
            ok.Click += (o, e) =>
            {
                try { Shortcuts.Apply(s, new Shortcuts.State { Desktop = desktop.Checked, Menu = menu.Checked, Logon = logon.Checked }, null); ServerRegistry.Remember(s.Dir); DialogResult = DialogResult.OK; }
                catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            };
            var p = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Padding = new Padding(14), WrapContents = false };
            p.Controls.AddRange(new Control[] { desktop, menu, logon });
            var b = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 10, 0, 0) };
            b.Controls.AddRange(new Control[] { ok, cancel });
            p.Controls.Add(b);
            Controls.Add(p);
            AcceptButton = ok;
            CancelButton = cancel;
            Ui.End(this);
        }
    }

    internal sealed class RestoreForm : Form
    {
        public string Backup { get; private set; }

        public RestoreForm(ServerInfo s)
        {
            Text = $"Restore a backup - {s.DisplayName}";
            Ui.Begin(this);
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(620, 380);
            MinimizeBox = MaximizeBox = false;
            ShowInTaskbar = false;
            var list = new ListView { View = View.Details, FullRowSelect = true, MultiSelect = false, Dock = DockStyle.Fill, HideSelection = false };
            list.Columns.Add("Backup", 330);
            list.Columns.Add("Made", 140);
            list.Columns.Add("Size", 90);
            Ui.ScaleColumns(list);
            // The name column takes what is left, so the list does not scroll sideways at a large display scale.
            list.ClientSizeChanged += (o, e) => list.Columns[0].Width = Math.Max(Ui.Px(120), list.ClientSize.Width - list.Columns[1].Width - list.Columns[2].Width);
            string dir = Path.Combine(s.Dir, "KMH-Data-Backups", ".setup");
            foreach (string name in s.Backups())
            {
                var fi = new FileInfo(Path.Combine(dir, name));
                list.Items.Add(new ListViewItem(new[] { name, fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm"), $"{fi.Length / (1024.0 * 1024):0.0} MB" }) { Tag = name });
            }
            if (list.Items.Count > 0) list.Items[0].Selected = true;
            var note = new Label
            {
                Dock = DockStyle.Top, Height = 58, Padding = new Padding(0, 0, 0, 6),
                Text = "Restore puts the server's world, players and settings back as they were in that backup. The current state is set aside first " +
                       "(not deleted), and live bans and the transaction ledger are kept. The server must be stopped; setup stops a service for you.",
            };
            var ok = new Button { Text = "Restore", Width = 100, Height = 30 };
            var cancel = new Button { Text = "Cancel", Width = 90, Height = 30, DialogResult = DialogResult.Cancel };
            ok.Click += (o, e) =>
            {
                if (list.SelectedItems.Count != 1) return;
                Backup = (string)list.SelectedItems[0].Tag;
                if (MessageBox.Show(this, $"Restore {Backup}? Players' progress since then is replaced (the current state is set aside, not deleted).", Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) == DialogResult.OK)
                    DialogResult = DialogResult.OK;
            };
            var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12) };
            body.Controls.Add(list);
            body.Controls.Add(note);
            var b = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(8) };
            b.Controls.AddRange(new Control[] { cancel, ok });
            Controls.Add(body);
            Controls.Add(b);
            CancelButton = cancel;
            Ui.End(this);
        }
    }

    internal sealed class UndoForm : Form
    {
        public bool WithData => _data.Checked;
        private readonly CheckBox _data = new CheckBox { Text = "Also put back the world and players as they were before the update (progress since then is lost)", AutoSize = true, MaximumSize = new Size(520, 0) };

        public UndoForm(ServerInfo s)
        {
            Text = $"Undo the last update - {s.DisplayName}";
            Ui.Begin(this);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = MaximizeBox = false;
            ShowInTaskbar = false;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            var p = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Padding = new Padding(14), WrapContents = false };
            p.Controls.Add(new Label
            {
                AutoSize = true, MaximumSize = new Size(520, 0),
                Text = $"This puts back the program files the last update replaced (Colony Nexus {s.Version} now). Without the box below, the world " +
                       "and players stay as they are now. Going back from 1.4.0 to 1.3.1.x needs the treasury moved back first: see SETUP.txt, " +
                       "\"Going back to v1.3.1.1 or v1.3.1.2\".",
            });
            p.Controls.Add(_data);
            var ok = new Button { Text = "Undo update", Width = 110, Height = 30, DialogResult = DialogResult.OK };
            var cancel = new Button { Text = "Cancel", Width = 90, Height = 30, DialogResult = DialogResult.Cancel };
            var b = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 10, 0, 0) };
            b.Controls.AddRange(new Control[] { ok, cancel });
            p.Controls.Add(b);
            Controls.Add(p);
            CancelButton = cancel;
            Ui.End(this);
        }
    }

    // After a new server: how players reach it, and starting it is one click (never automatic).
    internal sealed class ReadyForm : Form
    {
        public ReadyForm(ServerInfo s)
        {
            Text = "Your server is ready";
            Ui.Begin(this);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = MaximizeBox = false;
            ShowInTaskbar = false;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            var p = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Padding = new Padding(18, 16, 18, 12), WrapContents = false };
            var head = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 10) };
            head.Controls.Add(new MarkControl(40) { Margin = new Padding(0, 0, 12, 0) });
            head.Controls.Add(new Label { Text = $"\"{s.DisplayName}\" is ready", AutoSize = true, Font = Ui.Sized(14f, FontStyle.Bold), Margin = new Padding(0, 8, 0, 0), UseMnemonic = false });
            p.Controls.Add(head);
            string lan = ServerInfo.LanAddress();
            var lines = new List<string>
            {
                $"Players join in RimWorld Together's Join menu (RimWorld {s.RimWorld}):",
                $"•  on this computer: 127.0.0.1:{s.GamePort}",
            };
            if (!s.LocalOnly)
            {
                if (lan != null) lines.Add($"•  on your home network: {lan}:{s.GamePort}");
                lines.Add($"•  over the internet: your public address, once your router forwards TCP {s.GamePort} and {s.ApiPort} to this computer. Setup changed neither your router nor your firewall.");
            }
            else lines.Add("•  only this computer: the server was set up for testing (change it under Change settings).");
            lines.Add("");
            lines.Add(string.IsNullOrWhiteSpace(s.Owner)
                ? "Owner: none yet. Once the server runs, type kmh setup owner <your RimWorld Together name> in its console."
                : $"Owner: {s.Owner} has the Colony Nexus owner commands.");
            lines.Add("Backups: Colony Nexus backs up its data at every start; \"Back up now\" saves the world, players and settings together.");
            foreach (string l in lines)
                p.Controls.Add(new Label { Text = l, AutoSize = true, MaximumSize = new Size(560, 0), Margin = new Padding(0, 0, 0, 3), UseMnemonic = false });
            var start = new Button { Text = "Start the server", Width = 150, Height = 32, DialogResult = DialogResult.Yes };
            Theme.Primary(start);
            var folder = new Button { Text = "Open folder", Width = 110, Height = 32 };
            folder.Click += (o, e) => { if (Directory.Exists(s.Dir)) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", CommandLine.Quote(s.Dir)) { UseShellExecute = true }); };
            var close = new Button { Text = "Close", Width = 90, Height = 32, DialogResult = DialogResult.Cancel };
            var b = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 12, 0, 0) };
            b.Controls.AddRange(new Control[] { start, folder, close });
            p.Controls.Add(b);
            Controls.Add(p);
            AcceptButton = start;
            CancelButton = close;
            Ui.End(this);
        }
    }

    // Renders the windows to PNG files, for checking the layout without clicking through them.
    internal static class Screens
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int index);

        public static int Render(Args a)
        {
            string outDir = a.Get("screenshot");
            Directory.CreateDirectory(outDir);
            Application.EnableVisualStyles();
            var sample = ServerInfo.Read(Path.Combine(Path.GetTempPath(), "colony-nexus-screens-none"));
            sample.Name = "Vanilla Friends";
            sample.HasProgram = sample.HasServer = sample.Exists = true;
            sample.Version = "1.4.0+rel-293";
            Ui.KeepPosition = true;
            Out.Line($"[layout] scale {Ui.Factor:0.00} (base font {Ui.Base.Name} {Ui.Base.SizeInPoints:0.#} pt)");
            bool advanced = Prefs.Advanced;
            Prefs.Advanced = false;
            var basic = new ServerForm(null);
            Prefs.Advanced = true;
            var full = new ServerForm(null);
            var fullSettings = new ServerForm(sample);
            Prefs.Advanced = advanced;
            var forms = new List<(string, Form)>
            {
                ("main", new MainForm(null)),
                ("main-list", new MainForm(SampleServer())),
                ("new-server", basic),
                ("new-server-advanced", full),
                ("settings", fullSettings),
                ("service", new ServiceForm(sample)),
                ("shortcuts", new ShortcutsForm(sample)),
                ("undo", new UndoForm(sample)),
                ("restore", new RestoreForm(sample)),
                ("update-package", new PackageForm(sample.DisplayName)),
                ("ready", new ReadyForm(sample)),
                ("support", new SupportForm(sample)),
                ("doc-privacy", new DocForm(Doc.Privacy)),
                ("doc-help", new DocForm(Doc.Help)),
            };
            int problems = 0;
            foreach (var (name, f) in forms)
            {
                f.StartPosition = FormStartPosition.Manual;
                f.Location = new Point(-4000, -4000);
                f.Show();
                if (f is MainForm m) m.Reload();
                Application.DoEvents();
                problems += Check(name, f);
                using (var bmp = new Bitmap(f.Width, f.Height))
                {
                    f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height));
                    bmp.Save(Path.Combine(outDir, name + ".png"), ImageFormat.Png);
                }
                ScrollableControl scroll = (ScrollableControl)f.Controls.OfType<Panel>().FirstOrDefault(c => c.AutoScroll && c.Visible) ?? (f.AutoScroll ? f : null);
                {
                    if (scroll != null)
                    {
                        scroll.AutoScrollPosition = new Point(0, 2000);
                        Application.DoEvents();
                        using (var bmp = new Bitmap(f.Width, f.Height))
                        {
                            f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height));
                            bmp.Save(Path.Combine(outDir, name + "-end.png"), ImageFormat.Png);
                        }
                    }
                }
                f.Close();
                f.Dispose();
                Out.Line("rendered " + name);
            }
            if (a.Has("package") || a.Has("package-url")) problems += RenderRun(a, outDir);
            Out.Line($"[layout] {problems} layout problem(s) at scale {Ui.Factor:0.00}");
            return 0;
        }

        // A folder that looks like a server to the list (an empty program file and a config), so the list view is rendered too.
        private static string SampleServer()
        {
            string dir = Path.Combine(Path.GetTempPath(), "colony-nexus-screens-sample");
            Directory.CreateDirectory(Path.Combine(dir, "Configs"));
            File.WriteAllText(Path.Combine(dir, ServerInfo.AddonExe), "");
            File.WriteAllText(Path.Combine(dir, "Configs", "ServerConfig.json"), "{\"Name\":\"Vanilla Friends\",\"Port\":25555,\"MaxPlayers\":24}");
            return dir;
        }

        // Text that does not fit its control, and controls outside their parent, as a display scale would show them.
        private static int Check(string name, Form f)
        {
            int n = 0;
            // A container is named by the first text inside it.
            void Say(Control c, string what) { n++; Out.Line($"[layout] {name}: {c.GetType().Name} '{Short(c.Text.Length > 0 ? c.Text : Ui.All(c).Select(x => x.Text).FirstOrDefault(t => t.Length > 0))}' {what}"); }
            Rectangle wa = Ui.WorkArea(f);
            if (f.Width > wa.Width || f.Height > wa.Height) Say(f, $"is larger than the screen ({f.Width}x{f.Height} on {wa.Width}x{wa.Height})");
            foreach (Control c in Ui.All(f))
            {
                if (!c.Visible || c is TextBoxBase || c is ListControl || c is UpDownBase) continue;
                if ((c is ButtonBase || c is Label) && c.Text.Length > 0 && !(c is Label l0 && l0.AutoEllipsis))
                {
                    if (c is ButtonBase && !c.AutoSize || c.AutoSize && c.MaximumSize.Width == 0 && c is ButtonBase)
                    {
                        Size need = c.GetPreferredSize(Size.Empty);
                        if (need.Width > c.Width + 1 || need.Height > c.Height + 1) Say(c, $"needs {need.Width}x{need.Height}, has {c.Width}x{c.Height}");
                    }
                    else if (c is Label l)
                    {
                        // An auto-sized label narrower than its one line was wrapped by its layout (a heading in a table), so it
                        // is measured at the width it has, allowing for MeasureText's own padding over the label's measure.
                        bool squeezed = l.AutoSize && l.MaximumSize.Width == 0;
                        if (!squeezed || l.Width < l.PreferredSize.Width)
                        {
                            int w = (l.AutoSize && !squeezed ? l.MaximumSize.Width : l.ClientSize.Width) - l.Padding.Horizontal;
                            int slack = squeezed ? Math.Max(0, TextRenderer.MeasureText(l.Text, l.Font).Width - (l.PreferredSize.Width - l.Padding.Horizontal)) : 0;
                            Size need = TextRenderer.MeasureText(l.Text, l.Font, new Size(Math.Max(1, w), int.MaxValue), TextFormatFlags.WordBreak);
                            if (need.Width > w + slack + 1) Say(c, $"has a word wider than its {w} px");
                            else if (!l.AutoSize && need.Height > l.ClientSize.Height - l.Padding.Vertical + 1) Say(c, $"needs {need.Height} px high, has {l.ClientSize.Height - l.Padding.Vertical}");
                        }
                    }
                }
                if (c is ListView lv && lv.View == View.Details)
                {
                    int columns = lv.Columns.Cast<ColumnHeader>().Sum(h => h.Width);
                    if (columns > lv.ClientSize.Width + 1) Say(c, $"needs sideways scrolling ({columns} px of columns in {lv.ClientSize.Width})");
                    else if ((GetWindowLong(lv.Handle, -16) & 0x00100000) != 0) Say(c, $"shows a sideways scroll bar ({columns} px of columns in {lv.ClientSize.Width})");
                    if (lv.ClientSize.Height < Ui.Px(60)) Say(c, $"is only {lv.ClientSize.Height} px high");
                    ColumnHeader thin = lv.Columns.Cast<ColumnHeader>().FirstOrDefault(h => h.Width < Ui.Px(40));
                    if (thin != null) Say(c, $"has a column '{thin.Text}' only {thin.Width} px wide");
                }
                // Measured from what is drawn in it, not its preferred size, which a wrapping row inside a table overstates.
                if (c is Panel p && p.AutoSize && (p.Dock == DockStyle.Top || p.Dock == DockStyle.Bottom))
                {
                    int bottom = 0;
                    foreach (Control x in Ui.All(p).Where(x => x.Visible && !(x is Panel)))
                    {
                        int y = x.Bottom;
                        for (Control a = x.Parent; a != p; a = a.Parent) y += a.Top;
                        bottom = Math.Max(bottom, y);
                    }
                    int spare = p.ClientSize.Height - p.Padding.Bottom - bottom;
                    if (bottom > 0 && spare > Ui.Px(12)) Say(c, $"is {spare} px taller than its contents");
                }
                Control parent = c.Parent;
                if (parent == null) continue;
                bool scrolls = parent is ScrollableControl sc && sc.AutoScroll;
                // Against the scrolled origin, so a control above or left of where its parent starts can never be reached.
                Point origin = scrolls ? ((ScrollableControl)parent).DisplayRectangle.Location : Point.Empty;
                if (c.Left - origin.X < -1 || c.Top - origin.Y < -1) Say(c, $"starts outside its parent ({c.Left - origin.X},{c.Top - origin.Y})");
                if (parent is Form && (c.Dock == DockStyle.Fill || scrolls)) continue;
                if (c.Right > parent.ClientSize.Width + 1 || (!scrolls && c.Bottom > parent.ClientSize.Height + 1))
                    Say(c, scrolls ? $"needs sideways scrolling ({c.Right} px in {parent.ClientSize.Width})" : $"extends outside its parent ({c.Right}x{c.Bottom} in {parent.ClientSize.Width}x{parent.ClientSize.Height})");
            }
            Out.Line($"[layout] {name}: {f.Width}x{f.Height}, {n} problem(s)");
            return n;
        }

        private static string Short(string t)
        {
            t = (t ?? "").Replace("\r", " ").Replace("\n", " ");
            return t.Length > 40 ? t.Substring(0, 40) + "..." : t;
        }

        // A real package step (download or file, then the checksum) in the run window, rendered when it ends.
        private static int RenderRun(Args a, string outDir)
        {
            var pkg = new PackageChoice { LocalZip = a.Get("package"), Url = a.Get("package-url"), Download = a.Has("package-url") && !a.Has("package") };
            var f = new RunForm("New server", log => { using (PreparedPackage p = Operations.Obtain(pkg, log, RunForm.Progress, RunForm.Token)) log($"package: Colony Nexus {p.Version}"); return 0; }, true, true)
            {
                StartPosition = FormStartPosition.Manual, Location = new Point(-4000, -4000),
            };
            f.Show();
            var until = DateTime.UtcNow.AddMinutes(3);
            while (f.Running && DateTime.UtcNow < until) { Application.DoEvents(); Thread.Sleep(20); }
            for (int i = 0; i < 40; i++) { Application.DoEvents(); Thread.Sleep(25); }
            using (var bmp = new Bitmap(f.Width, f.Height))
            {
                f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height));
                bmp.Save(Path.Combine(outDir, "run.png"), ImageFormat.Png);
            }
            Out.Line($"rendered run: exit {f.Result.Code}, problem {(f.Result.Problem?.Kind.ToString() ?? "none")}");
            int n = Check("run", f);
            f.Dispose();
            return n;
        }
    }
}
