# Agent Tray

**一眼看出哪个 AI 会话在等你。** Windows 托盘小工具，汇总本机 Claude Code、Codex（桌面版和 CLI）、Grok Bot、Antigravity、Cursor 的会话闲忙，一键跳到对应的终端标签页、对话或窗口。Gemini 桌面应用的对话也列在里面，能一键打开（它的闲忙读不到）。

![演示](docs/demo.gif)

[English](#english)

## 为什么做这个

同时开着五个 Claude 终端、几个 Codex 对话、几个 Grok bot，再加上 Antigravity 和 Cursor 时：

- **等你确认的，没人看见**：权限提示停在某个标签页里，一等就是半小时。
- **做完了，也没人知道**：只能一个个标签页翻过去看。
- **关掉的，找不回来**：会话 ID 记不住，想接着聊得去翻记录。

## 能做什么

| | |
|---|---|
| 托盘图标就是状态灯 | 橙色数字：N 个会话需要你；蓝色转圈：有会话在干活；灰圈：全部空闲 |
| 简要面板（单击托盘） | 只列「需要你」的会话：等待确认、完成未看、Codex 有新回复、Grok 有未读 |
| 一键跳转 | Claude / Codex CLI：切到 Windows Terminal 里对应的那个标签页；Codex 桌面版：打开那条对话；Grok Bot：切到那个 bot；Antigravity、Gemini：打开那条对话；Cursor：切到打开着那个项目的窗口 |
| 关掉的会话也能接着用 | 终端已经关了，点「跳转」自动在新标签页 `claude --resume` / `codex resume` |
| 展开面板 | 搜索；按状态 / 按来源分组；只看某一个来源（本机没有会话的工具不显示）；Claude 已关闭的会话和其他来源默认只列最近 24 小时的，Ctrl+H 看更早的 |
| 预览 | 不切过去，先看最近几轮对话说到哪了 |
| 完成通知 | 会话变成「需要你」时弹系统通知，正文带上它最新的回复；点通知直接跳过去 |
| 稍后提醒 / 置顶 / 暂停通知 | 10 分钟后再提醒；常用会话置顶；暂停通知 1 小时或到明早 |
| 套餐额度 | 面板顶部一行、托盘提示里一行：Claude / Codex / Cursor / Antigravity 用掉了多少（取最紧的那个额度），DeepSeek 余额；鼠标停上去看每个额度窗口和重置时间。托盘右键「显示额度」可关 |

<p>
<img src="docs/images/compact.png" width="300" alt="简要面板">
<img src="docs/images/expanded.png" width="300" alt="展开面板">
<img src="docs/images/preview.png" width="300" alt="预览">
</p>

截图和视频里都是虚构的演示数据（见下文 `AGENTTRAY_DEMO`）。

## 安装

### 让你的 AI 编码助手来装（推荐）

把这句话发给 Claude Code、Codex 或其他能执行命令的 AI 助手：

> 按 https://github.com/Ariequ/agent-tray 的 README 里「给 AI 的安装步骤」帮我装上 Agent Tray。

### 给 AI 的安装步骤

> 这一节是写给 AI 助手看的。请按顺序执行，每一步都检查结果；任何一步失败就停下来，把命令输出原样告诉用户，不要跳过或猜测。

1. **确认环境**：必须是 Windows 10 或 11（x64）。在 PowerShell 里运行 `[Environment]::OSVersion.Version`，主版本号应为 10。不是 Windows 就告诉用户本工具只支持 Windows，然后停止。
2. **确认 .NET 8 SDK**：运行 `dotnet --list-sdks`，输出里要有 `8.0.x`。没有的话运行 `winget install --id Microsoft.DotNet.SDK.8 -e`。装完后**新开一个终端**再检查一次，因为 PATH 要在新终端里才生效。
3. **拿源码**：选一个用户认可的目录（默认 `%USERPROFILE%\tools`），运行 `git clone https://github.com/Ariequ/agent-tray.git`，然后进入 `agent-tray` 目录。
4. **编译**：运行 `dotnet build -c Release`。结尾应该是「已成功生成 / Build succeeded」，0 个错误。产物是 `bin\Release\net8.0-windows\AgentTray.exe`。
5. **先自检再启动**：运行 `bin\Release\net8.0-windows\AgentTray.exe --dump "$env:TEMP\agenttray-dump.txt" --preview`，然后读这个文件：
   - `# procs` 下列出本机正在运行的 `claude.exe` / `codex.exe`；
   - `# sessions` 下每行一个会话，格式是 `[来源] 状态 '标题' | 副标题 | ...`。
   用户本机装了哪些工具，就应该看到哪些来源。某个来源一条都没有，先确认用户确实在用它（数据位置见下文「数据从哪来」），再向用户说明。
6. **启动**：运行 `Start-Process bin\Release\net8.0-windows\AgentTray.exe`。从 AI 会话里启动是安全的：托盘启动时会丢掉继承来的环境变量（见「数据从哪来」下面的说明）。任务栏右下角会出现托盘图标（可能被收在 `^` 里）。这一步之后，请用户自己单击托盘图标确认面板能打开，因为 AI 看不到用户的屏幕。
7. **开机启动（先问用户）**：用户同意后，让用户右键托盘图标，勾选「开机启动」。它写的是 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 下的 `AgentTray`。
8. **告诉用户**：
   - 单击托盘：打开 / 关闭面板；双击托盘或按 `Ctrl+Alt+J`：跳到等得最久的那个会话；`Ctrl+Alt+A`：打开展开面板。
   - `Ctrl+Alt+A` 和 QQ 截图的默认热键冲突。被占用时热键会注册失败，按了没反应，单击托盘照样能用。
   - 本工具只读本地文件，不联网，不修改 Claude / Codex / Grok / Antigravity / Cursor 的任何配置，不安装 hook。

**更新**：在源码目录 `git pull`；右键托盘选「退出」，再 `dotnet build -c Release`（运行中的 exe 会被锁住，没法覆盖）；最后重新启动。

**卸载**：右键托盘选「退出」；有开机启动就先取消勾选；删掉源码目录；用户数据在 `%APPDATA%\AgentTray`，删掉即可。

### 手动安装

需要 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)：

