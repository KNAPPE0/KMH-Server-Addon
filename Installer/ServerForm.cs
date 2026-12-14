using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace ColonyNexusSetup
{
    // New server (recommended settings filled in, everything public off) or the settings of an existing one; the
    // advanced settings are one tick away and remembered.
    internal sealed class ServerForm : Form
    {
        public sealed class Result
        {
            public string Dir;
            public PackageChoice Package;
            public Dictionary<string, object> Answers = new Dictionary<string, object>();
            public Shortcuts.State Shortcuts = new Shortcuts.State();
            public bool Service;
        }

        public Result Value { get; private set; }

        private readonly ServerInfo _old;
        private bool New => _old == null;
        private readonly TableLayoutPanel _t = new TableLayoutPanel { ColumnCount = 3, Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(16, 6, 16, 10) };
        private readonly List<Control> _advancedRows = new List<Control>();
        private readonly CheckBox _showAdvanced = new CheckBox { Text = "Show advanced settings", AutoSize = true };
        private readonly TextBox _dir = new TextBox(), _name = new TextBox(), _desc = new TextBox(), _password = new TextBox { UseSystemPasswordChar = true }, _owner = new TextBox();
        private readonly ComboBox _rimworld = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList }, _economy = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly NumericUpDown _players = new NumericUpDown { Minimum = 1, Maximum = 500, Value = 100, Width = 80 };
        private readonly NumericUpDown _gamePort = new NumericUpDown { Minimum = 1024, Maximum = 65535, Value = 25555, Width = 80, AccessibleName = "Game port" }, _apiPort = new NumericUpDown { Minimum = 1024, Maximum = 65535, Value = 5099, Width = 80, AccessibleName = "Colony Nexus port" };
        private readonly Label _portsInfo = new Label { AutoSize = true, MaximumSize = new Size(470, 0), Margin = new Padding(0, 6, 0, 3) };
        private readonly CheckBox _anyMods = new CheckBox { Text = "Players may join with any mods (simplest for friends; you can require mods later)", AutoSize = true, Checked = true };
        private readonly CheckBox _localOnly = new CheckBox { Text = "This computer only (for testing; other players cannot join)", AutoSize = true };
        private readonly CheckBox _public = new CheckBox { Text = "List in RimWorld Together's public server browser (also turns on its telemetry)", AutoSize = true };
        private readonly CheckBox _telemetry = new CheckBox { Text = "Send RimWorld Together's anonymous server telemetry", AutoSize = true };
        private readonly CheckBox _federation = new CheckBox { Text = "Register with Colony Nexus Global, unlisted (players sign in there; needed for anyone to join)", AutoSize = true, Checked = true };
        private readonly CheckBox _discord = new CheckBox { Text = "Connect a Discord bot (optional)", AutoSize = true };
        private readonly TextBox _token = new TextBox { UseSystemPasswordChar = true }, _guild = new TextBox(), _chat = new TextBox(), _news = new TextBox(), _admin = new TextBox();
        private readonly CheckBox _media = new CheckBox { Text = "Install the chat video tools (downloads yt-dlp, ffmpeg and ffprobe from their publishers)", AutoSize = true };
        private PackagePanel _pkg;
        private readonly Label _rwNote = Theme.Muted(new Label { AutoSize = true, MaximumSize = new Size(470, 0), Margin = new Padding(0, 0, 0, 4) });
        private readonly Label _summary = new Label { AutoSize = true, MaximumSize = new Size(620, 0), Font = Ui.Bold, Margin = new Padding(0, 6, 0, 4) };
        private readonly CheckBox _desktop = new CheckBox { Text = "Desktop shortcut", AutoSize = true, Checked = true }, _menu = new CheckBox { Text = "Start Menu shortcuts", AutoSize = true, Checked = true };
        private readonly CheckBox _logon = new CheckBox { Text = "Start the server when I log in to Windows", AutoSize = true }, _service = new CheckBox { Text = "Then set it up as a Windows service (asks for administrator permission)", AutoSize = true };
        private readonly Label _error = new Label { AutoSize = true, MaximumSize = new Size(560, 0) };
        private bool _dirTouched, _keepPref;

        public ServerForm(ServerInfo existing)
        {
            _old = existing;
            Text = New ? "New Colony Nexus server" : $"Settings - {existing.DisplayName}";
            Ui.Begin(this);
            FormBorderStyle = FormBorderStyle.Sizable;
            MinimizeBox = MaximizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(780, 660);
            MinimumSize = new Size(700, 420);
            ShowInTaskbar = false;
            _error.ForeColor = Theme.P.Bad;

            foreach (var w in new Control[] { _dir, _name, _desc, _password, _owner, _token, _guild, _chat, _news, _admin }) w.Width = 420;
            _rimworld.Items.AddRange(new object[] { "RimWorld 1.7 (recommended)", "RimWorld 1.6" });
            _rimworld.Width = 420;
            _economy.Items.AddRange(new object[] { "Balanced (recommended): 1% fee, 5 s cooldown", "Standard: no fees, no cooldowns", "Localized: deposits from your colony, guild ones at a guild hall", "Hardcore: caravans only, 2% fee, blocked during raids" });
            _economy.Width = 420;

            _t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 180));
            _t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            var intro = Theme.Muted(new Label
            {
                AutoSize = true, MaximumSize = new Size(700, 0), Margin = new Padding(0, 0, 0, 4),
                Text = New ? "The recommended settings are filled in. Give your server a name, check the rest, and choose Install."
                           : "Changes apply the next time the server starts. Setup backs up the current settings first.",
            });
            _t.Controls.Add(intro);
            _t.SetColumnSpan(intro, 3);
            _t.Controls.Add(_showAdvanced);
            _t.SetColumnSpan(_showAdvanced, 3);

            if (New)
            {
                Heading("Where");
                Row("Server folder", _dir, Browse(() => { using (var d = new FolderBrowserDialog { Description = "Choose an empty folder for the new server (or a new one).", ShowNewFolderButton = true }) if (d.ShowDialog(this) == DialogResult.OK) { _dir.Text = d.SelectedPath; _dirTouched = true; } }));
                Note("Your world, players and backups live here. Choose a folder you can write to, not Program Files. Each server needs its own folder.");
            }
            Heading("Server");
            Row("Server name", _name);
            Row("Description", _desc);
            if (New)
            {
                Row("RimWorld version", _rimworld);
                _t.Controls.Add(new Label { AutoSize = true });
                _t.Controls.Add(_rwNote);
                _t.SetColumnSpan(_rwNote, 2);
            }
            Row("Most players at once", _players);
            Row(New ? "Join password" : "New join password", _password);
            Note(New ? "Optional. Leave empty for no password." : "Leave empty to keep the current password.");
            Row("Your RimWorld Together name", _owner);
            Note("The account name you log in with, so you become the Colony Nexus owner (admin). Can be set later.");
            Row("", _anyMods);

            Heading("Network");
            Row("Ports", _portsInfo, advanced: false, basicOnly: true);
            var ports = new FlowLayoutPanel { AutoSize = true, Margin = Padding.Empty };
            ports.Controls.AddRange(new Control[] { _gamePort, new Label { Text = "game", AutoSize = true, Padding = new Padding(0, 6, 16, 0) }, _apiPort, new Label { Text = "Colony Nexus", AutoSize = true, Padding = new Padding(0, 6, 0, 0) } });
            Row("Ports", ports, advanced: true);
            Note("Players outside your home network can join only if your router forwards both ports (TCP) to this computer.", advanced: true);
            Row("", _localOnly, advanced: true);
            _gamePort.ValueChanged += (s, e) => UpdatePortsInfo();
            _apiPort.ValueChanged += (s, e) => UpdatePortsInfo();
            _localOnly.CheckedChanged += (s, e) => UpdatePortsInfo();

            Heading("Privacy (all off unless you choose)");
            Row("", _public);
            Row("", _telemetry);
            Row("", _federation);
            var privacy = new LinkLabel { Text = "What each of these shares, and with whom", AutoSize = true, Margin = new Padding(0, 2, 0, 4) };
            privacy.LinkClicked += (s, e) => Docs.Show(this, Doc.Privacy);
            Row("", privacy);
            _public.CheckedChanged += (s, e) => { if (_public.Checked) _telemetry.Checked = true; _telemetry.Enabled = !_public.Checked; };

            Heading("Colony Nexus", advanced: true);
            Row("Treasury", _economy, advanced: true);
            Row("", _media, advanced: true);
            Row("", _discord, advanced: true);
            Row("Bot token", _token, advanced: true);
            Note(New ? "From the Discord Developer Portal (Bot, Reset Token). Kept in the server's DiscordConfig.json." : "Leave empty to keep the saved token.", advanced: true);
            Row("Discord server id", _guild, advanced: true);
            Row("Chat channel id", _chat, advanced: true);
            Row("Announcements channel id", _news, advanced: true);
            Row("Admin channel id", _admin, advanced: true);
            _discord.CheckedChanged += (s, e) => SetDiscordEnabled();

            if (New)
            {
                Heading("Downloads");
                _pkg = new PackagePanel(true);
                _t.Controls.Add(_pkg);
                _t.SetColumnSpan(_pkg, 3);
                _advancedRows.Add(_pkg);
                _t.Controls.Add(_summary);
                _t.SetColumnSpan(_summary, 3);
                Note("The Colony Nexus package is checked against the checksum built into this setup, and the RimWorld Together server against its published release, before anything is unpacked.");
                _pkg.Changed += UpdatePackageNotes;
                _media.CheckedChanged += (s, e) => UpdatePackageNotes();
                _rimworld.SelectedIndexChanged += (s, e) => UpdatePackageNotes();
                Heading("After installing");
                Row("", _desktop);
                Row("", _menu);
                Row("", _logon, advanced: true);
                Row("", _service, advanced: true);
                _logon.CheckedChanged += (s, e) => { if (_logon.Checked) _service.Checked = false; };
                _service.CheckedChanged += (s, e) => { if (_service.Checked) _logon.Checked = false; };
            }

            var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
            scroll.Controls.Add(_t);
            var ok = new Button { Text = New ? "Install" : "Apply", Width = 110, Height = 30, DialogResult = DialogResult.None };
            Theme.Primary(ok);
            var cancel = new Button { Text = "Cancel", Width = 90, Height = 30, DialogResult = DialogResult.Cancel };
            ok.Click += (s, e) => Accept();
            var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(10) };
            bottom.Controls.AddRange(new Control[] { cancel, ok, _error });
            Controls.Add(scroll);
            Controls.Add(bottom);
            AcceptButton = ok;
            CancelButton = cancel;
            Fill();
            _showAdvanced.Checked = Prefs.Advanced;
            _showAdvanced.CheckedChanged += (s, e) => { if (!_keepPref) Prefs.Advanced = _showAdvanced.Checked; ShowAdvanced(); };
            ShowAdvanced();
            Ui.End(this);
        }

        // Basic mode hides what most owners never change; anything set differently from the recommendation stays visible.
        private void ShowAdvanced()
        {
            bool all = _showAdvanced.Checked;
            _t.SuspendLayout();
            foreach (Control c in _advancedRows) c.Visible = all ^ Equals(c.Tag, "basic-only");
            _t.ResumeLayout();
            UpdatePortsInfo();
        }

        private void UpdatePortsInfo()
        {
            _portsInfo.Text = $"{_gamePort.Value} (game) and {_apiPort.Value} (Colony Nexus)" + (_localOnly.Checked ? ", this computer only." : ", free on this computer.") +
                              " Change them under advanced settings.";
        }

        private void Heading(string text, bool advanced = false)
        {
            var l = new Label { Text = text, Font = Ui.Sized(10.5f, FontStyle.Bold), AutoSize = true, Margin = new Padding(0, 14, 0, 4), UseMnemonic = false };
            _t.Controls.Add(l);
            _t.SetColumnSpan(l, 3);
            if (advanced) _advancedRows.Add(l);
        }

        private void Row(string label, Control c, Control extra = null, bool advanced = false, bool basicOnly = false)
        {
            var name = new Label { Text = label, AutoSize = true, Margin = new Padding(0, 6, 8, 0), UseMnemonic = false };
            _t.Controls.Add(name);
            c.Margin = c is Label ? c.Margin : new Padding(0, 3, 4, 3);
            if (label.Length > 0 && !(c is Label) && c.AccessibleName == null) c.AccessibleName = label;
            _t.Controls.Add(c);
            // Without a button beside it the control spans both right columns, so a long check box does not push Browse off the edge.
            if (extra != null) _t.Controls.Add(extra);
            else _t.SetColumnSpan(c, 2);
            if (advanced || basicOnly)
            {
                foreach (Control x in new[] { name, c, extra }.Where(x => x != null))
                {
                    if (basicOnly) x.Tag = x.Tag ?? "basic-only";
                    _advancedRows.Add(x);
                }
            }
        }

        private void Note(string text, bool advanced = false)
        {
            var spacer = new Label { AutoSize = true };
            _t.Controls.Add(spacer);
            var l = Theme.Muted(new Label { Text = text, AutoSize = true, MaximumSize = new Size(470, 0), Margin = new Padding(0, 0, 0, 4), UseMnemonic = false });
            _t.Controls.Add(l);
            _t.SetColumnSpan(l, 2);
            if (advanced) { _advancedRows.Add(spacer); _advancedRows.Add(l); }
        }

        private Button Browse(Action pick)
        {
            var b = new Button { Text = "Browse...", Width = 90, Height = 26 };
            b.Click += (s, e) => pick();
            return b;
        }

        private void SetDiscordEnabled()
        {
            foreach (var c in new Control[] { _token, _guild, _chat, _news, _admin }) c.Enabled = _discord.Checked;
        }

        private static readonly string[] EconomyValues = { "Balanced", "Standard", "Localized", "Hardcore" };

        private void Fill()
        {
            if (New)
            {
                // Ports no other server on this computer uses, so a second server starts beside the first.
                var used = ServerRegistry.Detect().Select(ServerInfo.Read).SelectMany(x => new[] { x.GamePort, x.ApiPort }).ToHashSet();
                int g = 25555, a = 5099;
                while (used.Contains(g) || ServerInfo.PortListening(g)) g++;
                while (used.Contains(a) || a == g || ServerInfo.PortListening(a)) a++;
                _gamePort.Value = g;
                _apiPort.Value = a;
                string baseName = "My Colony Nexus Server";
                string name = baseName;
                for (int i = 2; Directory.Exists(Path.Combine(ServerRegistry.DefaultRoot, Shortcuts.SafeName(name))) && i < 100; i++) name = $"{baseName} {i}";
                _name.Text = name;
                _dir.Text = Path.Combine(ServerRegistry.DefaultRoot, Shortcuts.SafeName(name));
                _name.TextChanged += (s, e) => { if (!_dirTouched) _dir.Text = Path.Combine(ServerRegistry.DefaultRoot, Shortcuts.SafeName(_name.Text)); };
                _dir.TextChanged += (s, e) => { if (_dir.Focused) _dirTouched = true; };
                _rimworld.SelectedIndex = 0;
                _economy.SelectedIndex = 0;
                _media.Checked = true;
                UpdatePackageNotes();
            }
            else
            {
                _name.Text = _old.Name;
                _desc.Text = _old.Description;
                _players.Value = Math.Max(1, Math.Min(500, _old.MaxPlayers));
                _owner.Text = _old.Owner;
                _anyMods.Checked = _old.AllowAllMods;
                _gamePort.Value = Math.Max(1024, Math.Min(65535, _old.GamePort));
                _apiPort.Value = Math.Max(1024, Math.Min(65535, _old.ApiPort));
                _localOnly.Checked = _old.LocalOnly;
                _public.Checked = _old.Public;
                _telemetry.Checked = _old.Telemetry;
                _federation.Checked = _old.Federation;
                int e = Array.FindIndex(EconomyValues, v => string.Equals(v, _old.Economy, StringComparison.OrdinalIgnoreCase));
                if (e < 0) { _economy.Items.Insert(0, $"Keep {_old.Economy} (set in Economy.json)"); e = 0; }
                else if (_economy.Items.Count > EconomyValues.Length) e++;
                _economy.SelectedIndex = e;
                _discord.Checked = _old.Discord;
                _guild.Text = _old.DiscordGuild; _chat.Text = _old.DiscordChat; _news.Text = _old.DiscordNews; _admin.Text = _old.DiscordAdmin;
            }
            SetDiscordEnabled();
            UpdatePortsInfo();
        }

        // The RimWorld version follows a chosen RimWorld Together zip; the summary says what will be downloaded.
        private void UpdatePackageNotes()
        {
            if (_pkg == null) return;
            RwtRelease z = _pkg.RwtRelease;
            if (z != null)
            {
                _rimworld.SelectedIndex = z.RimWorld == "1.6" ? 1 : 0;
                _rimworld.Enabled = false;
                _rwNote.Text = $"Set by the RimWorld Together zip below: RimWorld Together {z.Version} for RimWorld {z.RimWorld}.";
            }
            else
            {
                _rimworld.Enabled = true;
                RwtRelease n = RwtCatalog.NewestFor(_rimworld.SelectedIndex == 1 ? "1.6" : "1.7");
                _rwNote.Text = n != null ? $"Installs RimWorld Together {n.Version}, {n.Note}." : "";
            }
            var downloads = new List<string>();
            if (!_pkg.PackageLocal) downloads.Add("the Colony Nexus package");
            if (!_pkg.RwtLocal) downloads.Add("the RimWorld Together server");
            bool offline = downloads.Count == 0;
            if (_media.Checked) downloads.Add("the chat video tools");
            _summary.Text = downloads.Count == 0 ? "Offline install: both packages are on this computer, so setup downloads nothing."
                : offline ? "Both packages are on this computer; setup downloads only the chat video tools you ticked."
                : "Setup downloads " + string.Join(" and ", downloads) + ".";
            _summary.ForeColor = downloads.Count == 0 ? Theme.P.Good : Theme.P.Text;
        }

        public PackageChoice UsePackageFile(string path)
        {
            _pkg.UseFile(path);
            Value.Package = _pkg.Choice();
            return Value.Package;
        }

        private string EconomyChoice()
        {
            string label = (string)_economy.SelectedItem;
            return label.StartsWith("Keep ") ? _old.Economy : label.Split(' ', ':')[0];
        }

        private static bool ChannelOk(string v) => v.Length == 0 || v.Equals("none", StringComparison.OrdinalIgnoreCase) || v.Length >= 15 && v.Length <= 22 && v.All(char.IsDigit);

        private void Accept()
        {
            string problem = Problem();
            _error.Text = problem ?? "";
            if (problem != null) return;
            var r = new Result();
            var a = r.Answers;
            if (New)
            {
                r.Dir = ServerInfo.Normalize(_dir.Text.Trim());
                r.Package = _pkg.Choice();
                r.Shortcuts = new Shortcuts.State { Desktop = _desktop.Checked, Menu = _menu.Checked, Logon = _logon.Checked };
                r.Service = _service.Checked;
                a["resume"] = true;
                a["rimworld"] = _rimworld.SelectedIndex == 1 ? "1.6" : "1.7";
                Operations.Section(a, "update")["confirm"] = true;
            }
            var server = Operations.Section(a, "server");
            var features = Operations.Section(a, "features");
            void Set(Dictionary<string, object> d, string k, object v, object old) { if (New || !Equals(v, old)) d[k] = v; }
            Set(server, "name", _name.Text.Trim(), _old?.Name);
            Set(server, "description", _desc.Text.Trim(), _old?.Description);
            Set(server, "max_players", (int)_players.Value, _old?.MaxPlayers);
            Set(server, "owner", _owner.Text.Trim(), _old?.Owner);
            Set(server, "allow_all_mods", _anyMods.Checked, _old?.AllowAllMods);
            Set(server, "game_port", (int)_gamePort.Value, _old?.GamePort);
            Set(server, "api_port", (int)_apiPort.Value, _old?.ApiPort);
            Set(server, "local_only", _localOnly.Checked, _old?.LocalOnly);
            Set(server, "public", _public.Checked, _old?.Public);
            Set(server, "telemetry", _telemetry.Checked, _old?.Telemetry);
            if (_password.Text.Length > 0) server["password"] = _password.Text;
            Set(features, "global_identity", _federation.Checked, _old?.Federation);
            Set(features, "economy", EconomyChoice(), _old?.Economy);
            Set(features, "discord", _discord.Checked, _old?.Discord);
            if (_discord.Checked)
            {
                if (_token.Text.Length > 0) features["discord_token"] = _token.Text.Trim();
                Set(features, "discord_guild", _guild.Text.Trim(), _old?.DiscordGuild);
                Set(features, "discord_chat_channel", _chat.Text.Trim(), _old?.DiscordChat);
                Set(features, "discord_announcements_channel", _news.Text.Trim(), _old?.DiscordNews);
                Set(features, "discord_admin_channel", _admin.Text.Trim(), _old?.DiscordAdmin);
            }
            Operations.Section(a, "media")["install"] = _media.Checked;
            foreach (string k in new[] { "server", "features" }) if (((Dictionary<string, object>)a[k]).Count == 0) a.Remove(k);
            if (!New && !_media.Checked) a.Remove("media");
            Value = r;
            DialogResult = DialogResult.OK;
        }

        // A problem with a setting that basic mode hides opens the advanced settings, so the field named is on screen.
        private string Problem()
        {
            string p = BasicProblem();
            if (p != null) return p;
            p = AdvancedProblem();
            if (p != null && !_showAdvanced.Checked) { _keepPref = true; _showAdvanced.Checked = true; _keepPref = false; }
            return p;
        }

        private string BasicProblem()
        {
            if (New)
            {
                string folder = Operations.CheckNewFolder(_dir.Text.Trim());
                if (folder != null) return folder;
                if (Directory.Exists(_dir.Text.Trim()) && Operations.HoldsServer(_dir.Text.Trim()))
                    return "That folder already has a server. Pick it in the list and use Update, or choose another folder.";
            }
            if (_name.Text.Trim().Length == 0) return "Give the server a name.";
            if (_name.Text.Trim().Length > 64) return "Keep the server name to 64 characters.";
            if (_desc.Text.Trim().Length > 200) return "Keep the description under 200 characters.";
            if (_owner.Text.Trim().Length > 64) return "Use your RimWorld Together account name only (up to 64 characters).";
            return null;
        }

        private string AdvancedProblem()
        {
            if (New)
            {
                string pkg = _pkg.Problem();
                if (pkg != null) return pkg;
            }
            if (_gamePort.Value == _apiPort.Value) return "The game port and the Colony Nexus port must differ.";
            bool portsChanged = New || _gamePort.Value != _old.GamePort || _apiPort.Value != _old.ApiPort;
            if (portsChanged && New && (ServerInfo.PortListening((int)_gamePort.Value) || ServerInfo.PortListening((int)_apiPort.Value)))
                return "One of those ports is in use on this computer. Pick others.";
            if (_discord.Checked)
            {
                if (_token.Text.Length == 0 && (New || !_old.DiscordTokenSaved) && Environment.GetEnvironmentVariable("KMH_DISCORD_BOT_TOKEN") == null)
                    return "A Discord bot needs its token (or untick Discord).";
                if (_guild.Text.Trim().Length > 0 && !_guild.Text.Trim().All(char.IsDigit)) return "The Discord server id is digits only (right-click the server, Copy Server ID).";
                foreach (var c in new[] { _chat, _news, _admin })
                    if (!ChannelOk(c.Text.Trim())) return "A Discord channel id is 15 to 22 digits (right-click the channel, Copy Channel ID).";
            }
            return null;
        }
    }
}
