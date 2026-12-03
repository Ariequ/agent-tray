using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace AgentTray
{
    internal static class Native
    {
        // ---------- processes ----------
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PROCESSENTRY32W
        {
            public uint dwSize, cntUsage, th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID, cntThreads, th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr snap, ref PROCESSENTRY32W e);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(IntPtr snap, ref PROCESSENTRY32W e);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(IntPtr h, out long creation, out long exit, out long kernel, out long user);
        [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(IntPtr h, int cls, ref PROCESS_BASIC_INFORMATION pbi, int len, out int retLen);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ReadProcessMemory(IntPtr h, IntPtr addr, byte[] buf, IntPtr size, out IntPtr read);

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_BASIC_INFORMATION
        {
            public IntPtr ExitStatus, PebBaseAddress, AffinityMask, BasePriority, UniqueProcessId, InheritedFromUniqueProcessId;
        }

        public sealed class Proc
        {
            public int Pid, ParentPid;
            public string Name;
        }

        public static List<Proc> SnapshotProcesses()
        {
            var list = new List<Proc>();
            IntPtr snap = CreateToolhelp32Snapshot(0x2, 0);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return list;
            try
            {
                var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
                if (Process32FirstW(snap, ref e))
                {
                    do { list.Add(new Proc { Pid = (int)e.th32ProcessID, ParentPid = (int)e.th32ParentProcessID, Name = e.szExeFile }); }
                    while (Process32NextW(snap, ref e));
                }
            }
            finally { CloseHandle(snap); }
            return list;
        }

        public static DateTime? ProcessStart(int pid)
        {
            IntPtr h = OpenProcess(0x1000, false, pid);
            if (h == IntPtr.Zero) return null;
            try { return GetProcessTimes(h, out long c, out _, out _, out _) ? DateTime.FromFileTimeUtc(c) : (DateTime?)null; }
            finally { CloseHandle(h); }
        }

        /// <summary>Reads the current directory and command line from another 64-bit process's PEB.</summary>
        public static bool ReadCwdAndCmd(int pid, out string cwd, out string cmd)
        {
            cwd = null; cmd = null;
            IntPtr h = OpenProcess(0x0410, false, pid);
            if (h == IntPtr.Zero) return false;
            try
            {
                var pbi = new PROCESS_BASIC_INFORMATION();
                if (NtQueryInformationProcess(h, 0, ref pbi, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _) != 0) return false;
                IntPtr pp = ReadPtr(h, pbi.PebBaseAddress + 0x20);
                if (pp == IntPtr.Zero) return false;
                cwd = ReadUnicodeString(h, pp + 0x38);
                cmd = ReadUnicodeString(h, pp + 0x70);
                return cwd != null;
            }
            finally { CloseHandle(h); }
        }

        private static IntPtr ReadPtr(IntPtr h, IntPtr addr)
        {
            var b = new byte[8];
            return ReadProcessMemory(h, addr, b, (IntPtr)8, out _) ? (IntPtr)BitConverter.ToInt64(b, 0) : IntPtr.Zero;
        }

        private static string ReadUnicodeString(IntPtr h, IntPtr addr)
        {
            var hdr = new byte[16];
            if (!ReadProcessMemory(h, addr, hdr, (IntPtr)16, out _)) return null;
            int len = BitConverter.ToUInt16(hdr, 0);
            IntPtr buf = (IntPtr)BitConverter.ToInt64(hdr, 8);
            if (len == 0 || buf == IntPtr.Zero) return "";
            var data = new byte[len];
            if (!ReadProcessMemory(h, buf, data, (IntPtr)len, out _)) return null;
            return Encoding.Unicode.GetString(data);
        }

        // ---------- console ----------
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool AttachConsole(int pid);
        [DllImport("kernel32.dll")] public static extern bool FreeConsole();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern int GetConsoleTitleW(StringBuilder sb, int size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern bool SetConsoleTitleW(string title);
        [DllImport("kernel32.dll")] public static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);

        private static readonly object ConsoleLock = new object();

        /// <summary>Runs an action while attached to another process's console. Serialized; Ctrl+C is ignored while attached.</summary>
        public static T WithConsole<T>(int pid, Func<T> body, T fallback)
        {
            lock (ConsoleLock)
            {
                FreeConsole();
                if (!AttachConsole(pid)) return fallback;
                try
                {
                    SetConsoleCtrlHandler(IntPtr.Zero, true);
                    return body();
                }
                catch { return fallback; }
                finally { FreeConsole(); }
            }
        }

        public static string ConsoleTitle(int pid)
        {
            return WithConsole(pid, () =>
            {
                var sb = new StringBuilder(1024);
                GetConsoleTitleW(sb, sb.Capacity);
                return sb.ToString();
            }, null);
        }

        // ---------- windows ----------
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] public static extern int GetWindowThreadProcessId(IntPtr h, out int pid);
        [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
        [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);

        public static void BringToFront(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            if (IsIconic(hwnd)) ShowWindow(hwnd, 9);
            if (!SetForegroundWindow(hwnd) || GetForegroundWindow() != hwnd)
            {
                keybd_event(0x12, 0, 0, UIntPtr.Zero);
                keybd_event(0x12, 0, 2, UIntPtr.Zero);
                SetForegroundWindow(hwnd);
            }
        }

        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int L, T, R, B; }
        [StructLayout(LayoutKind.Sequential)] private struct WINDOWPLACEMENT { public int length, flags, showCmd; public int minX, minY, maxX, maxY; public RECT normal; }
        [DllImport("user32.dll")] private static extern bool GetWindowPlacement(IntPtr h, ref WINDOWPLACEMENT wp);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr h);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
        private delegate bool EnumWindowsProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc p, IntPtr l);

        /// <summary>Largest visible top-level, unowned window of any process with this name.</summary>
        public static IntPtr MainWindowOf(string processName)
        {
            var pids = new HashSet<int>(System.Diagnostics.Process.GetProcessesByName(processName).Select(p => p.Id));
            if (pids.Count == 0) return IntPtr.Zero;
            IntPtr best = IntPtr.Zero; long bestArea = -1;
            EnumWindows((h, l) =>
            {
                GetWindowThreadProcessId(h, out int pid);
                if (!pids.Contains(pid) || !IsWindowVisible(h) || GetWindow(h, 4 /*GW_OWNER*/) != IntPtr.Zero) return true;
                var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
                GetWindowPlacement(h, ref wp);
                long area = (long)(wp.normal.R - wp.normal.L) * (wp.normal.B - wp.normal.T);
                if (area > bestArea) { bestArea = area; best = h; }
                return true;
            }, IntPtr.Zero);
            return best;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr h, StringBuilder sb, int n);

        /// <summary>Top-level windows of one window class, by Win32 rather than UI Automation: asking UIA for the desktop's
        /// children waits on every top-level window, and a single slow one there took 18 s.</summary>
        public static List<IntPtr> WindowsOfClass(string cls)
        {
            var list = new List<IntPtr>();
            var sb = new StringBuilder(256);
            EnumWindows((h, l) =>
            {
                sb.Clear();
                if (GetClassNameW(h, sb, sb.Capacity) > 0 && sb.ToString() == cls) list.Add(h);
                return true;
            }, IntPtr.Zero);
            return list;
        }

        /// <summary>True if the window is maximized, or minimized but will restore to maximized.</summary>
        public static bool WantsMaximized(IntPtr h)
        {
            if (h == IntPtr.Zero) return false;
            if (IsZoomed(h)) return true;
            var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
            return GetWindowPlacement(h, ref wp) && wp.showCmd == 2 && (wp.flags & 2 /*WPF_RESTORETOMAXIMIZED*/) != 0;
        }

        /// <summary>
        /// Apps like Codex call ShowWindow(SW_SHOWNORMAL) when a deep link wakes them, which drops a minimized-from-maximized
        /// window back to its normal size. Un-minimize it ourselves first (SW_RESTORE keeps the maximized state), then watch
        /// briefly and re-maximize if the app still knocks it down.
        /// </summary>
        public static void OpenKeepingMaximized(string processName, Action open)
        {
            IntPtr h = MainWindowOf(processName);
            bool wantMax = WantsMaximized(h);
            if (wantMax && IsIconic(h)) ShowWindow(h, 9 /*SW_RESTORE*/);
            open();
            if (!wantMax) return;
            System.Threading.Tasks.Task.Run(() =>
            {
                for (int i = 0; i < 20; i++)
                {
                    System.Threading.Thread.Sleep(100);
                    if (!IsZoomed(h) && !IsIconic(h)) { ShowWindow(h, 3 /*SW_MAXIMIZE*/); return; }
                }
            });
        }

        public static int ForegroundPid()
        {
            GetWindowThreadProcessId(GetForegroundWindow(), out int pid);
            return pid;
        }

        public static string ForegroundProcessName()
        {
            string exe = ExeNameOf(ForegroundPid());
            return exe == null ? null : System.IO.Path.GetFileNameWithoutExtension(exe);
        }

        /// <summary>
        /// The file name a running process was started from, e.g. "claude.exe"; null if no such process.
        /// Not Process.ProcessName: on .NET 8 that follows the file when it is renamed, and updaters rename a running
        /// exe to put the new one in its place (Claude Code leaves "claude.exe.old.&lt;time&gt;.&lt;pid&gt;"), after which every
        /// process of the old version would stop looking like the program it is.
        /// </summary>
        public static string ExeNameOf(int pid)
        {
            if (pid <= 0) return null;
            foreach (var p in SnapshotProcesses()) if (p.Pid == pid) return p.Name;
            return null;
        }

        // ---------- environment ----------
        [DllImport("userenv.dll", SetLastError = true)] private static extern bool CreateEnvironmentBlock(out IntPtr env, IntPtr token, bool inherit);
        [DllImport("userenv.dll")] private static extern bool DestroyEnvironmentBlock(IntPtr env);
        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();

        /// <summary>The environment a program gets when the user starts it from Explorer: machine + user variables, nothing inherited.</summary>
        private static Dictionary<string, string> LogonEnvironment()
        {
            if (!OpenProcessToken(GetCurrentProcess(), 0x0008 | 0x0002 | 0x0004 /*QUERY | DUPLICATE | IMPERSONATE*/, out IntPtr token)) return null;
            try
            {
                if (!CreateEnvironmentBlock(out IntPtr block, token, false)) return null;
                try
                {
                    var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (IntPtr p = block; ;)
                    {
                        string entry = Marshal.PtrToStringUni(p);
                        if (string.IsNullOrEmpty(entry)) break;
                        int eq = entry.IndexOf('=', 1); // names like "=C:" start with '='
                        if (eq > 0 && entry[0] != '=') env[entry.Substring(0, eq)] = entry.Substring(eq + 1);
                        p += (entry.Length + 1) * 2;
                    }
                    return env;
                }
                finally { DestroyEnvironmentBlock(block); }
            }
            finally { CloseHandle(token); }
        }

        /// <summary>
        /// Everything the tray launches (a resumed claude/codex in a new terminal tab, the desktop apps) inherits the tray's
        /// environment. If the tray itself was started from inside an agent session, that carries the session's private
        /// variables along: a resumed Claude Code then sees CLAUDE_CODE_CHILD_SESSION, takes itself for a sub-session and
        /// stops saving its transcript. So the tray drops whatever it inherited and runs with the plain logon environment.
        /// AGENTTRAY_* stays: those are this program's own switches.
        /// </summary>
        public static int ResetToLogonEnvironment()
        {
            int removed = 0;
            try
            {
                var clean = LogonEnvironment();
                if (clean == null || !clean.ContainsKey("SystemRoot") || !clean.ContainsKey("USERPROFILE")) return 0;
                foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
                {
                    string k = (string)e.Key;
                    if (k.Length == 0 || k[0] == '=' || k.StartsWith("AGENTTRAY_", StringComparison.OrdinalIgnoreCase) || clean.ContainsKey(k)) continue;
                    Environment.SetEnvironmentVariable(k, null);
                    removed++;
                }
                foreach (var kv in clean) Environment.SetEnvironmentVariable(kv.Key, kv.Value);
            }
            catch { }
            return removed;
        }
    }

    /// <summary>Minimal read-only SQLite access through Windows' built-in winsqlite3.dll.</summary>
    internal sealed class Sqlite : IDisposable
    {
        [DllImport("winsqlite3.dll", CharSet = CharSet.Ansi)] private static extern int sqlite3_open_v2(byte[] path, out IntPtr db, int flags, IntPtr vfs);
        [DllImport("winsqlite3.dll")] private static extern int sqlite3_close(IntPtr db);
        [DllImport("winsqlite3.dll")] private static extern int sqlite3_prepare16_v2(IntPtr db, [MarshalAs(UnmanagedType.LPWStr)] string sql, int n, out IntPtr stmt, IntPtr tail);
        [DllImport("winsqlite3.dll")] private static extern int sqlite3_step(IntPtr stmt);
        [DllImport("winsqlite3.dll")] private static extern int sqlite3_finalize(IntPtr stmt);
        [DllImport("winsqlite3.dll")] private static extern int sqlite3_column_count(IntPtr stmt);
        [DllImport("winsqlite3.dll")] private static extern int sqlite3_column_type(IntPtr stmt, int i);
        [DllImport("winsqlite3.dll")] private static extern long sqlite3_column_int64(IntPtr stmt, int i);
        [DllImport("winsqlite3.dll")] private static extern IntPtr sqlite3_column_text16(IntPtr stmt, int i);
        [DllImport("winsqlite3.dll")] private static extern int sqlite3_busy_timeout(IntPtr db, int ms);

        private IntPtr _db;

        public static Sqlite OpenReadOnly(string path)
        {
            var bytes = Encoding.UTF8.GetBytes(path + "\0");
            if (sqlite3_open_v2(bytes, out IntPtr db, 0x1, IntPtr.Zero) != 0) { if (db != IntPtr.Zero) sqlite3_close(db); return null; }
            sqlite3_busy_timeout(db, 500);
            return new Sqlite { _db = db };
        }

        public List<object[]> Query(string sql)
        {
            var rows = new List<object[]>();
            if (sqlite3_prepare16_v2(_db, sql, -1, out IntPtr st, IntPtr.Zero) != 0) return rows;
            try
            {
                int n = sqlite3_column_count(st);
                while (sqlite3_step(st) == 100)
                {
                    var r = new object[n];
                    for (int i = 0; i < n; i++)
                    {
                        switch (sqlite3_column_type(st, i))
                        {
                            case 1: r[i] = sqlite3_column_int64(st, i); break;
                            case 5: r[i] = null; break;
                            default: r[i] = Marshal.PtrToStringUni(sqlite3_column_text16(st, i)); break;
                        }
                    }
                    rows.Add(r);
                }
            }
            finally { sqlite3_finalize(st); }
            return rows;
        }

        public void Dispose()
        {
            if (_db != IntPtr.Zero) { sqlite3_close(_db); _db = IntPtr.Zero; }
        }
    }
}
