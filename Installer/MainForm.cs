using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace ColonyNexusSetup
{
    internal sealed class MainForm : Form
    {
        public bool RestartRequested { get; private set; }
        public string FocusDir => Selected?.Dir ?? _focusDir;

        private readonly ListView _list = new ListView { View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false, Dock = DockStyle.Fill, AccessibleName = "Your servers" };
        private readonly FlowLayoutPanel _actions = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, Dock = DockStyle.Fill, WrapContents = false, AutoScroll = true, Padding = new Padding(4, 0, 0, 0) };
        private readonly Panel _welcome = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        private readonly Panel _manage = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        private readonly Label _detailName = new Label { AutoSize = true, Font = Ui.Sized(11.5f, FontStyle.Bold), UseMnemonic = false, Margin = new Padding(0, 0, 0, 2) };
        private readonly Label _detailState = new Label { AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 0, 0, 6) };
        private readonly Label _detail = new Label { AutoSize = true, MaximumSize = new Size(600, 0), UseMnemonic = false, Margin = Padding.Empty };
        private readonly Timer _timer = new Timer { Interval = 3000 };
        private readonly string _focusDir;
        private Button _start, _stop, _restart, _update, _repair, _backup, _restore, _undo, _settings, _service, _shortcuts, _report;
        private LinkLabel _folder, _logs, _forget;

        public MainForm(string focusDir)
        {
            _focusDir = focusDir;
            Text = $"Colony Nexus Server Setup {Release.Version}";
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            Ui.Begin(this);
            ClientSize = new Size(1000, 660);
            MinimumSize = new Size(860, 560);
            StartPosition = FormStartPosition.CenterScreen;
            KeyPreview = true;

            var header = new BrandHeader($"Server Setup {Release.Version}");
            header.Help.LinkClicked += (s, e) => Docs.Show(this, Doc.Help);
            header.Appearance.LinkClicked += (s, e) => AppearanceMenu(header.Appearance);
            var footer = new BrandFooter(this);

            BuildWelcome();
            BuildManage();

            Controls.Add(_manage);
            Controls.Add(_welcome);
            Controls.Add(footer);
            Controls.Add(header);
            Shown += (s, e) => { Reload(); _timer.Start(); };
            FormClosed += (s, e) => _timer.Dispose();
            _timer.Tick += (s, e) => RefreshStates();
            KeyDown += OnKeys;
            Microsoft.Win32.UserPreferenceChangedEventHandler follow = (s, e) => { if (IsHandleCreated) BeginInvoke((Action)FollowWindows); };
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += follow;
            FormClosed += (s, e) => Microsoft.Win32.SystemEvents.UserPreferenceChanged -= follow;
            Ui.End(this);
            int widest = _actions.Controls.OfType<Button>().Max(b => b.GetPreferredSize(Size.Empty).Width);
            foreach (Button b in _actions.Controls.OfType<Button>()) b.Width = widest;
            Control right = _actions.Parent;
            right.Width = Math.Max(right.Width, widest + _actions.Padding.Horizontal + right.Padding.Horizontal + SystemInformation.VerticalScrollBarWidth + 4);
        }

        private void BuildWelcome()
        {
            var col = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Anchor = AnchorStyles.None, Padding = new Padding(24) };
            col.Controls.Add(new MarkControl(72) { Margin = new Padding(0, 0, 0, 12) });
            col.Controls.Add(new Label { Text = "Host your own Colony Nexus server", AutoSize = true, Font = Ui.Sized(16f, FontStyle.Bold), Margin = new Padding(0, 0, 0, 6), UseMnemonic = false });
            col.Controls.Add(new Label
            {
                AutoSize = true, MaximumSize = new Size(560, 0), Margin = new Padding(0, 0, 0, 14), UseMnemonic = false,
                Text = "Setup installs everything a server needs, checks every download before using it, and keeps your world backed up. It takes a few minutes.",
            });
            string[] steps =
            {
                "Choose a name. The recommended settings are already filled in, and everything public stays off.",
                "Setup gets Colony Nexus and the RimWorld Together server and checks both against their published checksums.",
                "Start the server and invite your friends.",
            };
            for (int i = 0; i < steps.Length; i++)
            {
                var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 8) };
                row.Controls.Add(new Label { Text = (i + 1).ToString(), AutoSize = false, Size = new Size(26, 26), TextAlign = ContentAlignment.MiddleCenter, Font = Ui.Bold, Tag = "step", Margin = new Padding(0, 0, 10, 0) });
                row.Controls.Add(new Label { Text = steps[i], AutoSize = true, MaximumSize = new Size(520, 0), Margin = new Padding(0, 4, 0, 0), UseMnemonic = false });
                col.Controls.Add(row);
            }
            var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 10, 0, 10) };
            var create = new Button { Text = "Create a server", Width = 170, Height = 36, Margin = new Padding(0, 0, 10, 0) };
            Theme.Primary(create);
            create.Click += (s, e) => NewServer();
            var add = new Button { Text = "Add an existing server folder...", Width = 230, Height = 36 };
            add.Click += (s, e) => AddExisting();
            buttons.Controls.AddRange(new Control[] { create, add });
            col.Controls.Add(buttons);
            col.Controls.Add(Theme.Muted(new Label { AutoSize = true, MaximumSize = new Size(560, 0), UseMnemonic = false, Text = "Players do not need this program: they install Colony Nexus from the Steam Workshop." }));
            var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 3 };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            grid.Controls.Add(col, 1, 1);
            _welcome.Controls.Add(grid);
            // Centred while it fits; on a screen too small for it, it scrolls instead of losing its top and bottom.
            _welcome.Layout += (s, e) =>
            {
                Size need = col.PreferredSize + new Size(col.Margin.Horizontal, col.Margin.Vertical);
                if (_welcome.AutoScrollMinSize != need) _welcome.AutoScrollMinSize = need;
            };
            foreach (Label l in Ui.All(col).OfType<Label>().Where(l => Equals(l.Tag, "step")))
            {
                Label step = l;
                step.Paint += (s, e) =>
                {
                    if (!Theme.Styled) return;
                    e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    e.Graphics.Clear(Theme.P.Bg);
                    using (var b = new SolidBrush(Theme.P.Accent)) e.Graphics.FillEllipse(b, 0, 0, step.Width - 1, step.Height - 1);
                    TextRenderer.DrawText(e.Graphics, step.Text, step.Font, step.ClientRectangle, Theme.P.AccentText, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                };
            }
        }

        private void BuildManage()
        {
            _list.Columns.Add("Server", 210);
            _list.Columns.Add("State", 240);
            _list.Columns.Add("Colony Nexus", 120);
            _list.Columns.Add("Folder", 320);
            Ui.ScaleColumns(_list);
            int[] design = _list.Columns.Cast<ColumnHeader>().Select(h => h.Width).ToArray();
            Theme.StyleList(_list, i => StateColor(i.Tag as ServerInfo), 1);
            _list.SelectedIndexChanged += (s, e) => UpdateButtons();
            _list.DoubleClick += (s, e) => { if (Selected != null) Explore(Selected.Dir); };
            // The folder column takes what is left, and on a list too narrow for that all four share it, so it never scrolls sideways.
            bool shared = false;
            void Fit()
            {
                int w = _list.ClientSize.Width;
                int first = shared ? design[0] + design[1] + design[2] : _list.Columns[0].Width + _list.Columns[1].Width + _list.Columns[2].Width;
                if (w - first > Ui.Px(80))
                {
                    if (shared) for (int i = 0; i < 3; i++) _list.Columns[i].Width = design[i];
                    _list.Columns[3].Width = w - first;
                    shared = false;
                }
                else
                {
                    for (int i = 0; i < design.Length; i++) _list.Columns[i].Width = w * design[i] / design.Sum();
                    shared = true;
                }
            }
            // Posted once the list has a window: widths set while it is still resizing leave a stale sideways scroll bar.
            _list.ClientSizeChanged += (s, e) => { if (_list.IsHandleCreated) _list.BeginInvoke((Action)Fit); else Fit(); };

            var top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, Padding = new Padding(0, 0, 0, 8) };
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var title = new Label { Text = "Your servers", AutoSize = true, Font = Ui.Sized(12f, FontStyle.Bold), Anchor = AnchorStyles.Left, UseMnemonic = false };
            top.Controls.Add(title, 0, 0);
            var listButtons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Right, Margin = Padding.Empty };
            var create = Btn("New server...", (s, e) => NewServer(), 130);
            create.Margin = Padding.Empty;
            Theme.Primary(create);
            listButtons.Controls.Add(create);
            listButtons.Controls.Add(Btn("Add existing folder...", (s, e) => AddExisting(), 160));
            listButtons.Controls.Add(Btn("Refresh", (s, e) => Reload(), 90));
            top.Controls.Add(listButtons, 1, 0);

            var card = new Panel { Dock = DockStyle.Bottom, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(14, 10, 14, 12), Tag = Theme.CardTag, Margin = Padding.Empty };
            var lines = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Dock = DockStyle.Top };
            var links = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 8, 0, 0) };
            _folder = Link(links, "Open folder", () => Explore(Selected.Dir));
            _logs = Link(links, "Open logs", () => Explore(Path.Combine(Selected.Dir, "Logs")));
            _forget = Link(links, "Remove from this list", Forget);
            lines.Controls.AddRange(new Control[] { _detailName, _detailState, _detail, links });
            card.Controls.Add(lines);
            var gap = new Panel { Dock = DockStyle.Bottom, Height = 10 };

            var left = new Panel { Dock = DockStyle.Fill, Padding = new Padding(16, 14, 8, 14) };
            left.Controls.Add(_list);
            left.Controls.Add(gap);
            left.Controls.Add(card);
            left.Controls.Add(top);

            Group("Run");
            _start = Act("Start", (s, e) => StartServer(), "Start the selected server.");
            _stop = Act("Stop", (s, e) => StopServer(), "Stop the selected server; it saves first.");
            _restart = Act("Restart", (s, e) => RestartServer(), "Stop and start a server that runs as a Windows service.");
            Group("Maintain");
            _update = Act("Update", (s, e) => UpdateServer(), "Install this setup's Colony Nexus version; a backup is made first.");
            _repair = Act("Check and repair", (s, e) => Repair(), "Check files, settings and ports, and repair what can be repaired.");
            _backup = Act("Back up now", (s, e) => RunExisting("backup", new Dictionary<string, object>(), null, "Back up"), "Save the world, players and settings in one backup.");
            _restore = Act("Restore a backup...", (s, e) => Restore(), "Put the server back as it was in a setup backup.");
            _undo = Act("Undo the last update...", (s, e) => Undo(), "Put back the program files the last update replaced.");
            Group("Configure");
            _settings = Act("Change settings...", (s, e) => ChangeSettings(), "Name, password, ports, privacy and features.");
            _service = Act("Windows service...", (s, e) => { using (var f = new ServiceForm(Selected)) f.ShowDialog(this); Reload(); }, "Run the server in the background and start it with Windows.");
            _shortcuts = Act("Shortcuts and logon start...", (s, e) => { using (var f = new ShortcutsForm(Selected)) f.ShowDialog(this); Reload(); }, "Desktop and Start Menu shortcuts, start at logon.");
            Group("Help");
            _report = Act("Support report...", (s, e) => { using (var f = new SupportForm(Selected)) f.ShowDialog(this); }, "A text file for someone helping you, with passwords, tokens, addresses and ids removed.");

            var right = new Panel { Dock = DockStyle.Right, Width = 240, Padding = new Padding(4, 14, 16, 14) };
            right.Controls.Add(_actions);
            _manage.Controls.Add(left);
            _manage.Controls.Add(right);

            // The list's buttons go under the title when the two do not fit side by side, and on a screen too small for the
            // title, the details and a few rows of the list, the view scrolls instead of the details covering the list.
            _manage.Layout += (s, e) =>
            {
                int inner = _manage.ClientSize.Width - right.Width - left.Padding.Horizontal;
                bool beside = title.PreferredSize.Width + title.Margin.Horizontal + listButtons.PreferredSize.Width <= inner;
                var cell = beside ? new TableLayoutPanelCellPosition(1, 0) : new TableLayoutPanelCellPosition(0, 1);
                if (!top.GetCellPosition(listButtons).Equals(cell))
                {
                    top.SetCellPosition(listButtons, cell);
                    listButtons.Anchor = beside ? AnchorStyles.Right : AnchorStyles.Left;
                    listButtons.Margin = beside ? Padding.Empty : new Padding(0, Ui.Px(6), 0, 0);
                }
                // The details wrap at the card's own width, or the card is measured a line shorter than it is laid out.
                int text = Math.Min(Ui.Px(600), inner - card.Padding.Horizontal);
                if (text > 0 && _detail.MaximumSize.Width != text) _detail.MaximumSize = new Size(text, 0);
                int need = left.Padding.Vertical + top.GetPreferredSize(new Size(inner, 0)).Height + gap.Height + card.GetPreferredSize(new Size(inner, 0)).Height + Ui.Px(110);
                if (_manage.AutoScrollMinSize.Height != need) _manage.AutoScrollMinSize = new Size(0, need);
            };
            // Posted: a layout asked for from inside another one is dropped.
            card.SizeChanged += (s, e) => { if (IsHandleCreated) BeginInvoke((Action)(() => _manage.PerformLayout())); };
        }

        private ServerInfo Selected => _list.SelectedItems.Count == 1 ? _list.SelectedItems[0].Tag as ServerInfo : null;

        private static Button Btn(string text, EventHandler click, int width)
        {
            var b = new Button { Text = text, Width = width, Height = 30, Margin = new Padding(8, 0, 0, 0) };
            b.Click += click;
            return b;
        }

        private LinkLabel Link(Control parent, string text, Action click)
        {
            var l = new LinkLabel { Text = text, AutoSize = true, Margin = new Padding(0, 0, 16, 0) };
            l.LinkClicked += (s, e) => { if (Selected != null) click(); };
            parent.Controls.Add(l);
            return l;
        }

        private void Group(string title)
        {
            var l = Theme.Muted(new Label { Text = title.ToUpperInvariant(), AutoSize = true, Font = Ui.Sized(8f, FontStyle.Bold), Margin = new Padding(0, _actions.Controls.Count == 0 ? 0 : 10, 0, 4), UseMnemonic = false });
            l.AccessibleRole = AccessibleRole.StaticText;
            _actions.Controls.Add(l);
        }

        private Button Act(string text, EventHandler click, string description)
        {
            var b = new Button { Text = text, Width = 200, Height = 28, Margin = new Padding(0, 0, 0, 4), TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(6, 0, 0, 0), AccessibleDescription = description };
            b.Click += (s, e) => { if (Selected != null) click(s, e); };
            _actions.Controls.Add(b);
            return b;
        }

        private static Color? StateColor(ServerInfo s)
        {
            if (s == null || !Theme.Styled) return null;
            if (!s.Exists || !s.HasProgram || s.UpdateIncomplete || s.UnfinishedMode != null) return Theme.P.Bad;
            if (s.Service == ServiceState.Running || s.RunningHere) return Theme.P.Good;
            if (s.Service == ServiceState.Starting || s.Service == ServiceState.Stopping || !s.HasServer) return Theme.P.Warn;
            return s.PortsBusy ? Theme.P.Warn : Theme.P.Muted;
        }

        public void Reload()
        {
            string keep = Selected?.Dir ?? _focusDir;
            _list.BeginUpdate();
            _list.Items.Clear();
            foreach (string d in ServerRegistry.Detect(_focusDir))
            {
                ServerInfo s = ServerInfo.Read(d);
                var item = new ListViewItem(new[] { s.DisplayName, s.StatusText(), s.Version, s.Dir }) { Tag = s };
                _list.Items.Add(item);
                if (keep != null && string.Equals(ServerInfo.Normalize(keep), s.Dir, StringComparison.OrdinalIgnoreCase)) item.Selected = true;
            }
            if (_list.SelectedItems.Count == 0 && _list.Items.Count > 0) _list.Items[0].Selected = true;
            _list.EndUpdate();
            bool any = _list.Items.Count > 0;
            _welcome.Visible = !any;
            _manage.Visible = any;
            UpdateButtons();
        }

        // Every few seconds the states are read again (files, processes, ports), so a server started or stopped elsewhere shows.
        private void RefreshStates()
        {
            if (!Visible || WindowState == FormWindowState.Minimized || OwnedForms.Length > 0 || Application.OpenForms.Count > 1 || _list.Items.Count == 0) return;
            bool selectedChanged = false;
            foreach (ListViewItem item in _list.Items)
            {
                var old = (ServerInfo)item.Tag;
                ServerInfo now = ServerInfo.Read(old.Dir);
                if (now.StatusText() == item.SubItems[1].Text && now.Version == item.SubItems[2].Text && now.DisplayName == item.SubItems[0].Text && now.Service == old.Service && now.RunningHere == old.RunningHere) continue;
                item.Tag = now;
                item.SubItems[0].Text = now.DisplayName;
                item.SubItems[1].Text = now.StatusText();
                item.SubItems[2].Text = now.Version;
                if (item.Selected) selectedChanged = true;
            }
            _list.Invalidate();
            if (selectedChanged) UpdateButtons();
        }

        private void UpdateButtons()
        {
            ServerInfo s = Selected;
            bool has = s != null && s.HasProgram;
            bool capable = has && s.SetupCapable;
            bool svc = has && s.Service != ServiceState.None;
            bool running = has && (s.RunningHere || s.Service == ServiceState.Running || s.Service == ServiceState.Starting);
            _start.Enabled = has && s.HasServer && !running && capable;
            _stop.Enabled = running;
            _restart.Enabled = has && (s.Service == ServiceState.Running);
            _update.Enabled = has;
            _update.Text = !has ? "Update" : s.IsOlderThanPackage || !capable ? $"Update to {Release.Version}" : s.UpdateIncomplete ? "Finish the update" : $"Reinstall {Release.Version}";
            _repair.Enabled = capable && s.HasServer;
            _backup.Enabled = capable && s.HasServer;
            _restore.Enabled = capable && s.Backups().Count > 0;
            _undo.Enabled = capable && s.CanUndoUpdate;
            _settings.Enabled = capable && s.HasServer;
            _service.Enabled = capable && s.HasServer;
            _shortcuts.Enabled = capable && s.HasServer;
            _service.Text = svc ? "Windows service (installed)..." : "Windows service...";
            _folder.Enabled = _logs.Enabled = _forget.Enabled = s != null;
            _report.Enabled = s != null && s.Exists;
            if (s == null) { _detailName.Text = "No server selected"; _detailState.Text = "Choose one in the list, or create one with \"New server...\"."; _detail.Text = ""; return; }
            _detailName.Text = s.DisplayName;
            _detailState.Text = "● " + Capital(s.StatusText());
            _detailState.ForeColor = StateColor(s) ?? ForeColor;
            string upd = !has ? "" : !capable ? $"\nColony Nexus {s.Version} has no setup; update it to {Release.Version} first." : s.IsNewerThanPackage ? $"\nThis server is newer than this setup ({Release.Version})." : "";
            string join = s.LocalOnly ? $"only from this computer, at 127.0.0.1:{s.GamePort}"
                : ServerInfo.LanAddress() is string lan ? $"on your network at {lan}:{s.GamePort}; over the internet once your router forwards TCP {s.GamePort} and {s.ApiPort}"
                : $"at this computer's address, port {s.GamePort}";
            string svcLine = svc ? $"Windows service {s.ServiceName}: {s.Service.ToString().ToLowerInvariant()}." : "Runs in its own window (no Windows service).";
            _detail.Text = $"RimWorld {s.RimWorld} · Colony Nexus {s.Version} · up to {s.MaxPlayers} players\n" +
                           $"Ports {s.GamePort} (game) and {s.ApiPort} (Colony Nexus). Players join {join}.\n" +
                           $"{svcLine}\n{s.Dir}{upd}";
        }

        private static string Capital(string s) => string.IsNullOrEmpty(s) ? s : char.ToUpperInvariant(s[0]) + s.Substring(1);

        private void OnKeys(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.F5) { Reload(); e.Handled = true; }
            else if (e.KeyCode == Keys.F1) { Docs.Show(this, Doc.Help); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.N) { NewServer(); e.Handled = true; }
            else if (e.KeyCode == Keys.Delete && _list.Focused && Selected != null) { Forget(); e.Handled = true; }
        }

        // Windows switched light/dark or high contrast: the window is built again in the new colours, unless a dialog is open.
        private void FollowWindows()
        {
            bool styled = !Theme.HighContrast;
            bool dark = styled && (Prefs.Theme == "dark" || Prefs.Theme == "system" && Theme.SystemDark());
            if (styled == Theme.Styled && dark == Theme.P.Dark) return;
            if (OwnedForms.Length > 0 || Application.OpenForms.Count > 1) return;
            RestartRequested = true;
            Close();
        }

        private void AppearanceMenu(Control anchor)
        {
            var menu = new ContextMenuStrip();
            foreach (var (value, label) in new[] { ("system", "Match Windows"), ("light", "Light"), ("dark", "Dark") })
            {
                string v = value;
                var item = new ToolStripMenuItem(label) { Checked = Prefs.Theme == v, CheckOnClick = false };
                item.Click += (s, e) =>
                {
                    if (Prefs.Theme == v) return;
                    Prefs.Theme = v;
                    RestartRequested = true;
                    Close();
                };
                menu.Items.Add(item);
            }
            if (Theme.HighContrast) { menu.Items.Add(new ToolStripSeparator()); menu.Items.Add(new ToolStripMenuItem("High contrast is on: Windows' colours are used") { Enabled = false }); }
            Theme.StyleMenu(menu);
            menu.Closed += (s, e) => BeginInvoke((Action)menu.Dispose);
            menu.Show(anchor, new Point(0, anchor.Height));
        }

        // The same settings window comes back after a package problem, so nothing typed is lost.
        private void NewServer()
        {
            using (var f = new ServerForm(null))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                PackageChoice pkg = f.Value.Package;
                while (true)
                {
                    ServerForm.Result r = f.Value;
                    RunResult run = RunForm.RunInstall(this, "New server", log => Operations.InstallOrUpdate(r.Dir, pkg, r.Answers, false, log, RunForm.Progress, RunForm.Token), offerBack: true);
                    if (run.Next == AfterRun.Retry) { pkg = pkg.Again(); continue; }
                    if (run.Next == AfterRun.Choose)
                    {
                        string file = PackagePicker.Browse(this);
                        if (file != null) { pkg = f.UsePackageFile(file); continue; }
                    }
                    if (run.Next == AfterRun.Choose || run.Next == AfterRun.Back)
                    {
                        if (f.ShowDialog(this) != DialogResult.OK) break;
                        pkg = f.Value.Package;
                        continue;
                    }
                    if (Directory.Exists(r.Dir)) ServerRegistry.Remember(r.Dir);
                    Reload();
                    if (Operations.Ok(run.Code))
                    {
                        try { Shortcuts.Apply(ServerInfo.Read(r.Dir), r.Shortcuts, null); }
                        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Shortcuts", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
                        if (r.Service) using (var sf = new ServiceForm(ServerInfo.Read(r.Dir))) sf.ShowDialog(this);
                        else using (var ready = new ReadyForm(ServerInfo.Read(r.Dir))) if (ready.ShowDialog(this) == DialogResult.Yes) Start(ServerInfo.Read(r.Dir));
                    }
                    break;
                }
                Reload();
            }
        }

        private void AddExisting()
        {
            using (var d = new FolderBrowserDialog { Description = "Choose the folder of a Colony Nexus server (the one with KMHServerAddon.exe)." })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                if (!File.Exists(Path.Combine(d.SelectedPath, ServerInfo.AddonExe)))
                {
                    MessageBox.Show(this, "That folder has no KMHServerAddon.exe, so it is not a Colony Nexus server folder.", "Add a server", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                ServerRegistry.Remember(d.SelectedPath);
                Reload();
            }
        }

        private void Forget()
        {
            ServerInfo s = Selected;
            if (MessageBox.Show(this, $"Remove \"{s.DisplayName}\" from this list?\n\nNothing is deleted: the folder, its world and its backups stay where they are, and \"Add existing folder\" brings it back.",
                    "Remove from list", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            ServerRegistry.Forget(s.Dir);
            Reload();
        }

        private void StartServer() => Start(Selected);

        private void Start(ServerInfo s)
        {
            s = ServerInfo.Read(s.Dir);
            if (s.UpdateIncomplete)
            {
                MessageBox.Show(this, "The last update of this server did not finish, so its program files are mixed. Choose \"Finish the update\" or \"Undo the last update...\" first.",
                    "Start", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (s.Service != ServiceState.None)
            {
                RunForm.Run(this, "Start", log => { ServiceInstall.Start(s.ServiceName, log); return 0; });
            }
            else
            {
                if (s.PortsBusy) { MessageBox.Show(this, $"Port {s.GamePort} or {s.ApiPort} is already in use, probably by another server. Stop that one first, or change this server's ports.", "Start", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                Process.Start(new ProcessStartInfo(Path.Combine(s.Dir, ServerInfo.StartCmd)) { WorkingDirectory = s.Dir, UseShellExecute = true });
            }
            Reload();
        }

        private void StopServer()
        {
            ServerInfo s = Selected;
            if (s.Service == ServiceState.Running || s.Service == ServiceState.Starting)
                RunForm.Run(this, "Stop", log => { ServiceInstall.Stop(s.ServiceName, log); return 0; });
            else
                MessageBox.Show(this, "This server runs in its own window. Click that window and press Ctrl+C: the server saves, then stops.", "Stop", MessageBoxButtons.OK, MessageBoxIcon.Information);
            Reload();
        }

        private void RestartServer()
        {
            ServerInfo s = Selected;
            RunForm.Run(this, "Restart", log => { ServiceInstall.Stop(s.ServiceName, log); ServiceInstall.Start(s.ServiceName, log); return 0; });
            Reload();
        }

        private void UpdateServer()
        {
            ServerInfo s = Selected;
            if (s.IsNewerThanPackage && MessageBox.Show(this, $"This server runs Colony Nexus {s.Version}, newer than this setup's {Release.Version}. An older version refuses newer data. Continue anyway? (Setup will ask once more before it installs anything older.)",
                    "Update", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            var answers = new Dictionary<string, object> { ["resume"] = true };
            Operations.Section(answers, "update")["confirm"] = true;
            // Asked only where Colony Nexus never ran: without a registration nobody can sign in, so nobody could join.
            Operations.Section(answers, "features")["global_identity"] = true;
            using (var f = new PackageForm(s.DisplayName))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                PackageChoice pkg = f.Choice;
                while (true)
                {
                    RunResult run = RunForm.RunInstall(this, "Update", log => Operations.InstallOrUpdate(s.Dir, pkg, answers, false, log, RunForm.Progress, RunForm.Token), offerBack: true);
                    if (run.Next == AfterRun.Retry) { pkg = pkg.Again(); continue; }
                    if (run.Next == AfterRun.Choose)
                    {
                        string file = PackagePicker.Browse(this);
                        if (file != null) { pkg = pkg.WithFile(file); continue; }
                    }
                    if (run.Next == AfterRun.Choose || run.Next == AfterRun.Back)
                    {
                        if (f.ShowDialog(this) != DialogResult.OK) break;
                        pkg = f.Choice;
                        continue;
                    }
                    break;
                }
            }
            Reload();
        }

        private void Repair()
        {
            var answers = new Dictionary<string, object>();
            Operations.Section(answers, "repair")["download_rwt"] = true;
            RunExisting("check", answers, null, "Check and repair");
        }

        private void Restore()
        {
            ServerInfo s = Selected;
            using (var f = new RestoreForm(s))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                var answers = new Dictionary<string, object>();
                Operations.Section(answers, "restore")["confirm"] = true;
                Operations.Section(answers, "restore")["backup"] = f.Backup;
                RunExisting("restore", answers, new[] { "--backup", f.Backup }, "Restore");
            }
        }

        private void Undo()
        {
            ServerInfo s = Selected;
            using (var f = new UndoForm(s))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                var answers = new Dictionary<string, object>();
                Operations.Section(answers, "rollback")["confirm"] = true;
                Operations.Section(answers, "rollback")["data"] = f.WithData;
                RunExisting("rollback", answers, null, "Undo the last update");
            }
        }

        private void ChangeSettings()
        {
            using (var f = new ServerForm(Selected))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                if (f.Value.Answers.Count == 0) return;
                RunExisting("configure", f.Value.Answers, null, "Change settings");
            }
        }

        private void RunExisting(string mode, Dictionary<string, object> answers, IEnumerable<string> extra, string title)
        {
            ServerInfo s = Selected;
            RunForm.Run(this, title, log => Operations.RunExisting(s.Dir, mode, answers, extra, log));
            Reload();
        }

        private static void Explore(string dir)
        {
            if (Directory.Exists(dir)) Process.Start(new ProcessStartInfo("explorer.exe", CommandLine.Quote(dir)) { UseShellExecute = true });
        }
    }
}
