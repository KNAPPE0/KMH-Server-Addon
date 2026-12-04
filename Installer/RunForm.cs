using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ColonyNexusSetup
{
    internal enum AfterRun { Close, Retry, Choose, Back }

    internal sealed class RunResult
    {
        public int Code = 1;
        public PackageProblem Problem;
        public AfterRun Next = AfterRun.Close;
    }

    // Runs one action off the window's thread and shows the wizard's own output as it happens.
    internal sealed class RunForm : Form
    {
        private const int PbmSetState = 0x410, PbstNormal = 1, PbstError = 2, PbstPaused = 3;
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        // How far an install or update is when the wizard prints these headings; longer prefixes first.
        private static readonly (string Prefix, int Pct)[] Milestones =
        {
            ("Colony Nexus package:", 3), ("[ok] package verified", 45), ("Checking the package", 47), ("Unpacking Colony Nexus", 49),
            ("Step 1 ", 52), ("Step 2 ", 56), ("Step 3 ", 60), ("Step 4 ", 64), ("Step 5 ", 70), ("Step 6 ", 88), ("Step 7 ", 96),
            ("Update - checking the package", 55), ("Update - backing up", 62), ("Update - installing", 75), ("Update - checking", 90),
        };

        private readonly TextBox _log = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, Font = Ui.Mono, WordWrap = true };
        private readonly ProgressBar _bar = new ProgressBar { Dock = DockStyle.Top, Height = 16, Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 30 };
        private readonly Label _state = new Label { Dock = DockStyle.Top, AutoSize = false, Height = 28, Font = Ui.Sized(10f, FontStyle.Bold), Padding = new Padding(0, 6, 0, 0) };
        private readonly Label _package = new Label { Dock = DockStyle.Top, AutoSize = false, Height = 0, Padding = new Padding(0, 4, 0, 0), AutoEllipsis = true };
        private readonly Label _rwt = new Label { Dock = DockStyle.Top, AutoSize = false, Height = 0, AutoEllipsis = true };
        private string _source;
        private bool _rwtDownload;
        private readonly Button _close = new Button { Text = "Close", Width = 100, Height = 30, Enabled = false };
        private readonly Button _retry = new Button { Text = "Try again", Width = 110, Height = 30, Visible = false };
        private readonly Button _choose = new Button { Text = "Choose package file...", Width = 170, Height = 30, Visible = false };
        private readonly Button _back = new Button { Text = "Back to settings", Width = 140, Height = 30, Visible = false };
        private readonly Func<Action<string>, int> _work;
        private readonly bool _packageActions, _offerBack;
        private bool _running = true;
        private int _pct;
        private PackageProblem _problem;
        public RunResult Result { get; } = new RunResult();
        public bool Running => _running;

        [ThreadStatic] private static RunForm _current;
        public static CancellationToken Token => CancellationToken.None;
        public static void Progress(long got, long total) => _current?.ShowProgress(got, total);

        public static int Run(IWin32Window owner, string title, Func<Action<string>, int> work) => Show(owner, title, work, false, false).Code;

        // An install or update: a package that could not be had offers another try, another file, or the settings again.
        public static RunResult RunInstall(IWin32Window owner, string title, Func<Action<string>, int> work, bool offerBack) => Show(owner, title, work, true, offerBack);

        private static RunResult Show(IWin32Window owner, string title, Func<Action<string>, int> work, bool packageActions, bool offerBack)
        {
            using (var f = new RunForm(title, work, packageActions, offerBack)) { f.ShowDialog(owner); return f.Result; }
        }

        internal RunForm(string title, Func<Action<string>, int> work, bool packageActions, bool offerBack)
        {
            _work = work;
            _packageActions = packageActions;
            _offerBack = offerBack;
            Text = title;
            Ui.Begin(this);
            ClientSize = new Size(780, 480);
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false;
            ShowInTaskbar = false;
            _state.Text = title + " - working...";
            var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(8) };
            bottom.Controls.AddRange(new Control[] { _close, _back, _choose, _retry });
            var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 8, 12, 0) };
            body.Controls.Add(_log);
            body.Controls.Add(_rwt);
            body.Controls.Add(_package);
            body.Controls.Add(_bar);
            body.Controls.Add(_state);
            Controls.Add(body);
            Controls.Add(bottom);
            AcceptButton = _close;
            _close.Click += (s, e) => Finish(AfterRun.Close);
            _retry.Click += (s, e) => Finish(AfterRun.Retry);
            _choose.Click += (s, e) => Finish(AfterRun.Choose);
            _back.Click += (s, e) => Finish(AfterRun.Back);
            FormClosing += (s, e) =>
            {
                if (!_running) return;
                e.Cancel = true;
                MessageBox.Show(this, "Setup is still working. Closing now could leave the server half-changed; wait until it says it is done.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            };
            Shown += (s, e) => Task.Run(() =>
            {
                _current = this;
                int code;
                try { code = _work(Append); }
                catch (PackageProblem ex) { _problem = ex; Append($"[fail] {ex.Headline} {ex.Message}"); code = 1; }
                catch (SetupFailed ex) { Append("[fail] " + ex.Message); code = 1; }
                catch (Exception ex) { Append($"[fail] {ex.GetType().Name}: {ex.Message}"); code = 1; }
                BeginInvoke((Action)(() => Done(code)));
            });
            Ui.End(this);
        }

        private void Finish(AfterRun next)
        {
            Result.Next = next;
            DialogResult = DialogResult.OK;
        }

        private void Append(string line)
        {
            if (IsDisposed) return;
            BeginInvoke((Action)(() =>
            {
                _log.AppendText(line + Environment.NewLine);
                string t = line.Trim();
                if (t.StartsWith("Step ") || t.StartsWith("Update -") || t.StartsWith("Checking") || t.StartsWith("Unpacking")) _state.Text = t;
                foreach (var (prefix, pct) in Milestones)
                    if (t.StartsWith(prefix, StringComparison.Ordinal)) { if (pct > _pct) SetBar(pct); break; }
                if (t.StartsWith("Colony Nexus package: ", StringComparison.Ordinal)) { _source = Source(t.Substring(22)); ShowLine(_package, "Package: " + _source, Theme.P.Text); }
                else if (t.StartsWith("[ok] package verified", StringComparison.Ordinal)) ShowLine(_package, "Package checksum verified: " + _source, Theme.P.Good);
                else if (t.StartsWith("RimWorld Together server: ", StringComparison.Ordinal)) ShowLine(_rwt, t, Theme.P.Text);
                else if (t.StartsWith("[ok]", StringComparison.Ordinal) && t.Contains(" is RimWorld Together ") && t.EndsWith("(checksum verified)", StringComparison.Ordinal))
                    ShowLine(_rwt, "RimWorld Together server checksum verified: " + t.Substring(4).Trim().Replace(" (checksum verified)", ""), Theme.P.Good);
                else if (t.StartsWith("Downloading Server-", StringComparison.Ordinal)) { _rwtDownload = true; ShowLine(_rwt, "RimWorld Together server: " + t.Substring(12), Theme.P.Text); }
                else if (_rwtDownload && t.StartsWith("[ok]", StringComparison.Ordinal) && t.Contains("checksum verified")) { _rwtDownload = false; ShowLine(_rwt, "RimWorld Together server checksum verified: " + _rwt.Text.Substring(26), Theme.P.Good); }
            }));
        }

        // "downloading <name> from <url>" or a file path, as one short line.
        private static string Source(string s)
        {
            const string dl = "downloading ";
            if (!s.StartsWith(dl, StringComparison.Ordinal)) return s;
            int from = s.IndexOf(" from ", StringComparison.Ordinal);
            if (from < 0) return s;
            string url = s.Substring(from + 6);
            return s.Substring(dl.Length, from - dl.Length) + " from " + (Uri.TryCreate(url, UriKind.Absolute, out Uri u) ? u.Host : url);
        }

        private static void ShowLine(Label l, string text, Color color)
        {
            l.Text = text;
            l.ForeColor = color;
            l.Height = Ui.Px(22);
        }

        private void ShowProgress(long got, long total)
        {
            if (IsDisposed || total <= 0) return;
            BeginInvoke((Action)(() =>
            {
                SetBar((int)Math.Max(_pct, 3 + got * 40 / total));
                _state.Text = $"Downloading... {got / (1024 * 1024)} of {total / (1024 * 1024)} MB";
            }));
        }

        // Set without the bar's fill animation, which otherwise lags behind and stops short when the state turns red.
        private void SetBar(int v)
        {
            v = Math.Max(0, Math.Min(100, v));
            _pct = v;
            _bar.Style = ProgressBarStyle.Continuous;
            if (v < 100) { _bar.Value = v + 1; _bar.Value = v; }
            else { _bar.Value = 100; _bar.Value = 99; _bar.Value = 100; }
        }

        private void SetBarState(int state)
        {
            if (_bar.IsHandleCreated) SendMessage(_bar.Handle, PbmSetState, (IntPtr)state, IntPtr.Zero);
        }

        private void Done(int code)
        {
            Result.Code = code;
            Result.Problem = _problem;
            _running = false;
            bool ok = Operations.Ok(code);
            if (ok)
            {
                SetBar(100);
                SetBarState(code == 0 ? PbstNormal : PbstPaused);
                _state.Text = code == 0 ? "Done." : "Done - read the points marked [warn] above.";
                _state.ForeColor = code == 0 ? Theme.P.Good : Theme.P.Warn;
            }
            else
            {
                // A failure stays where it stopped and turns red; a full green bar would read as success.
                SetBar(Math.Max(_pct, 2));
                SetBarState(PbstError);
                _state.ForeColor = Theme.P.Bad;
                _state.Text = _problem != null ? "Stopped: " + _problem.Headline + " Nothing was changed." : "Stopped - see the reason above. Your server's data was not deleted.";
                if (_problem?.Kind == PackageProblemKind.Checksum) ShowLine(_package, "Package FAILED its checksum, not used: " + _source, Theme.P.Bad);
            }
            if (!ok && _problem != null && _packageActions)
            {
                _retry.Visible = _problem.CanRetry;
                _choose.Visible = true;
                _back.Visible = _offerBack;
            }
            _close.Enabled = true;
            (_retry.Visible ? _retry : _close).Focus();
        }
    }
}
