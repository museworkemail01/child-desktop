using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.IO;

public class Worker
{
    // ===================== 路径与常量 =====================
    static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
    static readonly string LogFile = BaseDir + @"\worker.log";
    const string MonitorEventName = @"Global\ChildDesktopMonitorAlive";
    // 普通用户进程默认没有 SeCreateGlobalPrivilege，无法创建 Global\ 命名对象；
    // Worker 只会在唯一子会话内被拉起，Local\ 互斥体足以防多开。
    const string WorkerMutexName = @"Local\ChildDesktopWorker";
    static readonly string StopFile1 = BaseDir + @"\STOP";            // 协议规定位置
    static readonly string StopFile2 = BaseDir + @"\mailbox\STOP";    // 简化版兼容位置

    static Mutex workerMutex; // 进程生命周期内保持引用，防止 GC 提前释放句柄

    // ===================== DPI 感知 =====================
    [DllImport("user32.dll")]
    static extern bool SetProcessDPIAware();

    // ===================== 屏幕（虚拟屏幕，多显示器安全） =====================
    [DllImport("user32.dll")]
    static extern int GetSystemMetrics(int nIndex);
    const int SM_XVIRTUALSCREEN = 76;
    const int SM_YVIRTUALSCREEN = 77;
    const int SM_CXVIRTUALSCREEN = 78;
    const int SM_CYVIRTUALSCREEN = 79;

    static int ScreenLeft, ScreenTop, ScreenWidth, ScreenHeight;

    static void LoadScreenMetrics()
    {
        ScreenLeft = GetSystemMetrics(SM_XVIRTUALSCREEN);
        ScreenTop = GetSystemMetrics(SM_YVIRTUALSCREEN);
        ScreenWidth = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        ScreenHeight = GetSystemMetrics(SM_CYVIRTUALSCREEN);
    }

    // ===================== 截图 =====================
    public static Bitmap CaptureScreen()
    {
        Bitmap bmp = new Bitmap(ScreenWidth, ScreenHeight, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(ScreenLeft, ScreenTop, 0, 0,
                new Size(ScreenWidth, ScreenHeight), CopyPixelOperation.SourceCopy);
        }
        return bmp;
    }

    public static void SaveScreenshot(string path, ImageFormat format, long quality = 80L)
    {
        using (Bitmap bmp = CaptureScreen())
        {
            if (format == ImageFormat.Jpeg)
            {
                ImageCodecInfo jpegCodec = GetEncoderInfo("image/jpeg");
                if (jpegCodec == null)
                {
                    WriteLog("JPEG codec missing, falling back to PNG");
                    bmp.Save(path, ImageFormat.Png);
                    return;
                }
                EncoderParameters encoderParams = new EncoderParameters(1);
                encoderParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
                bmp.Save(path, jpegCodec, encoderParams);
            }
            else // PNG 无损
            {
                bmp.Save(path, ImageFormat.Png);
            }
        }
    }

    private static ImageCodecInfo GetEncoderInfo(string mimeType)
    {
        ImageCodecInfo[] codecs = ImageCodecInfo.GetImageEncoders();
        foreach (ImageCodecInfo codec in codecs)
        {
            if (codec.MimeType == mimeType) return codec;
        }
        return null;
    }

    // ===================== SendInput 结构体与常量 =====================
    [StructLayout(LayoutKind.Sequential)]
    struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    // 原生 x64 INPUT：type@0（4 字节），union 因含 ULONG_PTR 成员按 8 字节对齐，
    // 从偏移 8 开始，sizeof(INPUT)==40。
    // 原 [FieldOffset(4)] 是 x86 布局（union@4、28 字节）：x64 下会使 SendInput
    // 数据整体错位 4 字节（鼠标 flags 被读成 0 退化为相对移动、键盘 wScan 丢失），
    // 输入全部失效。本进程强制 /platform:x64，Main 里另有 IntPtr.Size 守卫。
    [StructLayout(LayoutKind.Explicit)]
    struct INPUT
    {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public MOUSEINPUT mi;
        [FieldOffset(8)] public KEYBDINPUT ki;
        [FieldOffset(8)] public HARDWAREINPUT hi;
    }

