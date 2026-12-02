using System;
using System.Collections.Generic;

namespace AgentTray
{
    /// <summary>
    /// AGENTTRAY_DEMO=1 replaces every collector with fictional sessions, so screenshots and recordings never show real work.
    /// </summary>
    internal static class Demo
    {
        public static readonly bool Enabled = Environment.GetEnvironmentVariable("AGENTTRAY_DEMO") == "1";

        private static readonly DateTime Start = DateTime.UtcNow;

        private static Session Make(string key, Source src, string title, string sub, string cwd, Status st, string badge, double minutesAgo,
            JumpKind jump, int pid = 0, bool recent = true, params (string who, string text)[] lines)
        {
            var s = new Session
            {
                Key = "demo:" + key, Source = src, Title = title, Sub = sub, Cwd = cwd, Status = st, Badge = badge,
                LastActivityUtc = Start.AddMinutes(-minutesAgo), Jump = jump, Pid = pid, Recent = recent,
                ProviderId = Guid.NewGuid().ToString(),
                DemoLines = new List<PreviewLine>(),
            };
            if (src == Source.Claude) s.ResumeCommand = $"cd /d \"{cwd}\" && claude --resume {s.ProviderId}";
            else if (src == Source.Codex) s.ResumeCommand = $"codex resume {s.ProviderId}";
            if (jump == JumpKind.AppWindow) { s.App = src.ToString(); s.OpenFolder = src == Source.Cursor; }
            foreach (var (who, text) in lines) s.DemoLines.Add(new PreviewLine { Who = who, Text = text });
            return s;
        }

