using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace AgentTray
{
    /// <summary>
    /// The Gemini desktop app is a shell around gemini.google.com: conversations live in the user's Google account and
    /// nothing about them is stored on disk. The only local trace is the app's own window, whose sidebar lists the recent
    /// conversations as links ending in /app/&lt;id&gt;. That list is read through UI Automation and remembered, because
    /// Chromium only exposes a page while its window is actually on screen: once another window covers Gemini the tree
    /// shrinks to the window frame. So the list is refreshed while Gemini is in front and served from the cache otherwise.
    ///
    /// What this cannot know: whether a reply is still being generated, and when a conversation was last used. The time
    /// shown is the moment this tool saw a conversation appear or move to the top; before that it is left blank.
    /// </summary>
    internal static class GeminiCollector
    {
        public const string App = "Gemini";
        public const int ShownRecent = 5;      // the top of the sidebar counts as "recent"; the rest sits under "older"
        private const int Keep = 30;
        public static int OlderCount;

        private sealed class Entry
        {
            public string Id { get; set; }
            public string Title { get; set; }
            public long ActiveMs { get; set; }  // 0 = never seen changing
        }

        private static readonly Regex Conversation = new(@"^https://gemini\.google\.com/(?:u/\d+/)?app/([0-9a-zA-Z_-]{6,})/?$", RegexOptions.Compiled);
        private static readonly string CachePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AgentTray", "gemini.json");
        private static readonly object Gate = new();
        private static List<Entry> _cache;
        private static long _nextReadMs;
        private static bool _wasInFront, _readOnce;

        public static List<Session> Collect()
        {
            lock (Gate)
            {
                _cache ??= LoadCache();
                long now = UserState.NowMs;
                bool inFront = string.Equals(Native.ForegroundProcessName(), App, StringComparison.OrdinalIgnoreCase);
                // The list only changes while the user is in Gemini, so that is when it is read: every few seconds while it is
                // in front, and once more as they leave. Also once at startup, and at a slow pace while nothing is cached yet,
                // in case the window happens to be visible. Otherwise Gemini is left alone.
                bool leaving = _wasInFront && !inFront;
                if (leaving || (now >= _nextReadMs && (inFront || !_readOnce || _cache.Count == 0)))
                {
                    _readOnce = true;
                    _nextReadMs = now + (inFront ? 5000 : 20000);
                    var seen = ReadSidebar();
                    if (seen != null && seen.Count > 0 && Merge(seen, now)) SaveCache();
                }
                _wasInFront = inFront;

                var sessions = new List<Session>();
                for (int i = 0; i < _cache.Count; i++)
                {
                    var e = _cache[i];
                    sessions.Add(new Session
                    {
                        Key = "gemini:" + e.Id,
                        Source = Source.Gemini,
                        ProviderId = e.Id,
                        Title = string.IsNullOrWhiteSpace(e.Title) ? "未命名对话" : e.Title,
                        Sub = "Gemini 桌面应用",
                        Cwd = "",
                        // unknown times still have to keep the sidebar's order when sorted, hence the descending placeholders
                        LastActivityUtc = e.ActiveMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(e.ActiveMs).UtcDateTime : Fmt.UnknownTime.AddSeconds(_cache.Count - i),
                        Recent = i < ShownRecent,
                        Jump = JumpKind.AppWindow,
                        App = App,
                        Status = Status.Idle,
                        PreviewFallback = "Gemini 的对话存在云端，本机读不到正文，也看不出它是否还在生成。回车可以直接打开这条对话。",
                    });
                }
                OlderCount = Math.Max(0, _cache.Count - ShownRecent);
                return sessions;
            }
        }

        /// <summary>Conversation links in sidebar order, or null when the window is missing or shows no page right now.</summary>
        private static List<(string id, string title)> ReadSidebar()
        {
            try
            {
                IntPtr win = Native.MainWindowOf(App);
                if (win == IntPtr.Zero) return null;
                var root = AutomationElement.FromHandle(win);
                if (root.Current.ClassName != "Chrome_WidgetWin_1") return null; // some other program that happens to be called Gemini
                var found = new List<(string, string)>();
                var ids = new HashSet<string>();
                var links = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink);
                foreach (AutomationElement a in root.FindAll(TreeScope.Descendants, links))
                {
                    if (!a.TryGetCurrentPattern(ValuePattern.Pattern, out object v)) continue;
                    var m = Conversation.Match(((ValuePattern)v).Current.Value ?? "");
                    if (!m.Success || !ids.Add(m.Groups[1].Value)) continue;
                    string title = (a.Current.Name ?? "").Trim();
                    found.Add((m.Groups[1].Value, title.Length > 80 ? title.Substring(0, 80) : title));
                }
                return found;
            }
            catch { return null; }
        }

        /// <summary>Replaces the cache with what the sidebar shows now, carrying the known times over. Returns true if anything changed.</summary>
        private static bool Merge(List<(string id, string title)> seen, long now)
        {
            var old = _cache.ToDictionary(e => e.Id);
            bool hadAny = _cache.Count > 0;
            string oldTop = hadAny ? _cache[0].Id : null;
            var next = new List<Entry>();
            foreach (var (id, title) in seen.Take(Keep))
            {
                old.TryGetValue(id, out var prev);
                long active = prev?.ActiveMs ?? 0;
                // a conversation that is new to us, or that has just taken the top spot, was used a moment ago;
                // the very first snapshot says nothing about when its conversations were used
                if (hadAny && (prev == null || (next.Count == 0 && id != oldTop))) active = now;
                next.Add(new Entry { Id = id, Title = title.Length > 0 ? title : prev?.Title ?? "", ActiveMs = active });
            }
            bool changed = next.Count != _cache.Count;
            for (int i = 0; i < next.Count && !changed; i++)
                changed = next[i].Id != _cache[i].Id || next[i].Title != _cache[i].Title || next[i].ActiveMs != _cache[i].ActiveMs;
            _cache = next;
            return changed;
        }

        private static List<Entry> LoadCache()
        {
            try { return JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(CachePath)) ?? new List<Entry>(); }
            catch { return new List<Entry>(); }
        }

        private static void SaveCache()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(CachePath));
                File.WriteAllText(CachePath, JsonSerializer.Serialize(_cache));
            }
            catch { }
        }
    }
}