```powershell
git clone https://github.com/Ariequ/agent-tray.git
cd agent-tray
dotnet build -c Release
Start-Process bin\Release\net8.0-windows\AgentTray.exe
```

## 快捷键

| 范围 | 按键 | 作用 |
|---|---|---|
| 全局 | `Ctrl+Alt+A` | 打开 / 关闭展开面板 |
| 全局 | `Ctrl+Alt+J` | 跳到等得最久的「需要你」会话 |
| 面板 | `↑` `↓` / `Enter` | 选择 / 跳转 |
| 面板 | `Shift+Enter`（简要面板也可用 `Space`） | 预览最近对话 |
| 面板 | `Tab` | 简要 ⇄ 展开 |
| 面板 | `Ctrl+S` | 10 分钟后再提醒 |
| 面板 | `Ctrl+M` / `Ctrl+Shift+M` | 标为已看 / 全部标为已看 |
| 面板 | `Ctrl+C` | 复制 resume 命令 |
| 面板 | `Ctrl+P` | 置顶 / 取消置顶 |
| 面板 | `Ctrl+E` | 打开项目目录 |
| 面板 | `Ctrl+H` | 显示更早的会话 |
| 面板 | `Ctrl+G` | 按状态 ⇄ 按来源分组 |
| 面板 | `Alt+1` `Alt+2` `Alt+3` | 只看 需要你 / 工作中 / 空闲 |
| 面板 | `Esc` | 返回 / 关闭 |

行上右键还有：复制会话 ID、用 VS Code 打开、结束进程（会二次确认）。

## 数据从哪来

除了 Gemini 是读它窗口里的侧边栏，其余全部是读本机文件和进程信息，每 2 秒一轮，大约 50–200 毫秒。