        public static List<Session> Sessions()
        {
            ClaudeCollector.OlderCount = 6; CodexCollector.OlderCount = 12; GrokCollector.OlderCount = 4; AntigravityCollector.OlderCount = 3; CursorCollector.OlderCount = 5;
            const string Shop = @"C:\dev\shop-web", Api = @"C:\dev\api-server", Docs = @"C:\dev\docs-site", Mobile = @"C:\dev\mobile-app";
            return new List<Session>
            {
                Make("c1", Source.Claude, "支付回调加幂等校验", "本机终端 · api-server", Api, Status.Needs, "等待确认", 3, JumpKind.Terminal, 101, true,
                    ("你", "支付回调偶尔会重复入账，加上幂等校验"),
                    ("Claude", "原因是网关超时后会重发回调，而 handler 没有按 transaction_id 去重。我加一张 processed_callbacks 表，入账前先查重。"),
                    ("工具", "Edit · Edit · Bash"),
                    ("Claude", "迁移脚本写好了，需要执行 `npm run migrate` 建表，等你确认。")),
                Make("c2", Source.Claude, "首页首屏慢排查", "本机终端 · shop-web", Shop, Status.Working, null, 0.2, JumpKind.Terminal, 102, true,
                    ("你", "首页首屏要 4 秒，查一下慢在哪"),
                    ("Claude", "先跑一次 Lighthouse，再看打包产物里哪些依赖最大。"),
                    ("工具", "Bash · Read · Grep")),
                Make("c3", Source.Claude, "升级到 React 19", "本机终端 · mobile-app", Mobile, Status.Working, null, 0.5, JumpKind.Terminal, 103, true,
                    ("你", "把 React 升到 19，修掉所有类型错误"),
                    ("工具", "Bash · Edit · Edit · Edit")),
                Make("c4", Source.Claude, "生成本周更新日志", "本机终端 · docs-site", Docs, Status.Needs, "完成未看", 6, JumpKind.Terminal, 104, true,
                    ("你", "生成本周发布的更新日志"),
                    ("Claude", "更新日志写好了，放在 CHANGELOG.md 顶部：新功能 5 项、修复 12 项，已按模块分组，破坏性变更单独列在最前面。")),
                Make("c5", Source.Claude, "修复登录页闪退", "已关闭 · mobile-app", Mobile, Status.Idle, null, 180, JumpKind.ResumeInNewTab, 0, true,
                    ("你", "iOS 上登录页偶发闪退"),
                    ("Claude", "是键盘弹出时重复挂载导致的，已修复并补了一个回归测试。")),

                Make("x1", Source.Codex, "接入 Stripe 订阅", "Codex 桌面版 · shop-web · 含 3 个子任务", Shop, Status.Working, null, 0.1, JumpKind.CodexDesktop, 0, true,
                    ("你", "接入 Stripe 订阅，支持月付和年付"),
                    ("Codex", "拆成三个子任务并行：后端 webhook、价格页、账单管理页。"),
                    ("工具", "exec · exec · apply_patch")),
                Make("x2", Source.Codex, "整理 API 文档", "Codex 桌面版 · api-server", Api, Status.Needs, "有新回复", 9, JumpKind.CodexDesktop, 0, true,
                    ("你", "把 /orders 相关接口的文档补全"),
                    ("Codex", "补完了 7 个接口的请求、响应示例和错误码。有两个接口的分页参数前后不一致，需要你决定统一成 cursor 还是 page。")),
                Make("x3", Source.Codex, "迁移 CI 到 GitHub Actions", "Codex CLI · api-server", Api, Status.Idle, null, 95, JumpKind.ResumeInNewTab, 0, true,
                    ("Codex", "流水线已迁移，平均构建时间从 11 分钟降到 6 分钟。")),

                Make("g1", Source.Grok, "竞品周报", "Grok Bot", "", Status.Needs, "2 未读", 14, JumpKind.GrokApp, 0, true,
                    ("竞品周报", "本周三家竞品都上了 AI 搜索；其中一家把免费额度砍半，社区反馈很差。详细对比表已整理好。")),
                Make("g2", Source.Grok, "社媒运营", "Grok Bot", "", Status.Idle, null, 70, JumpKind.GrokApp, 0, true,
                    ("社媒运营", "明天的三条推文草稿已排期，发布时间 9:00 / 13:00 / 20:00。")),
                Make("g3", Source.Grok, "论文速读", "Grok Bot", "", Status.Idle, null, 300, JumpKind.GrokApp, 0, true,
                    ("论文速读", "今天 arXiv 上和 agent 评测相关的论文有 4 篇，摘要已整理。")),

                Make("a1", Source.Antigravity, "重做搜索页筛选器", "Antigravity · shop-web · 含 2 个子任务", Shop, Status.Working, null, 0.3, JumpKind.AppWindow, 0, true,
                    ("你", "搜索页的筛选器改成多选，并且把选中的条件同步到 URL"),
                    ("Antigravity", "先改筛选状态的数据结构，再让浏览器子任务把多选、清空、刷新后恢复三条路径各跑一遍。")),
                Make("a2", Source.Antigravity, "对比三家图表库", "Antigravity", "", Status.Idle, null, 130, JumpKind.AppWindow, 0, true,
                    ("Antigravity", "结论：数据量在一万点以内选 A，要画布缩放和大数据量选 B。对比表和各自的最小示例都放进了文档。")),

                Make("u1", Source.Cursor, "订单导出支持 CSV", "Cursor · api-server", Api, Status.Needs, "完成未看", 4, JumpKind.AppWindow, 0, true,
                    ("Cursor", "Edited export.ts, orders.controller.ts, export.test.ts")),
                Make("u2", Source.Cursor, "给设置页补单元测试", "Cursor · mobile-app", Mobile, Status.Idle, null, 210, JumpKind.AppWindow, 0, true,
                    ("Cursor", "Edited settings.test.tsx")),

                Make("m1", Source.Gemini, "周末两天的杭州行程", "Gemini 桌面应用", "", Status.Idle, null, 40, JumpKind.AppWindow, 0, true,
                    ("周末两天的杭州行程", "Gemini 的对话存在云端，本机读不到正文，也看不出它是否还在生成。回车可以直接打开这条对话。")),
                Make("m2", Source.Gemini, "帮我解释这段正则", "Gemini 桌面应用", "", Status.Idle, null, 260, JumpKind.AppWindow, 0, true,
                    ("帮我解释这段正则", "Gemini 的对话存在云端，本机读不到正文，也看不出它是否还在生成。回车可以直接打开这条对话。")),
            };
        }
    }
}
