using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Interop;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace AgentTray
{
    internal sealed class TrayApp
    {
        private const string ShowEventName = "AgentTray.ShowFlyout";
        private readonly UserState _state = UserState.Load();
        private System.Windows.Application _app;
        private Forms.NotifyIcon _icon;
        private FlyoutWindow _flyout;
        private HwndSource _hotkeyWindow;
        private DispatcherTimer _animTimer;
        private int _animFrame;
        private List<Session> _sessions = new();
        private HashSet<string> _prevNeeds;
        private string _balloonKey;       // the session the balloon on screen is about
        private string _pendingBalloon;   // the latest one a balloon is being prepared for; an older one still in the works gives way
        private int _collecting;
        private readonly string _snapDir = Environment.GetEnvironmentVariable("AGENTTRAY_SNAP");
        private readonly Usage.UsageService _usageService = new();
        private List<Usage.ProviderUsage> _usage = new();
        private int _usageRefreshing;

        public UserState State => _state;
        public IReadOnlyList<Session> Sessions => _sessions;
        /// <summary>Plan usage of the signed-in AI tools, worst first.</summary>
        public IReadOnlyList<Usage.ProviderUsage> UsageList => _usage;

        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int pid);

        public static void SignalExisting()
        {
            // we were launched by the user, so we hold foreground rights — hand them to the running instance
            AllowSetForegroundWindow(-1);
            try { using var ev = EventWaitHandle.OpenExisting(ShowEventName); ev.Set(); } catch { }
        }

        public void Run()
        {
            _app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
            _app.DispatcherUnhandledException += (s, e) => { Program.LogCrash(e.Exception); e.Handled = true; };
            _flyout = new FlyoutWindow(this);
            _animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _animTimer.Tick += (s, e) => { _animFrame = (_animFrame + 1) % 8; RenderIcon(); };

            _icon = new Forms.NotifyIcon { Visible = true, Text = "Agents" };
            _icon.MouseClick += (s, e) => { if (e.Button == Forms.MouseButtons.Left) ToggleFlyout(null); };
            _icon.MouseDoubleClick += (s, e) => { if (e.Button == Forms.MouseButtons.Left) JumpNextNeeds(); };
            _icon.BalloonTipClicked += (s, e) => { var t = _sessions.FirstOrDefault(x => x.Key == _balloonKey); if (t != null) DoJump(t); };
            _icon.ContextMenuStrip = BuildMenu();
            RenderIcon();

            SetupHotkeys();
            var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            new Thread(() => { while (showEvent.WaitOne()) _app.Dispatcher.BeginInvoke(() => ShowFlyout("expanded")); }) { IsBackground = true }.Start();

            StartUsage();
            var poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            poll.Tick += (s, e) => Poll();
            poll.Start();
            Poll();
            _app.Run();
        }

        // ---------- plan usage ----------
        private void StartUsage()
        {
            if (Demo.Enabled) { _usage = Usage.UsageService.DemoData(); return; }
            if (!_state.ShowUsage) return;
            if (_snapDir != null)
            {
                // the self-test snapshot is taken on the first poll: have the numbers ready by then
                try { _usageService.RefreshAsync(true).Wait(TimeSpan.FromSeconds(40)); } catch { }
                _usage = _usageService.Current;
                return;
            }
            StartUsageTimer();
        }

        private DispatcherTimer _usageTimer;

        private void StartUsageTimer()
        {
            if (_usageTimer != null) return;
            // each provider keeps its own interval (2-10 min); this tick only checks who is due
            var timer = _usageTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            timer.Tick += (s, e) => RefreshUsage(false);
            timer.Start();
            RefreshUsage(true);
        }

        public void RefreshUsage(bool force)
        {
            if (Demo.Enabled || !_state.ShowUsage || Interlocked.Exchange(ref _usageRefreshing, 1) == 1) return;
            Task.Run(async () =>
            {
                try
                {
                    await _usageService.RefreshAsync(force);
                    var list = _usageService.Current;
                    _ = _app.Dispatcher.BeginInvoke(() => { if (!_state.ShowUsage) return; _usage = list; RenderIcon(); _flyout.Refresh(); });
                }
                catch (Exception ex) { Program.LogCrash(ex); }
                finally { Interlocked.Exchange(ref _usageRefreshing, 0); }
            });
        }

        /// <summary>"Claude 26% · Codex 100% · DeepSeek ¥40.98" for the tray tooltip.</summary>
        private string UsageTip() => string.Join(" · ", _usage.Where(p => p.HasData).Select(p =>
            p.Name + " " + (p.HeadlinePercent >= 0 ? $"{Math.Round(p.HeadlinePercent)}%" : p.BalanceText)));

        // ---------- polling ----------
        private void Poll()
        {
            if (Interlocked.Exchange(ref _collecting, 1) == 1) return;
            Task.Run(() =>
            {
                try
                {
                    var list = Program.CollectAll();
                    string fgTab = Jumper.ForegroundTabName();
                    string fgProc = Native.ForegroundProcessName();
                    _app.Dispatcher.BeginInvoke(() => Apply(list, fgTab, fgProc));
                }
                catch { }
                finally { Interlocked.Exchange(ref _collecting, 0); }
            });
        }

        private void Apply(List<Session> list, string fgTab, string fgProc)
        {
            foreach (var s in list)
            {
                if (s.DemoLines != null) continue; // demo sessions are fixed pictures: no seen/snooze state, nothing written to state.json
                s.Pinned = _state.Pinned.Contains(s.Key);
                // "完成未看" = it went quiet while you were looking elsewhere. A terminal counts as looked-at while its tab is in
                // front; Antigravity and Cursor keep no read receipt, so theirs count while the app's window is in front.
                // Gemini is left out: nothing tells us when its reply finished, so it never asks for attention.
                bool appLike = s.Jump == JumpKind.AppWindow && s.Source != Source.Gemini;
                bool tracksUnseen = s.Jump == JumpKind.Terminal || appLike;
                if (fgTab != null && s.ConsoleTitle == fgTab && list.Count(x => x.ConsoleTitle == fgTab) == 1) _state.MarkSeen(s);
                if (appLike && fgProc != null && string.Equals(fgProc, s.App, StringComparison.OrdinalIgnoreCase)) _state.MarkSeen(s);
                if (tracksUnseen && s.Status == Status.Idle && _state.IsUnseen(s)) { s.Status = Status.Needs; s.Badge = "完成未看"; }
                if (!tracksUnseen) _state.IsUnseen(s); // keep a baseline for every key
                if (s.Status == Status.Needs && _state.IsSnoozed(s.Key)) { s.Status = Status.Idle; s.Badge = null; s.Sub = "稍后提醒中 · " + s.Sub; }
            }
            _sessions = list;
            Notify();
            RenderIcon();
            _flyout.Refresh();
            _state.Save();
            if (_snapDir != null)
            {
                try { _flyout.DebugSnap(_snapDir); } catch (Exception ex) { Program.LogCrash(ex); }
                _icon.Visible = false;
                _app.Shutdown();
            }
        }

        private void Notify()
        {
            var needs = new HashSet<string>(_sessions.Where(s => s.Status == Status.Needs && s.Recent).Select(s => s.Key));
            if (_prevNeeds != null && _state.MuteUntil < UserState.NowMs)
            {
                var fresh = _sessions.Where(s => needs.Contains(s.Key) && !_prevNeeds.Contains(s.Key)).OrderByDescending(s => s.LastActivityUtc).FirstOrDefault();
                if (fresh != null && !(_flyout.IsVisible && _flyout.IsActive))
                {
                    _pendingBalloon = fresh.Key;
                    string who = Sources.App(fresh.Source), badge = fresh.Badge;
                    string head = $"{fresh.Title} · {who} · {badge}";
                    if (head.Length > 60) head = head.Substring(0, 59) + "…";
                    // body = the agent's latest reply; reading the transcript tail can take a moment, so do it off the UI thread
                    Task.Run(() =>
                    {
                        // Nothing to tell about a session that is on screen in front of the user. The poll already marks a
                        // terminal as seen while its tab is in front, but it goes by tab names, which can miss; this asks
                        // again, exactly. A desktop app only tells that its window is in front, not which conversation it
                        // shows, so there a request for approval still gets through.
                        bool inFront = Jumper.InFront(fresh, out bool exact);
                        bool quiet = inFront && (exact || badge != "等待确认");
                        LogNotice(fresh.Key, badge, quiet ? (exact ? "quiet: its tab is in front" : "quiet: its app window is in front") : "shown");
                        string body = quiet ? null : LastReply(fresh);
                        _app.Dispatcher.BeginInvoke(() =>
                        {
                            if (quiet)
                            {
                                // looked at: also off the icon and the list, on whichever copy of the session is current
                                var now = _sessions.FirstOrDefault(x => x.Key == fresh.Key) ?? fresh;
                                if (now.Badge == "完成未看") MarkSeen(now);
                            }
                            else if (_pendingBalloon == fresh.Key)
                            {
                                _balloonKey = fresh.Key;   // what a click on the balloon jumps to
                                _icon.ShowBalloonTip(8000, head, body, Forms.ToolTipIcon.None);
                            }
                        });
                    });
                }
            }
            _prevNeeds = needs;
        }

        private static readonly string NoticeLog = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AgentTray", "notify.log");

        /// <summary>One line per notification decided on, so a wrong one can be explained afterwards. No titles or message text.</summary>
        private static void LogNotice(string key, string badge, string outcome)
        {
            try
            {
                var f = new System.IO.FileInfo(NoticeLog);
                if (f.Exists && f.Length > 256 * 1024) f.Delete();
                System.IO.File.AppendAllText(NoticeLog, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {key} {badge} | foreground: {Native.ForegroundProcessName()} | {outcome}\n");
            }
            catch { }
        }

        /// <summary>Latest non-user, non-tool message of the session, flattened and clipped for a toast.</summary>
        internal static string LastReply(Session s)
        {
            string text = null;
            try
            {
                var lines = Preview.Load(s, 8);
                for (int i = lines.Count - 1; i >= 0 && text == null; i--)
                    if (!lines[i].IsUser && !lines[i].IsTool) text = lines[i].Text;
                if (text == null && s.Badge == "等待确认")
                    text = lines.LastOrDefault(l => l.IsTool)?.Text is string t ? "等待确认：" + t : null;
            }
            catch { }
            text ??= s.PreviewFallback ?? s.Sub ?? "";
            text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
            text = System.Text.RegularExpressions.Regex.Replace(text, @"\[([^\]]+)\]\([^)]+\)", "$1");   // [text](url) -> text
            text = System.Text.RegularExpressions.Regex.Replace(text, @"(^|\s)#{1,6}\s", "$1");            // headings
            text = text.Replace("**", "").Replace("`", "").Replace("|---|", "");
            return text.Length > 200 ? text.Substring(0, 199) + "…" : (text.Length == 0 ? " " : text);
        }

        // ---------- actions ----------
        public void DoJump(Session s)
        {
            _state.MarkSeen(s);
            _state.SnoozeUntil.Remove(s.Key);
            _state.Save();
            _flyout.Hide();
            var err = Jumper.Jump(s, late => _app.Dispatcher.BeginInvoke(() => _icon.ShowBalloonTip(4000, "没能打开对话", late, Forms.ToolTipIcon.Warning)));
            if (err != null) _icon.ShowBalloonTip(4000, "跳转失败", err, Forms.ToolTipIcon.Warning);
        }

        public void JumpNextNeeds()
        {
            var next = _sessions.Where(s => s.Status == Status.Needs && s.Recent).OrderBy(s => s.LastActivityUtc).FirstOrDefault();
            if (next != null) DoJump(next);
            else ShowFlyout(null);
        }

        public void Snooze(Session s, int minutes = 10)
        {
            _state.SnoozeUntil[s.Key] = UserState.NowMs + minutes * 60_000L;
            _state.Save();
            s.Status = Status.Idle; s.Badge = null;
            RenderIcon(); _flyout.Refresh();
        }

        public void MarkSeen(Session s)
        {
            _state.MarkSeen(s); _state.Save();
            if (s.Badge == "完成未看") { s.Status = Status.Idle; s.Badge = null; }
            RenderIcon(); _flyout.Refresh();
        }

        public void MarkAllSeen()
        {
            foreach (var s in _sessions.Where(x => x.Badge == "完成未看").ToList()) { _state.MarkSeen(s); s.Status = Status.Idle; s.Badge = null; }
            _state.Save(); RenderIcon(); _flyout.Refresh();
        }

        public void TogglePin(Session s)
        {
            if (!_state.Pinned.Remove(s.Key)) _state.Pinned.Add(s.Key);
            s.Pinned = _state.Pinned.Contains(s.Key);
            _state.Save(); _flyout.Refresh();
        }

        public void ToggleFlyout(string mode)
        {
            if (_flyout.IsVisible) _flyout.Hide();
            else ShowFlyout(mode);
        }

        public void ShowFlyout(string mode)
        {
            _flyout.ShowAt(mode ?? _state.Mode);
        }

        // ---------- tray icon ----------
        private void RenderIcon()
        {
            int needs = _sessions.Count(s => s.Status == Status.Needs && s.Recent);
            int working = _sessions.Count(s => s.Status == Status.Working);
            int idle = _sessions.Count(s => s.Status == Status.Idle && s.Recent);
            bool animate = needs == 0 && working > 0;
            if (animate && !_animTimer.IsEnabled) _animTimer.Start();
            if (!animate && _animTimer.IsEnabled) _animTimer.Stop();

            using var bmp = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                if (needs > 0)
                {
                    using var b = new SolidBrush(Color.FromArgb(0xFF, 0xB4, 0x5C));
                    g.FillEllipse(b, 1, 1, 30, 30);
                    string t = needs > 9 ? "9+" : needs.ToString();
                    using var f = new Font("Segoe UI", needs > 9 ? 13 : 17, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
                    using var tb = new SolidBrush(Color.FromArgb(0x1A, 0x12, 0x06));
                    var sz = g.MeasureString(t, f);
                    g.DrawString(t, f, tb, (32 - sz.Width) / 2 + 0.5f, (32 - sz.Height) / 2 + 0.5f);
                }
                else if (working > 0)
                {
                    using var track = new Pen(Color.FromArgb(0x3A, 0x4C, 0x57), 4);
                    using var arc = new Pen(Color.FromArgb(0x6C, 0xCB, 0xFF), 4) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                    g.DrawEllipse(track, 5, 5, 22, 22);
                    g.DrawArc(arc, 5, 5, 22, 22, -90 + _animFrame * 45, 110);
                }
                else
                {
                    using var p = new Pen(Color.FromArgb(0xB0, 0xB0, 0xB0), 4);
                    g.DrawEllipse(p, 5, 5, 22, 22);
                }
            }
            IntPtr h = bmp.GetHicon();
            var old = _icon.Icon;
            _icon.Icon = Icon.FromHandle(h);
            if (old != null) { Native.DestroyIcon(old.Handle); old.Dispose(); }
            string tip = $"需要你 {needs} · 工作中 {working} · 空闲 {idle}";
            if (_state.MuteUntil > UserState.NowMs) tip += "\n通知已暂停";
            string usage = UsageTip();
            if (usage.Length > 0) tip += "\n" + usage;
            _icon.Text = tip.Length > 127 ? tip.Substring(0, 127) : tip;
        }

        private Forms.ContextMenuStrip BuildMenu()
        {
            var m = new Forms.ContextMenuStrip();
            m.Items.Add("打开面板\tCtrl+Alt+A", null, (s, e) => ShowFlyout("expanded"));
            m.Items.Add("接管下一个\tCtrl+Alt+J", null, (s, e) => JumpNextNeeds());
            m.Items.Add(new Forms.ToolStripSeparator());
            m.Items.Add("暂停通知 1 小时", null, (s, e) => { _state.MuteUntil = UserState.NowMs + 3600_000; _state.Save(); RenderIcon(); });
            m.Items.Add("暂停通知到明早 9 点", null, (s, e) =>
            {
                var t = DateTime.Today.AddDays(DateTime.Now.Hour < 9 ? 0 : 1).AddHours(9);
                _state.MuteUntil = new DateTimeOffset(t).ToUnixTimeMilliseconds(); _state.Save(); RenderIcon();
            });
            var resume = new Forms.ToolStripMenuItem("恢复通知", null, (s, e) => { _state.MuteUntil = 0; _state.Save(); RenderIcon(); });
            m.Items.Add(resume);
            m.Items.Add(new Forms.ToolStripSeparator());
            var usage = new Forms.ToolStripMenuItem("显示额度") { Checked = _state.ShowUsage, ToolTipText = "读取本机 Claude / Codex / Cursor / Antigravity / DeepSeek 的登录信息，查询各家的套餐用量" };
            usage.Click += (s, e) =>
            {
                _state.ShowUsage = !_state.ShowUsage; _state.Save(); usage.Checked = _state.ShowUsage;
                if (_state.ShowUsage) StartUsage();
                else { _usageTimer?.Stop(); _usageTimer = null; _usage = new(); RenderIcon(); _flyout.Refresh(); }
            };
            m.Items.Add(usage);
            var startup = new Forms.ToolStripMenuItem("开机启动") { Checked = Startup.IsEnabled() };
            startup.Click += (s, e) => { Startup.Set(!startup.Checked); startup.Checked = Startup.IsEnabled(); };
            m.Items.Add(startup);
            m.Items.Add("退出", null, (s, e) => { _icon.Visible = false; _icon.Dispose(); _app.Shutdown(); });
            m.Opening += (s, e) => resume.Visible = _state.MuteUntil > UserState.NowMs;
            return m;
        }

        // ---------- hotkeys ----------
        private void SetupHotkeys()
        {
            var p = new HwndSourceParameters("AgentTrayHotkeys") { Width = 0, Height = 0, WindowStyle = 0 };
            _hotkeyWindow = new HwndSource(p);
            _hotkeyWindow.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (msg == 0x0312)
                {
                    if (wParam.ToInt32() == 1) ToggleFlyout("expanded");
                    else if (wParam.ToInt32() == 2) JumpNextNeeds();
                    handled = true;
                }
                return IntPtr.Zero;
            });
            const uint MOD = 0x0001 | 0x0002 | 0x4000; // Alt + Ctrl + NoRepeat
            Native.RegisterHotKey(_hotkeyWindow.Handle, 1, MOD, 'A');
            Native.RegisterHotKey(_hotkeyWindow.Handle, 2, MOD, 'J');
        }
    }

    internal static class Startup
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        public static bool IsEnabled()
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue("AgentTray") != null;
        }
        public static void Set(bool on)
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey);
            if (on) k.SetValue("AgentTray", "\"" + Environment.ProcessPath + "\"");
            else k.DeleteValue("AgentTray", false);
        }
    }
}
