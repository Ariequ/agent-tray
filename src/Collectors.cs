using System;
using System.Collections.Generic;
using System.Globalization;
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
                    Title = OwnTitle(p.Pid, Native.ConsoleTitle(p.Pid)),
                    StartUtc = Native.ProcessStart(p.Pid) ?? DateTime.UtcNow,
                });
            }
            lock (OwnTitles)
                foreach (int gone in OwnTitles.Keys.Where(k => !byPid.ContainsKey(k)).ToList()) OwnTitles.Remove(gone);
            return result;
        }

        private static readonly Dictionary<int, string> OwnTitles = new();

        /// <summary>
        /// A jump, or the check whether a tab is in front, puts a marker in the console's title for a moment. That is not
        /// the program's title: taken as one it would show up as the session's name and, having no spinner in it, make a
        /// working session look finished. While the marker is on, the title the program last had stands.
        /// </summary>
        private static string OwnTitle(int pid, string title)
        {
            lock (OwnTitles)
            {
                if (title != null && title.StartsWith(Jumper.MarkerPrefix, StringComparison.Ordinal))
                    return OwnTitles.TryGetValue(pid, out string last) ? last : null;
                if (title != null) OwnTitles[pid] = title;
                return title;
            }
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

    /// <summary>
    /// Claude Code keeps one file per running process, ~/.claude/sessions/&lt;pid&gt;.json, naming the session that process has
    /// open right now (it follows /resume and /clear). This is the only exact process → session link: guessing from the
    /// folder and file times pairs a terminal with someone else's transcript as soon as two Claude processes share a
    /// folder, and the session it really has open then looks closed. The *.key files beside them are never read.
    /// </summary>
    internal static class ClaudeRegistry
    {
        internal sealed class Entry
        {
            public int Pid;
            public string SessionId, Cwd, Kind;
            public string Status;    // busy / idle / waiting, as the session itself reports it
            public long StatusAtMs;  // unix ms of when it entered that status, 0 if not recorded
            public long ProcStart;   // FILETIME of the process that wrote it, 0 if not recorded
            /// <summary>Stopped at a question only the user can answer (a permission prompt and the like).</summary>
            public bool Waiting => Status == "waiting";
            /// <summary>A terminal session, as opposed to Claude Code's background workers (bg, daemon, daemon-worker).</summary>
            public bool Interactive => Kind == null || Kind == "interactive";
        }

        private static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "sessions");
        private static readonly Dictionary<int, Entry> LastGood = new();

        /// <summary>What the process with this pid and start time has registered, or null if it registered nothing.</summary>
        public static Entry Of(int pid, DateTime? startUtc)
        {
            string path = Path.Combine(Dir, pid + ".json");
            Entry e;
            lock (LastGood)
            {
                if (!File.Exists(path)) { LastGood.Remove(pid); return null; }
                e = ReadFile(path);
                if (e != null) LastGood[pid] = e;
                else LastGood.TryGetValue(pid, out e);   // caught while being rewritten: keep what it said a moment ago
            }
            if (e == null || e.Pid != pid) return null;
            // a file left behind by an earlier process that had the same pid
            if (e.ProcStart != 0 && startUtc != null && Math.Abs((DateTime.FromFileTimeUtc(e.ProcStart) - startUtc.Value).TotalSeconds) > 2) return null;
            return e;
        }

        /// <summary>
        /// The most recently started running terminal session of Claude that has this session open, 0 if none.
        /// With <paramref name="anyKind"/> a background worker that has it open counts as well.
        /// </summary>
        public static int LivePidOf(string sessionId, bool anyKind = false)
        {
            if (string.IsNullOrEmpty(sessionId)) return 0;
            int best = 0; DateTime bestStart = DateTime.MinValue;
            try
            {
                var running = new HashSet<int>(Native.SnapshotProcesses().Where(p => p.Name.Equals("claude.exe", StringComparison.OrdinalIgnoreCase)).Select(p => p.Pid));
                foreach (string f in Directory.EnumerateFiles(Dir, "*.json"))
                {
                    if (!int.TryParse(Path.GetFileNameWithoutExtension(f), out int pid) || !running.Contains(pid)) continue;
                    DateTime? start = Native.ProcessStart(pid);
                    var e = Of(pid, start);
                    if (e == null || (!anyKind && !e.Interactive) || !string.Equals(e.SessionId, sessionId, StringComparison.OrdinalIgnoreCase)) continue;
                    if (best == 0 || (start ?? DateTime.MinValue) > bestStart) { best = pid; bestStart = start ?? DateTime.MinValue; }
                }
            }
            catch { }
            return best;
        }

        private static Entry ReadFile(string path)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var doc = JsonDocument.Parse(fs);
                var r = doc.RootElement;
                string id = r.Str("sessionId");
                if (string.IsNullOrEmpty(id)) return null;
                return new Entry
                {
                    Pid = (int)Num(r, "pid"),
                    SessionId = id.ToLowerInvariant(),
                    Cwd = r.Str("cwd"),
                    Kind = r.Str("kind"),
                    Status = r.Str("status"),
                    StatusAtMs = Num(r, "statusUpdatedAt"),
                    ProcStart = Num(r, "procStart"),
                };
            }
            catch { return null; }
        }

        private static long Num(JsonElement r, string name)
        {
            if (!r.TryGetProperty(name, out var v)) return 0;
            if (v.ValueKind == JsonValueKind.Number) return v.TryGetInt64(out long n) ? n : 0;
            return v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out long s) ? s : 0;
        }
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
                // `claude --resume` only finds a transcript from the directory its folder is named after. The first records
                // name another one when the session was moved to a different directory (see SessionMover) or was started
                // with the shell somewhere below the project, so the folder decides.
                if (facts.Cwd == null || !ProcessScan.NormPath(ProjectDirOf(facts.Cwd)).Equals(ProcessScan.NormPath(f.DirectoryName)))
                    facts.Cwd = DirOfProjectFolder(f.Directory.Name) ?? facts.Cwd;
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

        private static string Sanitized(string s) => Regex.Replace(s ?? "", "[^A-Za-z0-9]", "-");

        /// <summary>The folder Claude Code keeps the transcripts of sessions started in this directory in.</summary>
        internal static string ProjectDirOf(string cwd) => Path.Combine(ProjectsDir, Sanitized((cwd ?? "").TrimEnd('\\')));

        /// <summary>
        /// The directory a project folder belongs to. Its name is the directory with every character outside A-Z a-z 0-9
        /// turned into '-', which cannot be undone by itself, so the real directories are walked for one that turns into
        /// the same name. Null when there is none (deleted, or on a drive that is not there).
        /// </summary>
        private static string DirOfProjectFolder(string folder)
        {
            if (folder.Length < 2 || !char.IsLetter(folder[0]) || folder[1] != '-') return null;   // "E:" → "E-"
            string root = folder[0] + ":\\";
            try { return Directory.Exists(root) ? Descend(root, folder.Substring(2), 0) : null; }
            catch { return null; }
        }

        /// <summary><paramref name="rest"/> is what is left of the folder name: empty, or '-' (the backslash) and the next names.</summary>
        private static string Descend(string dir, string rest, int depth)
        {
            if (rest.Length == 0) return dir;
            if (depth > 32) return null;
            List<string> subs;
            try { subs = Directory.EnumerateDirectories(dir).ToList(); } catch { return null; }
            foreach (string sub in subs)
            {
                string part = "-" + Sanitized(Path.GetFileName(sub));
                if (!rest.StartsWith(part, StringComparison.OrdinalIgnoreCase)) continue;
                string left = rest.Substring(part.Length);
                if (left.Length != 0 && left[0] != '-') continue;
                string hit = Descend(sub, left, depth + 1);
                if (hit != null) return hit;
            }
            return null;
        }

        internal static FileInfo Transcript(string sessionId) => TranscriptOf(sessionId);

        internal static string TitleOf(FileInfo transcript)
        {
            var facts = Facts(transcript);
            return BestTitle(facts.Custom, facts, facts.Cwd ?? "");
        }

        private static readonly Dictionary<string, string> PathById = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, DateTime> SearchedAt = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The transcript of a session id. It lives in the folder of the directory the session was started in, which is
        /// not always where the process is now, so every project folder is searched when the likely ones miss.
        /// A brand-new session has no transcript until its first message.
        /// </summary>
        private static FileInfo TranscriptOf(string sessionId, params string[] cwds)
        {
            lock (PathById)
            {
                if (PathById.TryGetValue(sessionId, out string known) && File.Exists(known)) return new FileInfo(known);
                string found = null;
                foreach (string cwd in cwds)
                {
                    if (string.IsNullOrEmpty(cwd)) continue;
                    string f = Path.Combine(ProjectDirOf(cwd), sessionId + ".jsonl");
                    if (File.Exists(f)) { found = f; break; }
                }
                if (found == null && (!SearchedAt.TryGetValue(sessionId, out DateTime at) || (DateTime.UtcNow - at).TotalSeconds > 15))
                {
                    SearchedAt[sessionId] = DateTime.UtcNow;
                    try
                    {
                        foreach (string d in Directory.EnumerateDirectories(ProjectsDir))
                        {
                            string f = Path.Combine(d, sessionId + ".jsonl");
                            if (File.Exists(f)) { found = f; break; }
                        }
                    }
                    catch { }
                }
                if (found == null) return null;
                PathById[sessionId] = found;
                return new FileInfo(found);
            }
        }

        public static List<Session> Collect(List<ProcInfo> procs)
        {
            var sessions = new List<Session>();
            var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            DateTime weekAgo = DateTime.UtcNow.AddDays(-7), dayAgo = DateTime.UtcNow.AddDays(-1);
            // What Claude Code itself says each process has open. Processes it registered as background workers are not
            // terminals to jump to, and must not take a transcript away from the terminal that owns it.
            var registered = new Dictionary<int, FileInfo>();   // pid → its transcript, null while the session has none yet
            var entries = new Dictionary<int, ClaudeRegistry.Entry>();
            var terminals = new List<ProcInfo>();
            foreach (var p in procs.Where(p => p.Name == "claude.exe"))
            {
                var e = ClaudeRegistry.Of(p.Pid, p.StartUtc);
                if (e != null && !e.Interactive) continue;
                terminals.Add(p);
                if (e == null) continue;
                entries[p.Pid] = e;
                var f = TranscriptOf(e.SessionId, e.Cwd, p.Cwd);
                registered[p.Pid] = f;
                if (f != null) claimed.Add(f.FullName);   // claimed up front, so no guess below can take it
            }
            foreach (var group in terminals.GroupBy(p => ProcessScan.NormPath(p.Cwd)))
            {
                var ps = group.Select(p => (p, working: IsWorking(p.Title)))
                              .OrderByDescending(x => x.working).ThenByDescending(x => x.p.StartUtc).ToList();
                string dir = ProjectDirOf(group.First().Cwd);
                var assigned = new FileInfo[ps.Count];
                var known = new bool[ps.Count];   // the session is known exactly, even if it has no transcript yet
                // 1. the registry: exact
                for (int i = 0; i < ps.Count; i++)
                    if (registered.TryGetValue(ps[i].p.Pid, out var f)) { known[i] = true; assigned[i] = f; }
                // 2. a Claude Code too old to register: --resume <id> on the command line
                for (int i = 0; i < ps.Count; i++)
                {
                    if (known[i]) continue;
                    string rid = ResumeIdFromCmd(ps[i].p.Cmd);
                    if (rid == null) continue;
                    var f = new FileInfo(Path.Combine(dir, rid + ".jsonl"));
                    if (f.Exists) { assigned[i] = f; claimed.Add(f.FullName); known[i] = true; }
                }
                // 3. still unknown: guess the newest transcript of this folder that nobody has. Only interactive transcripts
                //    can belong to a terminal; automation (claude -p) writes sdk-cli ones into the same folder.
                if (known.Contains(false))
                {
                    var pool = Directory.Exists(dir)
                        ? new DirectoryInfo(dir).GetFiles("*.jsonl").Where(f => f.LastWriteTimeUtc > weekAgo).OrderByDescending(f => f.LastWriteTimeUtc).Where(f => Facts(f).Interactive).ToList()
                        : new List<FileInfo>();
                    for (int i = 0; i < ps.Count; i++)
                    {
                        if (known[i]) continue;
                        var f = pool.FirstOrDefault(x => !claimed.Contains(x.FullName));
                        if (f != null) { assigned[i] = f; claimed.Add(f.FullName); }
                    }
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
                    // Stopped at a permission prompt: the session says so itself, and since when. The transcript cannot be
                    // asked: the step being asked about is only written there once it has been answered. Reading the
                    // transcript stays as the fallback for a Claude Code that does not report its status.
                    // When it last said something. Not the transcript's write time: after a turn Claude Code keeps writing
                    // there (the "while you were away" recap ~3 minutes later, hook and attachment records, rewrites), and
                    // each write looked like a new reply that went unseen, so already-read sessions were announced again
                    // minutes or hours late. The session's own idle time is exact; else the last real message's timestamp.
                    entries.TryGetValue(p.Pid, out var reg);
                    if (!working)
                    {
                        if (reg?.Status == "idle" && reg.StatusAtMs > 0) s.LastActivityUtc = DateTimeOffset.FromUnixTimeMilliseconds(reg.StatusAtMs).UtcDateTime;
                        else if (file != null && LastTalkUtc(file.FullName) is DateTime talk) s.LastActivityUtc = talk;
                    }
                    if (reg != null && reg.Waiting)
                    {
                        s.Status = Status.Needs; s.Badge = "等待确认";
                        if (reg.StatusAtMs > 0) s.LastActivityUtc = DateTimeOffset.FromUnixTimeMilliseconds(reg.StatusAtMs).UtcDateTime;
                    }
                    else if (!working && reg?.Status == null && file != null && PendingToolUse(file.FullName)) { s.Status = Status.Needs; s.Badge = "等待确认"; }
                    sessions.Add(s);
                }
            }

            // The same session open in two terminals: both write to one transcript, so say so on each of them.
            foreach (var twice in sessions.Where(s => s.ProviderId != null).GroupBy(s => s.ProviderId).Where(g => g.Count() > 1))
                foreach (var s in twice) s.Sub += " · 同一会话开了 " + twice.Count() + " 处";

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
        /// <summary>Timestamp of the last user or assistant message of the main conversation, null if none is near the end.</summary>
        private static DateTime? LastTalkUtc(string path)
        {
            var lines = Tail.Lines(path, 256 * 1024);
            for (int i = lines.Count - 1; i >= 0; i--)
            {
                var e = Tail.Parse(lines[i]);
                if (e == null) continue;
                string type = e.Value.Str("type");
                if (type != "user" && type != "assistant") continue;
                if (e.Value.Obj("isSidechain")?.ValueKind == JsonValueKind.True) continue;
                if (DateTime.TryParse(e.Value.Str("timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t))
                    return t;
            }
            return null;
        }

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
