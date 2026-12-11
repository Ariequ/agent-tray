// Usage readers ported from Orca's rate-limit fetchers (https://github.com/stablyai/orca, src/main/rate-limits/providers).
// Orca: Copyright (c) 2026 Lovecast Inc., released under the MIT License.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace AgentTray.Usage
{
    /// <summary>
    /// Direct usage readers, ported from Orca's fetchers (github.com/stablyai/orca, src/main/rate-limits/providers).
    /// Each returns null when the tool is not signed in on this machine, and throws ProviderException on failure.
    /// None of them refresh or write credentials: they only read what the tools themselves keep fresh.
    /// </summary>
    static class Fetchers
    {
        // ---------------- Claude ----------------

        public static ProviderUsage Claude()
        {
            string dir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            string path = Path.Combine(string.IsNullOrWhiteSpace(dir) ? Path.Combine(Http.Home, ".claude") : dir, ".credentials.json");
            if (!File.Exists(path)) return null;
            string token, plan;
            using (var cred = JsonDocument.Parse(File.ReadAllText(path)))
            {
                var oauth = Http.Obj(cred.RootElement, "claudeAiOauth");
                if (oauth == null) return null;
                token = Http.Str(oauth.Value, "accessToken");
                plan = Http.Str(oauth.Value, "subscriptionType");
            }
            if (string.IsNullOrEmpty(token)) return null;

            var req = new HttpRequestMessage(HttpMethod.Get, "https://api.anthropic.com/api/oauth/usage");
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
            req.Headers.TryAddWithoutValidation("anthropic-beta", "oauth-2025-04-20");
            req.Headers.TryAddWithoutValidation("User-Agent", "claude-code/2.1.0");
            using var doc = Http.SendJson(req, "Claude", "Claude 登录已过期，用一下 Claude Code 就会自动续期");
            var root = doc.RootElement;

            var usage = new ProviderUsage { Id = "claude", Name = "Claude", Plan = plan };
            if (root.TryGetProperty("limits", out var limits) && limits.ValueKind == JsonValueKind.Array)
            {
                foreach (var l in limits.EnumerateArray())
                {
                    double? pct = Http.Num(l, "percent");
                    if (pct == null) continue;
                    DateTimeOffset? reset = l.TryGetProperty("resets_at", out var r) ? Http.ParseTime(r) : null;
                    string kind = Http.Str(l, "kind") ?? "";
                    string model = null;
                    var scope = Http.Obj(l, "scope");
                    if (scope != null && Http.Obj(scope.Value, "model") is JsonElement m) model = Http.Str(m, "display_name");
                    string label; bool primary;
                    switch (kind)
                    {
                        case "session": label = "5 小时"; primary = true; break;
                        case "weekly_all": label = "每周"; primary = true; break;
                        case "weekly_scoped": label = "每周 · " + (model ?? "部分模型"); primary = false; break;
                        default: label = model != null ? $"{kind} · {model}" : kind; primary = false; break;
                    }
                    usage.Windows.Add(Http.Window(label, pct.Value, reset, primary));
                }
            }
            if (usage.Windows.Count == 0)
            {
                // Older response shape.
                void Add(string key, string label, bool primary)
                {
                    var w = Http.Obj(root, key);
                    double? pct = w.HasValue ? (Http.Num(w.Value, "utilization") ?? Http.Num(w.Value, "used_percentage")) : null;
                    if (pct == null) return;
                    DateTimeOffset? reset = w.Value.TryGetProperty("resets_at", out var r) ? Http.ParseTime(r) : null;
                    usage.Windows.Add(Http.Window(label, pct.Value, reset, primary));
                }
                Add("five_hour", "5 小时", true);
                Add("seven_day", "每周", true);
                Add("seven_day_opus", "每周 · Opus", false);
                Add("seven_day_sonnet", "每周 · Sonnet", false);
            }
            return usage;
        }

        // ---------------- Codex ----------------

        public static ProviderUsage Codex()
        {
            string home = Environment.GetEnvironmentVariable("CODEX_HOME");
            string path = Path.Combine(string.IsNullOrWhiteSpace(home) ? Path.Combine(Http.Home, ".codex") : home, "auth.json");
            if (!File.Exists(path)) return null;
            string token, account;
            using (var auth = JsonDocument.Parse(File.ReadAllText(path)))
            {
                var tokens = Http.Obj(auth.RootElement, "tokens");
                if (tokens == null) return null;   // API-key login has no ChatGPT plan usage
                token = Http.Str(tokens.Value, "access_token");
                account = Http.Str(tokens.Value, "account_id");
            }
            if (string.IsNullOrEmpty(token)) return null;

            var req = new HttpRequestMessage(HttpMethod.Get, "https://chatgpt.com/backend-api/wham/usage");
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
            if (account != null) req.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", account);
            req.Headers.TryAddWithoutValidation("User-Agent", "Orca");
            req.Headers.TryAddWithoutValidation("OpenAI-Beta", "codex-1");
            req.Headers.TryAddWithoutValidation("originator", "orca");
            using var doc = Http.SendJson(req, "Codex", "Codex 登录已过期，用一下 Codex 就会自动续期");
            var root = doc.RootElement;

            var usage = new ProviderUsage { Id = "codex", Name = "Codex", Plan = Http.Str(root, "plan_type") };
            AddCodexWindows(usage, Http.Obj(root, "rate_limit"), null, true);

            // Per-model or per-feature pools, when the plan has them.
            if (root.TryGetProperty("additional_rate_limits", out var extra) && extra.ValueKind == JsonValueKind.Array)
                foreach (var item in extra.EnumerateArray())
                {
                    string name = Http.Str(item, "limit_name") ?? Http.Str(item, "metered_feature") ?? Http.Str(item, "name") ?? "其他";
                    AddCodexWindows(usage, Http.Obj(item, "rate_limit"), name, false);
                }
            var review = Http.Obj(root, "code_review_rate_limit");
            if (review != null) AddCodexWindows(usage, review, "代码审查", false);

            // Workspace seat cap (business plans): blocks usage once reached, independent of the windows above.
            var spend = Http.Obj(root, "spend_control");
            var seat = spend.HasValue ? Http.Obj(spend.Value, "individual_limit") : null;
            if (seat != null && Http.Num(seat.Value, "used_percent") is double seatPct)
            {
                DateTimeOffset? reset = seat.Value.TryGetProperty("reset_at", out var r) ? Http.ParseTime(r) : null;
                usage.Windows.Add(Http.Window("工作区额度", seatPct, reset, false));
            }
            return usage;
        }

        static void AddCodexWindows(ProviderUsage usage, JsonElement? rateLimit, string prefix, bool primary)
        {
            if (rateLimit == null) return;
            foreach (var key in new[] { "primary_window", "secondary_window" })
            {
                var w = Http.Obj(rateLimit.Value, key);
                if (w == null || !(Http.Num(w.Value, "used_percent") is double pct)) continue;
                double? seconds = Http.Num(w.Value, "limit_window_seconds");
                string label = seconds is double s && s > 0 ? Http.WindowLabelFromSeconds(s) : (key == "primary_window" ? "主额度" : "次额度");
                if (prefix != null) label = prefix + " · " + label;
                DateTimeOffset? reset = w.Value.TryGetProperty("reset_at", out var r) ? Http.ParseTime(r) : null;
                usage.Windows.Add(Http.Window(label, pct, reset, primary));
            }
        }

        // ---------------- Cursor ----------------

        const string CursorOrigin = "https://cursor.com";

        public static ProviderUsage Cursor()
        {
            string userData = Path.Combine(Http.AppData, "Cursor");
            string db = Path.Combine(userData, "User", "globalStorage", "state.vscdb");
            string stored = StateDb.ReadItem(db, "cursorAuth/accessToken");
            if (string.IsNullOrEmpty(stored)) return null;
            const string prefix = "cursor-safe-storage:v1:";
            string jwt = stored;
            if (stored.StartsWith(prefix))
            {
                try { jwt = ChromiumSecrets.Decrypt(Convert.FromBase64String(stored.Substring(prefix.Length)), Path.Combine(userData, "Local State")); }
                catch { jwt = null; }
                if (jwt == null) throw new ProviderException("解不开 Cursor 的登录 token");
            }
            string subject;
            using (var payload = Http.JwtPayload(jwt))
            {
                if (payload == null) throw new ProviderException("Cursor 的登录 token 格式不对");
                subject = Http.Str(payload.RootElement, "sub");
                if (Http.Num(payload.RootElement, "exp") is double exp && DateTimeOffset.FromUnixTimeSeconds((long)exp) < DateTimeOffset.UtcNow)
                    throw new ProviderException("Cursor 登录已过期，打开一次 Cursor 就会续期");
            }
            if (string.IsNullOrEmpty(subject)) throw new ProviderException("Cursor 的登录 token 缺少账号信息");
            string cookie = "WorkosCursorSessionToken=" + Uri.EscapeDataString(subject) + "%3A%3A" + jwt;

            using var summary = CursorRequest("/api/usage-summary", cookie, post: false);
            var root = summary.RootElement;
            string plan = Http.Str(root, "membershipType");
            var usage = new ProviderUsage { Id = "cursor", Name = "Cursor", Plan = plan };
            if (root.TryGetProperty("isUnlimited", out var unl) && unl.ValueKind == JsonValueKind.True)
                return usage;

            var individual = Http.Obj(root, "individualUsage");
            DateTimeOffset? end = root.TryGetProperty("billingCycleEnd", out var e) ? Http.ParseTime(e) : null;
            var planPool = PreferEnabled(individual.HasValue ? Http.Obj(individual.Value, "plan") : null,
                                         individual.HasValue ? Http.Obj(individual.Value, "overall") : null);
            var planWindows = CursorPlanWindows(planPool, end);

            // Weekly / unified plans leave obsolete zeros in the summary; the current period has the real numbers.
            bool unified = plan != null && plan.StartsWith("unified_");
            if (unified || (planWindows.Count > 0 && planWindows.All(w => w.UsedPercent <= 0)))
            {
                try
                {
                    using var period = CursorRequest("/api/dashboard/get-current-period-usage", cookie, post: true);
                    var pr = period.RootElement;
                    DateTimeOffset? pEnd = pr.TryGetProperty("billingCycleEnd", out var pe) ? Http.ParseTime(pe) : null;
                    var periodWindows = CursorPlanWindows(Http.Obj(pr, "planUsage"), pEnd);
                    if (periodWindows.Count > 0) planWindows = periodWindows;
                }
                catch (ProviderException) { }
            }
            usage.Windows.AddRange(planWindows);

            var onDemand = individual.HasValue ? Http.Obj(individual.Value, "onDemand") : null;
            if (onDemand != null && onDemand.Value.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.True)
            {
                double? pct = PoolPercent(onDemand.Value);
                if (pct != null) usage.Windows.Add(Http.Window("按量付费", pct.Value, end, false));
            }
            return usage;
        }

        static JsonDocument CursorRequest(string path, string cookie, bool post)
        {
            var req = new HttpRequestMessage(post ? HttpMethod.Post : HttpMethod.Get, CursorOrigin + path);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            req.Headers.TryAddWithoutValidation("Origin", CursorOrigin);
            req.Headers.TryAddWithoutValidation("Referer", CursorOrigin + "/dashboard");
            req.Headers.TryAddWithoutValidation("Cookie", cookie);
            if (post) req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            return Http.SendJson(req, "Cursor", "Cursor 登录已失效，打开一次 Cursor 再试");
        }

        static JsonElement? PreferEnabled(JsonElement? primary, JsonElement? fallback)
        {
            bool Disabled(JsonElement? p) => p.HasValue && p.Value.TryGetProperty("enabled", out var v) && v.ValueKind == JsonValueKind.False;
            bool Enabled(JsonElement? p) => p.HasValue && p.Value.TryGetProperty("enabled", out var v) && v.ValueKind == JsonValueKind.True;
            return Disabled(primary) && Enabled(fallback) ? fallback : (primary ?? fallback);
        }

        static List<UsageWindow> CursorPlanWindows(JsonElement? pool, DateTimeOffset? end)
        {
            var list = new List<UsageWindow>();
            if (pool == null) return list;
            if (pool.Value.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.False) return list;
            if (Http.Num(pool.Value, "autoPercentUsed") is double auto) list.Add(Http.Window("Cursor 模型", auto, end, true));
            if (Http.Num(pool.Value, "apiPercentUsed") is double api) list.Add(Http.Window("其他模型（API）", api, end, false));
            if (list.Count == 0 && (Http.Num(pool.Value, "totalPercentUsed") ?? PoolPercent(pool.Value)) is double total)
                list.Add(Http.Window("套餐额度", total, end, true));
            return list;
        }

        static double? PoolPercent(JsonElement pool)
        {
            double? used = Http.Num(pool, "used"), limit = Http.Num(pool, "limit");
            if (used != null && limit is double l && l > 0) return used.Value / l * 100;
            return Http.Num(pool, "totalPercentUsed");
        }

        // ---------------- Antigravity ----------------

        public static ProviderUsage Antigravity()
        {
            string exe = FindExecutable("agy.exe", Path.Combine(Http.LocalAppData, "agy", "bin", "agy.exe"));
            if (exe == null) return null;
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetTempPath(),
            };
            foreach (var a in new[] { "-p", "/usage", "--output-format", "json", "--print-timeout", "20s" }) psi.ArgumentList.Add(a);
            psi.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";
            using var proc = Process.Start(psi);
            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(35000))
            {
                try { proc.Kill(true); } catch { }
                throw new ProviderException("Antigravity 命令行超时");
            }
            string output = stdout.Result;
            string json = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("{"));
            if (json == null)
            {
                string err = (stderr.Result ?? "").Trim();
                if (err.IndexOf("log", StringComparison.OrdinalIgnoreCase) >= 0 && err.IndexOf("in", StringComparison.OrdinalIgnoreCase) >= 0)
                    throw new ProviderException("Antigravity 没有登录，运行一次 agy 登录");
                throw new ProviderException("Antigravity 命令行没有返回用量");
            }
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (Http.Str(root, "status") != "SUCCESS")
                throw new ProviderException("Antigravity：" + (Http.Str(root, "response") ?? Http.Str(root, "error") ?? "查询失败").Trim());
            var command = Http.Obj(root, "command");
            var data = command.HasValue ? Http.Obj(command.Value, "data") : null;
            if (data == null || !data.Value.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array)
                throw new ProviderException("Antigravity 返回格式不认识");

            var usage = new ProviderUsage { Id = "antigravity", Name = "Antigravity" };
            foreach (var g in groups.EnumerateArray())
            {
                string group = Http.Str(g, "name");
                if (group == null || !g.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array) continue;
                var enabled = buckets.EnumerateArray().Where(b => !(b.TryGetProperty("disabled", out var d) && d.ValueKind == JsonValueKind.True)).ToList();
                foreach (var b in enabled)
                {
                    if (!(Http.Num(b, "remaining_fraction") is double frac)) continue;
                    string id = Http.Str(b, "id") ?? "";
                    string window = Http.Str(b, "window");
                    string label = PoolName(group);
                    if (enabled.Count > 1) label += window == "5h" ? " · 5 小时" : window == "weekly" ? " · 每周" : " · " + (Http.Str(b, "name") ?? window);
                    DateTimeOffset? reset = b.TryGetProperty("reset_time", out var r) ? Http.ParseTime(r) : null;
                    bool primary = id.StartsWith("gemini", StringComparison.OrdinalIgnoreCase);
                    usage.Windows.Add(Http.Window(label, Math.Round((1 - frac) * 100), reset, primary));
                }
            }
            // No Gemini pool (e.g. a plan with one shared pool): every pool counts.
            if (!usage.Windows.Any(w => w.Primary)) usage.Windows.ForEach(w => w.Primary = true);
            return usage;
        }

        public static string PoolName(string name) => name switch
        {
            "Gemini Models" => "Gemini 模型",
            "Claude and GPT models" => "Claude / GPT 模型",
            _ => name,
        };

        static string FindExecutable(string name, string preferred)
        {
            if (preferred != null && File.Exists(preferred)) return preferred;
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                try
                {
                    string p = Path.Combine(dir.Trim(), name);
                    if (File.Exists(p)) return p;
                }
                catch { }
            }
            return null;
        }

        // ---------------- DeepSeek ----------------

        public static ProviderUsage DeepSeek()
        {
            string key = Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY")?.Trim();
            if (string.IsNullOrEmpty(key)) key = OrcaSavedDeepSeekKey();
            if (string.IsNullOrEmpty(key)) return null;

            var req = new HttpRequestMessage(HttpMethod.Get, "https://api.deepseek.com/user/balance");
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var doc = Http.SendJson(req, "DeepSeek", "DeepSeek API key 无效");
            var usage = new ProviderUsage { Id = "deepseek", Name = "DeepSeek" };
            var parts = new List<string>();
            if (doc.RootElement.TryGetProperty("balance_infos", out var infos) && infos.ValueKind == JsonValueKind.Array)
                foreach (var b in infos.EnumerateArray())
                {
                    string cur = Http.Str(b, "currency") ?? "";
                    double total = Http.Num(b, "total_balance") ?? 0;
                    string sym = cur == "CNY" ? "¥" : cur == "USD" ? "$" : cur + " ";
                    parts.Add(sym + total.ToString("0.00", CultureInfo.InvariantCulture));
                }
            usage.BalanceText = parts.Count > 0 ? string.Join(" / ", parts) : "¥0.00";
            return usage;
        }

        /// <summary>The key saved in Orca's settings: "orca-deepseek-api-key:v1:encrypted:&lt;base64 safeStorage&gt;".</summary>
        static string OrcaSavedDeepSeekKey()
        {
            string path = Path.Combine(Http.Home, ".orca", "deepseek-api-key.enc");
            if (!File.Exists(path)) return null;
            string raw = File.ReadAllText(path).Trim();
            const string prefix = "orca-deepseek-api-key:v1:";
            if (!raw.StartsWith(prefix)) return null;
            string rest = raw.Substring(prefix.Length);
            int colon = rest.IndexOf(':');
            if (colon < 0) return null;
            string kind = rest.Substring(0, colon);
            byte[] payload = Convert.FromBase64String(rest.Substring(colon + 1));
            if (kind == "plaintext") return Encoding.UTF8.GetString(payload).Trim();
            try { return ChromiumSecrets.Decrypt(payload, Path.Combine(Http.AppData, "Orca", "Local State"))?.Trim(); }
            catch { throw new ProviderException("解不开 Orca 里保存的 DeepSeek key"); }
        }
    }
}
