using System;
using System.Drawing;
using System.Windows.Forms;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.IO;
using System.Diagnostics;

namespace ChildDesktopMonitor
{
    public static class Program
    {
        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new ChildMonitorForm());
        }
    }

    // ============ 手写 IMsRdpExtendedSettings 互操作（无需 MSTSCLib/aximp） ============
    // 官方 IID：302D8188-0052-4807-806A-362B628F9AC5
    // vtable 顺序：put 在前、get 在后。写回校验保留，同时防止 vtable 顺序差异导致静默失败。
    // InterfaceIsIUnknown 已自带 IUnknown 三个槽位，不得再手工声明。
    [ComImport]
    [Guid("302D8188-0052-4807-806A-362B628F9AC5")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMsRdpExtendedSettings
    {
        // HRESULT put_Property(BSTR bstrPropertyName, VARIANT* pValue)
        [PreserveSig]
        int put_Property([MarshalAs(UnmanagedType.BStr)] string bstrPropertyName, ref object pValue);

        // HRESULT get_Property(BSTR bstrPropertyName, VARIANT* pValue)
        [PreserveSig]
        int get_Property([MarshalAs(UnmanagedType.BStr)] string bstrPropertyName, out object pValue);
    }

    // ============ AxHost 宿主：直接用 CLSID ============
    public class RdpClientAxHost : AxHost
    {
        // CLSID_MsRdpClient10 / MsRdpClient10NotSafeForScripting（Windows 10/11 已注册）。
        // AxHost 构造串支持 "clsid:" 前缀或裸 GUID（内部 new Guid() 解析成功即按 CLSID 处理，
        // 解析失败才按 ProgID 走 CLSIDFromProgID）。
        // 若系统缺少 mstscax.dll 导致创建失败，可回退 ProgID "MsTscAx.MsTscAx"。
        public RdpClientAxHost() : base("A0C63C30-F08D-4AB4-907C-34905D770C7D") { }

        public object GetRdpOcx()
        {
            return GetOcx();
        }
    }

    public class ChildMonitorForm : Form
    {
        static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
        static readonly string HandoffFile = BaseDir + @"\child-session.txt";
        const string MonitorEventName = @"Global\ChildDesktopMonitorAlive";
        const string MonitorMutexName = @"Local\ChildDesktopMonitor";
        const string LauncherTaskName = "ChildDesktopLauncher";
        const int PollLimit = 600; // 600 x 500ms = 5 分钟（含登录时间）

        RdpClientAxHost rdpHost;
        Timer pollTimer;
        bool connected = false;
        uint childSessionId = 0;
        System.Threading.EventWaitHandle aliveHandle = null;
        int pollCount = 0;
        System.Threading.Mutex monitorMutex;

        public ChildMonitorForm()
        {
            Text = "子桌面监视窗口";
            ClientSize = new Size(1280, 720);
            StartPosition = FormStartPosition.CenterScreen;
            MinimizeBox = true;
            MaximizeBox = true;
            FormBorderStyle = FormBorderStyle.Sizable;
        }

        bool initDone = false;
        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (initDone) return;
            initDone = true;
            BeginInvoke((Action)InitConnect);
        }

        void InitConnect()
        {

            // 日志/交接文件目录必须先存在
            try { Directory.CreateDirectory(BaseDir); } catch { }

            // 管理员权限检查
            if (!IsAdministrator())
            {
                MessageBox.Show("请以管理员身份运行本程序。", "权限不足",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                Close();
                return;
            }

            // 防多开：同一时刻系统只允许一个已连接的子会话
            bool createdNew;
            try
            {
                monitorMutex = new System.Threading.Mutex(true, MonitorMutexName, out createdNew);
            }
            catch
            {
                monitorMutex = null;
                createdNew = false;
            }
            if (!createdNew)
            {
                MessageBox.Show("监视窗口已在运行。系统同一时刻只支持一个子会话连接。",
                    "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                Close();
                return;
            }

            // 1. 启用子会话（一次性；官方未要求重启，多数环境立即生效）
            bool childEnabled;
            if (!ChildSessionNative.WTSIsChildSessionsEnabled(out childEnabled) || !childEnabled)
            {
                if (!ChildSessionNative.WTSEnableChildSessions(true))
                {
                    int err = Marshal.GetLastWin32Error();
                    MessageBox.Show("启用子会话失败。错误码: " + err +
                        "\n请确认系统非 Windows RT / Server Core / Hyper-V Server，并以管理员运行。",
                        "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    Close();
                    return;
                }
                MessageBox.Show("已启用子会话。若稍后连接失败，可重启系统后重试。",
                    "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }

            // 2. 创建 RDP ActiveX 宿主
            rdpHost = new RdpClientAxHost();
            rdpHost.Dock = DockStyle.Fill;
            ((System.ComponentModel.ISupportInitialize)rdpHost).BeginInit();
            Controls.Add(rdpHost);
            ((System.ComponentModel.ISupportInitialize)rdpHost).EndInit();
            Log("AxHost added");

            try { IntPtr forceHandle = rdpHost.Handle; }
            catch (Exception ex)
            {
                MessageBox.Show("创建 RDP 控件失败（可能缺少 mstscax.dll）。\n" + ex.Message,
                    "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Close();
                return;
            }

            object ocx = rdpHost.GetRdpOcx();
            if (ocx == null)
            {
                MessageBox.Show("无法获取 RDP ActiveX 控件对象。", "错误",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                Close();
                return;
            }

            dynamic rdp = ocx; // IMsTscAx / IMsRdpClient 基于 IDispatch，可用 dynamic 调用

            try
            {
                // ConnectToChildSession=true 时所有连接重定向到 localhost，
                // Server 仅作兜底，不会真正连接远程主机。
                rdp.Server = "localhost"; Log("Server ok");
                rdp.DesktopWidth = 1280; Log("Width ok");
                rdp.DesktopHeight = 720; Log("Height ok");
                rdp.ColorDepth = 32; Log("ColorDepth ok");

                // 注意：Redirect* 系列位于 IMsRdpClientAdvancedSettings（rdp.AdvancedSettings），
                // 不在控件默认接口上。直接写 rdp.RedirectXxx 会抛 RuntimeBinderException
                // 并被 catch 吞掉，"关闭重定向"会静默失效。
                dynamic adv = rdp.AdvancedSettings;
                try { adv.EnableCredSspSupport = true; Log("CredSSP ok"); } catch (Exception ex2) { Log("CredSSP fail: " + ex2.Message); }
                try { adv.SmartSizing = true; Log("SmartSizing ok"); } catch (Exception ex2) { Log("SmartSizing fail: " + ex2.Message); }
                adv.RedirectClipboard = false;
                adv.RedirectPrinters = false;
                adv.RedirectSmartCards = false;
                adv.RedirectPorts = false;
                adv.RedirectDrives = false;
            }
            catch (Exception ex)
            {
                Log("设置 RDP 属性失败: " + ex.Message);
            }

            // 3. 关键步骤：设置命名属性 ConnectToChildSession（IMsRdpExtendedSettings，IUnknown 派生，不能用 dynamic）
            IMsRdpExtendedSettings ext = (IMsRdpExtendedSettings)ocx; // RCW 自动 QueryInterface
            object vtTrue = true;
            int hr = ext.put_Property("ConnectToChildSession", ref vtTrue);
            if (hr >= 0)
            {
                // 写回校验：确认属性真的被置为 true（同时防类型库 vtable 顺序差异导致静默失败）
                object verify = null;
                int hrGet = ext.get_Property("ConnectToChildSession", out verify);
                if (hrGet < 0 || !(verify is bool) || !(bool)verify)
                {
                    hr = unchecked((int)0x80004005); // E_FAIL
                    Log("ConnectToChildSession 写回校验失败, hrGet=0x" + hrGet.ToString("X8"));
                }
            }
            if (hr < 0)
            {
                MessageBox.Show("设置 ConnectToChildSession 失败，HRESULT=0x" +
                    hr.ToString("X8") + "\n系统可能不支持子会话（Windows RT/Core/Hyper-V）。",
                    "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Close();
                return;
            }

            // 4. 连接：自动以当前用户登录子会话，不提示凭据；
            //    首次连接会创建子会话（创建前 WTSGetChildSessionId 返回 (ULONG)-1）。
            Log("put_Property ok, calling Connect");
            try { rdp.Connect(); Log("Connect returned"); }
            catch (Exception ex) { Log("Connect failed: " + ex.Message); }

            // 5. 轮询连接状态（免去 COM 事件汇收点复杂度），带 60 秒超时
            pollTimer = new Timer();
            pollTimer.Interval = 500;
            pollTimer.Tick += OnPoll;
            pollTimer.Start();
        }

        void OnPoll(object sender, EventArgs e)
        {
            if (connected) return;
            pollCount++;
            try
            {
                dynamic rdp = rdpHost.GetRdpOcx();
                if (rdp != null && rdp.Connected == 1) // IMsTscAx.Connected: 0 未连接 / 1 已连接
                {
                    connected = true;
                    pollTimer.Stop();
                    OnChildSessionConnected();
                    return;
                }
            }
            catch (Exception ex)
            {
                Log("轮询连接状态失败: " + ex.Message);
            }
            if (pollCount >= PollLimit)
            {
                pollTimer.Stop();
                Log("连接超时（" + (PollLimit * 500 / 1000) + " 秒）");
                MessageBox.Show("连接子会话超时。可能原因：\n" +
                    "1) 家庭版/22H2 环境下子会话可能不可用；\n" +
                    "2) 凭据委派组策略 Allow delegating default credentials 被禁用，导致弹凭据框被阻；\n" +
                    "3) 需要重启系统一次。\n详情见 monitor.log。",
                    "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        void OnChildSessionConnected()
        {
            // 1. 读取子会话 ID（连接成功后才存在）
            uint sid;
            if (!ChildSessionNative.WTSGetChildSessionId(out sid) || sid == 0xFFFFFFFFu)
            {
                // 登录画面阶段子会话 ID 可能尚未就绪，持续重试等用户登录
                Log("connected, waiting child session id");
                if (pollTimer == null) { pollTimer = new Timer(); pollTimer.Interval = 500; pollTimer.Tick += OnPoll; }
                connected = false; pollCount = 0; pollTimer.Start();
                return;
            }
            childSessionId = sid;

            // 2. 写交接文件，供 SYSTEM Launcher 读取
            try { File.WriteAllText(HandoffFile, childSessionId.ToString()); }
            catch (Exception ex)
            {
                MessageBox.Show("写入交接文件失败: " + ex.Message, "错误",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }

            // 3. 创建跨会话存活事件（手动重置，供 Worker 检测监视窗口存活）
            // 安全：ACL 仅授予当前用户（Worker 以同一账户运行），
            // 不给 World 权限，防止其他用户伪造"监视窗口存活"。
            try
            {
                var sec = new System.Security.AccessControl.EventWaitHandleSecurity();
                sec.AddAccessRule(new System.Security.AccessControl.EventWaitHandleAccessRule(
                    WindowsIdentity.GetCurrent().User,
                    System.Security.AccessControl.EventWaitHandleRights.FullControl,
                    System.Security.AccessControl.AccessControlType.Allow));
                bool created;
                aliveHandle = new System.Threading.EventWaitHandle(
                    true, System.Threading.EventResetMode.ManualReset, MonitorEventName, out created, sec);
                aliveHandle.Set();
                Log("alive event created=" + created);
            }
            catch (Exception ex) { Log("alive event failed: " + ex.Message); }

            // 4. 立即触发 Launcher（计划任务由 install.ps1 注册；未注册时忽略）
            try
            {
                Process.Start("schtasks.exe", "/Run /TN \"" + LauncherTaskName + "\"");
            }
            catch { }

            Log("Child session " + childSessionId + " connected, launcher triggered");
            Text = "子桌面监视窗口 - 会话 " + childSessionId;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            try { if (pollTimer != null) pollTimer.Stop(); } catch { }

            if (rdpHost != null)
            {
                try
                {
                    dynamic rdp = rdpHost.GetRdpOcx();
                    if (rdp != null && rdp.Connected == 1)
                    {
                        rdp.Disconnect(); // 断开后子会话保留、状态变 Disconnected（官方行为）
                    }
                }
                catch { }
                try { rdpHost.Dispose(); } catch { }
                rdpHost = null;
            }

            // 释放存活事件（句柄关闭 → 内核对象销毁 → Worker 检测到丢失）
            if (aliveHandle != null)
            {
                try { aliveHandle.Reset(); } catch { }
                aliveHandle.Dispose();
                aliveHandle = null;
            }

            // 删除交接文件，避免 Launcher 读到过期 ID
            try { if (File.Exists(HandoffFile)) File.Delete(HandoffFile); } catch { }

            if (monitorMutex != null)
            {
                try { monitorMutex.ReleaseMutex(); } catch { }
                try { monitorMutex.Dispose(); } catch { }
                monitorMutex = null;
            }

            base.OnFormClosing(e);
        }

        static void Log(string msg)
        {
            try
            {
                File.AppendAllText(BaseDir + @"\monitor.log",
                    DateTime.Now.ToString("HH:mm:ss") + " " + msg + "\r\n");
            }
            catch { }
        }

        private static bool IsAdministrator()
        {
            WindowsIdentity identity = WindowsIdentity.GetCurrent();
            WindowsPrincipal principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    public static class ChildSessionNative
    {
        [DllImport("wtsapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool WTSIsChildSessionsEnabled(
            [MarshalAs(UnmanagedType.Bool)] out bool pbEnabled);

        // 启用/禁用子会话。需要管理员权限。
        [DllImport("wtsapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool WTSEnableChildSessions([MarshalAs(UnmanagedType.Bool)] bool bEnable);

        // 取得当前会话的子会话 ID；无子会话时输出 (ULONG)-1（0xFFFFFFFF）。
        // 注意：必须从「父会话」（监视窗口所在会话）调用才有效；
        // 从会话 0（服务）调用没有意义。
        [DllImport("wtsapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool WTSGetChildSessionId(out uint pSessionId);
    }
}
