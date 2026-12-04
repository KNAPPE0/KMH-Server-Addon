using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace ColonyNexusSetup
{
    // Where the Colony Nexus package (and for a new server the RimWorld Together server) comes from, each checked as it is chosen.
    internal sealed class PackagePanel : FlowLayoutPanel
    {
        private static Color Good => Theme.P.Good;
        private static Color Bad => Theme.P.Bad;
        private readonly RadioButton _nearby = new RadioButton { AutoSize = true };
        private readonly RadioButton _download = new RadioButton { Text = $"Download Colony Nexus {Release.Version} from GitHub (about 45 MB)", AutoSize = true };
        private readonly RadioButton _file = new RadioButton { Text = "Use a package file I choose:", AutoSize = true };
        private readonly TextBox _filePath = new TextBox { Width = 470, AccessibleName = "Package file" };
        private readonly Label _nearbyInfo = Info(), _fileInfo = Info(), _otherInfo = Info();
        private readonly CheckBox _rwt = new CheckBox { Text = "Use this RimWorld Together server zip (no download):", AutoSize = true };
        private readonly TextBox _rwtPath = new TextBox { Width = 470, AccessibleName = "RimWorld Together server zip" };
        private readonly Label _rwtInfo = Info();
        private readonly bool _withRwt;
        private FoundPackage _near, _chosen;
        private RwtCheck _rwtCheck;

        public event Action Changed;

        public PackagePanel(bool withRwt)
        {
            _withRwt = withRwt;
            FlowDirection = FlowDirection.TopDown;
            WrapContents = false;
            AutoSize = true;
            Margin = new Padding(0);

            var found = PackageLocator.Nearby();
            _near = found.FirstOrDefault(f => f.Verified);
            var others = found.Where(f => !f.Verified).ToList();
            _nearby.Text = "Use the package next to this setup";
            if (_near != null) Say(_nearbyInfo, $"{_near.Describe()} (in {PackageLocator.SetupDir.TrimEnd('\\')})", Good);
            else
            {
                _nearby.Enabled = false;
                Say(_nearbyInfo, $"None here. To install without downloading, put {Release.PackageName} in {PackageLocator.SetupDir.TrimEnd('\\')} and open setup again.", Theme.P.Muted);
            }
            if (others.Count > 0) Say(_otherInfo, "Next to this setup but not usable: " + string.Join("; ", others.Select(o => o.Describe())), Bad);
            else _otherInfo.Visible = false;
            _download.Enabled = Release.Pinned && !string.IsNullOrEmpty(Release.PackageUrl);
            (_near != null ? _nearby : _download.Enabled ? _download : _file).Checked = true;
            _fileInfo.Visible = false;

            Controls.Add(_nearby);
            Controls.Add(Indent(_nearbyInfo));
            Controls.Add(_download);
            Controls.Add(Line(_file, Browse(PickPackage)));
            Controls.Add(Indent(_filePath));
            Controls.Add(Indent(_fileInfo));
            Controls.Add(_otherInfo);
            _filePath.Leave += (s, e) => CheckFile();
            foreach (var r in new[] { _nearby, _download, _file }) r.CheckedChanged += (s, e) => Changed?.Invoke();

            if (withRwt)
            {
                Controls.Add(Line(_rwt, Browse(PickRwt), 14));
                Controls.Add(Indent(_rwtPath));
                Controls.Add(Indent(_rwtInfo));
                string near = PackageLocator.NearbyRwt();
                if (near != null)
                {
                    _rwtPath.Text = near;
                    CheckRwt();
                    _rwt.Checked = _rwtCheck.Known && _rwtCheck.Release.Newest;
                    if (_rwtCheck.Known && !_rwtCheck.Release.Newest) Say(_rwtInfo, _rwtCheck.Describe() + $" ({_rwtCheck.Release.Note}; players on the Workshop have the newest). Tick to use it anyway.", Theme.P.Muted);
                }
                else Say(_rwtInfo, "Not ticked: setup downloads the RimWorld Together server from RimWorld Together's own GitHub release and checks its checksum.", Theme.P.Muted);
                _rwtPath.Leave += (s, e) => { CheckRwt(); Changed?.Invoke(); };
                _rwt.CheckedChanged += (s, e) => Changed?.Invoke();
            }
        }

        private static Label Info() => new Label { AutoSize = true, MaximumSize = new Size(560, 0), Margin = new Padding(20, 0, 0, 4) };
        private static Control Indent(Control c) { c.Margin = new Padding(20, 0, 0, 4); return c; }

        private static Control Line(Control a, Control b, int top = 0)
        {
            var p = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, top, 0, 0), WrapContents = false };
            a.Margin = new Padding(0, 4, 8, 0);
            p.Controls.AddRange(new[] { a, b });
            return p;
        }

        private static Button Browse(Action pick)
        {
            var b = new Button { Text = "Browse...", Width = 90, Height = 26 };
            b.Click += (s, e) => pick();
            return b;
        }

        private static void Say(Label l, string text, Color color)
        {
            l.Text = text;
            l.ForeColor = color;
            l.Visible = true;
        }

        private void PickPackage()
        {
            string f = PackagePicker.Browse(FindForm(), false);
            if (f == null) return;
            _filePath.Text = f;
            _file.Checked = true;
            CheckFile();
        }

        private void PickRwt()
        {
            using (var d = new OpenFileDialog { Title = "Choose the RimWorld Together server zip", Filter = "RimWorld Together server|Server-win-x64*.zip|Zip files|*.zip", InitialDirectory = PackageLocator.SetupDir })
            {
                if (d.ShowDialog(FindForm()) != DialogResult.OK) return;
                _rwtPath.Text = d.FileName;
                CheckRwt();
                _rwt.Checked = _rwtCheck.Known;
                Changed?.Invoke();
            }
        }

        private void CheckFile()
        {
            string path = _filePath.Text.Trim();
            if (path.Length == 0) { _chosen = null; _fileInfo.Visible = false; return; }
            if (_chosen != null && string.Equals(_chosen.Path, path, StringComparison.OrdinalIgnoreCase)) return;
            if (!File.Exists(path)) { _chosen = null; Say(_fileInfo, "No file there.", Bad); return; }
            _chosen = PackageLocator.Check(path);
            Say(_fileInfo, _chosen.Describe(), _chosen.Verified ? Good : Bad);
            Changed?.Invoke();
        }

        private void CheckRwt()
        {
            string path = _rwtPath.Text.Trim();
            if (path.Length == 0 || !File.Exists(path)) { _rwtCheck = null; Say(_rwtInfo, path.Length == 0 ? "" : "No file there.", Bad); return; }
            if (_rwtCheck != null && string.Equals(_rwtCheck.Path, path, StringComparison.OrdinalIgnoreCase)) return;
            _rwtCheck = RwtCatalog.Check(path);
            Say(_rwtInfo, _rwtCheck.Describe(), _rwtCheck.Known ? Good : Bad);
        }

        public void UseFile(string path)
        {
            _filePath.Text = path;
            _file.Checked = true;
            _chosen = null;
            CheckFile();
        }

        // The RimWorld Together release the zip will install, when one is ticked and known.
        public RwtRelease RwtRelease => _withRwt && _rwt.Checked && _rwtCheck != null && _rwtCheck.Known ? _rwtCheck.Release : null;
        public bool RwtLocal => _withRwt && _rwt.Checked;
        public bool PackageLocal => !_download.Checked;

        public string Problem()
        {
            if (_file.Checked)
            {
                CheckFile();
                if (_filePath.Text.Trim().Length == 0) return "Choose the Colony Nexus package file, or pick another option.";
                if (_chosen == null) return "There is no package file at that path.";
                if (!_chosen.Verified) return _chosen.Describe() + $". Choose the {Release.PackageName} published with this setup.";
            }
            if (_withRwt && _rwt.Checked)
            {
                CheckRwt();
                if (_rwtCheck == null) return "Choose the RimWorld Together server zip, or untick that option.";
                if (!_rwtCheck.Known && RwtCatalog.All.Count > 0) return _rwtCheck.Describe() + ". Use the Server-win-x64.zip of a release this setup knows, or untick that option.";
            }
            return null;
        }

        public PackageChoice Choice() => new PackageChoice
        {
            LocalZip = _nearby.Checked ? _near?.Path : _file.Checked ? _filePath.Text.Trim() : null,
            Download = _download.Checked,
            RwtZip = RwtLocal ? _rwtPath.Text.Trim() : null,
            RwtAuto = false,
        };
    }

    // The update's package: the one next to this setup, a download, or a file.
    internal sealed class PackageForm : Form
    {
        private readonly PackagePanel _panel = new PackagePanel(false);
        private readonly Label _error = new Label { ForeColor = Theme.P.Bad, AutoSize = true, MaximumSize = new Size(560, 0) };
        public PackageChoice Choice { get; private set; }

        public PackageForm(string server)
        {
            Text = $"Update {server} to Colony Nexus {Release.Version}";
            Ui.Begin(this);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = MaximizeBox = false;
            ShowInTaskbar = false;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            var p = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Padding = new Padding(14), WrapContents = false };
            p.Controls.Add(new Label { Text = "Whichever you choose, the package is checked against the checksum built into this setup before anything changes.", AutoSize = true, MaximumSize = new Size(560, 0), Margin = new Padding(0, 0, 0, 8) });
            p.Controls.Add(_panel);
            p.Controls.Add(_error);
            var ok = new Button { Text = "Update", Width = 100, Height = 30 };
            var cancel = new Button { Text = "Cancel", Width = 90, Height = 30, DialogResult = DialogResult.Cancel };
            ok.Click += (s, e) =>
            {
                string problem = _panel.Problem();
                _error.Text = problem ?? "";
                if (problem != null) return;
                Choice = _panel.Choice();
                DialogResult = DialogResult.OK;
            };
            var b = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 10, 0, 0) };
            b.Controls.AddRange(new Control[] { ok, cancel });
            p.Controls.Add(b);
            Controls.Add(p);
            AcceptButton = ok;
            CancelButton = cancel;
            Ui.End(this);
        }
    }

    internal static class PackagePicker
    {
        // A package file, checked at once; one that fails its checksum is named and another can be chosen.
        public static string Browse(IWin32Window owner, bool mustVerify = true)
        {
            string stem = Path.GetFileNameWithoutExtension(Release.PackageName);
            while (true)
            {
                using (var d = new OpenFileDialog { Title = "Choose the Colony Nexus server package", Filter = $"Colony Nexus {Release.Version} server package|{stem}*.zip|Zip files|*.zip", InitialDirectory = PackageLocator.SetupDir })
                {
                    if (d.ShowDialog(owner) != DialogResult.OK) return null;
                    if (!mustVerify) return d.FileName;
                    FoundPackage f = PackageLocator.Check(d.FileName);
                    if (f.Verified) return d.FileName;
                    if (MessageBox.Show(owner, $"{f.Describe()}.\n\nIt was not used. Choose another file?", "Colony Nexus package", MessageBoxButtons.RetryCancel, MessageBoxIcon.Warning) != DialogResult.Retry) return null;
                }
            }
        }
    }
}
