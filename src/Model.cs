using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace AgentTray
{
    internal enum Source { Claude, Codex, Grok, Antigravity, Cursor, Gemini }
    internal enum Status { Needs = 0, Working = 1, Idle = 2 }
    internal enum JumpKind { Terminal, CodexDesktop, GrokApp, ResumeInNewTab, AppWindow }

    internal static class Sources
    {
        public static readonly Source[] All = { Source.Claude, Source.Codex, Source.Grok, Source.Antigravity, Source.Cursor, Source.Gemini };

        /// <summary>Short name for chips and meta lines.</summary>
        public static string Name(Source s) => s.ToString();

        /// <summary>Product name for section headers and notifications.</summary>
        public static string App(Source s) => s == Source.Grok ? "Grok Bot" : s.ToString();

        public static int Older(Source s) => s switch
        {
            Source.Claude => ClaudeCollector.OlderCount,
            Source.Codex => CodexCollector.OlderCount,
            Source.Grok => GrokCollector.OlderCount,
            Source.Antigravity => AntigravityCollector.OlderCount,
            Source.Cursor => CursorCollector.OlderCount,
            Source.Gemini => GeminiCollector.OlderCount,
            _ => 0,
        };
    }

    internal sealed class Session
    {
        public string Key;            // stable id for seen/snooze/pin
        public Source Source;
        public string Title;
        public string Sub;            // meta line
        public string Cwd;
        public Status Status;
        public string Badge;          // short reason when Needs
        public DateTime LastActivityUtc;
        public bool Recent = true;    // inside the 24h window (always true for live terminals)
        public int Pid;               // terminal process, 0 if none
        public string ProviderId;     // claude session id / codex thread id / grok agent id
        public string TranscriptPath;
        public JumpKind Jump;
        public string ResumeCommand;
        public string PreviewFallback; // e.g. Grok's last entry text
        public string ConsoleTitle;    // raw console title of the terminal process (matches the WT tab name)
        public bool Pinned;
        public List<PreviewLine> DemoLines; // demo mode only
        public string App;             // AppWindow jumps: process name of the desktop app that owns the session
        public bool OpenFolder;        // AppWindow jumps: the app is VS Code based, so passing Cwd focuses that workspace's window

        /// <summary>The standalone Antigravity app and Gemini list their conversations as links in the sidebar, so the jump can open this one.</summary>
        public bool OpensConversation => Jump == JumpKind.AppWindow && (Source == Source.Antigravity || Source == Source.Gemini) && !OpenFolder && !string.IsNullOrEmpty(ProviderId);

        /// <summary>The part of a sidebar link's target that precedes the conversation id.</summary>
        public string ConversationLinkMarker => Source == Source.Gemini ? "/app/" : "/c/";

        public string JumpLabel => Jump switch
        {
            JumpKind.CodexDesktop => "在 Codex 打开",
            JumpKind.GrokApp => "在 Grok Bot 打开",
            JumpKind.AppWindow => OpensConversation ? $"在 {App} 里打开这条对话" : OpenFolder ? $"切到 {App} 里这个项目的窗口" : $"切到 {App} 窗口",
            JumpKind.ResumeInNewTab => "在新终端 resume",
            _ => "跳转到终端",
        };
    }

    /// <summary>Per-session user state: last seen activity, snooze, pins. Persisted to %APPDATA%\AgentTray\state.json.</summary>
    internal sealed class UserState
    {
        public Dictionary<string, long> Seen { get; set; } = new();       // key -> activity ms the user has seen
        public Dictionary<string, long> SnoozeUntil { get; set; } = new(); // key -> unix ms
        public HashSet<string> Pinned { get; set; } = new();
        public string Mode { get; set; } = "compact";
        public string View { get; set; } = "source";
        public long MuteUntil { get; set; }
        /// <summary>Plan usage strip; reading it means reading the AI tools' sign-in tokens, so it can be switched off.</summary>
        public bool ShowUsage { get; set; } = true;

        // A run narrowed to one directory (AGENTTRAY_ONLY) keeps its own file: what was seen there says nothing about the real sessions.
        private static string PathOf => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AgentTray",
            Program.Only == null ? "state.json" : "state-only.json");

        public static UserState Load()
        {
            try { return JsonSerializer.Deserialize<UserState>(File.ReadAllText(PathOf)) ?? new UserState(); }
            catch { return new UserState(); }
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PathOf));
                File.WriteAllText(PathOf, JsonSerializer.Serialize(this));
            }
            catch { }
        }

        public static long Ms(DateTime utc) => new DateTimeOffset(utc).ToUnixTimeMilliseconds();
        public static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        /// <summary>First sighting counts as seen, so only activity after the app starts can become "完成未看".</summary>
        public bool IsUnseen(Session s)
        {
            long act = Ms(s.LastActivityUtc);
            if (!Seen.TryGetValue(s.Key, out long seen)) { Seen[s.Key] = act; return false; }
            return act > seen + 1000;
        }

        public void MarkSeen(Session s) => Seen[s.Key] = Math.Max(Ms(s.LastActivityUtc), NowMs);

        public bool IsSnoozed(string key) => SnoozeUntil.TryGetValue(key, out long t) && t > NowMs;
    }

    internal static class Fmt
    {
        /// <summary>Stands in for "no idea when": anything this early is shown without a time.</summary>
        public static readonly DateTime UnknownTime = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public static string Ago(DateTime utc)
        {
            if (utc.Year < 2000) return "";
            var d = DateTime.UtcNow - utc;
            if (d.TotalSeconds < 60) return "刚刚";
            if (d.TotalMinutes < 60) return $"{(int)d.TotalMinutes} 分钟";
            if (d.TotalHours < 24) return $"{(int)d.TotalHours} 小时";
            return $"{(int)d.TotalDays} 天";
        }

        public static string ShortPath(string p)
        {
            if (string.IsNullOrEmpty(p)) return "";
            p = p.Replace(@"\\?\", "").TrimEnd('\\', '/');
            int i = p.LastIndexOfAny(new[] { '\\', '/' });
            return i >= 0 && i < p.Length - 1 ? p.Substring(i + 1) : p;
        }
    }
}