    const int INPUT_MOUSE = 0;
    const int INPUT_KEYBOARD = 1;
    const uint MOUSEEVENTF_MOVE = 0x0001;
    const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    const uint MOUSEEVENTF_LEFTUP = 0x0004;
    const uint MOUSEEVENTF_WHEEL = 0x0800;
    const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    const uint KEYEVENTF_KEYUP = 0x0002;
    const uint KEYEVENTF_UNICODE = 0x0004;
    const ushort VK_RETURN = 0x0D;

    [DllImport("user32.dll", SetLastError = true)]
    static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    static uint SendInputChecked(INPUT[] inputs)
    {
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
        if (sent != (uint)inputs.Length)
        {
            WriteLog(string.Format("SendInput returned {0}/{1}, err={2}",
                sent, inputs.Length, Marshal.GetLastWin32Error()));
        }
        return sent;
    }

    // ===================== 鼠标操作（绝对坐标，虚拟屏幕映射） =====================
    public static void MouseMoveAbsolute(int x, int y)
    {
        int w = (ScreenWidth > 1) ? (ScreenWidth - 1) : 1;
        int h = (ScreenHeight > 1) ? (ScreenHeight - 1) : 1;
        int normalizedX = (int)Math.Round((x - ScreenLeft) * 65535.0 / w);
        int normalizedY = (int)Math.Round((y - ScreenTop) * 65535.0 / h);
        if (normalizedX < 0) normalizedX = 0;
        else if (normalizedX > 65535) normalizedX = 65535;
        if (normalizedY < 0) normalizedY = 0;
        else if (normalizedY > 65535) normalizedY = 65535;

        INPUT[] inputs = new INPUT[1];
        inputs[0].type = INPUT_MOUSE;
        inputs[0].mi.dx = normalizedX;
        inputs[0].mi.dy = normalizedY;
        inputs[0].mi.mouseData = 0;
        inputs[0].mi.dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE;
        inputs[0].mi.time = 0;
        inputs[0].mi.dwExtraInfo = IntPtr.Zero;
        SendInputChecked(inputs);
    }

    public static void MouseClickLeft(int x, int y)
    {
        MouseMoveAbsolute(x, y);
        Thread.Sleep(50);
        INPUT down = new INPUT();
        down.type = INPUT_MOUSE;
        down.mi.dwFlags = MOUSEEVENTF_LEFTDOWN;
        SendInputChecked(new INPUT[] { down });
        Thread.Sleep(30);
        INPUT up = new INPUT();
        up.type = INPUT_MOUSE;
        up.mi.dwFlags = MOUSEEVENTF_LEFTUP;
        SendInputChecked(new INPUT[] { up });
    }

    public static void MouseWheel(int delta)
    {
        INPUT[] inputs = new INPUT[1];
        inputs[0].type = INPUT_MOUSE;
        inputs[0].mi.mouseData = (uint)delta; // 正向上，负向下
        inputs[0].mi.dwFlags = MOUSEEVENTF_WHEEL;
        SendInputChecked(inputs);
    }

