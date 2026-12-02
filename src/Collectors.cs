using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentTray
{
    internal static class Tail
    {
        public static List<string> Lines(string path, int maxBytes)
        {
            var result = new List<string>();
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long start = Math.Max(0, fs.Length - maxBytes);
                fs.Seek(start, SeekOrigin.Begin);
                var buf = new byte[fs.Length - start];
                int read = 0;
                while (read < buf.Length) { int n = fs.Read(buf, read, buf.Length - read); if (n <= 0) break; read += n; }
                var text = Encoding.UTF8.GetString(buf, 0, read);
                var lines = text.Split('\n');
                for (int i = start > 0 ? 1 : 0; i < lines.Length; i++)
                    if (lines[i].Length > 1) result.Add(lines[i].TrimEnd('\r'));
            }
            catch { }
            return result;
        }

        public static JsonElement? Parse(string line)
        {
            try { using var d = JsonDocument.Parse(line); return d.RootElement.Clone(); } catch { return null; }
        }

        public static string Str(this JsonElement e, string name)
            => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        public static JsonElement? Obj(this JsonElement e, string name)
            => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : (JsonElement?)null;
    }

    internal sealed class ProcInfo
    {
        public int Pid;
        public string Name;
        public string Cwd;
        public string Cmd;
        public string Title;
        public DateTime StartUtc;
    }

    internal static class ProcessScan
    {
        /// <summary>Interactive claude.exe / codex.exe processes with cwd, command line and console title.</summary>
        public static List<ProcInfo> Agents()
        {
            var all = Native.SnapshotProcesses();
            var byPid = all.ToDictionary(p => p.Pid, p => p);
            var result = new List<ProcInfo>();
            foreach (var p in all)
            {
                string n = p.Name.ToLowerInvariant();
                if (n != "claude.exe" && n != "codex.exe") continue;
                if (n == "codex.exe" && HasAncestor(byPid, p, "chatgpt.exe")) continue; // Codex desktop's own backend
                if (!Native.ReadCwdAndCmd(p.Pid, out string cwd, out string cmd)) continue;
                if (IsNonInteractive(n, cmd)) continue;
                result.Add(new ProcInfo
                {
                    Pid = p.Pid, Name = n, Cwd = cwd, Cmd = cmd,
                    Title = Native.ConsoleTitle(p.Pid),
                    StartUtc = Native.ProcessStart(p.Pid) ?? DateTime.UtcNow,
                });
            }
            return result;
        }

        private static bool HasAncestor(Dictionary<int, Native.Proc> byPid, Native.Proc p, string name)
        {
            for (int i = 0; i < 8 && byPid.TryGetValue(p.ParentPid, out var parent) && parent.Pid != p.Pid; i++)
            {
                if (parent.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return true;
                p = parent;
            }
            return false;
        }

        private static bool IsNonInteractive(string exe, string cmd)
        {
            if (string.IsNullOrEmpty(cmd)) return false;
            string c = " " + cmd + " ";
            if (exe == "claude.exe") return c.Contains(" -p ") || c.Contains(" --print ") || c.Contains(" mcp ");
            return c.Contains(" exec ") || c.Contains(" app-server ") || c.Contains(" mcp") || c.Contains(" proto ");
        }

        public static string NormPath(string p) => (p ?? "").Replace(@"\\?\", "").TrimEnd('\\', '/').ToLowerInvariant();
    }

    internal static class ClaudeCollector
    {
        private static readonly string ProjectsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects");

        public static int OlderCount;

        /// <summary>Per-transcript facts, cached by (path, length) so unchanged files are not re-read every poll.</summary>
        private sealed class FileFacts { public long Length; public bool Interactive; public bool HasReply; public string Cwd; public string Custom; public string Ai; public string FirstPrompt; }
        private static readonly Dictionary<string, FileFacts> Cache = new(StringComparer.OrdinalIgnoreCase);

        private static FileFacts Facts(FileInfo f)
        {
            lock (Cache)
            {
                if (Cache.TryGetValue(f.FullName, out var c) && c.Length == f.Length) return c;
            }
            var facts = new FileFacts { Length = f.Length };
            try
            {
                // head: entrypoint (cli = interactive terminal, sdk-cli = claude -p automation), cwd, first real prompt
                using (var fs = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Encoding.UTF8))
                {
                    string line; int n = 0; bool sawEntry = false;
                    while ((line = sr.ReadLine()) != null && n++ < 400)
                    {
                        if (!line.Contains("\"entrypoint\"") && !line.Contains("\"type\":\"assistant\"")) continue;
                        var e = Tail.Parse(line);
                        if (e == null) continue;
                        string ep = e.Value.Str("entrypoint");
                        if (ep != null && !sawEntry) { sawEntry = true; facts.Interactive = ep == "cli"; }
                        facts.Cwd ??= e.Value.Str("cwd");
                        string type = e.Value.Str("type");
                        if (type == "assistant") facts.HasReply = true;
                        if (type == "user" && facts.FirstPrompt == null && e.Value.Str("isSidechain") == null)
                        {
                            string text = UserText(e.Value);
                            if (!string.IsNullOrWhiteSpace(text) && !text.TrimStart().StartsWith("<")) facts.FirstPrompt = text.Trim();
                        }
                        if (sawEntry && facts.HasReply && facts.FirstPrompt != null && facts.Cwd != null) break;
                    }
                }
                // tail: latest custom-title (/rename, -n) or ai-title
                if (facts.Interactive)
                {
                    string custom = null, ai = null;
                    foreach (var line in Tail.Lines(f.FullName, 256 * 1024))
                    {
                        if (line.Contains("\"custom-title\"")) custom = Tail.Parse(line)?.Str("customTitle") ?? custom;
                        else if (line.Contains("\"ai-title\"")) ai = Tail.Parse(line)?.Str("aiTitle") ?? ai;
                        else if (!facts.HasReply && line.Contains("\"type\":\"assistant\"")) facts.HasReply = true;
                    }
                    facts.Custom = custom; facts.Ai = ai;
                }
            }
            catch { }
            lock (Cache) Cache[f.FullName] = facts;
            return facts;
        }

        /// <summary>
        /// Prefer a name the user gave. A name equal to one of the repo's branches was injected by the old
        /// "name the session after the branch" wrapper, so fall back to Claude's own summary title, then the first prompt.
        /// </summary>
        private static string BestTitle(string named, FileFacts facts, string cwd)
        {
            string t = named;
            if (string.IsNullOrWhiteSpace(t) || t == Fmt.ShortPath(cwd) || IsBranchName(cwd, t))
                t = facts?.Ai ?? facts?.FirstPrompt ?? (string.IsNullOrWhiteSpace(t) ? Fmt.ShortPath(cwd) : t);
            t = Regex.Replace(t ?? "", @"\s+", " ").Trim();
            return t.Length > 60 ? t.Substring(0, 60) + "…" : t;
        }

        private static readonly Dictionary<string, (DateTime at, HashSet<string> names)> Branches = new(StringComparer.OrdinalIgnoreCase);

        private static bool IsBranchName(string cwd, string name)
        {
            if (string.IsNullOrEmpty(cwd) || string.IsNullOrEmpty(name) || name.Contains(' ')) return false;
            string key = ProcessScan.NormPath(cwd);
            HashSet<string> set;
            lock (Branches)
            {
                if (!Branches.TryGetValue(key, out var e) || (DateTime.UtcNow - e.at).TotalMinutes > 10)
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    try
                    {
                        var psi = new System.Diagnostics.ProcessStartInfo("git", "for-each-ref --format=%(refname:short) refs/heads")
                        { WorkingDirectory = cwd, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
                        using var pr = System.Diagnostics.Process.Start(psi);
                        string output = pr.StandardOutput.ReadToEnd();
                        pr.WaitForExit(3000);
                        foreach (var l in output.Split('\n')) if (l.Trim().Length > 0) set.Add(l.Trim());
                    }
                    catch { }
                    Branches[key] = (DateTime.UtcNow, set);
                }
                set = Branches[key].names;
            }
            // the wrapper also produced "<repo>/<branch>" style names in some setups
            return set.Contains(name) || (name.Contains('/') && set.Contains(name.Substring(name.IndexOf('/') + 1)));
        }

        private static string UserText(JsonElement e)
        {
            var content = e.Obj("message")?.Obj("content");
            if (content == null) return null;
            if (content.Value.ValueKind == JsonValueKind.String) return content.Value.GetString();
            if (content.Value.ValueKind != JsonValueKind.Array) return null;
            foreach (var c in content.Value.EnumerateArray()) if (c.Str("type") == "text") return c.Str("text");
            return null;
        }

        private static string ResumeIdFromCmd(string cmd)
        {
            if (string.IsNullOrEmpty(cmd)) return null;
            var m = Regex.Match(cmd, @"(?:--resume|-r|--session-id)\s+""?([0-9a-fA-F-]{36})");
            return m.Success ? m.Groups[1].Value.ToLowerInvariant() : null;
        }

        public static List<Session> Collect(List<ProcInfo> procs)
        {
            var sessions = new List<Session>();
            var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            DateTime weekAgo = DateTime.UtcNow.AddDays(-7), dayAgo = DateTime.UtcNow.AddDays(-1);
            foreach (var group in procs.Where(p => p.Name == "claude.exe").GroupBy(p => ProcessScan.NormPath(p.Cwd)))
            {
                var ps = group.Select(p => (p, working: IsWorking(p.Title)))
                              .OrderByDescending(x => x.working).ThenByDescending(x => x.p.StartUtc).ToList();
                string dir = Path.Combine(ProjectsDir, Regex.Replace(group.First().Cwd.TrimEnd('\\'), "[^A-Za-z0-9]", "-"));
                // only interactive transcripts can belong to a terminal; automation (claude -p) writes sdk-cli ones into the same folder
                var pool = Directory.Exists(dir)
                    ? new DirectoryInfo(dir).GetFiles("*.jsonl").Where(f => f.LastWriteTimeUtc > weekAgo).OrderByDescending(f => f.LastWriteTimeUtc).Where(f => Facts(f).Interactive).ToList()
                    : new List<FileInfo>();
                // explicit --resume <id> wins, the rest take the newest unclaimed transcript
                var assigned = new FileInfo[ps.Count];
                for (int i = 0; i < ps.Count; i++)
                {
                    string rid = ResumeIdFromCmd(ps[i].p.Cmd);
                    if (rid == null) continue;
                    var f = new FileInfo(Path.Combine(dir, rid + ".jsonl"));
                    if (f.Exists) { assigned[i] = f; claimed.Add(f.FullName); }
                }
                for (int i = 0; i < ps.Count; i++)
                {
                    if (assigned[i] != null) continue;
                    var f = pool.FirstOrDefault(x => !claimed.Contains(x.FullName));
                    if (f != null) { assigned[i] = f; claimed.Add(f.FullName); }
                }
                for (int i = 0; i < ps.Count; i++)
                {
                    var (p, working) = ps[i];
                    var file = assigned[i];
                    var s = new Session
                    {
                        Key = "claude:" + p.Pid,
                        Source = Source.Claude,
                        Title = BestTitle(CleanTitle(p.Title, p.Cwd), file != null ? Facts(file) : null, p.Cwd),
                        Cwd = p.Cwd,
                        Pid = p.Pid,
                        ConsoleTitle = p.Title,
                        Jump = JumpKind.Terminal,
                        Status = working ? Status.Working : Status.Idle,
                        LastActivityUtc = file?.LastWriteTimeUtc ?? p.StartUtc,
                        TranscriptPath = file?.FullName,
                        ProviderId = file != null ? Path.GetFileNameWithoutExtension(file.Name) : null,
                    };
                    s.Sub = $"本机终端 · {Fmt.ShortPath(p.Cwd)}";
                    if (s.ProviderId != null) s.ResumeCommand = $"cd /d \"{p.Cwd}\" && claude --resume {s.ProviderId}";
                    if (!working && file != null && PendingToolUse(file.FullName)) { s.Status = Status.Needs; s.Badge = "等待确认"; }
                    sessions.Add(s);
                }
            }

            // closed terminals: interactive transcripts touched in the last 7 days that no running process owns
            OlderCount = 0;
            if (Directory.Exists(ProjectsDir))
            {
                foreach (var d in new DirectoryInfo(ProjectsDir).EnumerateDirectories())
                {
                    if (d.LastWriteTimeUtc < weekAgo && !d.EnumerateFiles("*.jsonl").Any(f => f.LastWriteTimeUtc > weekAgo)) continue;
                    foreach (var f in d.EnumerateFiles("*.jsonl"))
                    {
                        if (f.LastWriteTimeUtc <= weekAgo || claimed.Contains(f.FullName)) continue;
                        var facts = Facts(f);
                        if (!facts.Interactive || !facts.HasReply) continue;
                        bool recent = f.LastWriteTimeUtc > dayAgo;
                        if (!recent) OlderCount++;
                        string id = Path.GetFileNameWithoutExtension(f.Name);
                        string cwd = facts.Cwd ?? "";
                        string title = BestTitle(facts.Custom, facts, cwd);
                        sessions.Add(new Session
                        {
                            Key = "claude-s:" + id,
                            Source = Source.Claude,
                            Title = title.Replace('\n', ' '),
                            Sub = $"已关闭 · {Fmt.ShortPath(cwd)}",
                            Cwd = cwd,
                            Status = Status.Idle,
                            LastActivityUtc = f.LastWriteTimeUtc,
                            Recent = recent,
                            Jump = JumpKind.ResumeInNewTab,
                            TranscriptPath = f.FullName,
                            ProviderId = id,
                            ResumeCommand = $"cd /d \"{cwd}\" && claude --resume {id}",
                        });
                    }
                }
            }
            return sessions;
        }

        /// <summary>Claude Code puts a spinner glyph at the start of the console title while busy and ✳ when idle.</summary>
        public static bool IsWorking(string title)
        {
            if (string.IsNullOrEmpty(title)) return false;
            char c = title[0];
            if (c == '\u2733') return false;
            return (c >= '\u2800' && c <= '\u28FF') || "◐◓◑◒·✢✶✻✽⠂⠐".IndexOf(c) >= 0;
        }

        private static string CleanTitle(string title, string cwd)
        {
            if (string.IsNullOrWhiteSpace(title)) return Fmt.ShortPath(cwd);
            string t = title;
            if (!char.IsLetterOrDigit(t[0]) && t.Length > 1 && t[1] == ' ') t = t.Substring(2);
            t = t.Trim();
            if (t.Length == 0 || t.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return Fmt.ShortPath(cwd);
            return t;
        }

        /// <summary>Last conversational record is an assistant tool_use with no result yet.</summary>
        private static bool PendingToolUse(string path)
        {
            var lines = Tail.Lines(path, 96 * 1024);
            for (int i = lines.Count - 1; i >= 0; i--)
            {
                var e = Tail.Parse(lines[i]);
                if (e == null) continue;
                string type = e.Value.Str("type");
                if (type != "user" && type != "assistant") continue;
                if (type == "user") return false;
                var content = e.Value.Obj("message")?.Obj("content");
                if (content?.ValueKind != JsonValueKind.Array) return false;
                foreach (var c in content.Value.EnumerateArray())
                    if (c.Str("type") == "tool_use") return true;
                return false;
            }
            return false;
        }
    }

    internal static class CodexCollector
    {
        private static readonly string Home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        public static int OlderCount;

        public static List<Session> Collect(List<ProcInfo> procs)
        {
            var sessions = new List<Session>();
            string dbPath = Path.Combine(Home, "state_5.sqlite");
            if (!File.Exists(dbPath)) return sessions;
            long now = UserState.NowMs, day = now - 24L * 3600 * 1000, week = now - 7L * 24 * 3600 * 1000;
            List<object[]> rows;
            Dictionary<string, int> children = new();
            HashSet<string> unread = new();
            using (var db = Sqlite.OpenReadOnly(dbPath))
            {
                if (db == null) return sessions;
                const string mainOnly = "archived=0 and source in ('vscode','cli') and id not in (select child_thread_id from thread_spawn_edges)";
                rows = db.Query($"select id, coalesce(nullif(name,''), title), updated_at_ms, cwd, source, rollout_path from threads where {mainOnly} and updated_at_ms > {week} order by updated_at_ms desc limit 80");
                var older = db.Query($"select count(*) from threads where {mainOnly} and updated_at_ms <= {day} and updated_at_ms > {week}");
                OlderCount = older.Count > 0 ? (int)(long)older[0][0] : 0;
                foreach (var r in db.Query("select parent_thread_id, count(*) from thread_spawn_edges group by 1"))
                    children[(string)r[0]] = (int)(long)r[1];
                foreach (var r in db.Query("select thread_id from thread_read_receipts where first_unread_turn is not null"))
                    unread.Add((string)r[0]);
            }

            var cliProcs = procs.Where(p => p.Name == "codex.exe").ToList();
            var usedPids = new HashSet<int>();
            foreach (var r in rows)
            {
                string id = (string)r[0];
                string title = FirstLine((string)r[1]);
                long updated = r[2] is long l ? l : 0;
                string cwd = ((string)r[3] ?? "").Replace(@"\\?\", "");
                bool isCli = (string)r[4] == "cli";
                string rollout = ((string)r[5] ?? "").Replace(@"\\?\", "");
                var s = new Session
                {
                    Key = "codex:" + id,
                    Source = Source.Codex,
                    ProviderId = id,
                    Title = string.IsNullOrWhiteSpace(title) ? Fmt.ShortPath(cwd) : title,
                    Cwd = cwd,
                    TranscriptPath = rollout,
                    LastActivityUtc = DateTimeOffset.FromUnixTimeMilliseconds(updated).UtcDateTime,
                    Recent = updated > day,
                    ResumeCommand = $"cd /d \"{cwd}\" && codex resume {id}",
                };
                try { if (File.Exists(rollout)) { var mt = File.GetLastWriteTimeUtc(rollout); if (mt > s.LastActivityUtc) s.LastActivityUtc = mt; } } catch { }
                bool working = IsWorking(rollout, s.LastActivityUtc);
                s.Status = working ? Status.Working : Status.Idle;
                children.TryGetValue(id, out int kids);
                string kidText = kids > 0 ? $" · 含 {kids} 个子任务" : "";
                if (isCli)
                {
                    var proc = cliProcs.FirstOrDefault(p => !usedPids.Contains(p.Pid) && ProcessScan.NormPath(p.Cwd) == ProcessScan.NormPath(cwd));
                    if (proc != null) { usedPids.Add(proc.Pid); s.Pid = proc.Pid; s.ConsoleTitle = proc.Title; s.Jump = JumpKind.Terminal; s.Recent = true; }
                    else s.Jump = JumpKind.ResumeInNewTab;
                    s.Sub = $"Codex CLI · {Fmt.ShortPath(cwd)}{kidText}";
                }
                else
                {
                    s.Jump = JumpKind.CodexDesktop;
                    s.Sub = $"Codex 桌面版 · {Fmt.ShortPath(cwd)}{kidText}";
                    if (!working && unread.Contains(id)) { s.Status = Status.Needs; s.Badge = "有新回复"; }
                }
                sessions.Add(s);
            }
            return sessions;
        }

        private static string FirstLine(string t)
        {
            if (string.IsNullOrEmpty(t)) return t;
            foreach (var line in t.Split('\n'))
            {
                var x = line.Trim().TrimStart('#').Trim();
                if (x.Length == 0 || x.StartsWith("Files mentioned", StringComparison.OrdinalIgnoreCase)) continue;
                return x.Length > 80 ? x.Substring(0, 80) : x;
            }
            return t.Trim();
        }

        private static bool IsWorking(string rollout, DateTime lastUtc)
        {
            if (DateTime.UtcNow - lastUtc > TimeSpan.FromMinutes(30)) return false;
            var lines = Tail.Lines(rollout, 256 * 1024);
            for (int i = lines.Count - 1; i >= 0; i--)
            {
                string l = lines[i];
                if (!l.Contains("\"event_msg\"")) continue;
                if (l.Contains("\"task_started\"")) return true;
                if (l.Contains("\"task_complete\"") || l.Contains("\"turn_aborted\"")) return false;
            }
            return DateTime.UtcNow - lastUtc < TimeSpan.FromSeconds(20);
        }
    }

    internal static class GrokCollector
    {
        private static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Grok Bot", "sand-client-persistence");
        public static int OlderCount;

        public static string KeyOf(string fileName)
        {
            string s = Path.GetFileNameWithoutExtension(fileName).ToUpperInvariant();
            s = s.PadRight((s.Length + 7) / 8 * 8, '=');
            return Encoding.UTF8.GetString(Base32Decode(s));
        }

        private static byte[] Base32Decode(string s)
        {
            const string A = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
            var bytes = new List<byte>();
            int buffer = 0, bits = 0;
            foreach (char c in s)
            {
                if (c == '=') break;
                int v = A.IndexOf(c);
                if (v < 0) continue;
                buffer = (buffer << 5) | v; bits += 5;
                if (bits >= 8) { bytes.Add((byte)(buffer >> (bits - 8))); bits -= 8; }
            }
            return bytes.ToArray();
        }

        public static string FindFile(string keySuffix)
        {
            if (!Directory.Exists(Dir)) return null;
            foreach (var f in Directory.GetFiles(Dir, "*.blob"))
            {
                try { if (KeyOf(f).EndsWith(keySuffix, StringComparison.Ordinal)) return f; } catch { }
            }
            return null;
        }

        public static List<Session> Collect()
        {
            var sessions = new List<Session>();
            OlderCount = 0;
            string roster = FindFile("roster.last-roster");
            if (roster == null) return sessions;
            long day = UserState.NowMs - 24L * 3600 * 1000;
            try
            {
                using var fs = new FileStream(roster, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var doc = JsonDocument.Parse(fs);
                foreach (var r in doc.RootElement.GetProperty("value").GetProperty("rows").EnumerateArray())
                {
                    long updated = r.TryGetProperty("updatedAt", out var u) && u.ValueKind == JsonValueKind.Number ? u.GetInt64() : 0;
                    bool recent = updated > day;
                    if (!recent) OlderCount++;
                    int unreadCount = r.TryGetProperty("unreadCount", out var uc) && uc.ValueKind == JsonValueKind.Number ? uc.GetInt32() : 0;
                    bool hasUnread = r.TryGetProperty("hasUnread", out var hu) && hu.ValueKind == JsonValueKind.True;
                    string id = r.Str("id");
                    string last = r.Obj("lastEntry")?.Str("text");
                    var s = new Session
                    {
                        Key = "grok:" + id,
                        Source = Source.Grok,
                        ProviderId = id,
                        Title = r.Str("name") ?? "Grok bot",
                        LastActivityUtc = DateTimeOffset.FromUnixTimeMilliseconds(updated).UtcDateTime,
                        Recent = recent,
                        Jump = JumpKind.GrokApp,
                        Status = (hasUnread || unreadCount > 0) ? Status.Needs : Status.Idle,
                        PreviewFallback = last,
                    };
                    if (s.Status == Status.Needs) s.Badge = unreadCount > 0 ? $"{unreadCount} 未读" : "有未读";
                    s.Sub = "Grok Bot";
                    sessions.Add(s);
                }
            }
            catch { }
            return sessions;
        }
    }
}
