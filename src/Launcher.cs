using System;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace ChildSessionLauncher
{
    class Program
    {
        // ---------------- 结构体 ----------------
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WTS_SESSION_INFO
        {
            public int SessionId;
            [MarshalAs(UnmanagedType.LPTStr)] public string pWinStationName;
            public WTS_CONNECTSTATE_CLASS State;
        }

        enum WTS_CONNECTSTATE_CLASS
        {
            WTSActive,
            WTSConnected,
            WTSConnectQuery,
            WTSShadow,
            WTSDisconnected,
            WTSIdle,
            WTSListen,
            WTSReset,
            WTSDown,
            WTSInit
        }

        [StructLayout(LayoutKind.Sequential)]
        struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct STARTUPINFO
        {
            public int cb;
            public string lpReserved;
            public string lpDesktop;
            public string lpTitle;
            public int dwX, dwY, dwXSize, dwYSize;
            public int dwXCountChars, dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput, hStdOutput, hStdError;
        }

        // ---------------- P/Invoke ----------------
        [DllImport("wtsapi32.dll", SetLastError = true)]
        static extern bool WTSEnumerateSessions(IntPtr hServer, int Reserved, int Version,
            out IntPtr ppSessionInfo, out int pCount);

        // 官方要求：调用进程须以 LocalSystem 运行并持有 SE_TCB_NAME 特权
        [DllImport("wtsapi32.dll", SetLastError = true)]
        static extern bool WTSQueryUserToken(int SessionId, out IntPtr phToken);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern int WTSGetActiveConsoleSessionId();

        [DllImport("wtsapi32.dll", SetLastError = true)]
        static extern bool WTSQuerySessionInformation(IntPtr hServer, int SessionId,
            int WTSInfoClass, out IntPtr ppBuffer, out int pBytesReturned);

        [DllImport("wtsapi32.dll")]
        static extern void WTSFreeMemory(IntPtr memory);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr hObject);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        static extern bool CreateProcessAsUser(
            IntPtr hToken,
            string lpApplicationName,
            string lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string lpCurrentDirectory,
            ref STARTUPINFO lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("userenv.dll", SetLastError = true)]
        static extern bool CreateEnvironmentBlock(out IntPtr lpEnvironment, IntPtr hToken, bool bInherit);

        [DllImport("userenv.dll", SetLastError = true)]
        static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool DuplicateTokenEx(
            IntPtr hExistingToken,
            uint dwDesiredAccess,
            IntPtr lpTokenAttributes,
            int ImpersonationLevel,
            int TokenType,
            out IntPtr phNewToken);

        // ---------------- 常量 ----------------
        const uint TOKEN_QUERY = 0x0008;
        const uint TOKEN_DUPLICATE = 0x0002;
        const uint TOKEN_ASSIGN_PRIMARY = 0x0001;
        const uint TOKEN_ADJUST_DEFAULT = 0x0080;
        const uint TOKEN_ADJUST_SESSIONID = 0x0100;
        const uint STANDARD_RIGHTS_REQUIRED = 0x000F0000;
        const uint TOKEN_ALL_ACCESS = STANDARD_RIGHTS_REQUIRED | TOKEN_ASSIGN_PRIMARY |
            TOKEN_DUPLICATE | TOKEN_QUERY | TOKEN_ADJUST_DEFAULT | TOKEN_ADJUST_SESSIONID;
        const uint PROCESS_QUERY_INFORMATION = 0x0400;
        const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
        const uint CREATE_NO_WINDOW = 0x08000000;
        const uint STARTF_USESHOWWINDOW = 0x00000001;
        const short SW_SHOWNORMAL = 1;

        const int WTSInfoClass_UserName = 5;      // WTSUserName
        const int WTSInfoClass_ConnectState = 8;  // WTSConnectState

        static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
        static readonly string HandoffFile = BaseDir + @"\child-session.txt";
        static readonly string LogFile = BaseDir + @"\launcher.log";
        const int HandoffTimeoutSec = 60;

        static int Main(string[] args)
        {
            Log("Launcher started.");
            try
            {
                // 1. 等待监视窗口写完交接文件（子会话在监视窗口 Connect 后才存在）
                int childSessionId = WaitForHandoffFile(HandoffTimeoutSec);
                if (childSessionId == -1)
                {
                    Log("Handoff file timeout, trying enumeration fallback.");
                    childSessionId = FindChildSessionFallback();
                }
                if (childSessionId == -1)
                {
                    Log("No child session found. Exiting.");
                    return 11;
                }
                Log("Child session ID: " + childSessionId);

                // 2. 子会话必须处于 Active（监视窗口已连接），否则 Worker 会立刻 fail-closed
                if (!IsSessionActive(childSessionId))
                {
                    Log("Child session is not active, retry later.");
                    return 16;
                }

                // 2b. 合理性校验：交接文件可能残留旧 ID（会话 ID 会被复用），
                //     防止把 Worker 注入其他用户的活动 RDP 会话
                if (!IsPlausibleChildSession(childSessionId))
                {
                    Log("Session " + childSessionId + " failed plausibility check, aborting.");
                    return 17;
                }

                // 3. 获取子会话用户令牌（LocalSystem + SE_TCB_NAME）
                IntPtr userToken = IntPtr.Zero;
                if (!WTSQueryUserToken(childSessionId, out userToken))
                {
                    Log("WTSQueryUserToken failed: " + Marshal.GetLastWin32Error() +
                        ", trying explorer.exe token fallback...");
                    userToken = GetExplorerTokenInSession(childSessionId);
                    if (userToken == IntPtr.Zero)
                    {
                        Log("Failed to obtain user token for session " + childSessionId);
                        return 12;
                    }
                }

                // 4. 复制为主令牌（CreateProcessAsUser 需要）
                IntPtr primaryToken = IntPtr.Zero;
                if (!DuplicateTokenEx(userToken, TOKEN_ALL_ACCESS, IntPtr.Zero,
                    2 /*SecurityImpersonation*/, 1 /*TokenPrimary*/, out primaryToken))
                {
                    Log("DuplicateTokenEx failed: " + Marshal.GetLastWin32Error());
                    CloseHandle(userToken);
                    return 13;
                }
                CloseHandle(userToken);

                // 5. 创建环境块
                IntPtr envBlock = IntPtr.Zero;
                if (!CreateEnvironmentBlock(out envBlock, primaryToken, false))
                {
                    Log("CreateEnvironmentBlock failed: " + Marshal.GetLastWin32Error());
                    CloseHandle(primaryToken);
                    return 14;
                }

                // 6. 启动 Worker
                string workerPath = BaseDir + @"\Worker.exe";
                string cmdLine = "\"" + workerPath + "\" --expected-session " + childSessionId;
                STARTUPINFO si = new STARTUPINFO();
                si.cb = Marshal.SizeOf(typeof(STARTUPINFO));
                // 关键：lpDesktop=NULL 的语义是"继承调用者桌面"。Launcher 以 SYSTEM 运行在
                // 会话 0 的服务桌面，若不显式指定，Worker 会继承服务桌面：不可见、截图黑屏、
                // SendInput/EnumWindows 全部失效。必须显式指定目标会话的交互桌面。
                // 每个交互会话（含 RDP 子会话）的交互窗口站都叫 WinSta0，桌面为 Default。
                si.lpDesktop = "winsta0\\default";
                si.dwFlags = (int)STARTF_USESHOWWINDOW;
                si.wShowWindow = SW_SHOWNORMAL;
                PROCESS_INFORMATION pi = new PROCESS_INFORMATION();

                bool result = CreateProcessAsUser(
                    primaryToken, null, cmdLine,
                    IntPtr.Zero, IntPtr.Zero, false,
                    CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW,
                    envBlock, BaseDir, ref si, out pi);

                if (!result)
                {
                    Log("CreateProcessAsUser failed: " + Marshal.GetLastWin32Error());
                    DestroyEnvironmentBlock(envBlock);
                    CloseHandle(primaryToken);
                    return 15;
                }

                Log("Worker started, PID=" + pi.dwProcessId);
                CloseHandle(pi.hProcess);
                CloseHandle(pi.hThread);
                DestroyEnvironmentBlock(envBlock);
                CloseHandle(primaryToken);
                return 0;
            }
            catch (Exception ex)
            {
                Log("Unhandled exception: " + ex.Message);
                return 99;
            }
        }

        // 合理性校验：非会话 0、非控制台、用户名与控制台用户一致（Active 由调用方先查）
        static bool IsPlausibleChildSession(int sessionId)
        {
            if (sessionId == 0) return false;
            int consoleSessionId = WTSGetActiveConsoleSessionId();
            if (consoleSessionId == -1 || sessionId == consoleSessionId) return false;
            string consoleUser = GetSessionUserName(consoleSessionId);
            string childUser = GetSessionUserName(sessionId);
            if (string.IsNullOrEmpty(childUser)) return false;
            // Windows 用户名大小写不敏感，用 OrdinalIgnoreCase 比较，避免大小写差异导致误拒
            if (!string.IsNullOrEmpty(consoleUser) &&
                !string.Equals(childUser, consoleUser, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        // 轮询等待监视窗口写交接文件（ONLOGON 触发时监视窗口可能尚未连接完成）
        static int WaitForHandoffFile(int timeoutSec)
        {
            for (int i = 0; i < timeoutSec; i++)
            {
                if (File.Exists(HandoffFile))
                {
                    try
                    {
                        string text = File.ReadAllText(HandoffFile).Trim();
                        int sid;
                        if (int.TryParse(text, out sid) && sid > 0)
                        {
                            return sid;
                        }
                    }
                    catch { /* 读取失败则继续等待 */ }
                }
                Thread.Sleep(1000);
            }
            return -1;
        }

        // 回退启发式：非控制台、Active、排除会话 0 与监听会话、用户名与控制台一致
        static int FindChildSessionFallback()
        {
            int consoleSessionId = WTSGetActiveConsoleSessionId();
            if (consoleSessionId == -1)
            {
                Log("Cannot determine console session.");
                return -1;
            }
            string consoleUser = GetSessionUserName(consoleSessionId);

            IntPtr ppSessionInfo = IntPtr.Zero;
            int count = 0;
            if (!WTSEnumerateSessions(IntPtr.Zero, 0, 1, out ppSessionInfo, out count))
            {
                Log("WTSEnumerateSessions failed: " + Marshal.GetLastWin32Error());
                return -1;
            }

            try
            {
                for (int i = 0; i < count; i++)
                {
                    IntPtr p = IntPtr.Add(ppSessionInfo, i * Marshal.SizeOf(typeof(WTS_SESSION_INFO)));
                    WTS_SESSION_INFO info = (WTS_SESSION_INFO)Marshal.PtrToStructure(p, typeof(WTS_SESSION_INFO));
                    if (info.SessionId == 0 || info.SessionId == consoleSessionId) continue;
                    if (info.State != WTS_CONNECTSTATE_CLASS.WTSActive) continue;

                    string user = GetSessionUserName(info.SessionId);
                    // 用户名为空或与控制台用户不同则跳过（避免误抓其他用户的 RDP 会话）；大小写不敏感比较
                    if (string.IsNullOrEmpty(user)) continue;
                    if (!string.IsNullOrEmpty(consoleUser) &&
                        !string.Equals(user, consoleUser, StringComparison.OrdinalIgnoreCase)) continue;

                    Log("Fallback found child session " + info.SessionId + " (user=" + user + ")");
                    return info.SessionId;
                }
            }
            finally
            {
                WTSFreeMemory(ppSessionInfo);
            }
            return -1;
        }

        static string GetSessionUserName(int sessionId)
        {
            IntPtr buffer = IntPtr.Zero;
            int bytes;
            if (WTSQuerySessionInformation(IntPtr.Zero, sessionId, WTSInfoClass_UserName,
                out buffer, out bytes))
            {
                string name = Marshal.PtrToStringUni(buffer);
                WTSFreeMemory(buffer);
                return name ?? "";
            }
            return "";
        }

        static bool IsSessionActive(int sessionId)
        {
            IntPtr buffer = IntPtr.Zero;
            int bytes;
            if (WTSQuerySessionInformation(IntPtr.Zero, sessionId, WTSInfoClass_ConnectState,
                out buffer, out bytes))
            {
                int state = Marshal.ReadInt32(buffer);
                WTSFreeMemory(buffer);
                return state == 0; // WTSActive
            }
            return false;
        }

        // 回退：取子会话内 explorer.exe 的令牌（SYSTEM 拥有 SeDebugPrivilege，可行）
        static IntPtr GetExplorerTokenInSession(int sessionId)
        {
            Process[] processes = Process.GetProcessesByName("explorer");
            foreach (Process p in processes)
            {
                if (p.SessionId != sessionId) continue;
                IntPtr hProcess = OpenProcess(PROCESS_QUERY_INFORMATION, false, p.Id);
                if (hProcess == IntPtr.Zero) continue;
                IntPtr token;
                if (OpenProcessToken(hProcess, TOKEN_DUPLICATE | TOKEN_QUERY | TOKEN_ASSIGN_PRIMARY, out token))
                {
                    CloseHandle(hProcess);
                    return token;
                }
                CloseHandle(hProcess);
            }
            return IntPtr.Zero;
        }

        static void Log(string message)
        {
            try
            {
                File.AppendAllText(LogFile,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + message + Environment.NewLine);
            }
            catch { /* 忽略日志写入错误 */ }
        }
    }
}