    // ===================== 键盘操作（Unicode 文本与单键） =====================
    public static void TypeText(string text)
    {
        if (text == null) return;
        string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (i > 0) SendKeyPress(VK_RETURN);
            string line = lines[i];
            foreach (char c in line)
            {
                // 协议要求禁止控制字符输入
                if (c < 0x20 || (c >= 0x7F && c < 0xA0)) continue;
                SendUnicodeChar(c);
            }
        }
    }

    static void SendUnicodeChar(char c)
    {
        // 注意：KEYEVENTF_UNICODE 仅支持 BMP 字符，代理对会被截断
        INPUT down = new INPUT();
        down.type = INPUT_KEYBOARD;
        down.ki.wVk = 0;
        down.ki.wScan = (ushort)c; // Unicode 字符
        down.ki.dwFlags = KEYEVENTF_UNICODE;
        SendInputChecked(new INPUT[] { down });

        INPUT up = new INPUT();
        up.type = INPUT_KEYBOARD;
        up.ki.wVk = 0;
        up.ki.wScan = (ushort)c;
        up.ki.dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP;
        SendInputChecked(new INPUT[] { up });
    }

    public static void SendKeyPress(ushort vk)
    {
        INPUT down = new INPUT();
        down.type = INPUT_KEYBOARD;
        down.ki.wVk = vk;
        down.ki.dwFlags = 0;
        SendInputChecked(new INPUT[] { down });

        INPUT up = new INPUT();
        up.type = INPUT_KEYBOARD;
        up.ki.wVk = vk;
        up.ki.dwFlags = KEYEVENTF_KEYUP;
        SendInputChecked(new INPUT[] { up });
    }

    // ===================== 窗口操作（仅能枚举当前会话的窗口） =====================
    [DllImport("user32.dll")]
    static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")]
    static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

    public static List<string> ListVisibleWindows()
    {
        List<string> result = new List<string>();
        EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
        {
            if (IsWindowVisible(hWnd))
            {
                StringBuilder sb = new StringBuilder(256);
                GetWindowText(hWnd, sb, sb.Capacity);
                if (sb.Length > 0)
                {
                    result.Add(sb.ToString());
                }
            }
            return true;
        }, IntPtr.Zero);
        return result;
    }

    public static void OpenNotepadAndFocus()
    {
        Process.Start("notepad.exe");
        // 等待窗口出现（最多 5 秒）
        for (int i = 0; i < 50; i++)
        {
            IntPtr hWnd = FindWindow("Notepad", null); // Win11 新版记事本类名仍为 "Notepad"
            if (hWnd != IntPtr.Zero)
            {
                SetForegroundWindow(hWnd);
                return;
            }
            Thread.Sleep(100);
        }
        IntPtr alt = FindWindow(null, "无标题 - 记事本");
        if (alt != IntPtr.Zero) SetForegroundWindow(alt);
    }

    // ===================== fail-closed 校验与存活性检测 =====================
    [DllImport("kernel32.dll")]
    static extern uint GetCurrentProcessId();

    [DllImport("kernel32.dll")]
    static extern bool ProcessIdToSessionId(uint dwProcessId, out uint pSessionId);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern int WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    static extern bool WTSQuerySessionInformation(
        IntPtr hServer,
        int SessionId,
        int WTSInfoClass,
        out IntPtr ppBuffer,
        out int pBytesReturned);

    [DllImport("wtsapi32.dll")]
    static extern void WTSFreeMemory(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenEvent(uint dwDesiredAccess, bool bInheritHandle, string lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr hObject);

    const int WTSInfoClass_ConnectState = 8;
    const uint EVENT_SYNCHRONIZE = 0x00100000;
    const uint WAIT_OBJECT_0 = 0;

    // 返回 0 表示通过；非 0 为失败退出码
    static int ValidateSession(int expectedSession)
    {
        uint currentPid = GetCurrentProcessId();
        uint currentSession;
        if (!ProcessIdToSessionId(currentPid, out currentSession))
        {
            WriteLog("ProcessIdToSessionId failed", 2);
            return 2;
        }

        if (currentSession != (uint)expectedSession)
        {
            WriteLog(string.Format("Session mismatch: expected {0}, actual {1}",
                expectedSession, currentSession), 1);
            return 1;
        }

        int consoleSession = WTSGetActiveConsoleSessionId();
        if (consoleSession == -1)
        {
            WriteLog("Cannot determine console session", 2);
            return 2;
        }

        if (currentSession == (uint)consoleSession)
        {
            WriteLog("Current session equals console session, refusing to run", 1);
            return 1;
        }

        // 再确认当前会话为 Active（连接状态），三保险
        if (!IsSessionActive(expectedSession))
        {
            WriteLog("Current session is not active, refusing to run", 4);
            return 4;
        }

        return 0;
    }

    // 监视窗口存活检测：Global 命名事件存在且已置位。
    // 监视窗口关闭时句柄销毁 → 内核对象销毁 → OpenEvent 失败。
    static bool IsMonitorAlive()
    {
        IntPtr hEvent = OpenEvent(EVENT_SYNCHRONIZE, false, MonitorEventName);
        if (hEvent == IntPtr.Zero) return false;
        uint result = WaitForSingleObject(hEvent, 0); // 手动重置事件，等待不消耗信号
        CloseHandle(hEvent);
        return result == WAIT_OBJECT_0;
    }

    // 子会话连接状态检测：监视窗口断开后子会话变 WTSDisconnected（官方行为）
    static bool IsSessionActive(int sessionId)
    {
        IntPtr buffer = IntPtr.Zero;
        int bytesReturned;
        if (WTSQuerySessionInformation(IntPtr.Zero, sessionId, WTSInfoClass_ConnectState,
            out buffer, out bytesReturned))
        {
            int state = Marshal.ReadInt32(buffer);
            WTSFreeMemory(buffer);
            return state == 0; // WTSActive
        }
        return false; // 查询失败视为不活跃
    }

    // ===================== 日志 =====================
    static void WriteLog(string message, int exitCode = -1)
    {
        try
        {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " [INFO] " + message;
            if (exitCode >= 0)
                line += " (exit code " + exitCode + ")";
            File.AppendAllText(LogFile, line + Environment.NewLine);
        }
        catch { /* 忽略 */ }
    }

    // ===================== 主入口 =====================
    public static int Main(string[] args)
    {
        // 0. x64 守卫：INPUT 结构按 x64 布局定义（union 偏移 8），x86 进程直接拒绝
        if (IntPtr.Size != 8)
        {
            WriteLog("Worker must run as x64 (INPUT layout is x64-specific)", 6);
            return 6;
        }

        // 1. DPI 感知 + 屏幕指标（必须在任何 GetSystemMetrics/截图之前）
        SetProcessDPIAware();
        LoadScreenMetrics();

        // 2. 解析期望会话 ID
        int expectedSession = ParseExpectedSession(args);
        if (expectedSession <= 0)
        {
            WriteLog("Missing or invalid --expected-session argument", 1);
            return 1;
        }

        // 3. 防多开（重复触发计划任务时第二个实例立即退出）
        //    Local\ 互斥体：Worker 只会在子会话内被拉起，会话内唯一即全局唯一；
        //    普通用户无 SeCreateGlobalPrivilege，不能创建 Global\ 命名对象。
        bool createdNew;
        try
        {
            workerMutex = new Mutex(true, WorkerMutexName, out createdNew);
        }
        catch
        {
            WriteLog("Cannot create worker mutex", 5);
            return 5;
        }
        if (!createdNew)
        {
            WriteLog("Another worker is already running", 5);
            return 5;
        }

        // 4. fail-closed 校验：任何环节不确定即退出，绝不操作
        int ret = ValidateSession(expectedSession);
        if (ret != 0) return ret;

        WriteLog("Worker started in child session " + expectedSession +
            ", screen " + ScreenWidth + "x" + ScreenHeight);

        // 5. 主循环：STOP（250ms）/ 信箱轮询（500ms）/ 存活性检查（1.5s），
        //    任一条件不满足立即停止；STOP 一经触发永久停止，删除 STOP 不自动恢复
        Mailbox.EnsureDirs();
        WriteLog("Mailbox ready");
        int tick = 0;
        while (true)
        {
            Thread.Sleep(250);
            tick++;

            if (Mailbox.IsStopped())
            {
                WriteLog("STOP detected, exiting", 7);
                return 7;
            }

            if (tick % 6 == 0)
            {
                if (!IsMonitorAlive())
                {
                    WriteLog("Monitor window gone, exiting", 3);
                    return 3;
                }
                if (!IsSessionActive(expectedSession))
                {
                    WriteLog("Child session no longer active, exiting", 4);
                    return 4;
                }
            }

            if (tick % 2 == 0)
            {
                int session = expectedSession;
                if (Mailbox.Poll(delegate { return ValidateSession(session); }) < 0)
                {
                    WriteLog("STOP detected during mailbox poll, exiting", 7);
                    return 7;
                }
            }
        }
    }

    static int ParseExpectedSession(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--expected-session" && i + 1 < args.Length)
            {
                int v;
                if (int.TryParse(args[i + 1], out v)) return v;
            }
            else if (args[i].StartsWith("--expected-session="))
            {
                int v;
                if (int.TryParse(args[i].Substring("--expected-session=".Length), out v)) return v;
            }
        }
        return -1;
    }
}
