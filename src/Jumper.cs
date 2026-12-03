using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows.Automation;

namespace AgentTray
{
    internal static class Jumper
    {
        /// <summary>
        /// Returns null on success or a message to show. <paramref name="late"/> receives a failure that is only known after
        /// the call returned (a jump that keeps working in the background); without it such a jump blocks until it is done.
        /// </summary>
        public static string Jump(Session s, Action<string> late = null)
        {
            if (s.DemoLines != null) return "演示模式：不会真的跳转";
            try
            {
                switch (s.Jump)
                {
                    case JumpKind.Terminal:
                        return OffTheUiThread(() =>
                        {
                            // Still running: go to it, and if its window cannot be found say so. Resuming here would open
                            // the same session a second time, with two processes writing to one transcript.
                            if (IsAgentAlive(s.Pid)) return JumpToTerminal(s.Pid) ? null : StillOpen(s.Pid);
                            // terminal closed (or pid reused by something else) → resume the session in a new tab
                            return ResumeUnlessOpen(s);
                        }, late);
                    case JumpKind.CodexDesktop:
                        Native.OpenKeepingMaximized("ChatGPT", () => OpenUrl("codex://threads/" + s.ProviderId));
                        return null;
                    case JumpKind.GrokApp:
                        Native.OpenKeepingMaximized("Grok Bot", () => OpenUrl("grokbot://app/v1/agent?id=" + Uri.EscapeDataString(s.ProviderId)));
                        return null;
                    case JumpKind.AppWindow:
                        return OpenAppWindow(s, late);
                    default:
                        return OffTheUiThread(() => ResumeUnlessOpen(s), late);
                }
            }
            catch (Exception e) { return e.Message; }
        }

        /// <summary>
        /// Finding a terminal tab reads other programs' UI trees and waits on their consoles. Done on the panel's own thread
        /// that freezes the panel for a second and makes UI Automation unreliable, so it runs on a thread of its own; a
        /// failure is reported through <paramref name="late"/>. Without one (command line) the call waits for the result.
        /// </summary>
        private static string OffTheUiThread(Func<string> work, Action<string> late)
        {
            string err = null;
            var t = new Thread(() =>
            {
                try { err = work(); } catch (Exception e) { err = e.Message; }
                if (err != null) late?.Invoke(err);
            }) { IsBackground = true };
            t.SetApartmentState(ApartmentState.MTA);
            t.Start();
            if (late != null) return null;
            t.Join();
            return err;
        }

        private static string StillOpen(int pid) => $"这个会话还开着（进程 {pid}），但没找到它所在的窗口，所以没有再开一个。请手动切到那个终端。";

        /// <summary>
        /// The list is a few seconds old and the pairing of processes with sessions can be wrong, so ask Claude Code's own
        /// registry once more whether some running terminal has this session open before starting another one on it.
        /// </summary>
        private static string ResumeUnlessOpen(Session s)
        {
            if (s.Source == Source.Claude)
            {
                int pid = ClaudeRegistry.LivePidOf(s.ProviderId);
                if (pid > 0) return JumpToTerminal(pid) ? null : StillOpen(pid);
            }
            return ResumeInNewTab(s);
        }

        /// <summary>
        /// Antigravity and Cursor have no link that opens one given conversation, so the jump starts from the right window.
        /// Cursor (and the Antigravity IDE) are VS Code builds: starting the exe with a folder focuses the window that has
        /// that folder open, or opens it. Without a folder, the app's existing window is brought forward as it is.
        /// Antigravity then gets its conversation opened from the sidebar, see <see cref="ClickConversationLink"/>.
        /// </summary>
        private static string OpenAppWindow(Session s, Action<string> late)
        {
            IntPtr win = Native.MainWindowOf(s.App);
            bool folder = s.OpenFolder && !string.IsNullOrEmpty(s.Cwd) && System.IO.Directory.Exists(s.Cwd);
            bool running = win != IntPtr.Zero;
            if (!folder && running) Native.BringToFront(win);
            else
            {
                string exe = AppExe(s.App);
                if (exe == null) return $"没找到 {s.App}，它可能没有安装";
                Native.OpenKeepingMaximized(s.App, () =>
                {
                    var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
                    if (folder) psi.ArgumentList.Add(s.Cwd);
                    Process.Start(psi)?.Dispose();
                });
            }
            if (!s.OpensConversation) return null;

            // Reading another app's UI tree takes a second or more, so it runs off the caller's (UI) thread.
            string app = s.App, id = s.ProviderId, title = s.Title, marker = s.ConversationLinkMarker, err = null;
            var t = new Thread(() =>
            {
                try { if (!ClickConversationLink(app, marker, id, running ? 6000 : 30000)) err = $"已切到 {app}，但侧边栏里没找到「{title}」。侧边栏可能收起了，或者这条对话被折叠、归档了，请在 {app} 里手动打开。"; }
                catch (Exception e) { err = e.Message; }
                if (err != null) late?.Invoke(err);
            }) { IsBackground = true };
            t.SetApartmentState(ApartmentState.MTA);
            t.Start();
            if (late != null) return null;
            t.Join(); // no one to report to later (command line): wait for the result here
            return err;
        }

