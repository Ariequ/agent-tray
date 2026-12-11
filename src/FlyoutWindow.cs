using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace AgentTray
{
    internal sealed class FlyoutWindow : Window
    {
        // palette (Windows 11 dark)
        private static readonly Brush BgBrush = B("#202020"), Line = B("#2E2E2E"), Border1 = B("#3A3A3A"), Surface = B("#2B2B2B"),
            RowSel = B("#2C2C2C"), RowSelLine = B("#444444"), Text1 = B("#FFFFFF"), Text2 = B("#C5C5C5"), Text3 = B("#9E9E9E"),
            Orange = B("#FFB45C"), OrangeText = B("#FFD29C"), OrangeInk = B("#1A1206"), Blue = B("#6CCBFF"), Accent = B("#60CDFF"),
            AccentInk = B("#001A28"), Gray = B("#8A8A8A"), Footer = B("#1C1C1C"), Btn = B("#2D2D2D"), BtnLine = B("#454545"), Hover = B("#333333");

        private readonly TrayApp _tray;
        private string _mode = "compact";
        private string _filter = "all";
        private readonly HashSet<Source> _off = new();
        private bool _showOlder;
        private string _selectedKey;
        private Session _previewing;
        private bool _menuOpen;
        private string _lastSignature, _lastViewKey;
        private readonly List<string> _rowKeys = new();
        private readonly Dictionary<string, FrameworkElement> _rowElems = new();

        private readonly DockPanel _dock = new();
        private readonly StackPanel _header = new() { Orientation = Orientation.Horizontal };
        private readonly Grid _top = new();
        private readonly Border _usageBar = new();
        private readonly TextBox _search;
        private readonly StackPanel _list = new() { Margin = new Thickness(6, 0, 6, 8) };
        private readonly ScrollViewer _scroll;
        private readonly Border _footer = new();
        private readonly Grid _body = new();

        public FlyoutWindow(TrayApp tray)
        {
            _tray = tray;
            _mode = tray.State.Mode == "expanded" ? "expanded" : "compact";
            WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
            ShowInTaskbar = false; Topmost = true; ResizeMode = ResizeMode.NoResize; Width = 400;
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
            UseLayoutRounding = true; SnapsToDevicePixels = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

            _search = new TextBox
            {
                Background = Brushes.Transparent, Foreground = Text1, BorderThickness = new Thickness(0), CaretBrush = Text1,
                FontSize = 13, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(0),
            };
            _search.TextChanged += (s, e) => Refresh(true);
            _scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _list, Focusable = false };

            _body.Children.Add(_scroll);
            DockPanel.SetDock(_header, Dock.Top);
            DockPanel.SetDock(_usageBar, Dock.Top);
            DockPanel.SetDock(_top, Dock.Top);
            DockPanel.SetDock(_footer, Dock.Bottom);
            _dock.Children.Add(_header);
            _dock.Children.Add(_usageBar);
            _dock.Children.Add(_top);
            _dock.Children.Add(_footer);
            _dock.Children.Add(_body);
            Content = new Border { CornerRadius = new CornerRadius(8), Background = BgBrush, BorderBrush = Border1, BorderThickness = new Thickness(1), Child = _dock, ClipToBounds = true };

            PreviewKeyDown += OnKey;
            Deactivated += (s, e) => { if (!_menuOpen) Hide(); };
            SizeChanged += (s, e) => Reposition();
        }

        // ---------- show / layout ----------
        public void ShowAt(string mode)
        {
            _previewing = null;
            SetMode(mode, save: false);
            _search.Text = "";
            Refresh(true);
            Show();
            Activate();
            if (!IsActive)
            {
                var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                Native.BringToFront(hwnd);
                Activate();
            }
            Reposition();
            if (_mode == "expanded") _search.Focus(); else Focus();
        }

        private void SetMode(string mode, bool save = true)
        {
            _mode = mode == "expanded" ? "expanded" : "compact";
            if (_mode == "expanded") { SizeToContent = SizeToContent.Manual; Height = 720; }
            else { SizeToContent = SizeToContent.Height; MaxHeight = 620; }
            if (save) { _tray.State.Mode = _mode; _tray.State.Save(); }
        }

        private void Reposition()
        {
            var wa = SystemParameters.WorkArea;
            Left = wa.Right - Width - 12;
            Top = wa.Bottom - ActualHeight - 12;
        }

        // ---------- data shaping ----------
        private IEnumerable<Session> All => _tray.Sessions;

        private static int Rank(Status s) => (int)s;

        private IEnumerable<Session> Order(IEnumerable<Session> xs) =>
            xs.OrderByDescending(s => s.Pinned).ThenBy(s => Rank(s.Status)).ThenByDescending(s => s.Pid > 0).ThenByDescending(s => s.LastActivityUtc);

        private bool Matches(Session s)
        {
            if (_off.Contains(s.Source)) return false;
            if (!_showOlder && !s.Recent) return false;
            if (_filter != "all" && s.Status.ToString().ToLowerInvariant() != _filter) return false;
            string q = _search.Text.Trim();
            if (q.Length == 0) return true;
            string hay = $"{s.Title} {s.Sub} {s.Cwd} {s.Source}";
            return hay.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private string Signature()
        {
            var sb = new StringBuilder();
            sb.Append(_mode).Append('|').Append(_tray.State.View).Append('|').Append(_filter).Append('|').Append(string.Join(",", _off))
              .Append('|').Append(_showOlder).Append('|').Append(_search.Text).Append('|').Append(_selectedKey).Append('|').Append(_previewing?.Key);
            foreach (var u in _tray.UsageList) sb.Append(u.Id).Append(u.HeadlinePercent).Append(u.BalanceText).Append(u.Stale).Append(u.UpdatedAt.Ticks);
            foreach (var s in All) sb.Append(s.Key).Append(s.Status).Append(s.Badge).Append(s.Title).Append(s.Sub).Append(Fmt.Ago(s.LastActivityUtc)).Append(s.Pinned).Append(s.Recent);
            return sb.ToString();
        }

        public void Refresh(bool force = false)
        {
            if (!IsVisible && !force) return;
            string sig = Signature();
            if (!force && sig == _lastSignature) return;
            _lastSignature = sig;
            string viewKey = $"{_mode}|{_tray.State.View}|{_filter}|{string.Join(",", _off)}|{_showOlder}|{_search.Text}";
            double offset = viewKey == _lastViewKey ? _scroll.VerticalOffset : 0;
            _lastViewKey = viewKey;
            BuildHeader();
            BuildUsage();
            BuildTop();
            BuildFooter();
            if (_previewing != null) { BuildPreview(); return; }
            _body.Children.Clear(); _body.Children.Add(_scroll);
            if (_mode == "compact") BuildCompactList(); else BuildExpandedList();
            _scroll.ScrollToVerticalOffset(offset);
        }

        // ---------- header / top / footer ----------
        private void BuildHeader()
        {
            _header.Children.Clear();
            _header.Margin = new Thickness(16, 12, 8, 10);
            int needs = All.Count(s => s.Status == Status.Needs && s.Recent), working = All.Count(s => s.Status == Status.Working), idle = All.Count(s => s.Status == Status.Idle && s.Recent);
            var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (_mode == "compact")
            {
                left.Children.Add(Counter(Status.Needs, needs, "需要你"));
                left.Children.Add(Counter(Status.Working, working, "工作中"));
                left.Children.Add(Counter(Status.Idle, idle, "空闲"));
            }
            else left.Children.Add(T("Agents", 15, Text1, FontWeights.SemiBold));
            var grid = new Grid { Width = 374 };
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.Children.Add(left);
            var right = new StackPanel { Orientation = Orientation.Horizontal };
            right.Children.Add(Pill("本机", true));
            right.Children.Add(IconButton(_mode == "compact" ? "M9.5 2.5h4v4M13.5 2.5L9 7M6.5 13.5h-4v-4M2.5 13.5L7 9" : "M13.5 6.5h-4v-4M9.5 6.5L14 2M2.5 9.5h4v4M6.5 9.5L2 14",
                _mode == "compact" ? "展开 (Tab)" : "简要 (Tab)", () => ToggleMode()));
            Grid.SetColumn(right, 1);
            grid.Children.Add(right);
            _header.Children.Add(grid);
        }

        // ---------- plan usage strip ----------
        private static readonly Brush UsageFull = B("#FF7A70");

        private void BuildUsage()
        {
            var list = _tray.UsageList.Where(p => p.HasData || p.Error != null).ToList();
            if (list.Count == 0 || _previewing != null) { _usageBar.Visibility = Visibility.Collapsed; _usageBar.Child = null; return; }
            _usageBar.Visibility = Visibility.Visible;
            _usageBar.Margin = new Thickness(16, 0, 12, 10);
            var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
            var label = T("额度", 12, Text3); label.VerticalAlignment = VerticalAlignment.Center; label.Margin = new Thickness(0, 0, 10, 0);
            wrap.Children.Add(label);
            foreach (var p in list)
            {
                var chip = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 12, 2), Background = Brushes.Transparent, Opacity = p.Stale ? 0.5 : 1 };
                chip.Children.Add(UsageMark(p.Id, 16));
                double pct = p.HeadlinePercent;
                string text = pct >= 0 ? $"{Math.Round(pct)}%" : p.BalanceText ?? "—";
                Brush color = pct >= 99.5 ? UsageFull : pct >= 80 ? Orange : Text1;
                var v = T(text, 12, color, FontWeights.SemiBold); v.Margin = new Thickness(5, 0, 0, 0); v.VerticalAlignment = VerticalAlignment.Center;
                chip.Children.Add(v);
                chip.ToolTip = UsageTooltip(p);
                ToolTipService.SetInitialShowDelay(chip, 200);
                ToolTipService.SetShowDuration(chip, 60000);
                wrap.Children.Add(chip);
            }
            _usageBar.Child = wrap;
        }

        private static object UsageTooltip(Usage.ProviderUsage p)
        {
            var sp = new StackPanel { MinWidth = 200 };
            sp.Children.Add(new TextBlock { Text = p.Name + (string.IsNullOrEmpty(p.Plan) ? "" : "  ·  " + p.Plan), FontWeight = FontWeights.SemiBold });
            if (p.UpdatedAt != default) sp.Children.Add(new TextBlock { Text = $"{p.UpdatedAt:HH:mm} 更新", Foreground = Brushes.Gray, FontSize = 11, Margin = new Thickness(0, 0, 0, 4) });
            foreach (var w in p.Windows)
            {
                var line = new TextBlock();
                line.Inlines.Add(new System.Windows.Documents.Run($"{w.Label}：{Math.Round(Usage.ProviderUsage.Clamp(w.UsedPercent))}%"));
                string reset = UsageReset(w);
                if (reset != null) line.Inlines.Add(new System.Windows.Documents.Run($"    {reset} 重置") { Foreground = Brushes.Gray });
                sp.Children.Add(line);
            }
            if (p.BalanceText != null) sp.Children.Add(new TextBlock { Text = "余额：" + p.BalanceText });
            if (!string.IsNullOrEmpty(p.Error))
            {
                string note = p.HasData && p.UpdatedAt != default ? $"{p.Error}（显示的是 {p.UpdatedAt:HH:mm} 的数据）" : p.Error;
                sp.Children.Add(new TextBlock { Text = note, Foreground = Brushes.IndianRed, TextWrapping = TextWrapping.Wrap, MaxWidth = 320, Margin = new Thickness(0, 4, 0, 0) });
            }
            return sp;
        }

        /// <summary>今天 11:20 / 明天 00:50 / 周日 11:00 / 12月14日</summary>
        private static string UsageReset(Usage.UsageWindow w)
        {
            if (!(w.ResetsAt is long ms) || ms <= 0) return w.ResetDescription;
            var at = DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime;
            int days = (at.Date - DateTime.Today).Days;
            if (days <= 0) return "今天 " + at.ToString("HH:mm");
            if (days == 1) return "明天 " + at.ToString("HH:mm");
            if (days < 7) return "周" + "日一二三四五六"[(int)at.DayOfWeek] + " " + at.ToString("HH:mm");
            return at.ToString("M月d日");
        }

        private static FrameworkElement UsageMark(string provider, double size)
        {
            Source? src = provider switch
            {
                "claude" => Source.Claude, "codex" => Source.Codex, "antigravity" => Source.Antigravity,
                "cursor" => Source.Cursor, "gemini" => Source.Gemini, "grok" => Source.Grok, _ => null,
            };
            if (src != null) return Mark(src.Value, size);
            (string text, string bg, string fg) = provider == "deepseek" ? ("D", "#4D6BFE", "#FFFFFF") : (provider.Substring(0, 1).ToUpperInvariant(), "#3A3A3A", "#F2F2F2");
            var t = T(text, 9, B(fg), FontWeights.Bold);
            t.HorizontalAlignment = HorizontalAlignment.Center;
            return new Border { Width = size, Height = size, CornerRadius = new CornerRadius(5), Background = B(bg), BorderBrush = B(bg), BorderThickness = new Thickness(1), Child = t, VerticalAlignment = VerticalAlignment.Center };
        }

        private void BuildTop()
        {
            _top.Children.Clear();
            _top.RowDefinitions.Clear();
            if (_mode == "compact" || _previewing != null) { _top.Visibility = Visibility.Collapsed; return; }
            _top.Visibility = Visibility.Visible;
            var stack = new StackPanel { Margin = new Thickness(12, 0, 12, 8) };

            var segs = new UniformGrid { Columns = 3, Margin = new Thickness(0, 0, 0, 10) };
            foreach (var (st, key, label) in new[] { (Status.Needs, "needs", "需要你"), (Status.Working, "working", "工作中"), (Status.Idle, "idle", "空闲") })
            {
                int c = All.Count(s => s.Status == st && (s.Recent || _showOlder) && !_off.Contains(s.Source));
                bool on = _filter == key;
                var inner = new StackPanel();
                var lab = new StackPanel { Orientation = Orientation.Horizontal };
                lab.Children.Add(Glyph(st, c > 0)); lab.Children.Add(T(" " + label, 12, Text2));
                inner.Children.Add(lab);
                inner.Children.Add(T(c.ToString(), 22, st == Status.Needs ? Orange : st == Status.Working ? Blue : Text1, FontWeights.SemiBold));
                var b = Clickable(inner, () => { _filter = on ? "all" : key; Refresh(true); }, on ? B("#333333") : B("#272727"), on ? (st == Status.Needs ? Orange : st == Status.Working ? Blue : Text1) : B("#333333"));
                b.Margin = new Thickness(0, 0, key == "idle" ? 0 : 6, 0); b.Padding = new Thickness(10, 8, 10, 8);
                segs.Children.Add(b);
            }
            stack.Children.Add(segs);

            var box = new Border { Height = 34, CornerRadius = new CornerRadius(4), Background = Surface, BorderBrush = Border1, BorderThickness = new Thickness(1, 1, 1, 1), Padding = new Thickness(10, 0, 10, 0) };
            var sg = new Grid();
            sg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            sg.ColumnDefinitions.Add(new ColumnDefinition());
            var icon = PathIcon("M7 2.5a4.5 4.5 0 1 1 0 9 4.5 4.5 0 0 1 0-9zM10.4 10.4L14 14", Text2, 14);
            icon.Margin = new Thickness(0, 0, 8, 0);
            sg.Children.Add(icon);
            var hint = T("搜索标题、项目、目录…", 13, B("#8F8F8F"));
            hint.IsHitTestVisible = false; hint.VerticalAlignment = VerticalAlignment.Center;
            hint.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            _search.TextChanged -= HintToggle; _search.TextChanged += HintToggle;
            _hint = hint;
            Grid.SetColumn(hint, 1); Grid.SetColumn(_search, 1);
            if (_search.Parent is Panel old) old.Children.Remove(_search);
            sg.Children.Add(hint); sg.Children.Add(_search);
            box.Child = sg;
            stack.Children.Add(box);

            var chips = new DockPanel { Margin = new Thickness(0, 8, 0, 0), LastChildFill = false };
            // only the tools that actually have sessions on this machine get a chip
            var present = Sources.All.Where(x => _off.Count > 0 && !_off.Contains(x) || All.Any(a => a.Source == x) || Sources.Older(x) > 0).ToList();
            bool tight = present.Count > 3; // five named chips do not fit beside the view switch: show icons, name only the selected one
            foreach (var src in present)
            {
                // single-select: click = only this source; click the selected one again = all sources
                bool only = _off.Count > 0 && !_off.Contains(src);
                bool dim = _off.Contains(src);
                var sp = new StackPanel { Orientation = Orientation.Horizontal };
                var m = Mark(src, 18); m.Opacity = dim ? 0.45 : 1; sp.Children.Add(m);
                var tl = T(" " + Sources.Name(src), 12, dim ? B("#8F8F8F") : Text1, only ? FontWeights.SemiBold : FontWeights.Normal);
                if (!tight || only) sp.Children.Add(tl);
                var chip = Clickable(sp, () =>
                {
                    _off.Clear();
                    if (!only) foreach (var other in Sources.All) if (other != src) _off.Add(other);
                    Refresh(true);
                }, only ? B("#333333") : Brushes.Transparent, only ? Accent : B("#4A4A4A"));
                chip.ToolTip = only ? "再点一次显示全部" : $"只看 {Sources.App(src)}";
                chip.CornerRadius = new CornerRadius(14); chip.Padding = tight && !only ? new Thickness(5, 4, 5, 4) : new Thickness(5, 4, 10, 4); chip.Margin = new Thickness(0, 0, 6, 0);
                DockPanel.SetDock(chip, Dock.Left);
                chips.Children.Add(chip);
            }
            var views = new StackPanel { Orientation = Orientation.Horizontal };
            foreach (var (key, label) in new[] { ("status", "按状态"), ("source", "按来源") })
            {
                bool on = _tray.State.View == key;
                var v = Clickable(T(label, 12, on ? Text1 : B("#A8A8A8")), () => { _tray.State.View = key; _tray.State.Save(); Refresh(true); }, on ? B("#454545") : Brushes.Transparent, Brushes.Transparent);
                v.Padding = new Thickness(8, 3, 8, 3);
                views.Children.Add(v);
            }
            var vwrap = new Border { Background = Surface, CornerRadius = new CornerRadius(6), Padding = new Thickness(2), Child = views };
            DockPanel.SetDock(vwrap, Dock.Right);
            chips.Children.Add(vwrap);
            stack.Children.Add(chips);
            _top.Children.Add(stack);
        }

        private TextBlock _hint;
        private void HintToggle(object s, TextChangedEventArgs e) { if (_hint != null) _hint.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; }

        private void BuildFooter()
        {
            string text = _previewing != null ? (_previewing.ResumeCommand != null ? "Enter 跳转   Ctrl+C 复制 resume   Esc 返回" : "Enter 跳转   Esc 返回")
                : _mode == "compact" ? "Enter 跳转   Space 预览   Ctrl+S 稍后   Tab 展开"
                : "↑↓ 选择   Enter 跳转   ⇧Enter 预览   Tab 简要   Esc 关闭";
            var dp = new DockPanel();
            var t = T(text, 11, Text3); t.VerticalAlignment = VerticalAlignment.Center;
            if (_mode == "compact" && _previewing == null)
            {
                int idle = All.Count(s => s.Status == Status.Idle && s.Recent);
                var more = Clickable(T("展开全部", 12, Text1), () => ToggleMode(), Btn, BtnLine);
                more.Padding = new Thickness(10, 4, 10, 4);
                DockPanel.SetDock(more, Dock.Right);
                dp.Children.Add(more);
                t = T($"空闲 {idle} 个已收起", 11, Text3); t.VerticalAlignment = VerticalAlignment.Center;
            }
            dp.Children.Add(t);
            _footer.Child = dp;
            _footer.Background = Footer; _footer.BorderBrush = Line; _footer.BorderThickness = new Thickness(0, 1, 0, 0);
            _footer.Padding = new Thickness(16, 8, 8, 8);
        }

        // ---------- lists ----------
        private void BeginList()
        {
            _list.Children.Clear(); _rowKeys.Clear(); _rowElems.Clear();
        }

        private void EnsureSelection()
        {
            if (_rowKeys.Count == 0) { _selectedKey = null; return; }
            if (_selectedKey == null || !_rowKeys.Contains(_selectedKey)) { _selectedKey = _rowKeys[0]; Refresh(true); }
        }

        private void BuildCompactList()
        {
            BeginList();
            var needs = Order(All.Where(s => s.Status == Status.Needs && s.Recent)).ToList();
            var working = Order(All.Where(s => s.Status == Status.Working)).ToList();
            if (needs.Count == 0 && working.Count == 0)
            {
                var empty = T("全部空闲，没有要你处理的会话", 13, Text3); empty.Margin = new Thickness(10, 24, 10, 24); empty.HorizontalAlignment = HorizontalAlignment.Center;
                _list.Children.Add(empty);
            }
            if (needs.Count > 0)
            {
                _list.Children.Add(SectionHeader("需要你", Orange, needs.Count, null));
                foreach (var s in needs) AddRow(s, compactNeeds: true);
            }
            if (working.Count > 0)
            {
                _list.Children.Add(SectionHeader("工作中", Blue, working.Count, null));
                foreach (var s in working) AddCompactLine(s);
            }
            EnsureSelection();
        }

        private void BuildExpandedList()
        {
            BeginList();
            var visible = All.Where(Matches).ToList();
            if (_tray.State.View == "source")
            {
                foreach (var src in Sources.All)
                {
                    if (_off.Contains(src)) continue;
                    string label = Sources.App(src);
                    string rule = src == Source.Claude ? (_showOlder ? "运行中 + 最近 7 天" : "运行中 + 最近 24 小时")
                        : src == Source.Grok ? (_showOlder ? "全部" : "最近 24 小时活跃")
                        : src == Source.Gemini ? (_showOlder ? "侧边栏里的全部" : $"侧边栏最上面 {GeminiCollector.ShownRecent} 条")
                        : (_showOlder ? "最近 7 天" : "最近 24 小时活跃");
                    var items = Order(visible.Where(s => s.Source == src)).ToList();
                    int older = Sources.Older(src);
                    if (items.Count == 0 && older == 0) continue;
                    _list.Children.Add(SectionHeader(label, Text1, items.Count, rule));
                    foreach (var s in items) AddRow(s, false);
                    if (!_showOlder && older > 0 && _search.Text.Length == 0)
                        _list.Children.Add(MoreRow(src == Source.Claude ? $"更早关闭的 {older} 个会话 · Ctrl+H 显示" : src == Source.Grok ? $"另有 {older} 个 bot 超过 24 小时没动 · Ctrl+H 显示" : $"更早的 {older} 个对话 · Ctrl+H 显示"));
                }
            }
            else
            {
                foreach (var (st, label, color) in new[] { (Status.Needs, "需要你", Orange), (Status.Working, "工作中", Blue), (Status.Idle, "空闲", Text2) })
                {
                    var items = Order(visible.Where(s => s.Status == st)).ToList();
                    if (items.Count == 0) continue;
                    _list.Children.Add(SectionHeader(label, color, items.Count, null));
                    foreach (var s in items) AddRow(s, false);
                }
            }
            if (visible.Count == 0)
            {
                var empty = T("没有匹配的会话", 13, Text3); empty.Margin = new Thickness(10, 40, 10, 40); empty.HorizontalAlignment = HorizontalAlignment.Center;
                _list.Children.Add(empty);
            }
            EnsureSelection();
        }

        private FrameworkElement SectionHeader(string label, Brush color, int count, string rule)
        {
            var dp = new DockPanel { Margin = new Thickness(10, 12, 10, 6) };
            if (rule != null) { var r = T(rule, 12, B("#8F8F8F")); DockPanel.SetDock(r, Dock.Right); dp.Children.Add(r); }
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(T(label, 12, color, FontWeights.SemiBold));
            sp.Children.Add(T("  " + count, 12, Text3));
            dp.Children.Add(sp);
            return dp;
        }

        private FrameworkElement MoreRow(string text)
        {
            var b = Clickable(T(text, 12, Text3), () => { _showOlder = true; Refresh(true); }, Brushes.Transparent, Brushes.Transparent);
            b.Padding = new Thickness(54, 6, 10, 6);
            return b;
        }

        private void AddRow(Session s, bool compactNeeds)
        {
            bool sel = s.Key == _selectedKey;
            var grid = new Grid { Margin = new Thickness(10, 8, 6, 8) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var g = Glyph(s.Status); g.VerticalAlignment = VerticalAlignment.Center;
            grid.Children.Add(g);
            var mark = Mark(s.Source, 22); mark.Margin = new Thickness(10, 0, 0, 0);
            Grid.SetColumn(mark, 1); grid.Children.Add(mark);
            var texts = new StackPanel { Margin = new Thickness(10, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            var title = T((s.Pinned ? "📌 " : "") + s.Title, 13, Text1, FontWeights.SemiBold); title.TextTrimming = TextTrimming.CharacterEllipsis;
            if (s.Pinned) title.Text = "★ " + s.Title;
            var subText = compactNeeds ? $"{s.Badge} · {s.Sub} · {Fmt.Ago(s.LastActivityUtc)}" : s.Sub;
            var sub = T(subText, 12, s.Status == Status.Needs ? OrangeText : B("#A8A8A8")); sub.TextTrimming = TextTrimming.CharacterEllipsis;
            texts.Children.Add(title); texts.Children.Add(sub);
            Grid.SetColumn(texts, 2); grid.Children.Add(texts);

            FrameworkElement right;
            if (compactNeeds)
            {
                var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                sp.Children.Add(IconButton("M8 3a5.5 5.5 0 1 1 0 11A5.5 5.5 0 0 1 8 3zM8 5.5v3l2 1.5", "10 分钟后提醒 (Ctrl+S)", () => _tray.Snooze(s)));
                var jb = IconButton("M3 8h9M8.5 4.5L12 8l-3.5 3.5", s.JumpLabel + " (Enter)", () => _tray.DoJump(s), sel ? Accent : Hover, sel ? AccentInk : Text1);
                sp.Children.Add(jb);
                right = sp;
            }
            else
            {
                var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
                var ago = T(Fmt.Ago(s.LastActivityUtc), 11, Text3); ago.HorizontalAlignment = HorizontalAlignment.Right;
                sp.Children.Add(ago);
                if (!string.IsNullOrEmpty(s.Badge)) sp.Children.Add(Badge(s.Badge));
                right = sp;
            }
            Grid.SetColumn(right, 3); grid.Children.Add(right);

            var content = new StackPanel();
            content.Children.Add(grid);
            if (sel && !compactNeeds && _mode == "expanded") content.Children.Add(ActionsBar(s));

            var wrap = new Border
            {
                CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 1, 0, 1), Child = content, Cursor = Cursors.Hand,
                Background = sel ? RowSel : Brushes.Transparent, BorderBrush = sel ? RowSelLine : Brushes.Transparent, BorderThickness = new Thickness(1),
                ToolTip = s.Cwd,
            };
            ToolTipService.SetInitialShowDelay(wrap, 900);
            wrap.MouseEnter += (o, e) => { if (s.Key != _selectedKey) wrap.Background = B("#262626"); };
            wrap.MouseLeave += (o, e) => { if (s.Key != _selectedKey) wrap.Background = Brushes.Transparent; };
            wrap.MouseLeftButtonUp += (o, e) =>
            {
                if (e.OriginalSource is DependencyObject d && IsInsideButton(d)) return;
                if (compactNeeds) { _tray.DoJump(s); return; }
                if (_selectedKey == s.Key && e.ClickCount == 1) { _tray.DoJump(s); return; }
                _selectedKey = s.Key; Refresh(true);
            };
            wrap.MouseRightButtonUp += (o, e) => { _selectedKey = s.Key; ShowContextMenu(s, wrap); e.Handled = true; };
            _rowKeys.Add(s.Key); _rowElems[s.Key] = wrap;
            _list.Children.Add(wrap);
        }

        private void AddCompactLine(Session s)
        {
            bool sel = s.Key == _selectedKey;
            var dp = new DockPanel { Margin = new Thickness(10, 5, 10, 5) };
            var ago = T(Fmt.Ago(s.LastActivityUtc), 12, Text3); DockPanel.SetDock(ago, Dock.Right); dp.Children.Add(ago);
            var g = Glyph(Status.Working); g.Margin = new Thickness(0, 0, 10, 0); g.VerticalAlignment = VerticalAlignment.Center; dp.Children.Add(g);
            dp.Children.Add(T(s.Title, 12, Text1, FontWeights.SemiBold));
            var meta = T("  " + Sources.Name(s.Source) + (string.IsNullOrEmpty(s.Cwd) ? "" : " · " + Fmt.ShortPath(s.Cwd)), 12, B("#A8A8A8")); meta.TextTrimming = TextTrimming.CharacterEllipsis;
            dp.Children.Add(meta);
            var wrap = new Border { CornerRadius = new CornerRadius(6), Child = dp, Cursor = Cursors.Hand, Background = sel ? RowSel : Brushes.Transparent, BorderBrush = sel ? RowSelLine : Brushes.Transparent, BorderThickness = new Thickness(1) };
            wrap.MouseLeftButtonUp += (o, e) => _tray.DoJump(s);
            wrap.MouseRightButtonUp += (o, e) => { _selectedKey = s.Key; ShowContextMenu(s, wrap); e.Handled = true; };
            _rowKeys.Add(s.Key); _rowElems[s.Key] = wrap;
            _list.Children.Add(wrap);
        }

        private FrameworkElement ActionsBar(Session s)
        {
            // one action only; everything else lives in the right-click menu and keyboard shortcuts
            var wp = new WrapPanel { Margin = new Thickness(54, 0, 10, 10) };
            var jump = TextButton("跳转  Enter", () => _tray.DoJump(s), true);
            jump.ToolTip = s.Jump switch
            {
                JumpKind.Terminal => "切到终端标签页；终端已关闭就在新标签页 resume",
                JumpKind.ResumeInNewTab => "终端已关闭，会在新标签页 resume",
                _ => s.JumpLabel,
            };
            wp.Children.Add(jump);
            return wp;
        }

        // ---------- preview ----------
        private void OpenPreview(Session s)
        {
            if (s == null) return;
            _previewing = s;
            Refresh(true);
        }

        private void BuildPreview()
        {
            var s = _previewing;
            _body.Children.Clear();
            var dock = new DockPanel();
            var head = new DockPanel { Margin = new Thickness(8, 0, 12, 10) };
            var back = IconButton("M10 3L5 8l5 5", "返回 (Esc)", () => { _previewing = null; Refresh(true); });
            DockPanel.SetDock(back, Dock.Left); head.Children.Add(back);
            var mark = Mark(s.Source, 22); mark.Margin = new Thickness(4, 0, 10, 0); DockPanel.SetDock(mark, Dock.Left); head.Children.Add(mark);
            if (!string.IsNullOrEmpty(s.Badge)) { var bd = Badge(s.Badge); bd.VerticalAlignment = VerticalAlignment.Center; DockPanel.SetDock(bd, Dock.Right); head.Children.Add(bd); }
            var tt = new StackPanel();
            var t1 = T(s.Title, 14, Text1, FontWeights.SemiBold); t1.TextTrimming = TextTrimming.CharacterEllipsis;
            var t2 = T(s.Sub, 12, B("#A8A8A8")); t2.TextTrimming = TextTrimming.CharacterEllipsis;
            tt.Children.Add(t1); tt.Children.Add(t2);
            head.Children.Add(tt);
            DockPanel.SetDock(head, Dock.Top);
            dock.Children.Add(head);

            var actions = new StackPanel { Margin = new Thickness(12, 8, 12, 10) };
            var jump = TextButton(s.JumpLabel + "   Enter", () => _tray.DoJump(s), true);
            jump.HorizontalAlignment = HorizontalAlignment.Stretch; jump.Height = 36; jump.Margin = new Thickness(0, 0, 0, 8);
            actions.Children.Add(jump);
            var extra = new List<Border>();
            if (s.ResumeCommand != null) extra.Add(TextButton("复制 resume 命令", () => CopyResume(s)));
            if (!string.IsNullOrEmpty(s.Cwd)) extra.Add(TextButton("打开项目目录", () => OpenFolder(s)));
            if (extra.Count > 0)
            {
                var row = new UniformGrid { Columns = extra.Count };
                for (int i = 0; i < extra.Count; i++) { extra[i].Margin = new Thickness(i == 0 ? 0 : 4, 0, i == extra.Count - 1 ? 0 : 4, 0); row.Children.Add(extra[i]); }
                actions.Children.Add(row);
            }
            DockPanel.SetDock(actions, Dock.Bottom);
            dock.Children.Add(actions);

            var msgs = new StackPanel { Margin = new Thickness(12, 4, 12, 8) };
            var lines = Preview.Load(s, 8);
            if (lines.Count == 0) msgs.Children.Add(T("没有可显示的对话内容", 12, Text3));
            foreach (var l in lines)
            {
                if (l.IsTool)
                {
                    var tool = new Border { BorderBrush = B("#333333"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 0, 8) };
                    var tx = T("工具 · " + l.Text, 12, Text2); tx.FontFamily = new FontFamily("Cascadia Mono, Consolas"); tx.TextTrimming = TextTrimming.CharacterEllipsis;
                    tool.Child = tx; msgs.Children.Add(tool); continue;
                }
                var box = new StackPanel { Margin = new Thickness(0, 0, 0, 10), HorizontalAlignment = l.IsUser ? HorizontalAlignment.Right : HorizontalAlignment.Left, MaxWidth = 340 };
                if (!l.IsUser) box.Children.Add(T(l.Who, 11, Text3));
                var bubble = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8, 10, 8), Background = l.IsUser ? B("#2F3A44") : Surface };
                var bt = T(l.Text, 13, Text1); bt.TextWrapping = TextWrapping.Wrap; bt.LineHeight = 19;
                bubble.Child = bt; box.Children.Add(bubble);
                msgs.Children.Add(box);
            }
            var sv = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = msgs, BorderBrush = Line };
            dock.Children.Add(new Border { BorderBrush = Line, BorderThickness = new Thickness(0, 1, 0, 0), Child = sv });
            _body.Children.Add(dock);
            if (_mode == "compact") { Height = Math.Max(ActualHeight, 520); SizeToContent = SizeToContent.Manual; }
            sv.Loaded += (o, e) => sv.ScrollToEnd();
        }

        // ---------- keyboard ----------
        private void OnKey(object sender, KeyEventArgs e)
        {
            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0, shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            var sel = Selected();
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            bool alt = e.Key == Key.System;
            switch (key)
            {
                case Key.Escape:
                    if (_previewing != null) { _previewing = null; SetMode(_mode, false); Refresh(true); } else Hide();
                    break;
                case Key.Tab:
                    ToggleMode(); break;
                case Key.Down: Move(1); break;
                case Key.Up: Move(-1); break;
                case Key.Left when _previewing != null && _search.Text.Length == 0:
                    _previewing = null; SetMode(_mode, false); Refresh(true); break;
                case Key.Enter:
                    var target = _previewing ?? sel;
                    if (target == null) return;
                    if (shift && _previewing == null) OpenPreview(target); else _tray.DoJump(target);
                    break;
                case Key.Space when _mode == "compact" || _previewing != null:
                    if (_previewing != null) { _previewing = null; SetMode(_mode, false); Refresh(true); } else OpenPreview(sel);
                    break;
                case Key.S when ctrl: if (sel != null) _tray.Snooze(sel); break;
                case Key.M when ctrl && shift: _tray.MarkAllSeen(); break;
                case Key.M when ctrl: if (sel != null) _tray.MarkSeen(sel); break;
                case Key.C when ctrl && _search.SelectionLength == 0: CopyResume(_previewing ?? sel); break;
                case Key.P when ctrl: if (sel != null) _tray.TogglePin(sel); break;
                case Key.E when ctrl: OpenFolder(_previewing ?? sel); break;
                case Key.H when ctrl: _showOlder = !_showOlder; if (_mode == "compact") SetMode("expanded"); Refresh(true); break;
                case Key.G when ctrl: _tray.State.View = _tray.State.View == "source" ? "status" : "source"; _tray.State.Save(); if (_mode == "compact") SetMode("expanded"); Refresh(true); break;
                case Key.D1 when alt: SetFilter("needs"); break;
                case Key.D2 when alt: SetFilter("working"); break;
                case Key.D3 when alt: SetFilter("idle"); break;
                default: return;
            }
            e.Handled = true;
        }

        private void SetFilter(string f) { if (_mode == "compact") SetMode("expanded"); _filter = _filter == f ? "all" : f; Refresh(true); }

        private void ToggleMode()
        {
            _previewing = null;
            SetMode(_mode == "compact" ? "expanded" : "compact");
            Refresh(true);
            if (_mode == "expanded") _search.Focus(); else Focus();
        }

        private Session Selected() => All.FirstOrDefault(s => s.Key == _selectedKey);

        private void Move(int d)
        {
            if (_previewing != null || _rowKeys.Count == 0) return;
            int i = _rowKeys.IndexOf(_selectedKey);
            i = Math.Clamp(i < 0 ? 0 : i + d, 0, _rowKeys.Count - 1);
            _selectedKey = _rowKeys[i];
            Refresh(true);
            if (_rowElems.TryGetValue(_selectedKey, out var el)) el.BringIntoView();
        }

        // ---------- actions ----------
        private void CopyResume(Session s)
        {
            if (s?.ResumeCommand == null) return;
            try { Clipboard.SetText(s.ResumeCommand); } catch { }
        }

        private void OpenFolder(Session s)
        {
            if (string.IsNullOrEmpty(s?.Cwd)) return;
            try { Process.Start(new ProcessStartInfo("explorer.exe", "\"" + s.Cwd + "\"") { UseShellExecute = true }); Hide(); } catch { }
        }

        private void ShowContextMenu(Session s, FrameworkElement anchor)
        {
            var m = new ContextMenu { PlacementTarget = anchor };
            void Add(string header, string gesture, Action act, bool enabled = true)
            {
                var mi = new MenuItem { Header = header, InputGestureText = gesture, IsEnabled = enabled };
                mi.Click += (o, e) => act();
                m.Items.Add(mi);
            }
            Add(s.JumpLabel, "Enter", () => _tray.DoJump(s));
            Add("预览最近对话", "Shift+Enter", () => OpenPreview(s));
            Add("稍后提醒（10 分钟）", "Ctrl+S", () => _tray.Snooze(s), s.Status == Status.Needs);
            Add("标为已看", "Ctrl+M", () => _tray.MarkSeen(s), s.Badge == "完成未看");
            m.Items.Add(new Separator());
            Add("复制 resume 命令", "Ctrl+C", () => CopyResume(s), s.ResumeCommand != null);
            Add("复制会话 ID", "", () => { try { Clipboard.SetText(s.ProviderId ?? ""); } catch { } }, s.ProviderId != null);
            Add("打开项目目录", "Ctrl+E", () => OpenFolder(s), !string.IsNullOrEmpty(s.Cwd));
            Add("用 VS Code 打开", "", () => { try { Process.Start(new ProcessStartInfo("code", "\"" + s.Cwd + "\"") { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden }); Hide(); } catch { } }, !string.IsNullOrEmpty(s.Cwd));
            Add(s.Pinned ? "取消置顶" : "置顶", "Ctrl+P", () => _tray.TogglePin(s));
            if (s.Pid > 0)
            {
                m.Items.Add(new Separator());
                Add("结束进程…", "", () =>
                {
                    _menuOpen = true;
                    var r = MessageBox.Show(this, $"结束「{s.Title}」的进程（PID {s.Pid}）？\n终端里没保存的输入会丢失。", "结束进程", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
                    _menuOpen = false;
                    if (r == MessageBoxResult.OK) { try { Process.GetProcessById(s.Pid).Kill(); } catch { } }
                });
            }
            m.Opened += (o, e) => _menuOpen = true;
            m.Closed += (o, e) => { _menuOpen = false; Activate(); };
            m.IsOpen = true;
        }

        // ---------- self test: render every state to PNG (AGENTTRAY_SNAP=<dir>) ----------
        public void DebugSnap(string dir)
        {
            System.IO.Directory.CreateDirectory(dir);
            _menuOpen = true; // keep Deactivated from hiding us
            void Save(string name)
            {
                UpdateLayout();
                var root = (FrameworkElement)Content;
                double k = double.TryParse(Environment.GetEnvironmentVariable("AGENTTRAY_SNAP_SCALE"), out var sc) ? sc : 1;
                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth * k), (int)Math.Ceiling(root.ActualHeight * k), 96 * k, 96 * k, PixelFormats.Pbgra32);
                rtb.Render(root);
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                using var fs = System.IO.File.Create(System.IO.Path.Combine(dir, name + ".png"));
                enc.Save(fs);
            }
            string view = _tray.State.View;
            ShowAt("expanded"); _tray.State.View = "source"; Refresh(true); Save("1-expanded");
            _showOlder = true; Refresh(true); _scroll.ScrollToEnd(); UpdateLayout(); Save("2-older"); _showOlder = false; _scroll.ScrollToHome();
            _tray.State.View = "status"; Refresh(true); Save("3-bystatus"); _tray.State.View = view;
            _search.Text = "api"; Refresh(true); Save("4-search"); _search.Text = "";
            var grok = All.FirstOrDefault(s => s.Source == Source.Grok && s.Recent);
            if (grok != null) { OpenPreview(grok); Save("5-preview-grok"); _previewing = null; }
            var codex = All.FirstOrDefault(s => s.Source == Source.Codex && s.Recent);
            if (codex != null) { OpenPreview(codex); Save("6-preview-codex"); _previewing = null; }
            var claude = All.FirstOrDefault(s => s.Source == Source.Claude);
            if (claude != null) { OpenPreview(claude); Save("7-preview-claude"); _previewing = null; }
            // fake a couple of "needs" rows so the compact layout can be checked (real data only; demo data already has some)
            if (!All.Any(s => s.Status == Status.Needs)) foreach (var s in All.Where(s => s.Source == Source.Grok && s.Recent).Take(1)) { s.Status = Status.Needs; s.Badge = "2 未读"; }
            if (!All.Any(s => s.Status == Status.Needs && s.Source == Source.Claude)) foreach (var s in All.Where(s => s.Source == Source.Claude && s.Status == Status.Idle).Take(1)) { s.Status = Status.Needs; s.Badge = "等待确认"; }
            SetMode("compact", save: false); _selectedKey = null; Refresh(true); Save("8-compact");
            // a closed session selected in the full list: what "resume" looks like before the click
            var closed = All.FirstOrDefault(s => s.Jump == JumpKind.ResumeInNewTab && s.Source == Source.Claude && s.Recent);
            if (closed != null)
            {
                SetMode("expanded", save: false); _tray.State.View = "source"; _selectedKey = closed.Key; Refresh(true);
                if (_rowElems.TryGetValue(closed.Key, out var el)) { el.BringIntoView(); UpdateLayout(); }
                Save("9-resume"); _tray.State.View = view; _selectedKey = null;
            }
            _menuOpen = false;
        }

        // ---------- small builders ----------
        private static SolidColorBrush B(string hex)
        {
            var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex);
            b.Freeze();
            return b;
        }

        private static TextBlock T(string text, double size, Brush fg, FontWeight? w = null)
            => new TextBlock { Text = text, FontSize = size, Foreground = fg, FontWeight = w ?? FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center };

        private static bool IsInsideButton(DependencyObject d)
        {
            while (d != null) { if (d is FrameworkElement fe && fe.Tag as string == "btn") return true; d = VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d); }
            return false;
        }

        private static Border Clickable(UIElement child, Action onClick, Brush bg, Brush border)
        {
            var b = new Border { Child = child, Background = bg, BorderBrush = border, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Cursor = Cursors.Hand, Tag = "btn" };
            if (onClick != null) b.MouseLeftButtonUp += (o, e) => { onClick(); e.Handled = true; };
            return b;
        }

        private static Border TextButton(string text, Action onClick, bool primary = false)
        {
            var t = T(text, 12, primary ? AccentInk : Text1, primary ? FontWeights.SemiBold : FontWeights.Normal);
            t.HorizontalAlignment = HorizontalAlignment.Center;
            var b = Clickable(t, onClick, primary ? Accent : Btn, primary ? Accent : BtnLine);
            b.CornerRadius = new CornerRadius(4); b.Padding = new Thickness(10, 5, 10, 5); b.Margin = new Thickness(0, 0, 6, 0);
            return b;
        }

        private static Border IconButton(string pathData, string tip, Action onClick, Brush bg = null, Brush fg = null)
        {
            var b = Clickable(PathIcon(pathData, fg ?? Text2, 15), onClick, bg ?? Brushes.Transparent, Brushes.Transparent);
            b.Width = 30; b.Height = 30; b.CornerRadius = new CornerRadius(4); b.ToolTip = tip; b.Margin = new Thickness(2, 0, 0, 0);
            if (bg == null) { b.MouseEnter += (o, e) => b.Background = Hover; b.MouseLeave += (o, e) => b.Background = Brushes.Transparent; }
            return b;
        }

        private static FrameworkElement PathIcon(string data, Brush stroke, double size)
        {
            var p = new Path { Data = Geometry.Parse(data), Stroke = stroke, StrokeThickness = 1.5, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Stretch = Stretch.None };
            return new Viewbox { Width = size, Height = size, Child = new Canvas { Width = 16, Height = 16, Children = { p } }, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        }

        private static FrameworkElement Pill(string label, bool online)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(new Ellipse { Width = 6, Height = 6, Fill = online ? B("#6CCB5F") : Brushes.Transparent, Stroke = online ? null : Gray, Margin = new Thickness(0, 0, 5, 0) });
            sp.Children.Add(T(label, 12, online ? Text2 : Text3));
            return new Border { Background = Surface, CornerRadius = new CornerRadius(10), Padding = new Thickness(8, 3, 8, 3), Child = sp, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) };
        }

        private static FrameworkElement Counter(Status st, int n, string label)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 14, 0) };
            var g = Glyph(st, n > 0); g.Margin = new Thickness(0, 0, 6, 0); sp.Children.Add(g);
            sp.Children.Add(T(n.ToString(), 16, st == Status.Needs ? Orange : st == Status.Working ? Blue : Text1, FontWeights.SemiBold));
            sp.Children.Add(T(" " + label, 12, Text2));
            return sp;
        }

        private static FrameworkElement Badge(string text)
        {
            var t = T(text, 11, OrangeInk, FontWeights.SemiBold);
            return new Border { Background = Orange, CornerRadius = new CornerRadius(8), Padding = new Thickness(6, 0, 6, 1), Child = t, Margin = new Thickness(0, 3, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
        }

        private static FrameworkElement Mark(Source s, double size)
        {
            (string text, string bg, string fg, string line) = s switch
            {
                Source.Claude => ("C", "#D97757", "#1A1A1A", "#D97757"),
                Source.Codex => ("Cx", "#E6E6E6", "#111111", "#E6E6E6"),
                Source.Antigravity => ("A", "#3B7DED", "#FFFFFF", "#3B7DED"),
                Source.Cursor => ("Cu", "#2E2E2E", "#F2F2F2", "#9A9A9A"),
                Source.Gemini => ("Ge", "#241B4D", "#D6C8FF", "#8E75F0"),
                _ => ("G", "#000000", "#FFFFFF", "#5A5A5A"),
            };
            var t = T(text, size > 20 ? 11 : 9, B(fg), FontWeights.Bold);
            t.HorizontalAlignment = HorizontalAlignment.Center;
            return new Border { Width = size, Height = size, CornerRadius = new CornerRadius(5), Background = B(bg), BorderBrush = B(line), BorderThickness = new Thickness(1), Child = t, VerticalAlignment = VerticalAlignment.Center };
        }

        private static FrameworkElement Glyph(Status st, bool animate = true)
        {
            if (st == Status.Needs) return new Ellipse { Width = 8, Height = 8, Fill = Orange };
            if (st == Status.Idle) return new Ellipse { Width = 8, Height = 8, Stroke = Gray, StrokeThickness = 1.5 };
            if (!animate) return new Ellipse { Width = 8, Height = 8, Stroke = B("#4A6070"), StrokeThickness = 1.5 };
            var arc = new Path
            {
                Data = Geometry.Parse("M5 1 A4 4 0 0 1 9 5"), Stroke = Blue, StrokeThickness = 2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            };
            var track = new Ellipse { Width = 8, Height = 8, Stroke = B("#30485A"), StrokeThickness = 2, Margin = new Thickness(1) };
            var canvas = new Grid { Width = 10, Height = 10 };
            canvas.Children.Add(track);
            var arcHost = new Canvas { Width = 10, Height = 10 };
            arcHost.Children.Add(arc);
            canvas.Children.Add(arcHost);
            var rt = new RotateTransform(0, 5, 5);
            arcHost.RenderTransform = rt;
            rt.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9)) { RepeatBehavior = RepeatBehavior.Forever });
            return canvas;
        }
    }
}
