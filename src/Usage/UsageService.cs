using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace AgentTray.Usage
{
    /// <summary>One usage window, such as a 5-hour session, a weekly pool or a model bucket.</summary>
    public sealed class UsageWindow
    {
        public string Label;
        public double UsedPercent;
        public long? ResetsAt;          // unix ms
        public string ResetDescription;
        public bool Primary;            // counts toward the headline percentage
    }

    public sealed class ProviderUsage
    {
        public string Id;
        public string Name;
        public string Plan;
        public string Error;
        public List<UsageWindow> Windows = new List<UsageWindow>();
        public string BalanceText;      // prepaid balance, e.g. ¥40.98
        public DateTime UpdatedAt;
        public bool Stale;              // the latest attempt failed; values are from UpdatedAt

        public bool HasData => Windows.Count > 0 || BalanceText != null;

        /// <summary>Most-consumed primary window, as Orca's status bar picks it; -1 when none.</summary>
        public double HeadlinePercent
        {
            get
            {
                var primary = Windows.Where(w => w.Primary).ToList();
                return primary.Count == 0 ? -1 : primary.Max(w => Clamp(w.UsedPercent));
            }
        }

        public static double Clamp(double v) => Math.Max(0, Math.Min(100, v));
    }

    /// <summary>
    /// Plan usage for the AI tools signed in on this machine, read straight from each provider with the
    /// credentials those tools keep (ported from Orca's fetchers). Each provider has its own poll interval;
    /// a failed reading keeps the last good one, marked stale.
    /// </summary>
    public sealed class UsageService
    {
        sealed class Source
        {
            public string Id, Name;
            public TimeSpan Interval;
            public Func<ProviderUsage> Fetch;
            public DateTime LastAttempt = DateTime.MinValue;
            public DateTime BackoffUntil = DateTime.MinValue;
        }

        readonly List<Source> sources = new List<Source>
        {
            new Source { Id = "claude", Name = "Claude", Interval = TimeSpan.FromMinutes(2), Fetch = Fetchers.Claude },
            new Source { Id = "codex", Name = "Codex", Interval = TimeSpan.FromMinutes(2), Fetch = Fetchers.Codex },
            new Source { Id = "cursor", Name = "Cursor", Interval = TimeSpan.FromMinutes(3), Fetch = Fetchers.Cursor },
            new Source { Id = "antigravity", Name = "Antigravity", Interval = TimeSpan.FromMinutes(5), Fetch = Fetchers.Antigravity },
            new Source { Id = "deepseek", Name = "DeepSeek", Interval = TimeSpan.FromMinutes(10), Fetch = Fetchers.DeepSeek },
        };

        readonly Dictionary<string, ProviderUsage> latest = new Dictionary<string, ProviderUsage>();

        /// <summary>Providers worst first; balance-only ones trail.</summary>
        public List<ProviderUsage> Current
        {
            get
            {
                lock (latest)
                    return latest.Values
                        .OrderByDescending(x => x.HeadlinePercent >= 0 ? x.HeadlinePercent : (x.BalanceText != null ? -1 : -2))
                        .ToList();
            }
        }

        public async Task RefreshAsync(bool force)
        {
            var now = DateTime.Now;
            var due = sources.Where(s => force || (now - s.LastAttempt >= s.Interval && now >= s.BackoffUntil)).ToList();
            await Task.WhenAll(due.Select(s => Task.Run(() => Run(s))));
        }

        void Run(Source s)
        {
            s.LastAttempt = DateTime.Now;
            ProviderUsage result;
            try
            {
                result = s.Fetch();
                if (result == null)
                {
                    lock (latest) latest.Remove(s.Id);   // not signed in on this machine
                    return;
                }
                result.UpdatedAt = DateTime.Now;
            }
            catch (Exception ex)
            {
                var pe = ex as ProviderException;
                if (pe?.RetryAfter is TimeSpan wait) s.BackoffUntil = DateTime.Now + wait;
                string message = pe != null ? pe.Message : $"{s.Name} 读取失败：{ex.Message}";
                lock (latest)
                {
                    if (latest.TryGetValue(s.Id, out var prev) && prev.HasData)
                    {
                        prev.Stale = true;
                        prev.Error = message;
                    }
                    else latest[s.Id] = new ProviderUsage { Id = s.Id, Name = s.Name, Error = message, Stale = true };
                }
                return;
            }
            lock (latest) latest[s.Id] = result;
        }

        /// <summary>Fictional numbers for AGENTTRAY_DEMO screenshots.</summary>
        public static List<ProviderUsage> DemoData()
        {
            long In(double hours) => DateTimeOffset.Now.AddHours(hours).ToUnixTimeMilliseconds();
            UsageWindow W(string label, double pct, double hours, bool primary = true) =>
                new UsageWindow { Label = label, UsedPercent = pct, ResetsAt = In(hours), Primary = primary };
            var now = DateTime.Now;
            return new List<ProviderUsage>
            {
                new ProviderUsage { Id = "cursor", Name = "Cursor", Plan = "pro", UpdatedAt = now, Windows = { W("Cursor 模型", 86, 96), W("按量付费", 0, 400, false) } },
                new ProviderUsage { Id = "claude", Name = "Claude", Plan = "max", UpdatedAt = now, Windows = { W("5 小时", 42, 2.5), W("每周", 31, 70), W("每周 · Fable", 8, 70, false) } },
                new ProviderUsage { Id = "codex", Name = "Codex", Plan = "plus", UpdatedAt = now, Windows = { W("5 小时", 18, 3), W("每周", 27, 100) } },
                new ProviderUsage { Id = "antigravity", Name = "Antigravity", UpdatedAt = now, Windows = { W("Gemini 模型", 12, 120), W("Claude / GPT 模型", 35, 120, false) } },
                new ProviderUsage { Id = "deepseek", Name = "DeepSeek", UpdatedAt = now, BalanceText = "¥58.20" },
            };
        }
    }
}