| 来源 | 读什么 | 闲忙怎么判断 | 怎么跳转 |
|---|---|---|---|
| Claude Code | 正在运行的 `claude.exe`（工作目录、命令行、控制台标题）；`~/.claude/sessions/<pid>.json`（Claude Code 自己登记的「这个进程开着哪个会话」）；`~/.claude/projects/*/*.jsonl` | 控制台标题前缀：转圈字符 = 工作中，`✳` = 空闲。空闲且最后一条是还没结果的工具调用 = 等待确认 | 临时改控制台标题做标记，用 UI Automation 找到 Windows Terminal 里对应的标签页并选中 |
| Codex 桌面版 / CLI | `~/.codex/state_5.sqlite`（只读打开）和 rollout 文件 | rollout 最后一个事件是 `task_started` = 工作中；桌面版有未读回合 = 有新回复 | 桌面版用 `codex://threads/<id>`；CLI 切标签页或 `codex resume` |
| Grok Bot | `%APPDATA%\Grok Bot\sand-client-persistence\*.blob` 里的 bot 列表和对话记录 | bot 有未读 = 需要你 | `grokbot://app/v1/agent?id=<id>` |
| Antigravity（独立版和 IDE） | `~/.gemini/antigravity/conversation_summaries.db` 和 `~/.gemini/antigravity-ide/` 下的同名库（只读打开） | 对话状态是 `RUNNING` / `BUSY` = 工作中；运行中且最后一步在等批准 = 等待确认；子任务不单列，计入父对话 | 独立版：把窗口提到前台，再在侧边栏里找到这条对话的链接点开（UI Automation）；IDE 版：切到打开着那个项目的窗口 |
| Cursor | `%APPDATA%\Cursor\User\globalStorage\state.vscdb` 的 `composerHeaders` 表（只读打开） | 正在生成回复 = 工作中；`hasBlockingPendingActions` = 等待确认；`hasUnreadMessages` = 有新回复 | 用项目目录启动 `Cursor.exe`，切到打开着这个项目的窗口 |
| Gemini 桌面应用 | 它的对话存在 Google 账号里，本机没有文件可读。读的是它窗口侧边栏里的对话链接（UI Automation），标题和 ID 缓存到 `%APPDATA%\AgentTray\gemini.json` | 读不到，一律算空闲，也不会提醒 | 把窗口提到前台，再在侧边栏里找到这条对话的链接点开 |

- 自动化会话会被排除：`claude -p` 写出的会话记录 `entrypoint` 是 `sdk-cli`，不会出现在列表里。
- 同一个会话不会被开第二份。会话还开着时，「跳转」只会切过去；找不到它的窗口就提示，不会再 resume 一个。判断「还开着」有两处容易错，都处理了：进程和会话的对应关系读 Claude Code 自己的登记文件，不按目录和文件时间猜（同一目录开两个会话时会猜错）；进程是不是 Claude 按它启动时的文件名认，因为 Claude Code 自动更新时会把正在运行的 `claude.exe` 改名成 `claude.exe.old.<时间>.<pid>`。旧版 Claude Code 没有登记文件时才退回去猜。
- 「完成未看」：终端会话从工作中变成空闲、而你还没切到那个标签页看过，就算一次。Antigravity 和 Cursor 没有已读记录，按「它安静下来时，它的窗口不在前台」算。Gemini 不参与，因为看不出它什么时候答完。
- 你正看着的会话不弹通知。终端会话：它的标签页就是前台 Windows Terminal 窗口里选中的那一个时，什么通知都不弹；弹之前会给它的控制台标题挂一下临时标记来确认是哪个标签页，不只靠标题比对（两个会话同名、子进程共用控制台时，标题比对会认错）。桌面应用（Codex、Grok、Cursor、Antigravity）：它的窗口在前台时不弹「完成 / 有新回复」这类通知；「等待确认」照弹，因为看不出窗口里显示的是不是那条对话。每次弹或不弹都在 `%APPDATA%\AgentTray\notify.log` 里记一行（不含标题和正文），误弹了可以对着查。
- 托盘启动的程序（新标签页里 resume 的 `claude` / `codex`、各个桌面应用）会继承托盘的环境变量。托盘如果是从某个 AI 会话里启动的，会带着那个会话的私有变量：resume 出来的 Claude Code 看到 `CLAUDE_CODE_CHILD_SESSION` 会把自己当成子会话，不再保存对话记录。所以托盘启动时会丢掉继承来的环境，换成和从资源管理器启动一样的环境（只保留 `AGENTTRAY_*`）。
- 会话列表不读任何凭据文件，也不读 Antigravity 守护进程的令牌和 Cursor 记录里的密钥字段。也不碰 Gemini 的登录信息，不用你的账号去调 Google 的接口。读凭据的只有下面的「套餐额度」，可以关掉。用户状态（已看、稍后提醒、置顶）存在 `%APPDATA%\AgentTray\state.json`。

## 套餐额度从哪来

