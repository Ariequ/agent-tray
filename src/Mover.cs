using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace AgentTray
{
    /// <summary>
    /// Moves a Claude Code session to another working directory.
    /// Claude Code keeps a session's transcript in a folder named after the directory the session was started in, and
    /// `claude --resume` only looks in the folder of the directory it is run from. Moving a session therefore means
    /// moving its transcript, and the folder of the same name beside it (subagent transcripts, the title), into the
    /// other directory's folder and resuming from there. What else Claude Code keeps for a session (file history,
    /// tasks) is filed under the session id alone and stays where it is. What belongs to the directory rather than to
    /// the session (memory, permissions, project settings) is not moved.
    /// This is the one place where the tool changes Claude Code's files, and only when asked on the command line.
    /// </summary>
    internal static class SessionMover
    {
        /// <summary>Exit hooks still write after the process is gone from the registry; the transcript must have been left alone this long.</summary>
        private const int QuietSeconds = 3;

        private static readonly string LogPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AgentTray", "move.log");

        /// <summary>
        /// Returns null once the session is moved (and resumed in a new tab, if asked), otherwise what went wrong.
        /// While a process still has the session open nothing is touched: it appends to the transcript for as long as it
        /// lives, and a transcript moved under it would be split in two. <paramref name="waited"/> says that happened.
        /// </summary>
        public static string Move(string sessionId, string targetDir, bool resume, TimeSpan patience, out bool waited)
        {
            waited = false;
            string err = MoveCore((sessionId ?? "").Trim().ToLowerInvariant(), targetDir, resume, patience, ref waited);
            if (err != null) Log("failed: " + err);
            return err;
        }

        private static string MoveCore(string id, string targetDir, bool resume, TimeSpan patience, ref bool waited)
        {
            if (!Guid.TryParse(id, out _)) return "会话 ID 不对，应该是 36 位的 UUID";
            string dir;
            try { dir = Path.GetFullPath(targetDir); } catch { return "目标目录不对：" + targetDir; }
            if (dir.Length > 3) dir = dir.TrimEnd('\\');
            if (!Directory.Exists(dir)) return "目标目录不存在：" + dir;

            FileInfo from = ClaudeCollector.Transcript(id);
            if (from == null) return "没找到这个会话的记录（还没发过消息的新会话没有记录）";
            string toDir = ClaudeCollector.ProjectDirOf(dir);
            if (ProcessScan.NormPath(from.DirectoryName) == ProcessScan.NormPath(toDir)) return "这个会话已经在目标目录下了";
            string to = Path.Combine(toDir, from.Name);
            string sideFrom = Path.Combine(from.DirectoryName, id), sideTo = Path.Combine(toDir, id);
            if (File.Exists(to) || Directory.Exists(sideTo)) return "目标目录下已经有这个会话的记录，没有覆盖：" + to;
            string title = ClaudeCollector.TitleOf(from);
            Log($"move {id} from {from.DirectoryName} to {toDir}");

            var seen = new HashSet<int>();
            DateTime deadline = DateTime.UtcNow + patience;
            while (true)
            {
                int pid = ClaudeRegistry.LivePidOf(id, anyKind: true);
                if (pid > 0 && seen.Add(pid)) { waited = true; Log($"session is open in process {pid}, waiting for it to close"); }
                bool open = pid > 0 || seen.Any(p => StillOn(p, id));
                from.Refresh();
                if (!from.Exists) return "等待期间会话记录不见了，没有迁移";
                bool quiet = (DateTime.UtcNow - from.LastWriteTimeUtc).TotalSeconds >= QuietSeconds;
                if (!open && quiet) break;
                if (DateTime.UtcNow > deadline)
                    return open ? $"等了 {patience.TotalHours:0.#} 小时，会话还开着，没有迁移" : "会话记录一直有人在写，没有迁移";
                Thread.Sleep(open ? 1000 : 500);
            }

            // Both are renames inside ~/.claude/projects, so neither can stop halfway.
            Directory.CreateDirectory(toDir);
            File.Move(from.FullName, to);
            if (Directory.Exists(sideFrom))
            {
                Exception last = null;
                for (int i = 0; i < 10; i++)
                {
                    try { Directory.Move(sideFrom, sideTo); last = null; break; }
                    catch (Exception e) { last = e; Thread.Sleep(300); }
                }
                if (last != null)
                {
                    try { File.Move(to, from.FullName); }
                    catch (Exception e) { return $"没能移动会话的附属目录（{last.Message}），记录也没能放回原处（{e.Message}），它现在在 {to}"; }
                    return $"没能移动会话的附属目录（{last.Message}），记录已放回原处";
                }
            }
            Log($"moved {from.Length} bytes{(Directory.Exists(sideTo) ? " and the session folder" : "")}");
            if (!resume) return null;

            var s = new Session
            {
                Source = Source.Claude, Jump = JumpKind.ResumeInNewTab, ProviderId = id, Cwd = dir, Title = title,
                ResumeCommand = $"cd /d \"{dir}\" && claude --resume {id}",
            };
            string err = Jumper.Jump(s);
            if (err != null) return $"会话已经迁到 {dir}，但没能自动打开：{err}。到那个目录下运行 claude --resume {id} 即可。";
            Log("resumed in a new tab at " + dir);
            return null;
        }

        /// <summary>
        /// A process seen with the session open, a moment after it stopped saying so: gone, moved on to another session
        /// (/clear, /resume), or on its way out with its registration already taken down, which still counts as open.
        /// </summary>
        private static bool StillOn(int pid, string id)
        {
            if (!"claude.exe".Equals(Native.ExeNameOf(pid), StringComparison.OrdinalIgnoreCase)) return false;
            var e = ClaudeRegistry.Of(pid, Native.ProcessStart(pid));
            return e == null || e.SessionId == id;
        }

        private static void Log(string line)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
                File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {line}\n", new UTF8Encoding(false));
            }
            catch { }
        }
    }
}
