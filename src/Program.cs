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
            int dump = Array.IndexOf(args, "--dump");
            if (dump >= 0) return Dump(args.Length > dump + 1 ? args[dump + 1] : "agenttray-dump.txt", args.Contains("--preview"));

            // debug: --jump codex|grok <id>  exercises the same jump path as the panel
            int jmp = Array.IndexOf(args, "--jump");
            if (jmp >= 0 && args.Length > jmp + 2)
            {
                var s = new Session { ProviderId = args[jmp + 2], Jump = args[jmp + 1] == "grok" ? JumpKind.GrokApp : JumpKind.CodexDesktop };
                Jumper.Jump(s);
                Thread.Sleep(2500); // let the re-maximize watcher finish
                return 0;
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
            return all;
        }

        private static int Dump(string path, bool withPreview)
        {
            var sb = new StringBuilder();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var procs = ProcessScan.Agents();
            sb.AppendLine($"# procs ({sw.ElapsedMilliseconds} ms)");
            foreach (var p in procs) sb.AppendLine($"{p.Pid} {p.Name} title='{p.Title}' cwd='{p.Cwd}' cmd='{p.Cmd}'");
            var all = new List<Session>();
            all.AddRange(ClaudeCollector.Collect(procs));
            all.AddRange(CodexCollector.Collect(procs));
            all.AddRange(GrokCollector.Collect());
            sb.AppendLine($"# sessions ({sw.ElapsedMilliseconds} ms) claudeOlder={ClaudeCollector.OlderCount} codexOlder={CodexCollector.OlderCount} grokOlder={GrokCollector.OlderCount}");
            foreach (var s in all.OrderBy(s => s.Source).ThenBy(s => s.Status))
            {
                sb.AppendLine($"[{s.Source}] {s.Status} {(s.Recent ? "" : "(old) ")}'{s.Title}' | {s.Sub} | badge={s.Badge} | {Fmt.Ago(s.LastActivityUtc)} | pid={s.Pid} jump={s.Jump} id={s.ProviderId}");
                if (withPreview && s.Recent) sb.AppendLine($"      [toast] {TrayApp.LastReply(s)}");
                if (withPreview && s.Recent)
                    foreach (var l in Preview.Load(s, 3)) sb.AppendLine($"      {l.Who}: {l.Text.Replace('\n', ' ').Substring(0, Math.Min(90, l.Text.Length))}");
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
            return 0;
        }
    }
}