额度要问各家的服务器，所以这一块**会读本机 AI 工具的登录信息**，并且只发给那一家自己的接口。只读，不刷新、不改写任何 token；token 过期时提示你用一下那个工具让它自己续期。查询逻辑移植自 [Orca](https://github.com/stablyai/orca) 的用量模块。不想要这一块，托盘右键取消「显示额度」，之后一个文件都不会读。

| 来源 | 读什么 | 查哪里 | 多久一次 |
|---|---|---|---|
| Claude Code | `~/.claude/.credentials.json` 里的 OAuth token | `api.anthropic.com/api/oauth/usage` | 2 分钟 |
| Codex | `~/.codex/auth.json` 里的 ChatGPT token（API key 登录没有套餐额度，不查） | `chatgpt.com/backend-api/wham/usage` | 2 分钟 |
| Cursor | `state.vscdb` 里的 `cursorAuth/accessToken`；新版是加密存的，用 Cursor 自己的 `Local State` 密钥按当前 Windows 用户解开（DPAPI） | `cursor.com/api/usage-summary` | 3 分钟 |
| Antigravity | 不读文件，运行 `agy -p /usage --output-format json`（不消耗额度） | 由 `agy` 自己去查 | 5 分钟 |
| DeepSeek | 环境变量 `DEEPSEEK_API_KEY`，没有就读 Orca 保存的 key（`~/.orca/deepseek-api-key.enc`，同样按当前用户解开） | `api.deepseek.com/user/balance` | 10 分钟 |

本机没登录的工具不显示。某一家这次查失败了，继续显示上次的数字并变暗，鼠标停上去能看到原因。总数和 Orca 状态栏一样取「最紧的主额度」：Antigravity 只看 Gemini 额度池，Cursor 只看 Cursor 模型，Claude 的 Fable 周额度这类按模型单列的不算进总数，但都能在提示里看到。

## 已知限制

- 只支持 Windows；界面只有中文。
- 跳到具体标签页只支持 Windows Terminal。VS Code 终端、conhost 只能把所在窗口提到前台。
- 「等待确认」是按会话记录推断的，没有接 Claude Code 的 hook，偶尔会误判。
- Codex 桌面版被链接唤起时，会把最小化前是最大化的窗口还原成普通大小，本工具在跳转前会先帮它恢复成最大化。
- Cursor 没有「打开某一条对话」的链接，跳转只能到打开着那个项目的窗口，到了之后要自己点开那条对话。它的对话正文是加密存的，预览只有它自己的一行摘要（改了哪些文件）。
- Antigravity 也没有这种链接，所以是在它的侧边栏里按对话 ID 找到那一条再点开。侧边栏收起来了、或者那条对话没列在侧边栏里（归档了、折叠在别的项目下）时找不到，这时只会切到窗口，并弹一条提示。Antigravity 没开着时会先启动它，等界面出来再点，要多等几秒。
- Gemini 桌面应用只有在窗口没被别的窗口盖住时才读得到侧边栏，所以列表是「上次看到的样子」：只在你用 Gemini 的时候刷新，从没在托盘运行期间打开过 Gemini 窗口就是空的。列的是侧边栏里显示出来的那些对话，最上面 5 条算最近的。没有闲忙，没有正文预览；时间只在本工具亲眼看到某条对话新出现或升到第一位时才有，否则留空。用 Gemini 期间每 5 秒读一次它的界面，会让它的无障碍支持保持开启。
- Antigravity 和 Cursor 的「工作中」「等待确认」是按它们本地库里的字段判断的，作者机器上还没有在真实运行中的对话上验证过；判断不准请提 issue。

## 把 Claude Code 会话迁到另一个目录

会话开在了 A 目录，干的却是 B 目录的活，想让它以后都在 B 目录下：

```powershell
bin\Release\net8.0-windows\AgentTray.exe --move-session <会话 ID> <目标目录>
```

- Claude Code 把会话记录放在按「启动时的工作目录」命名的文件夹里（`~/.claude/projects/<目录名>/<会话 ID>.jsonl`），`/resume` 和 `claude --continue` 只列当前目录的那一个文件夹。迁移就是把记录和它旁边同名的附属目录挪到目标目录对应的文件夹，然后在目标目录的新标签页里 `claude --resume`。
- 会话还开着时不会动它：进程活着就一直在往记录里追加，中途挪走会把记录劈成两半。命令会一直等到那个进程退出（最多等一天），所以可以先运行它，再去那个标签页里 `/exit`。会话 ID 在托盘面板里右键可以复制。
- 目标位置已经有这个会话的记录时不覆盖。加 `--no-resume` 只挪不开。过程记在 `%APPDATA%\AgentTray\move.log`；等待之后才失败的会弹窗提示。
- 跟着目录走而不是跟着会话走的东西不会搬：记忆（`memory/`）、`.claude/settings.local.json` 里的权限规则。想让新目录沿用原来的记忆，在目标目录的 `.claude/settings.local.json` 里把 `autoMemoryDirectory` 指到原来的记忆目录。
- 这是本工具唯一会改动 Claude Code 文件的地方，而且只在你运行这条命令时发生；托盘本身仍然只读。

## 开发

```powershell
dotnet build -c Release
# 打印采集结果和每个会话的预览、通知正文，不启动界面
bin\Release\net8.0-windows\AgentTray.exe --dump out.txt --preview
# 演示模式：所有数据换成虚构会话，截图、录屏不会泄露真实内容
$env:AGENTTRAY_DEMO = "1"
# 把面板各状态渲染成 PNG 后退出（AGENTTRAY_SNAP_SCALE=2 出 2 倍图）
$env:AGENTTRAY_SNAP = "$PWD\snap"; bin\Release\net8.0-windows\AgentTray.exe
# 只显示工作目录在某个目录下的会话（--dump 也认）：用真实会话录屏时，把别的会话挡在画面外。看过/置顶状态另存一份，不动平时的
$env:AGENTTRAY_ONLY = "$PWD\demo"
# 走真实的跳转逻辑（codex|grok <id>，cursor <项目目录>，antigravity|gemini <对话 id>）
bin\Release\net8.0-windows\AgentTray.exe --jump codex <thread-id>
# 某个终端会话（按 claude / codex 的进程号）的标签页现在是不是在前台，也就是它的通知会不会被压下
bin\Release\net8.0-windows\AgentTray.exe --front <pid>
# 列出托盘启动时丢掉了哪些继承来的环境变量（只写变量名）
bin\Release\net8.0-windows\AgentTray.exe --env env.txt
```

崩溃日志：`%APPDATA%\AgentTray\crash.log`。

## English

**Agent Tray** is a tiny Windows tray app that shows which of your local AI coding sessions need you — Claude Code (in Windows Terminal), Codex (desktop app and CLI), Grok Bot, Antigravity and Cursor — and jumps straight to the right terminal tab, conversation or window.

- Tray icon as a status light: orange count = sessions waiting for you, blue spinner = working, gray ring = all idle.
- One click jumps to the exact Windows Terminal tab (via a temporary console-title marker + UI Automation), Codex thread (`codex://`) or Grok bot (`grokbot://`). Closed sessions are resumed in a new tab automatically. Antigravity opens the conversation by invoking its sidebar link through UI Automation; Cursor jumps to the window that has the project open.
- A session is never opened twice. While it is still running, a jump only switches to it. Which session a Claude Code process has open is read from Claude Code's own `~/.claude/sessions/<pid>.json`, and a process counts as Claude by the file name it was started from, because Claude Code's auto-update renames the running `claude.exe`.
- The Gemini desktop app keeps nothing on disk, so its conversations are read from its sidebar (UI Automation) whenever its window is on screen and cached. They can be opened with one click, but their busy/idle state is unknown.
- Notifications include the agent's latest reply. None is shown for the session you are looking at: a terminal session whose tab is the selected one of the foreground Windows Terminal window, or, for completion notices, a desktop app whose window is in front.
- Read-only: the tray only reads local files and process info, never touches the network, configs or hooks.
- `AgentTray.exe --move-session <session id> <directory>` moves a Claude Code session to another working directory: it waits until the session is closed, moves its transcript into that directory's project folder and resumes it there in a new tab. This is the only thing that changes Claude Code's files, and only when you run it.
- Safe to start from inside an agent session: it drops the inherited environment at startup, so a resumed Claude Code does not mistake itself for a child session and stop saving its transcript.
- UI is Chinese only for now.

**Install with your AI assistant:** ask it to *"install Agent Tray following the AI install steps in the README of https://github.com/Ariequ/agent-tray"*. Manually: install the .NET 8 SDK, then `git clone`, `dotnet build -c Release`, and run `bin\Release\net8.0-windows\AgentTray.exe`.

## License

[MIT](LICENSE)
