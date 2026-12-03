using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace AgentTray
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            // debug: --env <file> writes the names of the variables the tray would hand to what it launches
            int envArg = Array.IndexOf(args, "--env");
            var inherited = Environment.GetEnvironmentVariables().Keys.Cast<string>().ToList();
            int dropped = Native.ResetToLogonEnvironment();
            if (envArg >= 0 && args.Length > envArg + 1)
            {
                var now = new HashSet<string>(Environment.GetEnvironmentVariables().Keys.Cast<string>(), StringComparer.OrdinalIgnoreCase);
                // what a launched program really receives: start one the same way a resume does and let it list its variables
                string childOut = args[envArg + 1] + ".child";
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c set > \"{childOut}\"") { UseShellExecute = true, WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden })?.WaitForExit(5000); } catch { }
                File.WriteAllText(args[envArg + 1], $"dropped {dropped}: {string.Join(" ", inherited.Where(k => !now.Contains(k)).OrderBy(k => k))}\nkept {now.Count}: {string.Join(" ", now.OrderBy(k => k))}\n", new UTF8Encoding(false));
                return 0;
            }

            int dump = Array.IndexOf(args, "--dump");
            if (dump >= 0) return Dump(args.Length > dump + 1 ? args[dump + 1] : "agenttray-dump.txt", args.Contains("--preview"));

            // debug: --jump codex|grok <id>, --jump cursor <folder or ->, --jump antigravity|gemini <conversation id or ->,
            // --jump terminal <pid>, --jump claude <session id> (goes to the terminal that has it open; never resumes)
            // exercises the same jump path as the panel
            int jmp = Array.IndexOf(args, "--jump");
            if (jmp >= 0 && args.Length > jmp + 2)
            {
                string kind = args[jmp + 1], arg = args[jmp + 2];
                var s = kind == "cursor" ? new Session { Source = Source.Cursor, Jump = JumpKind.AppWindow, App = "Cursor", Cwd = arg == "-" ? "" : arg, OpenFolder = arg != "-" }
                    : kind == "antigravity" ? new Session { Source = Source.Antigravity, Jump = JumpKind.AppWindow, App = "Antigravity", ProviderId = arg == "-" ? null : arg, Title = arg }
                    : kind == "gemini" ? new Session { Source = Source.Gemini, Jump = JumpKind.AppWindow, App = GeminiCollector.App, ProviderId = arg == "-" ? null : arg, Title = arg }
                    : kind == "terminal" ? new Session { Source = Source.Claude, Jump = JumpKind.Terminal, Pid = int.TryParse(arg, out int tp) ? tp : 0 }
                    : kind == "claude" ? new Session { Source = Source.Claude, Jump = JumpKind.ResumeInNewTab, ProviderId = arg }   // no ResumeCommand: a closed session only gets reported
                    : new Session { ProviderId = arg, Jump = kind == "grok" ? JumpKind.GrokApp : JumpKind.CodexDesktop };
                string err = Jumper.Jump(s);
                if (err != null) Console.Error.WriteLine(err);
                Thread.Sleep(2500); // let the re-maximize watcher finish
                return 0;
            }

            // debug: --front <pid> prints whether that terminal's tab is the selected one of the foreground Windows Terminal
            // window, which is what keeps a notification from being shown for it
            int fr = Array.IndexOf(args, "--front");
            if (fr >= 0 && args.Length > fr + 1)
            {
                int.TryParse(args[fr + 1], out int fp);
                bool front = Jumper.TabInFront(fp);
                bool found = Jumper.FindOwnTab(fp, out bool selected, out IntPtr window);
                Console.Out.WriteLine($"in front: {front} | its tab: {(found ? $"found, selected in its window: {selected}, that window is the foreground one: {window == Native.GetForegroundWindow()}" : "not found")} | foreground: {Native.ForegroundProcessName()}");
                return front ? 0 : 1;
            }

            // --move-session <session id> <directory> [--no-resume]: moves a Claude Code session to another working
            // directory and resumes it there in a new tab. Waits, up to a day, for as long as the session is still open.
            int mv = Array.IndexOf(args, "--move-session");
            if (mv >= 0)
            {
                if (args.Length <= mv + 2) { Console.Error.WriteLine("用法：--move-session <会话 ID> <目标目录> [--no-resume]"); return 2; }
                string err = SessionMover.Move(args[mv + 1], args[mv + 2], !args.Contains("--no-resume"), TimeSpan.FromHours(24), out bool waited);
                if (err != null)
                {
                    Console.Error.WriteLine(err);
                    // Whoever started a move that had to wait stopped watching long ago: its failure must not pass unseen.
                    if (waited) System.Windows.Forms.MessageBox.Show(err, "Agent Tray · 迁移会话", System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Warning);
                }
                return err == null ? 0 : 1;
            }

            using var mutex = new Mutex(true, "AgentTray.SingleInstance", out bool first);
            if (!first) { TrayApp.SignalExisting(); return 0; }
            AppDomain.CurrentDomain.UnhandledException += (s, e) => LogCrash(e.ExceptionObject as Exception);
            try
            {
                var app = new TrayApp();
                app.Run();
            }
            catch (Exception ex) { LogCrash(ex); return 1; }
            return 0;
        }

        public static void LogCrash(Exception ex)
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AgentTray");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "crash.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n");
            }
            catch { }
        }

        public static List<Session> CollectAll()
        {
            if (Demo.Enabled) return Demo.Sessions();
            var procs = ProcessScan.Agents();
            var all = new List<Session>();
            all.AddRange(ClaudeCollector.Collect(procs));
            all.AddRange(CodexCollector.Collect(procs));
            all.AddRange(GrokCollector.Collect());
            all.AddRange(AntigravityCollector.Collect());
            all.AddRange(CursorCollector.Collect());
            all.AddRange(GeminiCollector.Collect());
            return Only == null ? all : OnlyUnder(all);
        }

        /// <summary>
        /// AGENTTRAY_ONLY=&lt;directory&gt;: show nothing but the sessions working under that directory. For recording the real
        /// thing on real sessions (a folder of sample projects) on a machine whose other sessions must stay off screen.
        /// </summary>
        public static readonly string Only = OnlyRoot();

        private static string OnlyRoot()
        {
            string v = Environment.GetEnvironmentVariable("AGENTTRAY_ONLY");
            if (string.IsNullOrWhiteSpace(v)) return null;
            try { return Path.GetFullPath(v).TrimEnd('\\', '/') + "\\"; } catch { return null; }
        }

        private static List<Session> OnlyUnder(List<Session> all)
        {
            // the "N older sessions" footers count what was left out, so they go too
            ClaudeCollector.OlderCount = CodexCollector.OlderCount = GrokCollector.OlderCount = 0;
            AntigravityCollector.OlderCount = CursorCollector.OlderCount = GeminiCollector.OlderCount = 0;
            return all.Where(s =>
            {
                if (string.IsNullOrEmpty(s.Cwd)) return false;
                try { return (Path.GetFullPath(s.Cwd).TrimEnd('\\', '/') + "\\").StartsWith(Only, StringComparison.OrdinalIgnoreCase); }
                catch { return false; }
            }).ToList();
        }

        private static int Dump(string path, bool withPreview)
        {
            var sb = new StringBuilder();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var procs = ProcessScan.Agents();
            sb.AppendLine($"# procs ({sw.ElapsedMilliseconds} ms)");
            foreach (var p in procs) sb.AppendLine($"{p.Pid} {p.Name} title='{p.Title}' cwd='{p.Cwd}' cmd='{p.Cmd}'");
            var all = new List<Session>();
            var took = new List<string>();
            void Run(string name, Func<List<Session>> collect) { long t0 = sw.ElapsedMilliseconds; all.AddRange(collect()); took.Add($"{name} {sw.ElapsedMilliseconds - t0}"); }
            Run("claude", () => ClaudeCollector.Collect(procs));
            Run("codex", () => CodexCollector.Collect(procs));
            Run("grok", GrokCollector.Collect);
            Run("antigravity", AntigravityCollector.Collect);
            Run("cursor", CursorCollector.Collect);
            Run("gemini", GeminiCollector.Collect);
            if (Only != null) { all = OnlyUnder(all); sb.AppendLine($"# only sessions under {Only}"); }
            sb.AppendLine($"# per collector, ms: {string.Join(", ", took)}");
            sb.AppendLine($"# sessions ({sw.ElapsedMilliseconds} ms) claudeOlder={ClaudeCollector.OlderCount} codexOlder={CodexCollector.OlderCount} grokOlder={GrokCollector.OlderCount} agyOlder={AntigravityCollector.OlderCount} cursorOlder={CursorCollector.OlderCount} geminiOlder={GeminiCollector.OlderCount}");
            foreach (var s in all.OrderBy(s => s.Source).ThenBy(s => s.Status))
            {
                sb.AppendLine($"[{s.Source}] {s.Status} {(s.Recent ? "" : "(old) ")}'{s.Title}' | {s.Sub} | badge={s.Badge} | {Fmt.Ago(s.LastActivityUtc)} | pid={s.Pid} jump={s.Jump} id={s.ProviderId}");
                if (withPreview && (s.Recent || s.Jump == JumpKind.AppWindow)) sb.AppendLine($"      [toast] {TrayApp.LastReply(s)}");
                if (withPreview && (s.Recent || s.Jump == JumpKind.AppWindow))
                    foreach (var l in Preview.Load(s, 3)) sb.AppendLine($"      {l.Who}: {l.Text.Replace('\n', ' ').Substring(0, Math.Min(90, l.Text.Length))}");
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
            return 0;
        }
    }
}
