using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentTray
{
    /// <summary>
    /// Google Antigravity keeps one summary row per conversation in ~/.gemini/&lt;app&gt;/conversation_summaries.db.
    /// The standalone app writes to "antigravity" and the IDE to "antigravity-ide"; both use the same schema.
    /// Everything is read-only; the daemon's token files in that folder are never touched.
    /// </summary>
    internal static class AntigravityCollector
    {
        private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini");
        private static readonly (string dir, string app, bool ide)[] Homes = { ("antigravity", "Antigravity", false), ("antigravity-ide", "Antigravity IDE", true) };
        private const long StepWaiting = 9; // CORTEX_STEP_STATUS_WAITING: the step is parked until the user approves it
        public static int OlderCount;

        public static List<Session> Collect()
        {
            var sessions = new List<Session>();
            int older = 0;
            long now = UserState.NowMs, day = now - 24L * 3600 * 1000, week = now - 7L * 24 * 3600 * 1000;
            foreach (var (dir, app, ide) in Homes)
            {
                string home = Path.Combine(Root, dir);
                string dbPath = Path.Combine(home, "conversation_summaries.db");
                if (!File.Exists(dbPath)) continue;
                List<object[]> rows;
                var kids = new Dictionary<string, (int count, int busy)>();
                using (var db = Sqlite.OpenReadOnly(dbPath))
                {
                    if (db == null) continue;
                    rows = db.Query("select conversation_id, coalesce(nullif(title,''), nullif(preview,'')), last_modified_time, workspace_uris, status from conversation_summaries where nesting_depth = 0 order by last_modified_time desc limit 60");
                    foreach (var r in db.Query("select parent_conversation_id, count(*), sum(case when status in ('CASCADE_RUN_STATUS_RUNNING','CASCADE_RUN_STATUS_BUSY') then 1 else 0 end) from conversation_summaries where nesting_depth > 0 group by 1"))
                        if (r[0] is string p) kids[p] = ((int)(r[1] as long? ?? 0), (int)(r[2] as long? ?? 0));
                }

                bool? alive = null;
                foreach (var r in rows)
                {
                    if (r[0] is not string id) continue;
                    long updated = ParseTime(r[2] as string);
                    if (updated <= week) continue;
                    string cwd = FirstFolder(r[3] as string);
                    string st = r[4] as string ?? "";
                    kids.TryGetValue(id, out var k);
                    bool running = st.EndsWith("_RUNNING") || st.EndsWith("_BUSY") || st.EndsWith("_CANCELING") || k.busy > 0;
                    // a crashed app leaves RUNNING behind, so an old RUNNING only counts while the app is still alive
                    if (running && now - updated > 10 * 60_000L) running = alive ??= Process.GetProcessesByName(app).Length > 0;
                    bool recent = running || updated > day;
                    if (!recent) older++;
                    string title = OneLine(r[1] as string);
                    var s = new Session
                    {
                        Key = "agy:" + id,
                        Source = Source.Antigravity,
                        ProviderId = id,
                        Title = title.Length > 0 ? title : cwd.Length > 0 ? Fmt.ShortPath(cwd) : "未命名对话",
                        Cwd = cwd,
                        TranscriptPath = Path.Combine(home, "conversations", id + ".db"),
                        LastActivityUtc = DateTimeOffset.FromUnixTimeMilliseconds(updated).UtcDateTime,
                        Recent = recent,
                        Jump = JumpKind.AppWindow,
                        App = app,
                        OpenFolder = ide,
                        Status = running ? Status.Working : Status.Idle,
                    };
                    if (running && LastStepStatus(s.TranscriptPath) == StepWaiting) { s.Status = Status.Needs; s.Badge = "等待确认"; }
                    s.Sub = app + (cwd.Length > 0 ? " · " + Fmt.ShortPath(cwd) : "") + (k.count > 0 ? $" · 含 {k.count} 个子任务" : "");
                    sessions.Add(s);
                }
            }
            OlderCount = older;
            return sessions;
        }

        /// <summary>"2026-11-30 13:02:54.0307228+00:00" → unix ms. Go may write up to 9 fractional digits; .NET parses 7.</summary>
        private static long ParseTime(string t)
        {
            if (string.IsNullOrEmpty(t)) return 0;
            t = Regex.Replace(t, @"(\.\d{7})\d+", "$1");
            return DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d.ToUnixTimeMilliseconds() : 0;
        }

        /// <summary>workspace_uris is a JSON array of file:// URIs; the first one is the project folder.</summary>
        private static string FirstFolder(string json)
        {
            if (string.IsNullOrEmpty(json)) return "";
            try
            {
                using var d = JsonDocument.Parse(json);
                if (d.RootElement.ValueKind != JsonValueKind.Array) return "";
                foreach (var e in d.RootElement.EnumerateArray())
                    if (e.ValueKind == JsonValueKind.String) return UriToPath(e.GetString());
            }
            catch { }
            return "";
        }

        public static string UriToPath(string uri)
        {
            if (string.IsNullOrEmpty(uri) || !uri.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return uri ?? "";
            try
            {
                string p = Uri.UnescapeDataString(uri.Substring(7)).TrimStart('/').Replace('/', '\\');
                if (p.Length > 1 && p[1] == ':') p = char.ToUpperInvariant(p[0]) + p.Substring(1);
                return p;
            }
            catch { return ""; }
        }

        private static string OneLine(string t)
        {
            t = (t ?? "").Trim();
            int nl = t.IndexOf('\n');
            if (nl >= 0) t = t.Substring(0, nl).Trim();
            return t.Length > 80 ? t.Substring(0, 80) : t;
        }

        private static long LastStepStatus(string convDb)
        {
            try
            {
                if (!File.Exists(convDb)) return -1;
                using var db = Sqlite.OpenReadOnly(convDb);
                var r = db?.Query("select status from steps order by idx desc limit 1");
                return r != null && r.Count > 0 && r[0][0] is long v ? v : -1;
            }
            catch { return -1; }
        }

        /// <summary>
        /// The message text lives in the search index's backing table: one row per chunk of steps, with the user's and the
        /// agent's text concatenated and a [[stepIndex, byteOffset], …] list saying where each step starts.
        /// </summary>
        public static void LoadPreview(Session s, List<PreviewLine> list)
        {
            if (s.TranscriptPath == null || !Regex.IsMatch(s.ProviderId ?? "", "^[0-9a-fA-F-]{8,64}$")) return;
            string dbPath = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(s.TranscriptPath)), "conversation_summaries.db");
            if (!File.Exists(dbPath)) return;
            List<object[]> rows;
            using (var db = Sqlite.OpenReadOnly(dbPath))
            {
                if (db == null) return;
                rows = db.Query($"select cast(c8 as text), cast(c9 as text), c13, c14 from conversations_fts_content where c0 = '{s.ProviderId}' and cast(c1 as integer) >= 0 order by cast(c1 as integer) desc limit 1");
            }
            if (rows.Count == 0) return;
            var steps = new List<(int idx, string who, string text)>();
            foreach (var (idx, text) in SplitSteps(rows[0][0] as string, rows[0][2] as string)) steps.Add((idx, "你", text));
            foreach (var (idx, text) in SplitSteps(rows[0][1] as string, rows[0][3] as string)) steps.Add((idx, "Antigravity", text));
            foreach (var (idx, who, text) in steps.OrderBy(x => x.idx))
                list.Add(new PreviewLine { Who = who, Text = text.Length > 400 ? text.Substring(0, 400) + "…" : text });
        }

        private static IEnumerable<(int idx, string text)> SplitSteps(string offsets, string body)
        {
            if (string.IsNullOrEmpty(offsets) || string.IsNullOrEmpty(body)) yield break;
            var marks = new List<(int idx, int off)>();
            try
            {
                using var d = JsonDocument.Parse(offsets);
                foreach (var e in d.RootElement.EnumerateArray())
                    if (e.ValueKind == JsonValueKind.Array && e.GetArrayLength() == 2) marks.Add((e[0].GetInt32(), e[1].GetInt32()));
            }
            catch { yield break; }
            byte[] bytes = Encoding.UTF8.GetBytes(body);
            for (int i = 0; i < marks.Count; i++)
            {
                int from = Math.Min(marks[i].off, bytes.Length), to = i + 1 < marks.Count ? Math.Min(marks[i + 1].off, bytes.Length) : bytes.Length;
                if (to <= from) continue;
                string text = Encoding.UTF8.GetString(bytes, from, to - from).Trim();
                if (text.Length > 0) yield return (marks[i].idx, text);
            }
        }
    }

    /// <summary>
    /// Cursor lists every agent/chat ("composer") in the composerHeaders table of its global state.vscdb. The header row has
    /// the title, the project folder and the unread / pending-approval flags; whether a reply is still being generated is in
    /// the composerData record. Only those fields are read: the record also holds encryption keys, which are left alone.
    /// </summary>
    internal static class CursorCollector
    {
        private static readonly string DbPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Cursor", "User", "globalStorage", "state.vscdb");
        public static int OlderCount;

        public static List<Session> Collect()
        {
            var sessions = new List<Session>();
            int older = 0;
            if (!File.Exists(DbPath)) { OlderCount = 0; return sessions; }
            long now = UserState.NowMs, day = now - 24L * 3600 * 1000, week = now - 7L * 24 * 3600 * 1000;
            using (var db = Sqlite.OpenReadOnly(DbPath))
            {
                if (db == null) { OlderCount = 0; return sessions; }
                var rows = db.Query("select composerId, t, value from (select composerId, value, max(coalesce(lastUpdatedAt,0), coalesce(checkpointAt,0), coalesce(createdAt,0)) as t from composerHeaders where coalesce(isArchived,0) = 0 and coalesce(isSubagent,0) = 0) " +
                                    $"where t > {week} order by t desc limit 60");
                foreach (var r in rows)
                {
                    if (r[0] is not string id || !Regex.IsMatch(id, "^[0-9a-fA-F-]{8,64}$")) continue;
                    long updated = r[1] as long? ?? 0;
                    var head = Tail.Parse(r[2] as string ?? "");
                    if (head == null) continue;
                    var h = head.Value;
                    string name = (h.Str("name") ?? "").Trim(), subtitle = (h.Str("subtitle") ?? "").Trim();
                    // empty composers are the blank "new chat" tabs Cursor creates on its own
                    if (Flag(h, "isDraft") || Flag(h, "isBestOfNSubcomposer") || Flag(h, "isEphemeral") || (name.Length == 0 && subtitle.Length == 0)) continue;
                    string cwd = (h.Obj("workspaceIdentifier")?.Obj("uri")?.Str("fsPath") ?? "").TrimEnd('\\', '/');
                    if (cwd.Length > 1 && cwd[1] == ':') cwd = char.ToUpperInvariant(cwd[0]) + cwd.Substring(1);
                    bool working = now - updated < 30 * 60_000L && IsGenerating(db, id);
                    bool recent = working || updated > day;
                    if (!recent) older++;
                    var s = new Session
                    {
                        Key = "cursor:" + id,
                        Source = Source.Cursor,
                        ProviderId = id,
                        Title = name.Length > 0 ? name : (subtitle.Length > 60 ? subtitle.Substring(0, 60) : subtitle),
                        Cwd = cwd,
                        LastActivityUtc = DateTimeOffset.FromUnixTimeMilliseconds(updated).UtcDateTime,
                        Recent = recent,
                        Jump = JumpKind.AppWindow,
                        App = "Cursor",
                        OpenFolder = cwd.Length > 0,
                        Status = working ? Status.Working : Status.Idle,
                        PreviewFallback = subtitle.Length > 0 ? subtitle : null,
                        Sub = "Cursor" + (cwd.Length > 0 ? " · " + Fmt.ShortPath(cwd) : ""),
                    };
                    if (Flag(h, "hasBlockingPendingActions")) { s.Status = Status.Needs; s.Badge = "等待确认"; }
                    else if (!working && Flag(h, "hasUnreadMessages")) { s.Status = Status.Needs; s.Badge = "有新回复"; }
                    sessions.Add(s);
                }
            }
            OlderCount = older;
            return sessions;
        }

        private static bool Flag(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

        /// <summary>status is none / completed / aborted at rest; anything else, or a non-empty generatingBubbleIds, means a reply is in flight.</summary>
        private static bool IsGenerating(Sqlite db, string id)
        {
            var r = db.Query($"select json_extract(cast(value as text), '$.status'), json_array_length(json_extract(cast(value as text), '$.generatingBubbleIds')) from cursorDiskKV where key = 'composerData:{id}'");
            if (r.Count == 0) return false;
            string status = r[0][0] as string ?? "";
            long generating = r[0][1] as long? ?? 0;
            return generating > 0 || !(status == "" || status == "none" || status == "completed" || status == "aborted");
        }
    }
}