        /// <summary>
        /// Antigravity's sidebar lists each conversation as a link whose target ends in /c/&lt;conversation id&gt;, Gemini's in
        /// /app/&lt;id&gt;. Neither has a URL scheme route or command-line switch for "open this conversation", so the link is
        /// found and invoked through UI Automation, the same way a terminal tab is selected. Chromium builds its accessibility tree on demand: the
        /// first query returns only the window frame and the page shows up a second or two later, longer right after the
        /// app starts, hence the polling. Once conversation links are visible but ours is not among them, a short grace
        /// period covers a sidebar that is still filling in, then the search gives up.
        /// </summary>
        private static bool ClickConversationLink(string app, string marker, string id, int timeoutMs)
        {
            string tail = marker + id;
            var links = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink);
            var sw = Stopwatch.StartNew();
            long listSeenAt = -1;
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                IntPtr win = Native.MainWindowOf(app);
                if (win != IntPtr.Zero)
                {
                    try
                    {
                        bool anyConversation = false;
                        foreach (AutomationElement a in AutomationElement.FromHandle(win).FindAll(TreeScope.Descendants, links))
                        {
                            if (!a.TryGetCurrentPattern(ValuePattern.Pattern, out object v)) continue;
                            string url = ((ValuePattern)v).Current.Value ?? "";
                            if (url.Contains(marker)) anyConversation = true;
                            if (!url.EndsWith(tail, StringComparison.OrdinalIgnoreCase)) continue;
                            ((InvokePattern)a.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
                            return true;
                        }
                        if (anyConversation && listSeenAt < 0) listSeenAt = sw.ElapsedMilliseconds;
                    }
                    catch { } // the tree changes under us while the page loads; just look again
                }
                if (listSeenAt >= 0 && sw.ElapsedMilliseconds - listSeenAt > 2000) return false;
                Thread.Sleep(300);
            }
            return false;
        }

        private static string AppExe(string app)
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(app))
                    using (p) { try { string f = p.MainModule?.FileName; if (!string.IsNullOrEmpty(f)) return f; } catch { } }
            }
            catch { }
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            // per-user installs: %LOCALAPPDATA%\Programs\<app> (Electron's default), Google's own apps under %LOCALAPPDATA%\Google
            foreach (string dir in new[] { System.IO.Path.Combine("Programs", app), System.IO.Path.Combine("Programs", app.ToLowerInvariant()), System.IO.Path.Combine("Google", app) })
            {
                string f = System.IO.Path.Combine(local, dir, app + ".exe");
                if (System.IO.File.Exists(f)) return f;
            }
            return null;
        }

        private static bool IsAgentAlive(int pid)
        {
            string exe = Native.ExeNameOf(pid)?.ToLowerInvariant();
            return exe == "claude.exe" || exe == "codex.exe";
        }

        public static void OpenUrl(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

        private static string ResumeInNewTab(Session s)
        {
            if (string.IsNullOrEmpty(s.ResumeCommand)) return "这个会话没有可用的 resume 命令";
            string inner = s.Source == Source.Claude ? $"claude --resume {s.ProviderId}" : $"codex resume {s.ProviderId}";
            var psi = new ProcessStartInfo("wt.exe") { UseShellExecute = true };
            psi.ArgumentList.Add("-w"); psi.ArgumentList.Add("0");
            psi.ArgumentList.Add("nt"); psi.ArgumentList.Add("-d"); psi.ArgumentList.Add(string.IsNullOrEmpty(s.Cwd) ? "." : s.Cwd);
            psi.ArgumentList.Add("--title"); psi.ArgumentList.Add(s.Title ?? "resume");
            psi.ArgumentList.Add("cmd"); psi.ArgumentList.Add("/k"); psi.ArgumentList.Add(inner);
            Process.Start(psi);
            return null;
        }

        /// <summary>What a console's title starts with while a <see cref="TitleMarker"/> is on it.</summary>
        public const string MarkerPrefix = "AGENTTRAY-";

        /// <summary>
        /// A unique marker in a console's title, there until disposed. Windows Terminal shows the console title as the tab
        /// name, and that is the only link from a process to its tab. The program in the console can write its own title
        /// at any moment, which wipes the marker, so <see cref="Put"/> is called again every round until a tab shows it.
        /// </summary>
        private sealed class TitleMarker : IDisposable
        {
            public readonly string Text = MarkerPrefix + Guid.NewGuid().ToString("N").Substring(0, 8);
            /// <summary>The title the program itself had set, as last seen.</summary>
            public string Real { get; private set; }
            private readonly int _pid;
            public TitleMarker(int pid) { _pid = pid; }

            /// <summary>Reads the title; if it is not the marker, remembers it as the real one and puts the marker on. False when the console cannot be reached.</summary>
            public bool Put() => Native.WithConsole(_pid, () =>
            {
                string now = Read();
                if (now != Text) { Real = now; Native.SetConsoleTitleW(Text); }
                return true;
            }, false);

            /// <summary>Puts the real title back, unless the program has already written a newer one over the marker.</summary>
            public void Dispose() => Native.WithConsole(_pid, () =>
            {
                if (Read() == Text) Native.SetConsoleTitleW(Real ?? "");
                return true;
            }, false);

            private static string Read()
            {
                var sb = new StringBuilder(1024);
                Native.GetConsoleTitleW(sb, sb.Capacity);
                return sb.ToString();
            }
        }

        /// <summary>
        /// Marks the process's console, finds the Windows Terminal tab that shows the marker through UI Automation, selects
        /// it and brings its window forward. If no tab ever shows it (the tab was renamed by hand, say), the tab whose name
        /// is exactly the console's own title is taken, provided there is only one such tab.
        /// </summary>
        public static bool JumpToTerminal(int pid)
        {
            AutomationElement tab = null, window = null;
            // The tab named exactly like the console's title, when there is only one, is the quick way. Claude Code sets its
            // title through an escape sequence, and Windows Terminal then no longer shows a title set from outside, so the
            // marker below never appears on its tabs and only times out (about 18 s) before falling back to this.
            string real = Native.WithConsole(pid, () => { var sb = new StringBuilder(1024); Native.GetConsoleTitleW(sb, sb.Capacity); return sb.ToString(); }, null);
            if (!string.IsNullOrEmpty(real) && !real.StartsWith(MarkerPrefix)) (tab, window) = FindTab(name => name == real, onlyIfUnique: true);
            if (tab != null)
            {
                try { ((SelectionItemPattern)tab.GetCurrentPattern(SelectionItemPattern.Pattern)).Select(); } catch { }
                Native.BringToFront(new IntPtr(window.Current.NativeWindowHandle));
                return true;
            }
            using (var mark = new TitleMarker(pid))
            {
                if (!mark.Put()) return FocusAncestorWindow(pid);
                for (int i = 0; i < 30 && tab == null; i++)
                {
                    Thread.Sleep(40);
                    (tab, window) = FindTab(name => name.Contains(mark.Text));
                    if (tab == null) mark.Put();
                }
                real = mark.Real;
            }
            if (tab == null && !string.IsNullOrEmpty(real)) (tab, window) = FindTab(name => name == real, onlyIfUnique: true);
            if (tab == null) return FocusAncestorWindow(pid);
            try { ((SelectionItemPattern)tab.GetCurrentPattern(SelectionItemPattern.Pattern)).Select(); } catch { }
            Native.BringToFront(new IntPtr(window.Current.NativeWindowHandle));
            return true;
        }

        /// <summary>
        /// Is this session on screen in front of the user right now? A terminal session: its tab is the selected one of
        /// the foreground Windows Terminal window, which is exact. A desktop app's session: that app's window is the
        /// foreground window; which of its conversations it shows cannot be told, so <paramref name="exact"/> is false.
        /// </summary>
        public static bool InFront(Session s, out bool exact)
        {
            exact = s.Jump == JumpKind.Terminal;
            try
            {
                if (exact) return s.Pid > 0 && TabInFront(s.Pid);
                string app = s.Jump switch { JumpKind.CodexDesktop => "ChatGPT", JumpKind.GrokApp => "Grok Bot", JumpKind.AppWindow => s.App, _ => null };
                return app != null && string.Equals(Native.ForegroundProcessName(), app, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>
        /// True when the process's console is the selected tab of the foreground Windows Terminal window. Comparing the
        /// console title with the tab name is not enough to tell: two sessions can carry the same title, a child process
        /// shares its parent's console and title, and a working session's title changes with every spinner frame. So the
        /// console is marked for a moment, as for a jump. The marker is on a tab title for about a tenth of a second.
        /// </summary>
        public static bool TabInFront(int pid)
        {
            IntPtr fg = Native.GetForegroundWindow();
            try { if (AutomationElement.FromHandle(fg)?.Current.ClassName != "CASCADIA_HOSTING_WINDOW_CLASS") return false; }
            catch { return false; }
            return FindOwnTab(pid, out bool selected, out IntPtr window) && selected && window == fg;
        }

        /// <summary>
        /// Marks the process's console and looks for the tab that shows the marker: is it the selected tab of its
        /// window, and which window is that. False when no tab shows it (not hosted in Windows Terminal, or the tab was
        /// renamed by hand).
        /// </summary>
        public static bool FindOwnTab(int pid, out bool selected, out IntPtr window)
        {
            selected = false; window = IntPtr.Zero;
            using var mark = new TitleMarker(pid);
            if (!mark.Put()) return false;
            for (int i = 0; i < 15; i++)
            {
                Thread.Sleep(40);
                var (tab, w) = FindTab(name => name.Contains(mark.Text));
                if (tab == null) { mark.Put(); continue; }
                window = new IntPtr(w.Current.NativeWindowHandle);
                selected = tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object p) && ((SelectionItemPattern)p).Current.IsSelected;
                return true;
            }
            return false;
        }

        private static (AutomationElement tab, AutomationElement window) FindTab(Func<string, bool> match, bool onlyIfUnique = false)
        {
            var tc = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem);
            (AutomationElement, AutomationElement) found = (null, null);
            foreach (IntPtr h in Native.WindowsOfClass("CASCADIA_HOSTING_WINDOW_CLASS"))
            {
                AutomationElement w;
                try { w = AutomationElement.FromHandle(h); } catch { continue; }
                foreach (AutomationElement t in w.FindAll(TreeScope.Descendants, tc))
                {
                    if (!match(t.Current.Name ?? "")) continue;
                    if (!onlyIfUnique) return (t, w);
                    if (found.Item1 != null) return (null, null);   // two tabs carry this name: cannot tell which one is ours
                    found = (t, w);
                }
            }
            return found;
        }

        /// <summary>Name of the selected tab in the foreground Windows Terminal window, or null if WT is not in front.</summary>
        public static string ForegroundTabName()
        {
            try
            {
                IntPtr fg = Native.GetForegroundWindow();
                var w = AutomationElement.FromHandle(fg);
                if (w == null || w.Current.ClassName != "CASCADIA_HOSTING_WINDOW_CLASS") return null;
                var tc = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem);
                foreach (AutomationElement t in w.FindAll(TreeScope.Descendants, tc))
                {
                    if (t.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object p) && ((SelectionItemPattern)p).Current.IsSelected)
                        return t.Current.Name;
                }
            }
            catch { }
            return null;
        }

        /// <summary>Fallback for consoles not hosted in Windows Terminal (VS Code, conhost): bring the nearest ancestor with a window forward.</summary>
        private static bool FocusAncestorWindow(int pid)
        {
            var byPid = Native.SnapshotProcesses().ToDictionary(p => p.Pid, p => p);
            int cur = pid;
            for (int i = 0; i < 10 && byPid.TryGetValue(cur, out var p); i++)
            {
                try
                {
                    var proc = Process.GetProcessById(cur);
                    if (proc.MainWindowHandle != IntPtr.Zero) { Native.BringToFront(proc.MainWindowHandle); return true; }
                }
                catch { }
                cur = p.ParentPid;
            }
            return false;
        }
    }

    internal sealed class PreviewLine
    {
        public string Who;   // "你" / agent name / "工具"
        public string Text;
        public bool IsUser => Who == "你";
        public bool IsTool => Who == "工具";
    }

    internal static class Preview
    {
        public static List<PreviewLine> Load(Session s, int max = 8)
        {
            if (s.DemoLines != null) return s.DemoLines.Count > max ? s.DemoLines.GetRange(s.DemoLines.Count - max, max) : new List<PreviewLine>(s.DemoLines);
            var list = new List<PreviewLine>();
            try
            {
                if (s.Source == Source.Claude && s.TranscriptPath != null) LoadClaude(s.TranscriptPath, list);
                else if (s.Source == Source.Codex && s.TranscriptPath != null) LoadCodex(s.TranscriptPath, list);
                else if (s.Source == Source.Grok) LoadGrok(s, list);
                else if (s.Source == Source.Antigravity) AntigravityCollector.LoadPreview(s, list);
            }
            catch { }
            return list.Skip(Math.Max(0, list.Count - max)).ToList();
        }

        private static string Clip(string t, int n = 400)
        {
            t = (t ?? "").Trim();
            return t.Length > n ? t.Substring(0, n) + "…" : t;
        }

        private static void LoadClaude(string path, List<PreviewLine> list)
        {
            foreach (var line in Tail.Lines(path, 3 * 1024 * 1024))
            {
                var e = Tail.Parse(line);
                if (e == null) continue;
                string type = e.Value.Str("type");
                if (type != "user" && type != "assistant") continue;
                if (e.Value.TryGetProperty("isSidechain", out var sc) && sc.ValueKind == JsonValueKind.True) continue;
                var content = e.Value.Obj("message")?.Obj("content");
                if (content == null) continue;
                if (content.Value.ValueKind == JsonValueKind.String) { Add(list, type == "user" ? "你" : "Claude", content.Value.GetString()); continue; }
                if (content.Value.ValueKind != JsonValueKind.Array) continue;
                foreach (var c in content.Value.EnumerateArray())
                {
                    string ct = c.Str("type");
                    if (ct == "text") Add(list, type == "user" ? "你" : "Claude", c.Str("text"));
                    else if (ct == "tool_use") Add(list, "工具", c.Str("name"));
                }
            }
        }

        private static void LoadCodex(string path, List<PreviewLine> list)
        {
            foreach (var line in Tail.Lines(path, 3 * 1024 * 1024))
            {
                if (!line.Contains("\"response_item\"")) continue;
                var e = Tail.Parse(line);
                var p = e?.Obj("payload");
                if (p == null) continue;
                string pt = p.Value.Str("type");
                if (pt == "message")
                {
                    string role = p.Value.Str("role");
                    if (role != "user" && role != "assistant") continue;
                    var content = p.Value.Obj("content");
                    if (content?.ValueKind != JsonValueKind.Array) continue;
                    var sb = new StringBuilder();
                    foreach (var c in content.Value.EnumerateArray()) sb.Append(c.Str("text"));
                    string text = sb.ToString();
                    if (role == "user" && (text.StartsWith("<") || text.StartsWith("# AGENTS.md"))) continue;
                    if (role != "user") text = string.Join("\n", text.Split('\n').Where(l => !l.TrimStart().StartsWith("::"))).Trim();
                    Add(list, role == "user" ? "你" : "Codex", text);
                }
                else if (pt == "function_call" || pt == "custom_tool_call") Add(list, "工具", p.Value.Str("name"));
            }
        }

        private static void LoadGrok(Session s, List<PreviewLine> list)
        {
            string file = GrokCollector.FindFile("transcript.replicas." + s.ProviderId);
            if (file != null)
            {
                using var fs = new System.IO.FileStream(file, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete);
                using var doc = JsonDocument.Parse(fs);
                var entries = doc.RootElement.GetProperty("value").GetProperty("entries");
                int n = entries.GetArrayLength();
                for (int i = Math.Max(0, n - 40); i < n; i++)
                {
                    var en = entries[i];
                    string kind = en.Str("kind");
                    if (kind == "send-message")
                    {
                        var m = en.Obj("message");
                        if (m != null) Add(list, s.Title, ContentText(m.Value));
                    }
                    else if (kind == "message")
                    {
                        string role = en.Str("role");
                        var from = en.Obj("fromAgent"); var to = en.Obj("toAgent");
                        string who = role == "user" ? (from != null ? (from.Value.Str("name") ?? "bot") + " →" : "你")
                                   : (to != null ? s.Title + " → " + (to.Value.Str("name") ?? "bot") : s.Title);
                        Add(list, who, ContentText(en));
                    }
                }
            }
            if (list.Count == 0 && !string.IsNullOrWhiteSpace(s.PreviewFallback)) Add(list, s.Title, s.PreviewFallback);
        }

        private static string ContentText(JsonElement holder)
        {
            if (!holder.TryGetProperty("content", out var c)) return null;
            if (c.ValueKind == JsonValueKind.String) return c.GetString();
            if (c.ValueKind != JsonValueKind.Array) return null;
            var sb = new StringBuilder();
            foreach (var part in c.EnumerateArray())
                if (part.ValueKind == JsonValueKind.String) sb.Append(part.GetString());
                else if (part.ValueKind == JsonValueKind.Object) sb.Append(part.Str("text") ?? part.Str("content"));
            return sb.ToString();
        }

        private static void Add(List<PreviewLine> list, string who, string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            if (who == "工具" && list.Count > 0 && list[^1].IsTool) { list[^1].Text += " · " + text; return; }
            list.Add(new PreviewLine { Who = who, Text = Clip(text) });
        }
    }
}
