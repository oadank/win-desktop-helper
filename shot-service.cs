// shot-service — 自建 Session 1 多模态助手桥 (HTTP, 127.0.0.1:18800)
// 用途: Session 0 的任何 agent 通过 HTTP 请求, 让运行在用户会话(Session 1)的本服务:
//   看: 截图(全屏/区域/窗口/显示器) + 活动窗口信息 + 显示器元数据
//   动: 鼠标移动/点击/滚轮 + 键盘输入(含中文)/组合键 — T1 Safe Computer Control (Level 1)
// 绕开 Session 0 无显示/无输入通道的内核限制 (GDI 直截黑屏, SendInput 无目标)
// 编译 (系统自带 .NET Framework 4.8, C#5 语法):
//   C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /optimize+ ^
//     /out:shot-service.exe /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll shot-service.cs
//   (改码前必须先 Stop-Process shot-service, 否则 exe 被锁 CS0016)
// API:
//   GET /health                      存活/会话检查
//   -- 看 --
//   GET /shot?region=all             全部屏幕(虚拟屏并集) [默认]
//   GET /shot?screen=0               指定显示器(下标)
//   GET /shot?x=0&y=0&w=800&h=600    任意矩形(物理像素)
//   GET /shot?window=标题关键词       按窗口标题截取窗口区域
//   GET /active                      当前活动窗口: {title, process, rect}
//   GET /monitors                    显示器元数据: [{index,bounds,primary,device}]
//   -- 动 (Level 1 低风险, 需当前会话=Session 1) --
//   GET /mouse/move?x=100&y=200      移动鼠标(物理像素)
//   GET /mouse/click?x=&y=&button=left|right|middle&double=0|1   点击(可带坐标)
//   GET /mouse/scroll?delta=120      滚轮(正上负下, 典型±120)
//   GET /keyboard/type?text=...      键盘输入(URL编码, 支持中文/emoji/换行)
//   GET /keyboard/press?keys=ctrl+shift+a   组合键(修饰符: ctrl/shift/alt/win)
//   GET /taskbar-volume[?enabled=0|1&step=N&reverse=1]   任务栏滚轮调音量(常驻, 查状态/开关/步进/反向)
// 保存: <用户图片目录>\Screenshots\shot_yyyy-MM-dd_HH-mm-ss-fff.png (可用环境变量 WDH_SHOT_DIR 覆盖)
// 自启: HKCU\...\Run\shot-service + shot-watcher(崩溃自愈) + 计划任务 dsh-shot-helper(手动拉起)
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

public partial class ShotService
{
    const int PORT = 18800;
    const string APP_VERSION = "0.0.28";
    const string REPO_URL = "https://github.com/oadank/win-desktop-helper";
    // 最新版本检查: 走 releases/latest 的 302 重定向读 Location 尾部 tag — 零 GitHub API 调用零限流(60次/小时)
    const string LATEST_URL = REPO_URL + "/releases/latest";
    const string MUTEX_NAME = @"Global\WinDesktopHelper"; // 单实例互斥(跨会话, 防双进程)
    const string WATCHDOG_MUTEX = @"Global\WinDesktopHelperWatchdog"; // 看门狗专属互斥(与主互斥分离, 避免被主进程接管逻辑误杀)
    static Mutex instanceMutex;
    static string ShotDir = Environment.GetEnvironmentVariable("WDH_SHOT_DIR")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Screenshots");
    static readonly string LogPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "shot-service.log");
    static int MySession = Process.GetCurrentProcess().SessionId;
    static int ShotCount = 0;

    // ===== 资源台账与回收 (P0-3, 抄 web-access: 托管资源要有租约/回收, 健康检查要带账本) =====
    // 边界(刻意保守): ① 截图目录是用户的资产, 本回收器**永不删**里面的文件, 只报数;
    // ② 贴图窗**默认只记账不关窗** —— 不擅自关掉你正在看的图; 要自动回收须显式传 gc_pin_ttl_ms。
    static System.Threading.Timer resTimer;
    static int gcTicks = 0;
    static int refsDropped = 0;
    public static long PinTtlMs = 0;
    static readonly List<string> ownedTempFiles = new List<string>();   // 只登记本服务自己写的中间文件
    static long ownedTempBytes = 0;

    static void StartResourceGc()
    {
        try { resTimer = new System.Threading.Timer(delegate { ResourceTick(); }, null, 20000, 60000); Log("[gc] resource ledger started"); }
        catch (Exception ex) { Log("[gc] start fail " + ex.Message); }
    }

    static void ResourceTick()
    {
        try
        {
            gcTicks++;
            refsDropped += UiRefTrim();
            if (PinTtlMs > 0)
            {
                List<IntPtr> stale = new List<IntPtr>();
                lock (PinForm.Ledger)
                {
                    foreach (KeyValuePair<IntPtr, DateTime> kv in PinForm.Ledger)
                        if ((DateTime.Now - kv.Value).TotalMilliseconds > PinTtlMs) stale.Add(kv.Key);
                }
                for (int i = 0; i < stale.Count; i++)
                {
                    try
                    {
                        Control c = Control.FromHandle(stale[i]);
                        PinForm pf = c as PinForm;
                        if (pf != null) { pf.Close(); PinForm.GcClosedCount++; }
                    }
                    catch (Exception ex) { Log("[gc] close pin fail " + ex.Message); }
                    lock (PinForm.Ledger) PinForm.Ledger.Remove(stale[i]);
                }
            }
            // 自己造的中间文件超过 30 分钟才删, 且只删登记过的 —— 绝不按目录扫射
            List<string> doomed = null;
            lock (ownedTempFiles) { foreach (string f in ownedTempFiles) { try { if ((DateTime.Now - File.GetLastWriteTime(f)).TotalMinutes > 30) { if (doomed == null) doomed = new List<string>(); doomed.Add(f); } } catch { } } }
            if (doomed != null)
                for (int i = 0; i < doomed.Count; i++)
                {
                    try { ownedTempBytes -= new FileInfo(doomed[i]).Length; File.Delete(doomed[i]); lock (ownedTempFiles) ownedTempFiles.Remove(doomed[i]); }
                    catch { }
                }
        }
        catch (Exception ex) { Log("[gc] tick err " + ex.Message); }
    }

    static void OwnTempFile(string path)
    {
        try { long len = new FileInfo(path).Length; lock (ownedTempFiles) { ownedTempFiles.Add(path); ownedTempBytes += len; } } catch { }
    }

    // 供 /health 与 /diag/resources 用的账本
    static string ResourceLedgerJson(bool detail)
    {
        int pins = 0; long oldestSec = 0;
        try
        {
            lock (PinForm.Ledger)
            {
                pins = PinForm.Ledger.Count;
                foreach (KeyValuePair<IntPtr, DateTime> kv in PinForm.Ledger)
                { long s = (long)(DateTime.Now - kv.Value).TotalSeconds; if (s > oldestSec) oldestSec = s; }
            }
        }
        catch { }
        int shotFiles = 0; long shotBytes = 0;
        try
        {
            string[] fs = Directory.GetFiles(ShotDir);
            for (int i = 0; i < fs.Length; i++)
            {
                string e = fs[i].ToLowerInvariant();
                if (e.EndsWith(".png") || e.EndsWith(".jpg") || e.EndsWith(".jpeg")) { shotFiles++; try { shotBytes += new FileInfo(fs[i]).Length; } catch { } }
            }
        }
        catch { }
        int ffm = 0;
        try { ffm = System.Diagnostics.Process.GetProcessesByName("ffmpeg").Length; } catch { }
        string j = "{\"pinnedWindows\":" + pins + ",\"pinOldestSec\":" + oldestSec
                 + ",\"pinAutoClose\":\"" + (PinTtlMs > 0 ? (PinTtlMs / 1000) + "s" : "off(只记账)") + "\""
                 + ",\"pinClosedTotal\":" + PinForm.ClosedCount + ",\"pinClosedByGc\":" + PinForm.GcClosedCount
                 + ",\"uiaRefs\":" + UiRefCount + ",\"refsDropped\":" + refsDropped
                 + ",\"ownedTempFiles\":" + ownedTempFiles.Count + ",\"ownedTempKB\":" + (ownedTempBytes / 1024)
                 + ",\"shotDirFiles\":" + shotFiles + ",\"shotDirMB\":" + (shotBytes / (1024 * 1024))
                 + ",\"shotDirProtected\":true"
                 + ",\"ffmpegProcesses\":" + ffm + (ffm > 2 ? ",\"ffmpeg_suspect_leak\":true" : "")
                 + ",\"gcTicks\":" + gcTicks + "}";
        if (!detail) return j;
        string pinsDetail = "";
        try
        {
            lock (PinForm.Ledger)
                foreach (KeyValuePair<IntPtr, DateTime> kv in PinForm.Ledger)
                {
                    string sep = pinsDetail == "" ? "" : ",";
                    pinsDetail += sep + "{\"hwnd\":" + kv.Key.ToInt64() + ",\"ageSec\":" + (long)(DateTime.Now - kv.Value).TotalSeconds + "}";
                }
        }
        catch { }
        string tf = "";
        lock (ownedTempFiles) foreach (string f in ownedTempFiles) { string sep = tf == "" ? "" : ","; tf += sep + "\"" + JsonEscape(f) + "\""; }
        // j 自身已闭合, 明细必须插在它的 } 之前。上一版直接拼尾巴, pinLedger 掉到 detail 外面,
        // 按 .detail.pinLedger 读就是空数组 —— 我当场被这个假空值骗了一次, 误判成"登记没生效"。
        return j.Substring(0, j.Length - 1) + ",\"pinLedger\":[" + pinsDetail + "],\"ownedTempList\":[" + tf + "]}";
    }
    static DateTime StartTime = DateTime.Now;
    static NotifyIcon TrayIcon;

    // ---- Win32 ----
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr value);   // Win10 1703+; -4 = PerMonitorV2
    [DllImport("shcore.dll")] static extern int SetProcessDpiAwareness(int value);               // 2 = per-monitor
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll", EntryPoint = "GetParent")] static extern IntPtr GetParentW(IntPtr h);
    [DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();   // 读序号不开剪贴板, 零竞争
    [DllImport("user32.dll")] static extern IntPtr GetClipboardOwner();          // 当前剪贴板所有者窗口(判来源应用)
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);
    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll", SetLastError = true)] static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowW(string cls, string title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags); // flags=2 PW_RENDERFULLCONTENT: 拍 DirectComposition/D2D 硬件层 (Win8.1+)
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetWindowTextW(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll")] static extern bool EnumWindows(Callback cb, IntPtr lp);
    delegate bool Callback(IntPtr h, IntPtr lp);
    delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")]
    static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    [DllImport("user32.dll", SetLastError = true)]
    static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    const uint INPUT_MOUSE = 0, INPUT_KEYBOARD = 1;
    const uint MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004;
    const uint MOUSEEVENTF_RIGHTDOWN = 0x0008, MOUSEEVENTF_RIGHTUP = 0x0010;
    const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020, MOUSEEVENTF_MIDDLEUP = 0x0040;
    const uint MOUSEEVENTF_WHEEL = 0x0800;
    const uint KEYEVENTF_EXTENDEDKEY = 0x0001, KEYEVENTF_KEYUP = 0x0002, KEYEVENTF_UNICODE = 0x0004;

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    struct INPUT
    {
        public uint type;
        public InputUnion U;
    }
    [StructLayout(LayoutKind.Explicit)]
    struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct MOUSEINPUT
    {
        public int dx; public int dy; public uint mouseData;
        public uint dwFlags; public uint time; public IntPtr dwExtraInfo;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct KEYBDINPUT
    {
        public ushort wVk; public ushort wScan; public uint dwFlags;
        public uint time; public IntPtr dwExtraInfo;
    }

    // 日志轮转 (2026-10-19 卡顿治理): 超 2MB → 旧内容转 .1 备份后截断。以前从不轮转, 22 万行/17MB,
    // 每帧 IO 越来越慢 (拉手柄卡顿的帮凶)。每天检一次, 不在热路径做 stat。
    static DateTime logRotateCheck = DateTime.MinValue;
    static void Log(string msg)
    {
        try
        {
            if ((DateTime.Now - logRotateCheck).TotalMinutes > 30)
            {
                logRotateCheck = DateTime.Now;
                try
                {
                    FileInfo fi = new FileInfo(LogPath);
                    if (fi.Exists && fi.Length > 2L * 1024 * 1024)
                    {
                        string bak = LogPath + ".1";
                        try { if (File.Exists(bak)) File.Delete(bak); } catch { }
                        File.Move(LogPath, bak);
                    }
                }
                catch { }
            }
            File.AppendAllText(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + msg + "\r\n");
        }
        catch { }
    }

    // 构建指纹: 本进程 exe 的修改时间+大小 (= csc 写出 exe 的时刻)。日志/托盘/气泡/health 都带它,
    // 用户肉眼比对"编译时间 vs 运行时间"即可确认跑的是不是刚编的
    static string BuildStamp()
    {
        try
        {
            string exe = Process.GetCurrentProcess().MainModule.FileName;
            FileInfo fi = new FileInfo(exe);
            return fi.LastWriteTime.ToString("MM-dd HH:mm") + " " + (fi.Length / 1024) + "KB";
        }
        catch { return "unknown"; }
    }
    static string BuildStampShort()
    {
        try
        {
            string exe = Process.GetCurrentProcess().MainModule.FileName;
            return new FileInfo(exe).LastWriteTime.ToString("MM-dd HH:mm");
        }
        catch { return "?"; }
    }

    // ---- 看: 屏幕/窗口 ----
    static Rectangle VirtualScreen()
    {
        int minX = int.MaxValue, minY = int.MaxValue, maxR = int.MinValue, maxB = int.MinValue;
        foreach (Screen s in Screen.AllScreens)
        {
            if (s.Bounds.X < minX) minX = s.Bounds.X;
            if (s.Bounds.Y < minY) minY = s.Bounds.Y;
            if (s.Bounds.Right > maxR) maxR = s.Bounds.Right;
            if (s.Bounds.Bottom > maxB) maxB = s.Bounds.Bottom;
        }
        return new Rectangle(minX, minY, maxR - minX, maxB - minY);
    }

    // 分级匹配: 标题完全相等 > 标题前缀 > 标题包含 > 仅按进程名; 可选 process 过滤
    // 2026-09-07 修: 旧版纯 IndexOf 包含匹配, title="微信" 命中 Edge 标签页标题(含"微信"二字) 实测误伤
    static IntPtr FindWindowByTitle(string keyword, string process)
    {
        if (keyword == "" && process == "") return IntPtr.Zero;
        System.Collections.Generic.List<IntPtr> exact = new System.Collections.Generic.List<IntPtr>();
        System.Collections.Generic.List<IntPtr> starts = new System.Collections.Generic.List<IntPtr>();
        System.Collections.Generic.List<IntPtr> contains = new System.Collections.Generic.List<IntPtr>();
        System.Collections.Generic.List<IntPtr> procOnly = new System.Collections.Generic.List<IntPtr>();
        string pnNeed = process;
        if (pnNeed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) pnNeed = pnNeed.Substring(0, pnNeed.Length - 4);
        EnumWindows(delegate(IntPtr h, IntPtr lp)
        {
            if (!IsWindowVisible(h)) return true;
            string t = WindowTitle(h);
            uint pid; GetWindowThreadProcessId(h, out pid);
            string pn = "";
            try { pn = Process.GetProcessById((int)pid).ProcessName; } catch { }
            if (pnNeed != "" && !string.Equals(pn, pnNeed, StringComparison.OrdinalIgnoreCase)) return true;
            if (pnNeed != "" && keyword == "") { procOnly.Add(h); return true; }
            if (keyword != "" && string.Equals(t, keyword, StringComparison.OrdinalIgnoreCase)) { exact.Add(h); return true; }
            if (keyword != "" && t.StartsWith(keyword, StringComparison.OrdinalIgnoreCase)) { starts.Add(h); return true; }
            if (keyword != "" && t.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0) { contains.Add(h); return true; }
            return true;
        }, IntPtr.Zero);
        if (exact.Count > 0) return exact[0];
        if (starts.Count > 0) return starts[0];
        if (contains.Count > 0) return contains[0];
        if (procOnly.Count > 0) return procOnly[0];
        return IntPtr.Zero;
    }

    static IntPtr FindWindowByTitle(string keyword) { return FindWindowByTitle(keyword, ""); }

    static string WindowJsonByTitle(string keyword) { return WindowJsonByTitle(keyword, ""); }

    static string WindowTitle(IntPtr h)
    {
        StringBuilder sb = new StringBuilder(1024);
        GetWindowTextW(h, sb, 1024);
        return sb.ToString();
    }

    static string DoShot(Rectangle r)
    {
        using (Bitmap bmp = new Bitmap(r.Width, r.Height, PixelFormat.Format32bppArgb))
        {
            using (Graphics g = Graphics.FromImage(bmp))
                g.CopyFromScreen(r.X, r.Y, 0, 0, new Size(r.Width, r.Height));
            string name = "shot_" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss-fff") + ".png";
            string path = Path.Combine(ShotDir, name);
            bmp.Save(path, ImageFormat.Png);
            return path;
        }
    }

    // 2026-10-22 P0-2: 从截图文件名提取帧时间戳 (shot_yyyy-MM-dd_HH-mm-ss-fff) — 调用方据此发现拿到的是旧帧
    static string FrameTsFrom(string fp)
    {
        try
        {
            string n = Path.GetFileNameWithoutExtension(fp);
            if (n.StartsWith("shot_")) n = n.Substring(5);
            n = n.Replace('_', ' ');
            DateTime t;
            if (DateTime.TryParseExact(n, "yyyy-MM-dd HH-mm-ss-fff", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out t))
                return t.ToString("yyyy-MM-ddTHH:mm:ss.fff");
        }
        catch { }
        return DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fff");
    }

    // ---- 坐标轴叠印 (AI 定位专用, 2026-09-17 老大方案) ----
    // 目的: 截图叠加屏幕绝对坐标网格, AI 看图直接读出目标元素坐标, 不用图像处理算 bbox、不用盲估。
    // 关键: 标的是**屏幕绝对坐标**(r.X/r.Y 偏移已加回), 读出的数字可直接喂 mouse_click。
    // 默认关闭, 只有显式传 axes=1 才叠 —— 人手动截图/日常用不受影响。
    static string DoShotAxes(Rectangle r)
    {
        using (Bitmap bmp = new Bitmap(r.Width, r.Height, PixelFormat.Format32bppArgb))
        {
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(r.X, r.Y, 0, 0, new Size(r.Width, r.Height));
                DrawAxes(g, r);
            }
            string name = "shot_axes_" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss-fff") + ".png";
            string path = Path.Combine(ShotDir, name);
            bmp.Save(path, ImageFormat.Png);
            return path;
        }
    }

    // 网格线密度(2026-09-17 按老大"准确率优先"调密):
    //   AXES_MINOR = 细网格间距(20px, 提高读数精度)
    //   AXES_MAJOR = 主网格/数字标注间距(100px)
    //   实际: 20px 细线 + 100px 主线上带数字; 交点画小十字便于 AI 对齐
    const int AXES_MINOR = 20;
    const int AXES_MAJOR = 100;

    static void DrawAxes(Graphics g, Rectangle r)
    {
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.None;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

        // 细网格: 1px 淡青线(透明度低, 不挡内容)
        using (Pen penMinor = new Pen(Color.FromArgb(55, 0, 190, 255), 1f))
        // 主网格: 稍明显的青线
        using (Pen penMajor = new Pen(Color.FromArgb(125, 0, 160, 255), 1f))
        // 刻度数字: 亮黄字 + 纯黑实底(保证任何底图上都清晰可读)
        using (Font fnt = new Font("Consolas", 11f, FontStyle.Bold, GraphicsUnit.Pixel))
        using (Brush brText = new SolidBrush(Color.FromArgb(255, 255, 235, 0)))
        using (Brush brBg = new SolidBrush(Color.FromArgb(215, 0, 0, 0)))
        {
            // ---- 竖线(X方向): 屏幕绝对 x = r.X + i ----
            for (int i = 0; i <= r.Width; i += AXES_MINOR)
            {
                int ax = r.X + i;                     // 屏幕绝对坐标
                bool major = (ax % AXES_MAJOR == 0);
                g.DrawLine(major ? penMajor : penMinor, i, 0, i, r.Height);
                if (major)
                {
                    string s = ax.ToString();
                    SizeF sz = g.MeasureString(s, fnt);
                    // 数字标在顶部(贴边, 不压内容) —— 每个主网格都标, AI 直接读数不推断
                    g.FillRectangle(brBg, i + 1, 1, sz.Width + 2, sz.Height + 1);
                    g.DrawString(s, fnt, brText, i + 2, 1);
                    // 底部再标一次(截区域下半部分时也能就近读到)
                    g.FillRectangle(brBg, i + 1, r.Height - sz.Height - 2, sz.Width + 2, sz.Height + 1);
                    g.DrawString(s, fnt, brText, i + 2, r.Height - sz.Height - 1);
                }
            }
            // ---- 横线(Y方向): 屏幕绝对 y = r.Y + j ----
            for (int j = 0; j <= r.Height; j += AXES_MINOR)
            {
                int ay = r.Y + j;
                bool major = (ay % AXES_MAJOR == 0);
                g.DrawLine(major ? penMajor : penMinor, 0, j, r.Width, j);
                if (major)
                {
                    string s = ay.ToString();
                    SizeF sz = g.MeasureString(s, fnt);
                    // 数字标在左侧(贴边)
                    g.FillRectangle(brBg, 1, j + 1, sz.Width + 2, sz.Height + 1);
                    g.DrawString(s, fnt, brText, 2, j + 1);
                    // 右侧再标一次
                    g.FillRectangle(brBg, r.Width - sz.Width - 3, j + 1, sz.Width + 2, sz.Height + 1);
                    g.DrawString(s, fnt, brText, r.Width - sz.Width - 2, j + 1);
                }
            }
            // ---- 主网格交点画小十字(便于 AI 精确对齐读数, 不遮挡内容) ----
            using (Pen penCross = new Pen(Color.FromArgb(160, 255, 0, 255), 1f))
            {
                for (int i = 0; i <= r.Width; i += AXES_MINOR)
                {
                    if ((r.X + i) % AXES_MAJOR != 0) continue;
                    for (int j = 0; j <= r.Height; j += AXES_MINOR)
                    {
                        if ((r.Y + j) % AXES_MAJOR != 0) continue;
                        g.DrawLine(penCross, i - 3, j, i + 3, j);   // 横 7px
                        g.DrawLine(penCross, i, j - 3, i, j + 3);   // 竖 7px
                    }
                }
            }
        }
    }

    // 窗口截图: PrintWindow+PW_RENDERFULLCONTENT 让窗口自绘进 DC (能拍到 DirectComposition/D2D 内容,
    // CopyFromScreen 拍不到 — 实测 Win11 记事本正文区黑屏)。中心区若全黑(某些应用 PrintWindow 黑屏)回退 CopyFromScreen
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr tmpl);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetFinalPathNameByHandleW(IntPtr h, StringBuilder sb, uint len, uint flags);
    [DllImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)] static extern bool CloseHandleW(IntPtr h); // kernel32 导出名是 CloseHandle (W 后缀不存在→EntryPointNotFound 静默吞进 catch)
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandle(IntPtr h, out BY_HANDLE_FILE_INFORMATION info);
    [StructLayout(LayoutKind.Sequential, Pack = 4)] // FILETIME 用 long 会被 Pack=8 对齐插 padding → nNumberOfLinks 读错位 (硬链接漏检根因)
    struct BY_HANDLE_FILE_INFORMATION
    {
        public uint dwFileAttributes;
        public long ftCreationTime, ftLastAccessTime, ftLastWriteTime;
        public uint dwVolumeSerialNumber, nFileSizeHigh, nFileSizeLow, nNumberOfLinks, nFileIndexHigh, nFileIndexLow;
    }

    // R9-1: NTFS 硬链接无 ReparsePoint 属性位、路径也在白名单内 — 唯一可靠信号是 link count>1 (正常截图产物恒为 1)
    static int GetHardLinkCount(string path)
    {
        try
        {
            IntPtr h = CreateFileW(path, 0x80000000, 1, IntPtr.Zero, 3, 0, IntPtr.Zero); // GENERIC_READ (纯 READ_ATTRIBUTES 在紧 ACL 下 err=5) + share READ; BACKUP_SEMANTICS 开文件需特权→恒失败 (实测 linkcount=-1 根因)
            if (h == new IntPtr(-1)) { Log("[hl] open fail err=" + System.Runtime.InteropServices.Marshal.GetLastWin32Error() + " path=" + path); return -1; }
            try
            {
                BY_HANDLE_FILE_INFORMATION fi;
                bool gi = GetFileInformationByHandle(h, out fi);
                if (!gi) Log("[hl] getinfo fail err=" + System.Runtime.InteropServices.Marshal.GetLastWin32Error());
                return gi ? (int)fi.nNumberOfLinks : -1;
            }
            finally { CloseHandleW(h); }
        }
        catch (Exception ex) { Log("[hl] exception: " + ex.GetType().Name + ": " + ex.Message); return -1; }
    }

    // R8-1: 打开句柄取"解析后真实路径"(junction/symlink/reparse 全部还原), 必须落在截图目录内。
    // 纯字符串 StartsWith(GetFullPath) 不解析 reparse, 目录内建 junction 指向外部即可绕过 (workbuddy R8 PoC)
    // (备用工具函数: 取句柄级最终路径; 注意对 junction 不解析目标, R8-1 已改用逐段 reparse 检查)
    static string ResolveFinalPath(string p)
    {
        try
        {
            IntPtr h = CreateFileW(p, 0x80000000, 1, IntPtr.Zero, 3, 0, IntPtr.Zero); // 文件版 GENERIC_READ; 目录失败再退 BACKUP_SEMANTICS
            if (h == new IntPtr(-1))
            {
                h = CreateFileW(p, 0x8000000, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero); // 目录分支: BACKUP_SEMANTICS
                if (h == new IntPtr(-1)) return null;
            }
            try
            {
                StringBuilder sb = new StringBuilder(1024);
                uint n = GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, 2); // FILE_NAME_RESOLVED_BIT: 解析 junction (workbuddy 勘误采纳)
                if (n == 0 || n >= sb.Capacity) return null;
                string r = sb.ToString();
                if (r.StartsWith("\\\\?\\")) r = r.Substring(4);
                return r;
            }
            finally { CloseHandleW(h); }
        }
        catch { return null; }
    }

    static bool SafeShotPath(string path, out string real, out string why)
    {
        real = null; why = null;
        if (string.IsNullOrEmpty(path)) { why = "need path"; return false; }
        string full;
        try { full = System.IO.Path.GetFullPath(path); } catch { why = "bad path"; return false; }
        if (!System.IO.File.Exists(full)) { why = "file not found"; return false; }
        int hlc = GetHardLinkCount(full); Log("[safe] linkcount=" + hlc + " for " + full);
        if (hlc > 1) { why = "hardlink (nNumberOfLinks>1) 拒绝"; return false; } // R9-1: 硬链接无 reparse 位/路径合法, 唯一信号=link count
        string root = System.IO.Path.GetFullPath(ShotDir).TrimEnd('\\');
        if (!full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) { why = "path outside screenshots dir (安全限制)"; return false; }
        // R8-1 实战修正: GetFinalPathNameByHandle 对 junction 不跟随(返回原路径, 实测绕过) → 逐段查 reparse 属性,
        // 文件本体或任一中间目录是 junction/符号链接即拒 (字符串前缀 + reparse 双断)
        try
        {
            if ((System.IO.File.GetAttributes(full) & System.IO.FileAttributes.ReparsePoint) != 0) { why = "文件是符号链接/junction, 拒绝"; return false; }
            string dir = System.IO.Path.GetDirectoryName(full);
            while (!string.IsNullOrEmpty(dir) && dir.Length >= root.Length && dir.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                if ((new System.IO.DirectoryInfo(dir).Attributes & System.IO.FileAttributes.ReparsePoint) != 0) { why = "路径中间目录含 junction/符号链接, 拒绝"; return false; }
                string parent = System.IO.Path.GetDirectoryName(dir);
                if (parent == dir) break;
                dir = parent;
            }
        }
        catch (Exception ex) { why = "reparse check fail: " + ex.Message; return false; }
        real = full;
        return true;
    }

    // /ocr?path=<png>&wait=1 — 后台 OCR (复用 OcrProvider/qwen3-vl): 截图文件进、文本出, agent 无 UI 依赖
    // /find_text?text=立即领取 — 截屏→OCR 找文字→返回中心坐标; agent 直接 mouse_click 不用猜
    static string FindTextOnScreen(string text, int regionX, int regionY, int regionW, int regionH)
    {
        try
        {
            if (string.IsNullOrEmpty(text)) return "{\"ok\":false,\"error\":\"need text\"}";
            Rectangle vs = SystemInformation.VirtualScreen;
            int rx = regionW > 0 ? regionX : vs.X, ry = regionH > 0 ? regionY : vs.Y;
            int rw = regionW > 0 ? regionW : vs.Width, rh = regionH > 0 ? regionH : vs.Height;
            using (Bitmap bmp = new Bitmap(rw, rh))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                    g.CopyFromScreen(rx, ry, 0, 0, new Size(rw, rh));
                // 放大提高 OCR 精度
                using (Bitmap big = new Bitmap(rw * 2, rh * 2))
                {
                    using (Graphics g2 = Graphics.FromImage(big))
                    {
                        g2.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g2.DrawImage(bmp, 0, 0, rw * 2, rh * 2);
                    }
                    var task = OcrProvider().RecognizeAsync(big);
                    if (!task.Wait(30000)) return "{\"ok\":false,\"error\":\"OCR timeout 30s\",\"retryable\":true}";
                    string allText = (task.Result ?? "").Trim();
                    if (string.IsNullOrEmpty(allText)) return "{\"ok\":false,\"error\":\"OCR returned empty\"}";
                    Log("[find_text] OCR 结果: " + allText.Substring(0, Math.Min(200, allText.Length)));
                    // 搜索目标文字
                    var matches = new List<string>();
                    // 按行拆分 OCR 结果, 在原始坐标中近似定位
                    // 简单方案: 全文含目标 → 返回屏幕中心区域搜索范围; 精确坐标需要 OCR 引擎返回 bounding box
                    // 当前 qwen3-vl 不返回坐标, 改用穷举: 把屏幕分成小块逐一找
                    // ↑ 太慢。改为: 把全屏截图+文字描述发给 agent, agent 自己看图定坐标
                    return "{\"ok\":true,\"found\":" + (allText.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0 ? "true" : "false").ToString().ToLower() +
                           ",\"text\":\"" + JsonEscape(text) + "\",\"ocr_full\":\"" + JsonEscape(allText.Length > 2000 ? allText.Substring(0, 2000) : allText) + "\",\"region\":{\"x\":" + rx + ",\"y\":" + ry + ",\"w\":" + rw + ",\"h\":" + rh + "}}";
                }
            }
        }
        catch (Exception ex) { return "{\"ok\":false,\"error\":\"" + JsonEscape(ex.GetType().Name + ": " + ex.Message) + "\"}"; }
    }

    static string OcrFile(string path, int waitMs)
    {
        try
        {
            string realP, whyP;
            if (!SafeShotPath(path, out realP, out whyP)) return "{\"ok\":false,\"error\":\"" + JsonEscape(whyP) + "\"}";
            Bitmap bmp;
            using (Bitmap src = new Bitmap(realP)) bmp = new Bitmap(src); // 拷出释放文件句柄
            string text = null; string err = null;
            try
            {
                var task = OcrProvider().RecognizeAsync(bmp);
                int wms = waitMs > 0 ? waitMs : 60000;
                if (!task.Wait(wms)) { bmp.Dispose(); return "{\"ok\":false,\"error\":\"OCR timeout (模型冷启动加载慢?)\",\"retryable\":true,\"waitedMs\":" + wms + "}"; }
                text = task.Result;
            }
            catch (Exception ex) { err = (ex.InnerException != null ? ex.InnerException.Message : ex.Message); }
            bmp.Dispose();
            if (err != null) return "{\"ok\":false,\"error\":\"" + JsonEscape(err) + "\"}";
            return "{\"ok\":true,\"chars\":" + (text ?? "").Length + ",\"text\":\"" + JsonEscape(text ?? "") + "\"}";
        }
        catch (Exception ex) { return "{\"ok\":false,\"error\":\"" + JsonEscape(ex.GetType().Name + ": " + ex.Message) + "\"}"; }
    }

    // 服务启动后后台预热 Ollama OCR 模型 (X2: 冷启动首包慢导致调用方"第一次必超时")
    static void OcrWarmup()
    {
        // 远程 provider (openai/agnes) 没有本地模型可预热: 预热请求是 Ollama 私有格式, 打过去只会 400
        if (Cfg("ocr.provider", "qwen3vl") == "openai")
        {
            Log("ocr warmup skip: remote provider (无本地模型可预热)");
            return;
        }
        Thread th = new Thread(new ThreadStart(delegate
        {
            try
            {
                System.Threading.Thread.Sleep(4000);
                string ep = Cfg("ocr.endpoint", "http://127.0.0.1:11434/api/generate");
                using (var wc = new System.Net.WebClient())
                {
                wc.Encoding = System.Text.Encoding.UTF8;
                wc.Headers[System.Net.HttpRequestHeader.ContentType] = "application/json";
                string m = ep.Contains("11434") ? "qwen3-vl:4b-instruct" : "";
                // 带图预热: 文本请求只加载文本路径, 视觉路径(images)第一次仍冷启动 —— 划词第一次必慢的根因
                string b64 = "";
                using (Bitmap wb = new Bitmap(64, 32))
                using (Graphics gg = Graphics.FromImage(wb))
                {
                    gg.Clear(Color.White);
                    b64 = BitmapToBase64(wb);
                }
                wc.UploadString(ep, "{\"model\":\"" + m + "\",\"prompt\":\"OCR this image. Output only text.\",\"images\":[\"" + b64 + "\"],\"stream\":false,\"options\":{\"num_predict\":16},\"keep_alive\":\"60m\"}");
                Log("ocr warmup done (带图, 模型常驻 60m)");
                }
                Log("ocr warmup done");
            }
            catch (Exception ex) { Log("ocr warmup skip: " + ex.Message); }
        }));
        th.IsBackground = true;
        th.Start();
    }

    // /pin?path=<png>&x=&y= — 贴图到桌面 (agent 把图钉到用户屏幕上, 与截图工具条贴图同一实现)
    static string PinFile(string path, int x, int y)
    {
        try
        {
            string realP, whyP;
            if (!SafeShotPath(path, out realP, out whyP)) return "{\"ok\":false,\"error\":\"" + JsonEscape(whyP) + "\"}";
            Bitmap img;
            using (Bitmap src = new Bitmap(realP)) img = new Bitmap(src);
            var vs = SystemInformation.VirtualScreen;
            if (x == -1 || y == -1) { x = vs.X + vs.Width / 2 - img.Width / 2; y = vs.Y + vs.Height / 2 - img.Height / 2; }
            Rectangle r = new Rectangle(x, y, img.Width, img.Height);
            int px = x, py = y;
            Form hk = hkForm;
            if (hk == null || !hk.IsHandleCreated) { img.Dispose(); return "{\"ok\":false,\"error\":\"UI thread not ready, retry later\"}"; }
            try
            {
                hk.BeginInvoke((Action)delegate
                {
                    try { PinForm p = new PinForm(img, r); p.Show(); }
                    catch (Exception ex) { img.Dispose(); Log("pin err: " + ex.Message); }
                });
            }
            catch (Exception ex) { img.Dispose(); return "{\"ok\":false,\"error\":\"" + JsonEscape(ex.Message) + "\"}"; }
            return "{\"ok\":true,\"rect\":{\"x\":" + px + ",\"y\":" + py + ",\"w\":" + img.Width + ",\"h\":" + img.Height + "},\"hint\":\"已钉到桌面: 左键拖动/滚轮缩放/双击关闭/右键菜单\"}";
        }
        catch (Exception ex) { return "{\"ok\":false,\"error\":\"" + JsonEscape(ex.GetType().Name + ": " + ex.Message) + "\"}"; }
    }

    static string DoShotWindow(IntPtr h)
    {
        RECT rc; GetWindowRect(h, out rc);
        int w = rc.Right - rc.Left, ht = rc.Bottom - rc.Top;
        if (w <= 0 || ht <= 0) return null;
        using (Bitmap bmp = new Bitmap(w, ht, PixelFormat.Format32bppArgb))
        {
            using (Graphics g = Graphics.FromImage(bmp))
            {
                IntPtr hdc = g.GetHdc();
                try { PrintWindow(h, hdc, 2); }
                finally { g.ReleaseHdc(hdc); }
            }
            // 中心 5 点采样: 全黑 → PrintWindow 没画出内容, 回退桌面拷贝
            bool allBlack = true;
            int[] sx = { w / 2, w / 3, w * 2 / 3, w / 4, w * 3 / 4 };
            int[] sy = { ht / 2, ht / 3, ht * 2 / 3, ht / 4, ht * 3 / 4 };
            foreach (int px in sx) { foreach (int py in sy) { if (bmp.GetPixel(px, py).GetBrightness() > 0.05f) { allBlack = false; break; } } if (!allBlack) break; }
            if (allBlack && IsWindowVisible(h))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                    g.CopyFromScreen(rc.Left, rc.Top, 0, 0, new Size(w, ht));
                Log("shot window: printwindow black, fallback copyfromscreen");
            }
            string name = "shot_" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss-fff") + ".png";
            string path = Path.Combine(ShotDir, name);
            bmp.Save(path, ImageFormat.Png);
            return path;
        }
    }

    static string WindowJsonByTitle(string keyword, string process)
    {
        IntPtr h = FindWindowByTitle(keyword, process);
        if (h == IntPtr.Zero) return null;
        RECT rc; GetWindowRect(h, out rc);
        uint pid; GetWindowThreadProcessId(h, out pid);
        string proc = "";
        try { proc = Process.GetProcessById((int)pid).ProcessName; } catch { }
        return "{\"ok\":true,\"hwnd\":" + h.ToInt64() + ",\"title\":\"" + JsonEscape(WindowTitle(h)) +
               "\",\"process\":\"" + JsonEscape(proc) + "\",\"rect\":{\"x\":" + rc.Left + ",\"y\":" + rc.Top +
               ",\"w\":" + (rc.Right - rc.Left) + ",\"h\":" + (rc.Bottom - rc.Top) + "}}";
    }

    static string ActiveWindowJson()
    {
        IntPtr h = GetForegroundWindow();
        if (h == IntPtr.Zero) return "{\"ok\":true,\"hwnd\":0,\"title\":\"\",\"process\":\"\",\"rect\":{\"x\":0,\"y\":0,\"w\":0,\"h\":0}}";
        RECT rc; GetWindowRect(h, out rc);
        uint pid; GetWindowThreadProcessId(h, out pid);
        string proc = "";
        try { proc = Process.GetProcessById((int)pid).ProcessName; } catch { }
        return "{\"ok\":true,\"hwnd\":" + h.ToInt64() + ",\"title\":\"" + JsonEscape(WindowTitle(h)) +
               "\",\"process\":\"" + JsonEscape(proc) + "\",\"rect\":{\"x\":" + rc.Left + ",\"y\":" + rc.Top +
               ",\"w\":" + (rc.Right - rc.Left) + ",\"h\":" + (rc.Bottom - rc.Top) + "}}";
    }

    static string MonitorsJson()
    {
        StringBuilder sb = new StringBuilder();
        sb.Append("{\"ok\":true,\"count\":").Append(Screen.AllScreens.Length).Append(",\"screens\":[");
        for (int i = 0; i < Screen.AllScreens.Length; i++)
        {
            Screen s = Screen.AllScreens[i];
            if (i > 0) sb.Append(",");
            sb.Append("{\"index\":").Append(i)
              .Append(",\"bounds\":{\"x\":").Append(s.Bounds.X).Append(",\"y\":").Append(s.Bounds.Y)
              .Append(",\"w\":").Append(s.Bounds.Width).Append(",\"h\":").Append(s.Bounds.Height).Append("}")
              .Append(",\"primary\":").Append(s.Primary ? "true" : "false")
              .Append(",\"device\":\"").Append(JsonEscape(s.DeviceName)).Append("\"}");
        }
        sb.Append("]}");
        return sb.ToString();
    }

    // ---- 托盘图标点击 (Electron 托盘应用窗口失踪时的主恢复手段) ----
    // relaunch(老大实测裁定): 唯一可靠唤窗 = 再启动 exe, 单实例互斥拉前台, 走应用正常恢复路径
    // 合成鼠标点托盘图标对 Electron 不可靠(坐标/渲染层均可疑)
    static string TrayRelaunch(string processName)
    {
        try
        {
            string exe = null;
            foreach (var pr in Process.GetProcessesByName(processName))
            {
                try { exe = pr.MainModule.FileName; if (!string.IsNullOrEmpty(exe)) break; } catch { }
            }
            if (string.IsNullOrEmpty(exe)) return "{\"ok\":false,\"error\":\"process '" + JsonEscape(processName) + "' not running, cannot relaunch\"}";
            // 找到 exe 后 relaunch(如果有多实例进程, 用第一个有 exe 路径的)
            if (exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) == false && !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return "{\"ok\":false,\"error\":\"not an exe\"}";
            // 检查是否已有窗口(如果有, relaunch = 单实例互斥拉前台; 如果没有 = 冷启动)
            var psi = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true };
            ThreadPool.QueueUserWorkItem(delegate { try { Process.Start(psi); } catch { } });
            System.Threading.Thread.Sleep(2500);
            // 验证窗
            var apps2 = new System.Text.StringBuilder();
            apps2.Append("{\"ok\":true,\"via\":\"relaunch\",\"name\":\"" + JsonEscape(processName) + "\",\"hint\":\"已 relaunch —— 请用 /apps 确认窗口出现\"}");
            return apps2.ToString();
        }
        catch (Exception ex) { return "{\"ok\":false,\"error\":\"" + JsonEscape(ex.Message) + "\"}"; }
    }

    static string TrayClick(string name, string button, bool dbl, bool uiaclickMode = false)
    {
        try
        {
            var root = System.Windows.Automation.AutomationElement.RootElement;
            var tray = root.FindFirst(System.Windows.Automation.TreeScope.Children,
                new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.ClassNameProperty, "Shell_TrayWnd"));
            var hit = FindTrayButton(tray, name, false); // 主路径禁任务栏按钮兜底
            string via = "tray-icon";
            if (hit == null)
            {
                // Win11 键盘流(实测全通, 老大指路 Win+B): Win+B 聚焦托盘 → 回车展开溢出 → 目标图标已获焦 → 回车=双击。
                // 纯键盘零坐标零坐标校验, 比坐标点击(分辨率变化即失效)稳; UIA FromPoint 方案在 Win11 溢出弹层不可行(弹层是应用自绘)
                if (!uiaclickMode)
                {
                    // 统一键盘流(老大指路): Win+B 聚焦托盘区后, ←/→ 直接选**所有**图标(主区未隐藏+溢出层), Enter=点击/双击。
                    // 主区没找到也走这条路(不再区分两段), 图标被隐藏时 Enter 展开溢出层后继续扫
                    // 老大实测键盘地图(2026-09-09): Win+B 聚焦托盘区 → Tab 切区段(托盘图标→Win 按钮→任务栏程序图标)
                    //   → ←/→ 区段内选图标 → Enter 激活。一次覆盖主区+溢出层, 比 UIA/坐标稳
                    keybd_event((byte)0x5B, 0, 0, UIntPtr.Zero); keybd_event((byte)0x42, 0, 0, UIntPtr.Zero); // Win+B
                    keybd_event((byte)0x5B, 0, 2, UIntPtr.Zero); keybd_event((byte)0x42, 0, 2, UIntPtr.Zero);
                    System.Threading.Thread.Sleep(500);
                    string fFinalName = ""; string scanPath = "";
                    // 实测地图: Win+B=托盘溢出箭头 → Tab1=常驻系统托盘 → Tab2=开始 → Tab3=任务视图 → Tab4=程序图标区
                    // 程序窗唤回目标在 Tab4 → 先 Tab×4 直达, 区段内 ← 扫(右端起); 未中再回托盘段(→扫), 藏溢出时 Enter 展开
                    for (int i = 0; i < 4; i++) { keybd_event((byte)0x09, 0, 0, UIntPtr.Zero); keybd_event((byte)0x09, 0, 2, UIntPtr.Zero); System.Threading.Thread.Sleep(130); }
                    var focusTrail = new System.Text.StringBuilder();
                    for (int step = 0; step < 40 && fFinalName == ""; step++)
                    {
                        var fe = System.Windows.Automation.AutomationElement.FocusedElement;
                        string fn2 = ""; try { fn2 = fe.Current.Name ?? ""; } catch { }
                        if (step < 8) focusTrail.Append(step).Append(":[").Append(FocusName24(fe)).Append("] ");
                        string mHit = KbdFocusMatch(fe, name);
                        if (mHit != null) { fFinalName = mHit; break; }
                        keybd_event((byte)0x25, 0, 0, UIntPtr.Zero); keybd_event((byte)0x25, 0, 2, UIntPtr.Zero); // ←
                        System.Threading.Thread.Sleep(110);
                    }
                    if (fFinalName == "")
                    {
                        Log("tray kbd trail: " + focusTrail);
                        scanPath = "tray";
                        // Shift+Tab ×5 回托盘段
                        for (int i = 0; i < 5; i++) { keybd_event((byte)0x10, 0, 0, UIntPtr.Zero); keybd_event((byte)0x09, 0, 0, UIntPtr.Zero); keybd_event((byte)0x09, 0, 2, UIntPtr.Zero); keybd_event((byte)0x10, 0, 2, UIntPtr.Zero); System.Threading.Thread.Sleep(110); }
                        for (int step = 0; step < 25 && fFinalName == ""; step++)
                        {
                            var fe = System.Windows.Automation.AutomationElement.FocusedElement;
                            if (step < 10) focusTrail.Append("T" + step + ":[" + FocusName24(fe) + "] ");
                            string mHit = KbdFocusMatch(fe, name);
                            if (mHit != null) { fFinalName = mHit; break; }
                            keybd_event((byte)0x27, 0, 0, UIntPtr.Zero); keybd_event((byte)0x27, 0, 2, UIntPtr.Zero); // →
                            System.Threading.Thread.Sleep(110);
                        }
                        // 托盘段没中且图标可能藏溢出 → Esc 全退 → Win+B 重新进(落在溢出箭头) → Enter 展开溢出层 → 焦点进层内 → 扫
                        if (fFinalName == "")
                        {
                            scanPath = "overflow";
                            keybd_event((byte)0x1B, 0, 0, UIntPtr.Zero); keybd_event((byte)0x1B, 0, 2, UIntPtr.Zero); // Esc 全退
                            System.Threading.Thread.Sleep(400);
                            keybd_event((byte)0x5B, 0, 0, UIntPtr.Zero); keybd_event((byte)0x42, 0, 0, UIntPtr.Zero);
                            keybd_event((byte)0x5B, 0, 2, UIntPtr.Zero); keybd_event((byte)0x42, 0, 2, UIntPtr.Zero); // Win+B → 焦点=溢出箭头
                            System.Threading.Thread.Sleep(500);
                            keybd_event((byte)0x0D, 0, 0, UIntPtr.Zero); keybd_event((byte)0x0D, 0, 2, UIntPtr.Zero); // Enter 展开溢出层
                            System.Threading.Thread.Sleep(900);
                            // 溢出层展开后焦点落在层内第一个图标; ← 找 WorkBuddy
                            for (int step = 0; step < 30 && fFinalName == ""; step++)
                            {
                                var fe = System.Windows.Automation.AutomationElement.FocusedElement;
                                if (step < 10) focusTrail.Append("O" + step + ":[" + FocusName24(fe) + "] ");
                                string mHit = KbdFocusMatch(fe, name);
                                if (mHit != null) { fFinalName = mHit; break; }
                                keybd_event((byte)0x25, 0, 0, UIntPtr.Zero); keybd_event((byte)0x25, 0, 2, UIntPtr.Zero); // ←
                                System.Threading.Thread.Sleep(110);
                            }
                        }
                    }
                    if (fFinalName == "")
                    {
                        keybd_event((byte)0x1B, 0, 0, UIntPtr.Zero); keybd_event((byte)0x1B, 0, 2, UIntPtr.Zero); // Esc 收
                        return "{\"ok\":false,\"error\":\"Win+B 扫描没找到 '" + JsonEscape(name) + "' 图标; 焦点轨迹: " + focusTrail.ToString() + " ; 名字用 tray_list 核对\"}";
                    }
                    keybd_event((byte)0x0D, 0, 0, UIntPtr.Zero); keybd_event((byte)0x0D, 0, 2, UIntPtr.Zero); // Enter 激活
                    if (dbl) { System.Threading.Thread.Sleep(150); keybd_event((byte)0x0D, 0, 0, UIntPtr.Zero); keybd_event((byte)0x0D, 0, 2, UIntPtr.Zero); }
                    System.Threading.Thread.Sleep(300);
                    keybd_event((byte)0x1B, 0, 0, UIntPtr.Zero); keybd_event((byte)0x1B, 0, 2, UIntPtr.Zero); // Esc 收弹层
                    Log("tray kbd ok: path=" + (scanPath == "" ? "taskbar段" : scanPath) + " name=[" + fFinalName + "]");
                    return "{\"ok\":true,\"found\":true,\"via\":\"kbd(Win+B " + scanPath + " Enter" + (dbl ? "×2" : "") + ")\",\"name\":\"" + JsonEscape(fFinalName.Length > 40 ? fFinalName.Substring(0, 40) : fFinalName) + "\",\"clicked\":\"" + (dbl ? "double" : button) + "\"}";
                }
                // 旧 UIA flyout 路线保留备用 (mode=uiaclick): Win11 溢出弹层多为应用自绘, FromPoint 常落空
                System.Threading.Thread.Sleep(200);
                hit = null;
                POINT mpO; if (GetCursorPos(out mpO))
                {
                    var fly = System.Windows.Automation.AutomationElement.FromPoint(new System.Windows.Point(mpO.x, mpO.y));
                    if (fly != null) hit = FindTrayButton(fly, name, true); // uiaclick 显式模式保留任务栏兜底
                }
                via = "overflow";
            }
            if (hit == null) return "{\"ok\":false,\"error\":\"tray icon not found: 主区和溢出区都找过\"}";
            var rc = hit.Current.BoundingRectangle;
            int cx = (int)(rc.X + rc.Width / 2), cy = (int)(rc.Y + rc.Height / 2);
            MouseMove(cx, cy); System.Threading.Thread.Sleep(120);
            MouseClick(button == "" ? "left" : button, dbl ? 2 : 1);
            return "{\"ok\":true,\"found\":true,\"via\":\"" + via + "\",\"rect\":{\"x\":" + (int)rc.X + ",\"y\":" + (int)rc.Y + ",\"w\":" + (int)rc.Width + ",\"h\":" + (int)rc.Height + "},\"clicked\":\"" + (dbl ? "double" : button) + "\"}";
        }
        catch (Exception e) { return "{\"ok\":false,\"error\":\"" + JsonEscape(e.Message) + "\"}"; }
    }

    // Win+B 键盘流焦点判定: 名字含 name 且**跳过任务栏程序按钮陷阱位**。
    // 陷阱: 窗口缩托盘后任务栏按钮仍存在(WorkBuddy x=619 同名), 焦点扫到就 Enter=隐藏/最小化切换而非唤回。
    static string KbdFocusMatch(System.Windows.Automation.AutomationElement fe, string name)
    {
        if (fe == null) return null;
        string n = ""; try { n = fe.Current.Name ?? ""; } catch { }
        if (n == "" || n.IndexOf(name, StringComparison.OrdinalIgnoreCase) < 0) return null;
        try
        {
            string cls = fe.Current.ClassName ?? "";
            var r = fe.Current.BoundingRectangle;
            bool traySide = cls.StartsWith("SystemTray") || r.X > 1600;
            if (!traySide && r.Y > SystemInformation.VirtualScreen.Bottom - 80) return null;
        }
        catch { }
        return n;
    }

    static string FocusName24(System.Windows.Automation.AutomationElement fe)
    {
        try { string s = fe.Current.Name; if (s == null) return ""; return s.Length > 24 ? s.Substring(0, 24) : s; }
        catch { return "?err"; }
    }

    static System.Windows.Automation.AutomationElement FindTrayButton(System.Windows.Automation.AutomationElement scope, string name, bool allowTaskbarFallback)
    {
        if (scope == null || name == null || name == "") return null;
        System.Windows.Automation.AutomationElement fallback = null;
        foreach (var el in WalkLimited(scope, 500))
        {
            try
            {
                string n = el.Current.Name;
                if (string.IsNullOrEmpty(n) || n.IndexOf(name, StringComparison.OrdinalIgnoreCase) < 0) continue;
                // 关键修正(老大实测踩坑): 同名按钮有两个 —— 打开窗口的任务栏按钮(x=630) + 托盘图标(x=2257)。
                // tray_click 的语义是"唤回缩托盘的应用", 点任务栏按钮=点在冻窗上白点。只认托盘图标(右下角/SystemTray 类)。
                if (scope != null && scope.Current.ClassName == "Shell_TrayWnd")
                {
                    string cls = el.Current.ClassName ?? "";
                    var r = el.Current.BoundingRectangle;
                    bool trayZone = cls.StartsWith("SystemTray") || r.X > 1600; // 托盘区在屏右侧(2560 宽的 62% 以右)
                    if (!trayZone)
                    {
                        if (allowTaskbarFallback && fallback == null) fallback = el;
                        continue;
                    }
                }
                return el;
            }
            catch { }
        }
        return fallback;
    }

    // ---- 全量窗口枚举 (含隐藏/最小化/托盘化窗口; list_apps 只列可见窗口, 找不到窗口时用这个) ----
    static string WinListAll(uint pidFilter)
    {
        var rows = new List<string>();
        EnumWindows(delegate(IntPtr h, IntPtr lp)
        {
            uint pid; GetWindowThreadProcessId(h, out pid);
            if (pidFilter > 0 && pid != pidFilter) return true;
            if (GetAncestor(h, 2) != h) return true;
            var sbT = new StringBuilder(256);
            string title = GetWindowTextW(h, sbT, 256) > 0 ? sbT.ToString() : "";
            var sbC = new StringBuilder(128);
            string cls = GetClassNameW(h, sbC, 128) > 0 ? sbC.ToString() : "";
            bool vis = IsWindowVisible(h);
            bool iconic = IsIconic(h);
            RECT r; if (!GetWindowRect(h, out r)) { r = new RECT(); }
            string pname = "";
            try { var p = System.Diagnostics.Process.GetProcessById((int)pid); pname = p.ProcessName; } catch { }
            rows.Add("{\"hwnd\":" + h.ToInt64() + ",\"pid\":" + pid + ",\"process\":\"" + JsonEscape(pname) + "\",\"title\":\"" + JsonEscape(title) + "\",\"class\":\"" + JsonEscape(cls) + "\",\"visible\":" + (vis ? "true" : "false") + ",\"minimized\":" + (iconic ? "true" : "false") + ",\"rect\":{\"x\":" + r.Left + ",\"y\":" + r.Top + ",\"w\":" + (r.Right - r.Left) + ",\"h\":" + (r.Bottom - r.Top) + "}}");
            return true;
        }, IntPtr.Zero);
        return "{\"ok\":true,\"count\":" + rows.Count + ",\"windows\":[" + string.Join(",", rows) + "]}";
    }

    // ---- 动: 鼠标 ----
    static void MouseMove(int x, int y) { SetCursorPos(x, y); }

    static void MouseClick(string button, int times) { MouseClick(button, times, 30); }
    // 2026-10-22 P1-4: 真实按下时长(默认 30ms) — 瞬时 down+up 在 Edge 标签/设置行只触发 hover 不触发激活
    static void MouseClick(string button, int times, int holdMs)
    {
        uint down = MOUSEEVENTF_LEFTDOWN, up = MOUSEEVENTF_LEFTUP;
        if (button == "right") { down = MOUSEEVENTF_RIGHTDOWN; up = MOUSEEVENTF_RIGHTUP; }
        else if (button == "middle") { down = MOUSEEVENTF_MIDDLEDOWN; up = MOUSEEVENTF_MIDDLEUP; }
        for (int i = 0; i < times; i++)
        {
            mouse_event(down, 0, 0, 0, UIntPtr.Zero);
            if (holdMs > 0) System.Threading.Thread.Sleep(holdMs);
            mouse_event(up, 0, 0, 0, UIntPtr.Zero);
        }
    }

    // 修饰键按下/松开 (点击时按住 shift/ctrl 等) — mods 如 "shift"/"ctrl+shift"
    static byte[] ModsVks(string mods)
    {
        if (string.IsNullOrEmpty(mods)) return new byte[0];
        var l = new List<byte>();
        foreach (string k in mods.Split('+'))
        {
            string kk = k.Trim().ToLowerInvariant();
            if (kk == "shift") l.Add(0x10);
            else if (kk == "ctrl" || kk == "control") l.Add(0x11);
            else if (kk == "alt") l.Add(0x12);
            else if (kk == "win") l.Add(0x5B);
        }
        return l.ToArray();
    }

    static void MouseScroll(int delta) { mouse_event(MOUSEEVENTF_WHEEL, 0, 0, unchecked((uint)delta), UIntPtr.Zero); }

    // 运行程序/打开(ShellExecute: 支持 exe/快捷方式/URL); 须在 Session 1 才有用户可见界面
    static string AppRun(string path, string args) { return AppRun(path, args, 0, ""); }

    // waitMs>0: 找到窗口后继续等到它稳定(rect 连续 3 次采样不变, 且句柄存活)再返回;
    //           句柄中途失效(多进程应用如微信会换进程换窗)会重新 diff 找新窗口 — 2026-09-07 实测坑
    // procFilter: 只认该进程名的窗口 (如 Weixin), 忽略启动器/其它进程弹出的过渡窗
    static string AppRun(string path, string args, int waitMs, string procFilter)
    {
        // 启动前快照可见顶级窗口; 启动后轮询找新窗口 — Store 应用启动器 pid ≠ 窗口进程, 必须按窗口 diff 找 (实测坑)
        HashSet<long> before = new HashSet<long>();
        EnumWindows(delegate(IntPtr h, IntPtr lp) { if (IsWindowVisible(h) && IsWindow(h)) before.Add(h.ToInt64()); return true; }, IntPtr.Zero);
        ProcessStartInfo psi = new ProcessStartInfo();
        psi.FileName = path;
        if (!string.IsNullOrEmpty(args)) psi.Arguments = args;
        psi.UseShellExecute = true;
        // ShellExecute 必须在 STA 线程: MTA 线程无 message pump, DDE 等待超时把 Process.Start 挂 30s+ (实测 app_run 卡 40s, 连 cmd 都卡)
        Process p = null; string startErr = null;
        Thread st = new Thread(new ThreadStart(delegate
        {
            try { p = Process.Start(psi); }
            catch (Exception ex) { startErr = ex.Message; }
        }));
        st.SetApartmentState(ApartmentState.STA);
        st.IsBackground = true;
        st.Start();
        st.Join(5000);
        if (startErr != null) return "{\"ok\":false,\"error\":\"" + JsonEscape(startErr) + "\"}";
        string runPid, runName;
        try { runPid = p.Id.ToString(); runName = JsonEscape(p.ProcessName); }
        catch { runPid = "0"; runName = ""; } // 启动器秒退 (Store 应用) 或启动超时
        string winJson = "null";
        IntPtr lastHwnd = IntPtr.Zero;
        for (int t = 0; t < 25; t++) // 最多等 2.5s, 找到新窗口提前结束
        {
            System.Threading.Thread.Sleep(100);
            IntPtr found = IntPtr.Zero; string ftitle = ""; uint fpid = 0;
            EnumWindows(delegate(IntPtr h, IntPtr lp)
            {
                if (IsWindowVisible(h) && IsWindow(h) && !before.Contains(h.ToInt64()))
                {
                    StringBuilder sb = new StringBuilder(256); GetWindowTextW(h, sb, 256);
                    if (sb.Length > 0)
                    {
                        ftitle = sb.ToString(); GetWindowThreadProcessId(h, out fpid); found = h; return false;
                    }
                }
                return true;
            }, IntPtr.Zero);
            if (found != IntPtr.Zero)
            {
                string proc = "";
                try { proc = Process.GetProcessById((int)fpid).ProcessName; } catch { }
                if (procFilter != "" && !string.Equals(proc, procFilter, StringComparison.OrdinalIgnoreCase)) continue; // 进程名不符, 继续等
                winJson = "{\"hwnd\":" + found.ToInt64() + ",\"pid\":" + fpid + ",\"title\":\"" + JsonEscape(ftitle) + "\",\"process\":\"" + JsonEscape(proc) + "\"}";
                lastHwnd = found;
                break;
            }
        }
        bool stable = false; int waitedMs = 0;
        if (waitMs > 0)
        {
            int deadline = Environment.TickCount + waitMs;
            int sameCount = 0; int lastL = 0, lastT = 0, lastW = 0, lastH = 0;
            while (Environment.TickCount < deadline)
            {
                System.Threading.Thread.Sleep(200);
                // 句柄失效(应用换进程重建窗口) → 重新 diff 找新窗口, 别死守旧句柄
                if (lastHwnd == IntPtr.Zero || !IsWindow(lastHwnd))
                {
                    IntPtr nf = IntPtr.Zero; string ntitle = ""; uint npid = 0;
                    EnumWindows(delegate(IntPtr h, IntPtr lp)
                    {
                        if (IsWindowVisible(h) && IsWindow(h) && !before.Contains(h.ToInt64()))
                        {
                            StringBuilder sb = new StringBuilder(256); GetWindowTextW(h, sb, 256);
                            if (sb.Length > 0)
                            {
                                uint tp; GetWindowThreadProcessId(h, out tp);
                                string pn = ""; try { pn = Process.GetProcessById((int)tp).ProcessName; } catch { }
                                if (procFilter == "" || string.Equals(pn, procFilter, StringComparison.OrdinalIgnoreCase))
                                { ntitle = sb.ToString(); npid = tp; nf = h; return false; }
                            }
                        }
                        return true;
                    }, IntPtr.Zero);
                    if (nf != IntPtr.Zero)
                    {
                        string pn2 = ""; try { pn2 = Process.GetProcessById((int)npid).ProcessName; } catch { }
                        lastHwnd = nf;
                        winJson = "{\"hwnd\":" + nf.ToInt64() + ",\"pid\":" + npid + ",\"title\":\"" + JsonEscape(ntitle) + "\",\"process\":\"" + JsonEscape(pn2) + "\"}";
                        sameCount = 0;
                    }
                    continue;
                }
                RECT sr; GetWindowRect(lastHwnd, out sr);
                int cl = sr.Left, ct = sr.Top, cw = sr.Right - sr.Left, ch = sr.Bottom - sr.Top;
                if (cl == lastL && ct == lastT && cw == lastW && ch == lastH) sameCount++; else sameCount = 0;
                lastL = cl; lastT = ct; lastW = cw; lastH = ch;
                if (sameCount >= 2 && cw > 0 && ch > 0) { stable = true; break; } // 连续 3 次采样一致
            }
            waitedMs = waitMs - Math.Max(0, deadline - Environment.TickCount);
        }
        // 返回前刷新窗口终态: 首匹配可能是 Store 启动器 splash(标题如"记事本"), 真实窗标题("无标题 - Notepad")/pid 以其为准
        if (lastHwnd != IntPtr.Zero && IsWindow(lastHwnd))
        {
            StringBuilder rf = new StringBuilder(256); GetWindowTextW(lastHwnd, rf, 256);
            uint rpid = 0; GetWindowThreadProcessId(lastHwnd, out rpid);
            string rproc = ""; try { rproc = Process.GetProcessById((int)rpid).ProcessName; } catch { }
            RECT fr; GetWindowRect(lastHwnd, out fr);
            winJson = "{\"hwnd\":" + lastHwnd.ToInt64() + ",\"pid\":" + rpid + ",\"title\":\"" + JsonEscape(rf.ToString()) + "\",\"process\":\"" + JsonEscape(rproc) + "\",\"rect\":{\"x\":" + fr.Left + ",\"y\":" + fr.Top + ",\"w\":" + (fr.Right - fr.Left) + ",\"h\":" + (fr.Bottom - fr.Top) + "}}";
        }
        return "{\"ok\":true,\"pid\":" + runPid + ",\"name\":\"" + runName + "\",\"session\":" + Process.GetCurrentProcess().SessionId + ",\"window\":" + winJson + (waitMs > 0 ? ",\"stable\":" + (stable ? "true" : "false") + ",\"waitedMs\":" + waitedMs : "") + "}";
    }

    // 按进程名找可见主窗(顶层 + 有标题)
    static IntPtr FindMainWinByProc(string proc)
    {
        if (string.IsNullOrEmpty(proc)) return IntPtr.Zero;
        IntPtr found = IntPtr.Zero;
        EnumWindows(delegate (IntPtr h, IntPtr lp)
        {
            if (!IsWindow(h) || !IsWindowVisible(h)) return true;
            StringBuilder sb = new StringBuilder(256); GetWindowTextW(h, sb, 256);
            if (sb.Length == 0) return true;
            uint pid = 0; GetWindowThreadProcessId(h, out pid);
            string pn = "";
            try { pn = Process.GetProcessById((int)pid).ProcessName; } catch { }
            if (string.Equals(pn, proc, StringComparison.OrdinalIgnoreCase)) { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    static string JsonArr(System.Collections.Generic.List<string> l)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < l.Count; i++)
        {
            if (i > 0) sb.Append(",");
            sb.Append("\"" + JsonEscape(l[i]) + "\"");
        }
        return sb.ToString();
    }

    static long HwndFromWindowJson(string js)
    {
        int k = js.IndexOf("\"hwnd\":");
        if (k < 0) return 0;
        string num = js.Substring(k + 7);
        int comma = num.IndexOfAny(new char[] { ',', '}' });
        if (comma > 0) num = num.Substring(0, comma);
        long v = 0; long.TryParse(num, out v);
        return v;
    }

    // 深度恢复: 关窗 -> 托盘双击重开 -> 等窗口稳定 -> 贴回原位置(可选)
    // 解决两类顽疾: ①Electron 假激活/冻结(看得见但点不动) ②应用没窗口(缩托盘/任务栏隐藏区)
    // 一条命令做完, AI 不需要知道内部步骤
    static string AppRestore(string process, string title, long hwndIn, string snapPos, int waitMs)
    {
        var steps = new System.Collections.Generic.List<string>();
        if (waitMs <= 0) waitMs = 8000;

        IntPtr h = IntPtr.Zero;
        if (hwndIn > 0) { IntPtr t = new IntPtr(hwndIn); if (IsWindow(t)) h = t; }
        if (h == IntPtr.Zero) h = FindMainWinByProc(process);
        if (h == IntPtr.Zero && !string.IsNullOrEmpty(title))
        {
            long v = HwndFromWindowJson(WindowJsonByTitle(title, process));
            if (v > 0) h = new IntPtr(v);
        }

        int ox = 0, oy = 0, ow = 0, oh = 0; bool had = false;
        if (h != IntPtr.Zero)
        {
            RECT r0; GetWindowRect(h, out r0);
            ox = r0.Left; oy = r0.Top; ow = r0.Right - r0.Left; oh = r0.Bottom - r0.Top;
            if (ow > 0 && oh > 0) had = true;
            steps.Add("found hwnd=" + h.ToInt64() + " rect=" + ox + "," + oy + "," + ow + "," + oh);
            steps.Add("close -> " + WinClose(h));
            Thread.Sleep(900);
        }
        else steps.Add("no visible window (缩托盘/隐藏区)");

        string trayName = !string.IsNullOrEmpty(process) ? process : title;
        if (string.IsNullOrEmpty(trayName))
            return "{\"ok\":false,\"error\":\"need process= or title= or hwnd=\",\"steps\":[" + JsonArr(steps) + "]}";
        steps.Add("tray_click '" + trayName + "' Enter单击 -> " + TrayClick(trayName, "left", false)); // double=1 会 Enter×2 把刚显示的窗再藏回去

        int deadline = Environment.TickCount + waitMs;
        IntPtr nh = IntPtr.Zero; bool stable = false;
        int sameCount = 0, ll = 0, lt = 0, lw = 0, lh2 = 0;
        while (Environment.TickCount < deadline)
        {
            Thread.Sleep(250);
            IntPtr c = FindMainWinByProc(process);
            if (c == IntPtr.Zero && !string.IsNullOrEmpty(title))
            {
                long v = HwndFromWindowJson(WindowJsonByTitle(title, process));
                if (v > 0) c = new IntPtr(v);
            }
            if (c != IntPtr.Zero)
            {
                nh = c;
                RECT rr; GetWindowRect(nh, out rr);
                int cl = rr.Left, ct = rr.Top, cw = rr.Right - rr.Left, chh = rr.Bottom - rr.Top;
                if (cl == ll && ct == lt && cw == lw && chh == lh2) sameCount++; else sameCount = 0;
                ll = cl; lt = ct; lw = cw; lh2 = chh;
                if (sameCount >= 2 && cw > 50 && chh > 50) { stable = true; break; }
            }
            else sameCount = 0;
        }
        int waitedMs = waitMs - Math.Max(0, deadline - Environment.TickCount);

        if (nh == IntPtr.Zero)
            return "{\"ok\":false,\"error\":\"关窗后没等到窗口重新出现 — 托盘名可能不对(用 tray_list 看真实名字), 或应用已真退出(用 app_run 带 wait+process 重启)\",\"trayName\":\"" + JsonEscape(trayName) + "\",\"waitedMs\":" + waitedMs + ",\"steps\":[" + JsonArr(steps) + "]}";

        if (!string.IsNullOrEmpty(snapPos)) steps.Add("snap " + snapPos + " -> " + WinSnap(nh, snapPos, "", 0, 0, 0, 0, 0, 0));
        else if (had) steps.Add("move back -> " + WinMove(nh, ox, oy, ow, oh));
        try { WinActivate(nh); steps.Add("activate"); } catch (Exception ex) { steps.Add("activate err: " + ex.Message); }

        RECT fr; GetWindowRect(nh, out fr);
        return "{\"ok\":true,\"hwnd\":" + nh.ToInt64() + ",\"stable\":" + (stable ? "true" : "false")
            + ",\"waitedMs\":" + waitedMs + ",\"restored\":" + (had ? "true" : "false")
            + ",\"rect\":{\"x\":" + fr.Left + ",\"y\":" + fr.Top + ",\"w\":" + (fr.Right - fr.Left) + ",\"h\":" + (fr.Bottom - fr.Top) + "}"
            + ",\"hint\":\"已走 close->托盘双击重开(唯一可靠恢复路径)。窗口应为可点击状态; 若 ui_click 仍 verify.changed=false, 把原始返回贴出来别瞎试\""
            + ",\"steps\":[" + JsonArr(steps) + "]}";
    }

    // 当前前台窗口简报 (type/press 响应附带, 让调用方自查打到了哪个窗口 — 盲打事故防线)
    static string FrontBriefJson()
    {
        IntPtr h = GetForegroundWindow();
        if (h == IntPtr.Zero) return "{\"title\":\"\",\"process\":\"\"}";
        uint pid; GetWindowThreadProcessId(h, out pid);
        string proc = "";
        try { proc = Process.GetProcessById((int)pid).ProcessName; } catch { }
        StringBuilder sb = new StringBuilder(256); GetWindowTextW(h, sb, 256);
        return "{\"title\":\"" + JsonEscape(sb.ToString()) + "\",\"process\":\"" + JsonEscape(proc) + "\"}";
    }

    // ---- 任务栏滚轮调音量 (Taskbar Wheel Volume, 常驻) ----
    // 机制: WH_MOUSE_LL 低级鼠标钩子 + 光标在任务栏(Shell_TrayWnd/Shell_SecondaryTrayWnd)矩形内
    //       + 拦截 WM_MOUSEWHEEL + 模拟系统音量键 (VK_VOLUME_UP/DOWN, 弹原生音量 OSD)
    // 与 Windhawk taskbar-volume-control 同款体验, 免注入免 COM, Win10/11 通用
    const int WH_MOUSE_LL = 14;
    const int WM_MOUSEWHEEL = 0x020A;
    const int WM_MBUTTONDOWN = 0x0207;
    const int HC_ACTION = 0;
    const ushort VK_VOLUME_UP = 0xAF, VK_VOLUME_DOWN = 0xAE, VK_VOLUME_MUTE = 0xAD;
    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)]
    struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData; public uint flags; public uint time; public IntPtr dwExtraInfo; }
    static IntPtr volHook;
    static LowLevelMouseProc volHookProc;
    static volatile int volEnabled = 1;   // 1=启用
    static volatile int volReverse = 0;   // 1=滚轮上=减小音量
    static volatile int volStep = 2;      // 每次滚轮一格音量变化 (%)
    static volatile IntPtr[] taskbarWnds = new IntPtr[0]; // 原子数组快照: 刷新线程整体替换, 回调无锁读
    static DateTime lastTaskbarScan = DateTime.MinValue;
    static DateTime lastHookDiag = DateTime.MinValue;
    static long volTriggers = 0;   // 钩子触发计数(离屏验证用)
    static long volCalls = 0;      // 钩子回调总次数(诊断: 回调是否进入)
    static long volLastWheelPtX = -9999, volLastWheelPtY = -9999;  // 最近一次滚轮事件坐标(内存探针, 零I/O)
    static long volLastWheelHit = -1;   // 最近一次任务栏判定结果
    static long volLastWheelTicks = 0;  // 最近滚轮事件时间戳
    static Form hkForm;            // 热键窗引用: heal 线程经它 Invoke 回消息循环线程重装钩子

    static IntPtr VolumeHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        // ⚠️ LowLevelHooksTimeout 本机=1ms: 回调内禁止任何 I/O/枚举/日志, 否则超时被静默拔钩
        Interlocked.Increment(ref volCalls); // 纯内存计数, 1ms 内必完成 — 诊断: 回调是否被调用
        try
        {
            if (nCode != HC_ACTION) return CallNextHookEx(volHook, nCode, wParam, lParam);
            MSLLHOOKSTRUCT ms = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(MSLLHOOKSTRUCT));
            int wd0 = (int)wParam == 0x020A ? (short)((long)wParam >> 16) : 0;   // 滚轮 delta(高位字)
            PickOnMouse((int)wParam, ms.pt.x, ms.pt.y, wd0); // 划词检测: 必须在 volEnabled 判断之前, 音量关了划词也要能用 (回调内只记坐标, 1ms 内返回)
            if (volEnabled != 1) return CallNextHookEx(volHook, nCode, wParam, lParam);
            if ((int)wParam == WM_MBUTTONDOWN && IsPointOnTaskbar(ms.pt))
            {
                KeyEvent(VK_VOLUME_MUTE, 0, 0);
                KeyEvent(VK_VOLUME_MUTE, 0, KEYEVENTF_KEYUP);
                Interlocked.Increment(ref volTriggers);
                return (IntPtr)1; // 拦截, 不让任务栏处理中键
            }
            if ((int)wParam == WM_MOUSEWHEEL)
            {
                // 探针: 记录滚轮事件坐标与判定(纯内存, 允许在 1ms 回调内)
                volLastWheelPtX = ms.pt.x; volLastWheelPtY = ms.pt.y;
                volLastWheelTicks = Environment.TickCount;
                if (IsPointOnTaskbar(ms.pt)) volLastWheelHit = 1;
                else volLastWheelHit = 0;
            }
            if ((int)wParam == WM_MOUSEWHEEL && IsPointOnTaskbar(ms.pt))
            {
                int delta = (short)((ms.mouseData >> 16) & 0xFFFF); // 高16位=滚轮刻度(正=上)
                if (delta != 0)
                {
                    bool up = delta > 0;
                    if (volReverse == 1) up = !up;
                    int clicks = volStep / 2;
                    if (clicks < 1) clicks = 1;
                    for (int i = 0; i < clicks; i++)
                    {
                        KeyEvent(up ? VK_VOLUME_UP : VK_VOLUME_DOWN, 0, 0);
                        KeyEvent(up ? VK_VOLUME_UP : VK_VOLUME_DOWN, 0, KEYEVENTF_KEYUP);
                    }
                    Interlocked.Increment(ref volTriggers);
                    return (IntPtr)1; // 拦截: 阻止任务栏默认滚动行为
                }
            }
        }
        catch { } // 静默: 回调里绝对不能抛/写日志
        return CallNextHookEx(volHook, nCode, wParam, lParam);
    }

    static bool IsPointOnTaskbar(POINT pt)
    {
        // 注意: 本函数在低级钩子回调中被高频调用, 必须轻量(回调超时会静默拔钩!)
        // 窗口列表是原子数组快照(刷新线程整体替换), 回调里只做 GetWindowRect 判位
        IntPtr[] wnds = taskbarWnds;
        for (int i = 0; i < wnds.Length; i++)
        {
            IntPtr h = wnds[i];
            if (h == IntPtr.Zero) continue;
            RECT r;
            if (GetWindowRect(h, out r) && pt.x >= r.Left && pt.x <= r.Right && pt.y >= r.Top && pt.y <= r.Bottom) return true;
        }
        return false;
    }

    // 任务栏窗口列表维护: 只在这里枚举(安装/定时线程调用, 不在钩子回调里!)
    static void RefreshTaskbarWindows()
    {
        List<IntPtr> fresh = new List<IntPtr>();
        IntPtr main = FindWindowW("Shell_TrayWnd", null);
        if (main != IntPtr.Zero) fresh.Add(main);
        try
        {
            EnumWindows(delegate(IntPtr wh, IntPtr lp)
            {
                StringBuilder sb = new StringBuilder(64);
                if (GetClassNameW(wh, sb, 64) > 0 && sb.ToString() == "Shell_SecondaryTrayWnd") fresh.Add(wh);
                return true;
            }, IntPtr.Zero);
        }
        catch { }
        taskbarWnds = fresh.ToArray(); // 原子替换快照
    }

    // 任务栏窗口列表定期刷新线程: 排除任务栏重启/分辨率变化导致句柄失效 (WM_DISPLAYCHANGE 之外的兜底)
    static void TaskbarRefreshLoop()
    {
        while (true)
        {
            Thread.Sleep(5000);
            try { RefreshTaskbarWindows(); } catch { }
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr GetModuleHandle(string name);
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
    const int WM_NCLBUTTONDOWN = 0xA1;

    // ---- 剪贴板历史 (Ctrl+Win+V, 常驻) ----
    // 后台 STA 线程轮询剪贴板文本 → 去重入历史(最新在前, 上限 50);
    // 热键窗口接收 WM_HOTKEY 弹历史列表, 双击/回车粘贴(设剪贴板+激活原窗口+模拟 Ctrl+V)
    const int MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_WIN = 0x8;
    const int WM_HOTKEY = 0x0312;
    const int HOTKEY_ID = 0x5712; // 'W'+'V' 记号
    static int clipMax = 50;    // 设置页可配 (剪贴板最大条数, 只淘汰未收藏)
    static int clipEnabled = 1; // 设置页可配: 0 = 暂停剪贴板监听
    static readonly List<string> clipHist = new List<string>();
    static readonly HashSet<string> clipPinned = new HashSet<string>(); // 收藏: 不淘汰, UI 显示 ★
    static string clipIgnoreApps = "";  // 逗号分隔进程名, 这些应用放上剪贴板的内容不进历史
    static string clipPeers = "";       // 跨机: http://ip:18800|http://ip:18800 (Tailscale/局域网)
    static int clipSyncPush = 0;        // 1=复制后自动推送到 peers
    static readonly object clipLock = new object();
    static string lastClipText = "";
    static string clipJustSetFromSync = ""; // 从 peer 同步来的文本; watcher 看到后【禁止再广播】, 防 A↔B 推送死循环

    // 跨机同步收件: 只进历史, 绝不改本机剪贴板 —— 否则对面一复制, 你手上要粘贴的内容就被顶掉
    static void ClipSyncIngest(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        lock (clipLock)
        {
            ClipHistRemoveDupLocked(text);
            clipHist.Insert(0, text);
            ClipHistEvictLocked();
        }
        SaveClipHistory();
        lastClipText = text; // 防 watcher 再读一遍当成“新复制”往外播
        Log("clip sync-into-history " + text.Length + " chars (clipboard untouched)");
    }

    // ── 每日 00:01 清理过期图片 (2026-09-29 老大: 每天自动删, 0.01 分执行) ──
    // 1) 历史里媒体路径已不存在 → 删条目
    // 2) Screenshots\clip_*.png 没被历史引用 → 删文件(临时副本)
    // 3) 被引用但超过 clipboard.cleanupDays(默认7天) 且未收藏 → 删文件+条目
    static void ClipCleanupExpired()
    {
        int removed = 0, deletedFiles = 0;
        long freed = 0;
        try
        {
            int keepDays = 7;
            int td; if (int.TryParse(Cfg("clipboard.cleanupDays", "7"), out td) && td >= 1) keepDays = td;
            DateTime cutoff = DateTime.Now.AddDays(-keepDays);
            var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            lock (clipLock)
            {
                for (int i = clipHist.Count - 1; i >= 0; i--)
                {
                    string e = clipHist[i];
                    if (e.StartsWith("[图片] ") || e.StartsWith("[视频] ") || e.StartsWith("[文件] "))
                    {
                        string p = e.Substring(e.IndexOf(' ') + 1).Trim();
                        referenced.Add(Path.GetFileName(p));
                        if (!File.Exists(p)) { clipHist.RemoveAt(i); clipPinned.Remove(e); removed++; continue; }
                        // 过期且未收藏: 连文件一起删
                        try
                        {
                            FileInfo fi = new FileInfo(p);
                            if (fi.LastWriteTime < cutoff && !clipPinned.Contains(e))
                            {
                                clipHist.RemoveAt(i); clipPinned.Remove(e); removed++;
                                try { freed += fi.Length; fi.Delete(); deletedFiles++; } catch { }
                            }
                        }
                        catch { }
                    }
                }
                ClipHistEvictLocked();
            }
            // 未引用的临时图 clip_*.png
            try
            {
                string[] dirs = new string[] {
                    ShotDir,
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Screenshots")
                };
                foreach (string dir in dirs)
                {
                    if (!Directory.Exists(dir)) continue;
                    foreach (string fp in Directory.GetFiles(dir, "clip_*.png"))
                    {
                        try
                        {
                            string name = Path.GetFileName(fp);
                            if (referenced.Contains(name)) continue;
                            FileInfo fi = new FileInfo(fp);
                            if (fi.LastWriteTime >= cutoff) continue; // 刚生成的先留一天
                            freed += fi.Length; fi.Delete(); deletedFiles++;
                        }
                        catch { }
                    }
                }
            }
            catch { }
            if (removed > 0 || deletedFiles > 0) SaveClipHistory();
            Log("clip cleanup: removed " + removed + " history items, deleted " + deletedFiles + " files, freed " + (freed / 1048576) + "MB (keep " + keepDays + "d)");
        }
        catch (Exception ex) { Log("clip cleanup err: " + ex.Message); }
    }

    // 每天 00:01 跑一次 ClipCleanupExpired
    static void ClipCleanupLoop()
    {
        try { ClipCleanupExpired(); } catch { } // 启动先扫一遍孤儿
        while (true)
        {
            try
            {
                DateTime now = DateTime.Now;
                DateTime next = now.Date.AddDays(1).AddMinutes(1); // 次日 00:01
                int wait = (int)Math.Min(int.MaxValue, (next - now).TotalMilliseconds);
                if (wait > 1000) Thread.Sleep(wait);
                ClipCleanupExpired();
            }
            catch { Thread.Sleep(60000); }
        }
    }

    static string lastPushedText = "";      // 去重: 同文只推一次
    static int clipPushing = 0;             // 推送进行中计数, 防重入
    static string lastClipImgHash = ""; // 剪贴板图片 MD5 (精确去重, 轮询防重复入库)
    static string clipHotkeyName = "";   // 实际注册成功的组合(候选自动降级)
    static Form clipHistWin;             // 当前打开的剪贴板历史窗(单例: 再按热键=关闭, 不叠窗)
    static readonly string ClipStorePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "clipboard-history.json");

    // 淘汰: 只从尾部找未收藏条目删, 全是收藏则允许超上限 (调用方已持 clipLock)
    static void ClipHistEvictLocked()
    {
        while (clipHist.Count > clipMax)
        {
            int removeIdx = -1;
            for (int i = clipHist.Count - 1; i >= 0; i--)
                if (!clipPinned.Contains(clipHist[i])) { removeIdx = i; break; }
            if (removeIdx < 0) break;
            clipHist.RemoveAt(removeIdx);
        }
    }

    // 去重键: 归一化换行(\r\n|\r → \n), 防"同文不同换行"占两条
    static string ClipNormKey(string s) { return s.Replace("\r\n", "\n").Replace("\r", "\n"); }

    // 近似重复键: 归一化后前 40 字 —— 仅供调试/日志
    static string ClipNearKey(string s)
    {
        string k = ClipNormKey(s);
        return k.Length <= 40 ? k : k.Substring(0, 40);
    }

    // 是否近似重复: 归一化后逐字比, 首个差异必须落在较长串的最后 5% 内(=同稿小修订/尾巴不同)
    // 图片路径在哈希处(约第 50 字)就分叉 → 不会误合并
    static bool ClipLooksNearDup(string a, string b)
    {
        string ka = ClipNormKey(a), kb = ClipNormKey(b);
        if (ka == kb) return true;
        int la = ka.Length, lb = kb.Length;
        if (la == 0 || lb == 0) return false;
        int mn = la < lb ? la : lb, mx = la > lb ? la : lb;
        int i = 0;
        while (i < mn && ka[i] == kb[i]) i++;
        // 首个差异位置 i; 要求 i 已覆盖较长串的 95% 以上, 且长度差也在 5% 内
        if (i * 100 < mx * 95) return false;
        return (mx - mn) * 20 <= mx;
    }

    // 删掉所有与 entry 同内容(含换行差异)的旧条目 (调用方已持 clipLock); 返回删除条数
    static int ClipHistRemoveDupLocked(string entry)
    {
        string key = ClipNormKey(entry);
        int n = 0;
        for (int i = clipHist.Count - 1; i >= 0; i--)
        {
            if (ClipNormKey(clipHist[i]) == key) { clipHist.RemoveAt(i); n++; }
        }
        return n;
    }

    // 合并重复: ①完全同文(含换行) ②前缀相同+长度差≤5% 的近似重复(保留较新一条)
    // 从新到旧扫, 遇到与已保留条近似/相同的就丢掉旧的。调用方已持 clipLock。返回合并条数
    static int ClipHistMergeDupLocked(bool includeNear)
    {
        int removed = 0;
        List<string> kept = new List<string>();
        for (int i = 0; i < clipHist.Count; i++)
        {
            string cur = clipHist[i];
            bool dup = false;
            for (int j = 0; j < kept.Count; j++)
            {
                if (ClipNormKey(kept[j]) == ClipNormKey(cur)) { dup = true; break; }
                if (includeNear && ClipLooksNearDup(kept[j], cur)) { dup = true; break; }
            }
            if (dup) removed++;
            else kept.Add(cur);
        }
        if (removed > 0)
        {
            // 收藏状态跟着保留条走(重复内容同键)
            clipHist.Clear();
            clipHist.AddRange(kept);
        }
        return removed;
    }

    // 文件类条目前缀: [图片] / [视频] / [文件]
    static string ClipFileEntry(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".gif" || ext == ".bmp" || ext == ".webp" || ext == ".tif" || ext == ".tiff")
            return "[图片] " + path;
        if (ext == ".mp4" || ext == ".mov" || ext == ".avi" || ext == ".mkv" || ext == ".webm" || ext == ".m4v" || ext == ".wmv" || ext == ".flv")
            return "[视频] " + path;
        return "[文件] " + path;
    }

    // 视频预览图: ffmpeg 抽一帧到临时 png, 回路径; 失败回 ""
    static string ClipVideoThumb(string path)
    {
        try
        {
            string ff = "ffmpeg";
            string outp = Path.Combine(Path.GetTempPath(), "clipv_" + Math.Abs(path.GetHashCode()).ToString("x8") + ".png");
            if (File.Exists(outp)) return outp;
            var psi = new ProcessStartInfo(ff, "-y -ss 00:00:01 -i \"" + path + "\" -frames:v 1 -vf scale=480:-1 \"" + outp + "\"");
            psi.CreateNoWindow = true; psi.UseShellExecute = false; psi.RedirectStandardError = true; psi.RedirectStandardOutput = true;
            using (var p = Process.Start(psi))
            {
                p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd();
                if (!p.WaitForExit(4000)) { try { p.Kill(); } catch { } }
            }
            return File.Exists(outp) ? outp : "";
        }
        catch { return ""; }
    }

    // 自动发现 Tailscale 在线 peer（去掉手机/本机），拼成 peers 串 —— 装了 helper 就能同步, 不用手填
    static string ClipAutoPeers()
    {
        try
        {
            var psi = new ProcessStartInfo("tailscale", "status");
            psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.CreateNoWindow = true;
            string output = "";
            using (var p = Process.Start(psi))
            {
                output = p.StandardOutput.ReadToEnd();
                p.StandardError.ReadToEnd();
                if (!p.WaitForExit(4000)) { try { p.Kill(); } catch { } }
            }
            string selfIp = "";
            try
            {
                var psi2 = new ProcessStartInfo("tailscale", "ip -4");
                psi2.UseShellExecute = false; psi2.RedirectStandardOutput = true; psi2.CreateNoWindow = true;
                using (var p2 = Process.Start(psi2)) { selfIp = p2.StandardOutput.ReadToEnd().Trim(); p2.WaitForExit(2000); }
            }
            catch { }
            ClipSelfTailIp = selfIp;
            var sb = new StringBuilder();
            foreach (string line in output.Split('\n'))
            {
                // 形如: 100.119.140.33   cszg   oadank@   windows   active; ...
                string[] parts = line.Trim().Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3) continue;
                string ip = parts[0];
                if (!ip.StartsWith("100.")) continue;
                if (ip == selfIp) continue;
                // 跳过手机/电视等非电脑（按名字粗滤）; 名字在第2段
                string name = parts.Length > 1 ? parts[1].ToLowerInvariant() : "";
                if (name.Contains("iphone") || name.Contains("ipad") || name.Contains("mitv") || name.Contains("android")) continue;
                // offline 的也填上: 上线后自然就能收
                string url = "http://" + ip + ":18800";
                if (sb.Length > 0) sb.Append("|");
                sb.Append(url);
            }
            return sb.ToString();
        }
        catch (Exception ex) { Log("tailscale auto peers err: " + ex.Message); return ""; }
    }

    // 跨机推送: 复制后把文本发到 peers 的 /clipboard/set (POST body, 支持长文)
    // peers = 配置里的 + Tailscale 自动发现的并集（去重）
    // 🔴 绝不能推给自己: POST /clipboard/set 会用纯文本覆盖本机剪贴板, 表格/图纸的图就没了
    static void ClipSyncPushToPeers(string text)
    {
        if (clipSyncPush != 1) return;
        var all = new List<string>();
        if (clipPeers != null && clipPeers.Trim().Length > 0)
            foreach (string p in clipPeers.Split('|')) if (p.Trim().Length > 0) all.Add(p.Trim());
        string auto = ClipAutoPeers();
        if (auto.Length > 0)
            foreach (string p in auto.Split('|'))
            {
                if (p.Trim().Length == 0) continue;
                bool dup = false;
                for (int i = 0; i < all.Count; i++) if (all[i].TrimEnd('/') == p.TrimEnd('/')) { dup = true; break; }
                if (!dup) all.Add(p.Trim());
            }
        if (all.Count == 0) return;
        if (text == null || text.Length == 0) return;
        string payload = text.Length > 200000 ? text.Substring(0, 200000) : text;
        int[] pushFails = new int[all.Count];   // 每轮推送的连续失败计数 (日志降噪用, 轮次内有效)
        for (int i = 0; i < all.Count; i++)
        {
            string peer = all[i];
            if (!peer.StartsWith("http")) peer = "http://" + peer;
            // 跳过自己: 127.x / localhost / 本机 Tailscale IP
            string peerIp = peer;
            try { peerIp = new Uri(peer).Host; } catch { }
            if (peerIp == "127.0.0.1" || peerIp == "localhost" || peerIp == "0.0.0.0") continue;
            if (peerIp == ClipSelfTailIp) continue;
            string url = peer.TrimEnd('/') + "/clipboard/set?sync=1"; // sync=1: 对端收下后不得再广播
            string bodyTxt = payload;
            int idx = i;   // for 循环变量不能直接进线程池闭包
            Interlocked.Increment(ref clipPushing);
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    byte[] data = Encoding.UTF8.GetBytes("text=" + Uri.EscapeDataString(bodyTxt));
                    HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                    req.Method = "POST";
                    req.ContentType = "application/x-www-form-urlencoded";
                    req.Timeout = 2500;
                    req.ReadWriteTimeout = 2500;
                    req.ContentLength = data.Length;
                    using (var s = req.GetRequestStream()) s.Write(data, 0, data.Length);
                    using (var r = (HttpWebResponse)req.GetResponse()) { }
                    // 🔴 2026-10-20 失败日志降噪: offline peer 反复失败会刷屏 (XDN 实测 30s 一条"无法将数据写入传输连接")。
                    //    首次失败记一条, 之后静默重试(每 60 次提醒一次), 恢复时记一条。
                    if (System.Threading.Interlocked.Exchange(ref pushFails[idx], 0) > 0)
                        Log("clip push ok → " + url + " (recovered)");
                    else
                        Log("clip push ok → " + url);
                }
                catch (Exception ex)
                {
                    int fails = System.Threading.Interlocked.Increment(ref pushFails[idx]);
                    if (fails == 1 || fails % 60 == 0)
                        Log("clip push fail " + url + ": " + ex.Message + (fails > 1 ? " (x" + fails + ")" : ""));
                }
                finally { Interlocked.Decrement(ref clipPushing); }
            });
        }
    }

    static string ClipSelfTailIp = ""; // 本机 Tailscale IP, 推送时跳过自己

    // 从 peer 拉取当前剪贴板到本机 (菜单/AI 用); peer 形如 http://ip:18800
    static string ClipSyncPullFrom(string peer)
    {
        try
        {
            if (peer == null || peer.Trim().Length == 0) return "{\"ok\":false,\"error\":\"need peer\"}";
            if (!peer.StartsWith("http")) peer = "http://" + peer;
            string url = peer.TrimEnd('/') + "/clipboard/get";
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Timeout = 4000;
            string raw;
            using (var r = (HttpWebResponse)req.GetResponse())
            using (var sr = new StreamReader(r.GetResponseStream(), Encoding.UTF8))
                raw = sr.ReadToEnd();
            // {"ok":true,"type":"text","chars":N,"text":"..."} — 简易抠 text
            int ti = raw.IndexOf("\"text\":\"");
            if (ti < 0) return "{\"ok\":false,\"error\":\"peer no text\",\"raw\":" + JsonEscape(raw.Length > 200 ? raw.Substring(0, 200) : raw) + "}";
            int start = ti + 8;
            var sb = new StringBuilder();
            for (int i = start; i < raw.Length; i++)
            {
                char c = raw[i];
                if (c == '\\' && i + 1 < raw.Length)
                {
                    char n = raw[++i];
                    if (n == 'n') sb.Append('\n');
                    else if (n == 'r') sb.Append('\r');
                    else if (n == 't') sb.Append('\t');
                    else if (n == '"') sb.Append('"');
                    else if (n == '\\') sb.Append('\\');
                    else if (n == 'u' && i + 4 < raw.Length)
                    {
                        string hex = raw.Substring(i + 1, 4); i += 4;
                        int cp; if (int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out cp)) sb.Append((char)cp);
                    }
                    else sb.Append(n);
                }
                else if (c == '"') break;
                else sb.Append(c);
            }
            string txt = sb.ToString();
            if (txt.Length == 0) return "{\"ok\":false,\"error\":\"peer text empty\"}";
            string setr = ClipboardSetText(txt);
            Log("clip pull from " + peer + " " + txt.Length + " chars");
            return "{\"ok\":true,\"from\":\"" + JsonEscape(peer) + "\",\"chars\":" + txt.Length + ",\"set\":" + setr + "}";
        }
        catch (Exception ex)
        {
            Log("clip pull fail " + peer + ": " + ex.Message);
            return "{\"ok\":false,\"error\":\"" + JsonEscape(ex.Message) + "\"}";
        }
    }

    // 来源应用是否在忽略名单 (密码管理器等, 不记历史)。owner 查不到 = 不忽略(fail-open)
    static bool ClipFromIgnoredApp()
    {
        try
        {
            if (clipIgnoreApps.Trim().Length == 0) return false;
            IntPtr owner = GetClipboardOwner();
            if (owner == IntPtr.Zero) return false;
            uint pid; GetWindowThreadProcessId(owner, out pid);
            if (pid == 0) return false;
            string name = Process.GetProcessById((int)pid).ProcessName.ToLowerInvariant();
            string[] parts = clipIgnoreApps.Split(',');
            for (int i = 0; i < parts.Length; i++)
            {
                string n = parts[i].Trim().ToLowerInvariant();
                if (n.Length > 0 && name == n) return true;
            }
        }
        catch { }
        return false;
    }

    // ---- 剪贴板历史持久化: 每行一条; 收藏行前缀 P, 例 P"escaped" / "escaped"; UTF-8 ----
    static string ClipStoreEscape(string s)
    {
        return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n");
    }
    static string ClipStoreUnescape(string s)
    {
        StringBuilder sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\\' && i + 1 < s.Length)
            {
                char n = s[++i];
                if (n == 'r') sb.Append('\r');
                else if (n == 'n') sb.Append('\n');
                else if (n == '\\') sb.Append('\\');
                else if (n == '"') sb.Append('"');
                else { sb.Append('\\'); sb.Append(n); }
            }
            else sb.Append(c);
        }
        return sb.ToString();
    }
    static void SaveClipHistory()
    {
        try
        {
            List<string> snap;
            HashSet<string> pins;
            lock (clipLock)
            {
                snap = new List<string>(clipHist);
                pins = new HashSet<string>(clipPinned);
            }
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < snap.Count; i++)
            {
                if (pins.Contains(snap[i])) sb.Append("P");
                sb.Append("\"").Append(ClipStoreEscape(snap[i])).Append("\"\r\n");
            }
            File.WriteAllText(ClipStorePath, sb.ToString(), Encoding.UTF8);
        }
        catch (Exception ex) { Log("clip save err: " + ex.Message); }
    }
    static void LoadClipHistory()
    {
        try
        {
            if (!File.Exists(ClipStorePath)) return;
            string[] lines = File.ReadAllLines(ClipStorePath, Encoding.UTF8);
            lock (clipLock)
            {
                clipHist.Clear();
                clipPinned.Clear();
                for (int i = 0; i < lines.Length; i++)
                {
                    string l = lines[i].Trim();
                    bool pinned = false;
                    if (l.StartsWith("P\"") && l.EndsWith("\"") && l.Length >= 3) { pinned = true; l = l.Substring(1); }
                    if (l.Length >= 2 && l[0] == '"' && l[l.Length - 1] == '"')
                    {
                        string v = ClipStoreUnescape(l.Substring(1, l.Length - 2));
                        if (string.IsNullOrEmpty(v)) continue;
                        // 去重: 同文(含换行变体)只留文件里第一条
                        bool dup = false;
                        string vkey = ClipNormKey(v);
                        for (int j = 0; j < clipHist.Count; j++)
                            if (ClipNormKey(clipHist[j]) == vkey) { dup = true; break; }
                        if (dup) continue;
                        clipHist.Add(v);
                        if (pinned) clipPinned.Add(v);
                    }
                }
                ClipHistEvictLocked();
                int merged = ClipHistMergeDupLocked(true); // 载入即合并完全重复+近似重复(同前缀同长度档)
                if (merged > 0) Log("clip load merged " + merged + " dup/near-dup items");
            }
            Log("clip history loaded: " + clipHist.Count + " items (" + clipPinned.Count + " pinned)");
        }
        catch (Exception ex) { Log("clip load err: " + ex.Message); }
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool OpenClipboard(IntPtr hWndNewOwner);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool CloseClipboard();
    [DllImport("user32.dll")] static extern IntPtr GetOpenClipboardWindow();

    // ── 剪贴板访问总闸 ─────────────────────────────────────────
    // 症状: 用一会儿 Ctrl+V 就失效。根因=watcher/HTTP/历史UI/划词 多线程同时
    //   Clipboard.Get/Set → 抢 OpenClipboard；再叠 UU/GameViewer 的剪贴板同步，一方不 Close 就全系统粘贴挂。
    // 对策: 全局一把锁 + 失败重试 + 强制 CloseClipboard；卡住>3s 记下占用者。
    static readonly object clipApiLock = new object();
    static void ClipForceClose()
    {
        try { OpenClipboard(IntPtr.Zero); CloseClipboard(); } catch { }
    }
    static void ClipDo(Action act, string tag)
    {
        lock (clipApiLock) // 全局串行: 同时只允许一个剪贴板操作
        {
            Exception err = null;
            Thread t = new Thread(new ThreadStart(delegate
            {
                for (int i = 0; i < 5; i++)
                {
                    try { act(); err = null; return; }
                    catch (Exception ex)
                    {
                        err = ex;
                        ClipForceClose();
                        Thread.Sleep(40 * (i + 1));
                    }
                }
            }));
            t.SetApartmentState(ApartmentState.STA); // Clipboard 必须 STA
            t.IsBackground = true;
            t.Start();
            t.Join(5000);
            if (err != null) { Log("clip " + tag + " err: " + err.Message); ClipLogHolder(tag); }
        }
    }
    // 🔴 2026-10-20 剪贴板坏图根治: WinForms Clipboard.SetImage 写的 CF_DIB 是 32bpp BI_BITFIELDS,
    // alpha 字节是未初始化内存(实测 130 万像素里 99.8% 的 alpha 既不是 0 也不是 255) ——
    // GDI+ 自己读没事(按无 alpha 掩码忽略), 但尊重 alpha 的程序(微信粘贴/Qt/Sunshine 跨机同步)
    // 读出来全是透明噪点 = 老大 XDN 实测"粘贴图片坏了"; Sunshine 更是直接不同步(实锤:
    // PixPin 截的图 0.4s 内同步到 peer, 我们 SetImage 的图从不出现)。
    // 正确姿势(PixPin 同款): PNG + 干净 DIB(BI_RGB 32bpp, alpha 全 255) + Bitmap 三格式齐上。
    internal static void ClipSetImage(Bitmap bmp)
    {
        try
        {
            var dao = new System.Windows.Forms.DataObject();
            try
            {
                // 🔴 不能 using/dispose: SetDataObject 是在后面才 flush 渲染, 流被提前释放会被静默丢格式 (实测踩坑)
                var ms = new MemoryStream();
                bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                ms.Position = 0;
                dao.SetData("PNG", false, ms);
            }
            catch (Exception px) { Log("clip png err: " + px.Message); }
            try { dao.SetData("DeviceIndependentBitmap", DibFromBitmap(bmp)); }
            catch (Exception dx) { Log("clip dib err: " + dx.Message); }
            dao.SetImage(bmp); // CF_BITMAP (自家 watcher ContainsImage 依赖)
            System.Windows.Forms.Clipboard.SetDataObject(dao, true);
        }
        catch (Exception ex) { Log("clip setimage err: " + ex.Message); }
    }

    // 手写 BITMAPINFOHEADER DIB: BI_RGB 32bpp, 底行在上, alpha 字节强制 255 (屏摄图全不透明)
    static MemoryStream DibFromBitmap(Bitmap src)
    {
        int w = src.Width, h = src.Height, stride = w * 4;
        byte[] data = new byte[40 + (long)stride * h];
        Buffer.BlockCopy(BitConverter.GetBytes(40), 0, data, 0, 4);              // biSize
        Buffer.BlockCopy(BitConverter.GetBytes(w), 0, data, 4, 4);               // biWidth
        Buffer.BlockCopy(BitConverter.GetBytes(h), 0, data, 8, 4);               // biHeight (正=bottom-up)
        Buffer.BlockCopy(BitConverter.GetBytes((short)1), 0, data, 12, 2);       // biPlanes
        Buffer.BlockCopy(BitConverter.GetBytes((short)32), 0, data, 14, 2);      // biBitCount
        Buffer.BlockCopy(BitConverter.GetBytes(0u), 0, data, 16, 4);             // biCompression=BI_RGB
        Buffer.BlockCopy(BitConverter.GetBytes((uint)((long)stride * h)), 0, data, 20, 4); // biSizeImage
        System.Drawing.Imaging.BitmapData bd = src.LockBits(new Rectangle(0, 0, w, h),
            System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < h; y++)
            {
                int off = 40 + y * stride;
                System.Runtime.InteropServices.Marshal.Copy((IntPtr)((long)bd.Scan0 + (long)(h - 1 - y) * bd.Stride), data, off, stride);
                for (int x = 3; x < stride; x += 4) data[off + x] = 255;
            }
        }
        finally { src.UnlockBits(bd); }
        return new MemoryStream(data);
    }

    // 诊断: 剪贴板被谁占着 (卡死时看日志)
    static void ClipLogHolder(string why)
    {
        try
        {
            IntPtr h = GetOpenClipboardWindow();
            if (h == IntPtr.Zero) return;
            uint pid; GetWindowThreadProcessId(h, out pid);
            string pn = "?";
            try { pn = Process.GetProcessById((int)pid).ProcessName; } catch { }
            Log("clip locked by " + pn + " pid=" + pid + " hwnd=" + h + " (" + why + ")");
        }
        catch { }
    }

    // 自动清理「卡死的 OpenWith」: 系统“选择打开方式”一旦无标题常驻并抢前台,
    // 全部 Ctrl+C/V 都被吃掉。装了助手的机器都会撞上, 所以启动+定时自愈。
    static void KillStuckOpenWith()
    {
        try
        {
            foreach (var p in Process.GetProcessesByName("OpenWith"))
            {
                try
                {
                    // 有正常窗口标题的对话框不杀; 空标题/无窗=卡死
                    string title = p.MainWindowTitle;
                    if (p.MainWindowHandle != IntPtr.Zero && title != null && title.Trim().Length > 0) continue;
                    Log("kill stuck OpenWith pid=" + p.Id);
                    p.Kill();
                }
                catch { }
            }
        }
        catch { }
    }

    static void ClipWatcherLoop()
    {
        uint lastClipSeq = 0;
        while (true)
        {
            try
            {
                // 2026-09-08 根治 Ctrl+C 失灵: 以前每 400ms 无条件 ContainsImage/GetImage/GetText 全量读
                // (有截图时每秒 2.5 次把 DIB 转 Image), 和用户复制写剪贴板打架 = 实锤的抢剪贴板竞争。
                // 现在先读序号(不开剪贴板, 零开销), 序号没变就完全不碰剪贴板。
                uint seq = GetClipboardSequenceNumber();
                if (seq == lastClipSeq) { Thread.Sleep(300); continue; }
                if (pickBusy == 1) { Thread.Sleep(150); continue; } // 划词取词中: 跳过本轮(不更新序号, 取词完仍会补读), 别把临时内容记进剪贴板历史
                lastClipSeq = seq;
                // 双格式同时入库(2026-09-27 修): Office 表格/CAD 图纸复制时剪贴板同时有「文字+图」。
                //   只存文字 → 表格/图纸复制不出来; 只存图 → 纯文字被截成图。现在两种都进历史, 用户自己挑。
                if (clipEnabled == 1 && Clipboard.ContainsText())
                {
                    string t = null;
                    ClipDo(delegate { t = Clipboard.GetText(); }, "get-text");
                    if (!string.IsNullOrEmpty(t) && t != lastClipText)
                    {
                        lastClipText = t; // 忽略名单也更新, 防同内容反复重判
                        // 同步来的文本只入库、不再往外推 —— 否则 A→B→A 死循环把系统剪贴板打死
                        bool fromSync = (t == clipJustSetFromSync);
                        if (fromSync) { clipJustSetFromSync = ""; }
                        if (ClipFromIgnoredApp())
                        {
                            Log("clip text ignored (deny-list): " + ClipDisplay(t));
                        }
                        else
                        {
                            lock (clipLock)
                            {
                                ClipHistRemoveDupLocked(t); // 同文(含换行变体)合并到顶部, 不占多条
                                clipHist.Insert(0, t);
                                ClipHistEvictLocked();
                            }
                            SaveClipHistory(); // 新记录落盘持久化
                            if (!fromSync)
                            {
                                if (t != lastPushedText) { lastPushedText = t; ClipSyncPushToPeers(t); }
                            }
                            else Log("clip text from sync (" + t.Length + " chars), skip rebroadcast");
                            if (Clipboard.ContainsImage())
                                Log("clip text captured " + t.Length + " chars (+image also below)");
                        }
                    }
                    // 有图也存图(表格/图纸场景) —— 不再因有文字就丢图
                    if (clipEnabled == 1 && Clipboard.ContainsImage())
                    {
                        Image img = null;
                        ClipDo(delegate { img = Clipboard.GetImage(); }, "get-image");
                        if (img != null)
                        {
                            string hash;
                            string path = SaveClipboardImage(img, out hash);
                            if (hash != "" && hash != lastClipImgHash)
                            {
                                lastClipImgHash = hash;
                                if (!ClipFromIgnoredApp())
                                {
                                    string entry = "[图片] " + path;
                                    lock (clipLock)
                                    {
                                        ClipHistRemoveDupLocked(entry);
                                        clipHist.Insert(0, entry);
                                        ClipHistEvictLocked();
                                    }
                                    SaveClipHistory();
                                    Log("clip image captured (with text) " + img.Width + "x" + img.Height);
                                }
                            }
                            img.Dispose();
                        }
                    }
                }
                else if (clipEnabled == 1 && Clipboard.ContainsImage())
                {
                    // 纯图片(无文本)
                    Image img = Clipboard.GetImage();
                    if (img != null)
                    {
                        string hash;
                        string path = SaveClipboardImage(img, out hash);
                        if (hash != "" && hash != lastClipImgHash)
                        {
                            lastClipImgHash = hash; // 忽略名单也更新, 防同内容反复重判
                            if (ClipFromIgnoredApp())
                            {
                                Log("clip image ignored (deny-list): " + path);
                            }
                            else
                            {
                                string entry = "[图片] " + path;
                                lock (clipLock)
                                {
                                    ClipHistRemoveDupLocked(entry);
                                    clipHist.Insert(0, entry);
                                    ClipHistEvictLocked();
                                }
                                SaveClipHistory(); // 图片条目即时持久化
                                Log("clip image captured " + img.Width + "x" + img.Height + " md5=" + (hash.Length > 8 ? hash.Substring(0, 8) : hash));
                            }
                        }
                        img.Dispose();
                    }
                }
                else if (clipEnabled == 1 && Clipboard.ContainsFileDropList())
                {
                    // 文件/视频复制入历史: 每个路径一条 [视频]/[图片]/[文件] 条目
                    try
                    {
                        var files = Clipboard.GetFileDropList();
                        if (files != null && files.Count > 0)
                        {
                            string marker = "FILES:" + files.Count + ":" + files[0];
                            if (marker != lastClipText)
                            {
                                lastClipText = marker;
                                if (ClipFromIgnoredApp())
                                {
                                    Log("clip files ignored (deny-list): " + files.Count);
                                }
                                else
                                {
                                    lock (clipLock)
                                    {
                                        // 逆序插入, 保持文件列表原顺序在上
                                        for (int fi = files.Count - 1; fi >= 0; fi--)
                                        {
                                            string entry = ClipFileEntry(files[fi]);
                                            ClipHistRemoveDupLocked(entry);
                                            clipHist.Insert(0, entry);
                                        }
                                        ClipHistEvictLocked();
                                    }
                                    SaveClipHistory();
                                    Log("clip files captured " + files.Count + ": " + files[0]);
                                }
                            }
                        }
                    }
                    catch (Exception ex) { Log("clip files err: " + ex.Message); }
                }
            }
            catch (Exception ex) { Log("clip watcher err: " + ex.Message); }
            Thread.Sleep(400);
        }
    }

    static string ClipDisplay(string s)
    {
        s = s.Replace("\r", " ").Replace("\n", " ");
        return s.Length > 80 ? s.Substring(0, 77) + "..." : s;
    }

    // 列表行: 摘要 + 字数(区分开头相同的不同长文)
    static string ClipDisplayRow(string s)
    {
        string d = ClipDisplay(s);
        return d + "  · " + s.Length + "字";
    }

    // 弹历史窗口: 在钩子线程调用(同 STA 消息循环), 单击=复制 双击=粘贴 右键=菜单, Enter/Esc 键盘
    // 单例: 已开窗口再按热键 = 关闭(普通人的开关习惯), 绝不叠多个窗口
    static void ShowClipHistory()
    {
        try
        {
            Form existing = clipHistWin;
            if (existing != null && !existing.IsDisposed)
            {
                try { existing.Close(); } catch { }
                clipHistWin = null;
                return;
            }
            List<string> snaps;
            lock (clipLock) { snaps = new List<string>(clipHist); }
            if (snaps.Count == 0) { TrayNotify("剪贴板历史", "还没有记录，复制点东西再按 " + (clipHotkeyName == "" ? "热键" : clipHotkeyName)); return; }
            IntPtr prevFg = GetForegroundWindow();

            Form f = new Form();
            clipHistWin = f; // 登记单例, 防热键连按竞态叠窗
            f.Text = "剪贴板历史";
            f.FormBorderStyle = FormBorderStyle.None;      // 无系统边框 → 没有巨大最小化/最大化/关闭按钮
            f.BackColor = Color.FromArgb(35, 36, 40);
            f.StartPosition = FormStartPosition.CenterScreen;
            f.TopMost = true;
            f.ShowInTaskbar = false;
            f.Size = new Size(760, 1000);   // 2026-10-01: 660x560→760x1000 (预览区加高后列表被挤没, 老大反馈"内容看不见")
            f.MinimumSize = new Size(560, 420);

            // ---- 标题栏: 只放标题 + 关闭 ----
            Panel title = new Panel();
            title.Dock = DockStyle.Top;
            title.Height = 42;
            title.BackColor = Color.FromArgb(22, 23, 26);
            Label tl = new Label();
            tl.Text = "剪贴板历史 (" + snaps.Count + ")";
            tl.ForeColor = Color.FromArgb(210, 215, 220);
            tl.Font = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold);
            tl.AutoSize = false;
            tl.Dock = DockStyle.Fill;
            tl.TextAlign = ContentAlignment.MiddleLeft;
            tl.Padding = new Padding(14, 0, 48, 0);
            Button bx = new Button();
            bx.Text = "×";
            bx.FlatStyle = FlatStyle.Flat;
            bx.FlatAppearance.BorderSize = 0;
            bx.FlatAppearance.MouseOverBackColor = Color.FromArgb(200, 60, 60);
            bx.BackColor = Color.Transparent;
            bx.ForeColor = Color.FromArgb(210, 215, 220);
            bx.Font = new Font("Microsoft YaHei UI", 14f, FontStyle.Bold);
            bx.Size = new Size(42, 42);
            bx.Dock = DockStyle.Right;
            bx.Click += delegate { f.Close(); };
            title.Controls.Add(tl);
            title.Controls.Add(bx);
            // 标题栏拖拽移动窗口 (WM_NCLBUTTONDOWN + HTCAPTION)
            title.MouseDown += delegate(object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left)
                {
                    ReleaseCapture();
                    SendMessage(f.Handle, (uint)WM_NCLBUTTONDOWN, (IntPtr)2, IntPtr.Zero); // 2=HTCAPTION
                }
            };
            tl.MouseDown += delegate(object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left)
                {
                    ReleaseCapture();
                    SendMessage(f.Handle, (uint)WM_NCLBUTTONDOWN, (IntPtr)2, IntPtr.Zero);
                }
            };
            // title 最后统一挂载(见下方 Layout)

            // ---- 筛选行: 输入框 + [全部|★收藏] ----
            Panel searchPanel = new Panel();
            searchPanel.Dock = DockStyle.Top;
            searchPanel.Height = 42;
            searchPanel.BackColor = Color.FromArgb(28, 29, 33);
            searchPanel.Padding = new Padding(12, 8, 12, 8);
            Label searchLb = new Label();
            searchLb.Text = "筛选";
            searchLb.ForeColor = Color.FromArgb(120, 128, 140);
            searchLb.Font = new Font("Microsoft YaHei UI", 9.5f);
            searchLb.AutoSize = false;
            searchLb.Width = 40;
            searchLb.Dock = DockStyle.Left;
            searchLb.TextAlign = ContentAlignment.MiddleLeft;
            TextBox searchBox = new TextBox();
            searchBox.Dock = DockStyle.Fill;
            searchBox.BackColor = Color.FromArgb(22, 23, 27);
            searchBox.ForeColor = Color.FromArgb(225, 228, 232);
            searchBox.BorderStyle = BorderStyle.FixedSingle;
            searchBox.Font = new Font("Microsoft YaHei UI", 10f);
            // 右侧标签页: 全部 / ★收藏
            Panel tabPanel = new Panel();
            tabPanel.Dock = DockStyle.Right;
            tabPanel.Width = 140;
            tabPanel.BackColor = Color.FromArgb(28, 29, 33);
            Button btnTabAll = new Button();
            btnTabAll.Text = "全部";
            btnTabAll.FlatStyle = FlatStyle.Flat;
            btnTabAll.FlatAppearance.BorderSize = 0;
            btnTabAll.Font = new Font("Microsoft YaHei UI", 9.5f);
            btnTabAll.Size = new Size(68, 26);
            btnTabAll.Location = new Point(2, 0);
            btnTabAll.Cursor = Cursors.Hand;
            Button btnTabFav = new Button();
            btnTabFav.Text = "★收藏";
            btnTabFav.FlatStyle = FlatStyle.Flat;
            btnTabFav.FlatAppearance.BorderSize = 0;
            btnTabFav.Font = new Font("Microsoft YaHei UI", 9.5f);
            btnTabFav.Size = new Size(68, 26);
            btnTabFav.Location = new Point(72, 0);
            btnTabFav.Cursor = Cursors.Hand;
            // onlyPinned: true=只看收藏
            bool onlyPinned = false;
            Action applyTabStyle = delegate
            {
                Color actBg = Color.FromArgb(45, 100, 175), actFg = Color.White;
                Color idleBg = Color.FromArgb(40, 42, 48), idleFg = Color.FromArgb(150, 158, 168);
                btnTabAll.BackColor = onlyPinned ? idleBg : actBg;
                btnTabAll.ForeColor = onlyPinned ? idleFg : actFg;
                btnTabFav.BackColor = onlyPinned ? actBg : idleBg;
                btnTabFav.ForeColor = onlyPinned ? actFg : idleFg;
            };
            applyTabStyle();
            tabPanel.Controls.Add(btnTabAll);
            tabPanel.Controls.Add(btnTabFav);
            searchPanel.Controls.Add(searchBox);
            searchPanel.Controls.Add(tabPanel);
            searchPanel.Controls.Add(searchLb);
            // 注意: 先不挂到 f, 等列表/预览/状态都建好后按固定顺序一次挂载

            // ---- 列表: 深色 + 自绘(选中高亮蓝条, 交替行色, 收藏 ★) ----
            // view = 当前可见条目的原文(过滤后); lb.Items 只放显示串
            List<string> view = new List<string>();
            ListBox lb = new ListBox();
            lb.Dock = DockStyle.Fill;
            lb.DrawMode = DrawMode.OwnerDrawFixed;
            lb.ItemHeight = 32;
            lb.IntegralHeight = false;
            lb.ScrollAlwaysVisible = true; // ListBox 无 ScrollBars 属性, 用这个保证出滚动条
            lb.BackColor = Color.FromArgb(35, 36, 40);
            lb.ForeColor = Color.FromArgb(225, 228, 232);
            lb.BorderStyle = BorderStyle.None;
            lb.Font = new Font("Microsoft YaHei UI", 9.5f);
            lb.DrawItem += delegate(object s, DrawItemEventArgs e)
            {
                if (e.Index < 0 || e.Index >= view.Count) return;
                bool sel = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
                Color bg = sel ? Color.FromArgb(45, 100, 175) : (e.Index % 2 == 0 ? Color.FromArgb(35, 36, 40) : Color.FromArgb(31, 32, 36));
                using (SolidBrush b2 = new SolidBrush(bg)) e.Graphics.FillRectangle(b2, e.Bounds);
                bool pinned = clipPinned.Contains(view[e.Index]);
                Color starColor = sel ? Color.FromArgb(255, 220, 120) : Color.FromArgb(220, 180, 80);
                Color txtColor = sel ? Color.White : Color.FromArgb(225, 228, 232);
                Rectangle sb = e.Bounds; sb.Offset(8, 0); sb.Width = 18;
                TextRenderer.DrawText(e.Graphics, pinned ? "★" : " ", lb.Font, sb, starColor, TextFormatFlags.VerticalCenter);
                Rectangle tb = e.Bounds; tb.Offset(30, 0); tb.Width -= 38;
                TextRenderer.DrawText(e.Graphics, ClipDisplayRow(view[e.Index]), lb.Font, tb, txtColor, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            };

            // 过滤重建列表; q 空 = 全量; onlyPinned 时只显示收藏
            Action syncPreview = null; // 后面赋值, refreshView 里空安全调用
            string previewPath = "";   // 当前预览媒体路径
            bool previewIsVideo = false;
            Action<string> refreshView = delegate(string q)
            {
                string qq = q == null ? "" : q.Trim();
                view.Clear();
                lb.BeginUpdate();
                lb.Items.Clear();
                for (int i = 0; i < snaps.Count; i++)
                {
                    if (onlyPinned && !clipPinned.Contains(snaps[i])) continue;
                    if (qq.Length > 0 && snaps[i].IndexOf(qq, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    view.Add(snaps[i]);
                    lb.Items.Add(ClipDisplayRow(snaps[i])); // 仅占位, 真绘制在 DrawItem
                }
                lb.EndUpdate();
                if (lb.Items.Count > 0) lb.SelectedIndex = 0;
                string tabName = onlyPinned ? "★收藏" : "全部";
                tl.Text = "剪贴板历史 [" + tabName + "]   " + view.Count + " / " + snaps.Count;
                if (syncPreview != null) syncPreview();
            };
            Action reFilter = delegate { refreshView(searchBox.Text); };
            btnTabAll.Click += delegate { onlyPinned = false; applyTabStyle(); reFilter(); };
            btnTabFav.Click += delegate { onlyPinned = true; applyTabStyle(); reFilter(); };
            // 列表装进独立容器, 避免 Dock.Fill 和 Top/Bottom 抢位导致头几行被裁掉
            Panel listHost = new Panel();
            listHost.Dock = DockStyle.Fill;
            listHost.BackColor = Color.FromArgb(35, 36, 40);
            lb.Dock = DockStyle.Fill;
            listHost.Controls.Add(lb);

            // ---- 底部状态条 ----
            Panel status = new Panel();
            status.Dock = DockStyle.Bottom;
            status.Height = 32;
            status.BackColor = Color.FromArgb(22, 23, 26);
            Label sl = new Label();
            sl.Text = "单击=预览   双击=填入   Ctrl+C=复制   Ctrl+P=收藏   Esc=关闭";
            sl.ForeColor = Color.FromArgb(130, 138, 148);
            sl.Font = new Font("Microsoft YaHei UI", 9f);
            sl.Dock = DockStyle.Fill;
            sl.TextAlign = ContentAlignment.MiddleLeft;
            sl.Padding = new Padding(14, 0, 8, 0);
            status.Controls.Add(sl);

            // ---- 预览区: 顶部小标题 + 内容 ----
            Panel preview = new Panel();
            preview.Dock = DockStyle.Bottom;
            preview.Height = 500;   // 2026-10-01: 170→500(老大反馈框太小), 底部=译文框(130)+翻译条(30)+标题(24), 原文框吃剩余 ~316
            preview.BackColor = Color.FromArgb(28, 29, 33);
            preview.Padding = new Padding(0, 0, 0, 0);
            Label pvHead = new Label();
            pvHead.Text = "  预览（单击条目切换 · 点图片可放大）";
            pvHead.Dock = DockStyle.Top;
            pvHead.Height = 24;
            pvHead.ForeColor = Color.FromArgb(110, 118, 130);
            pvHead.Font = new Font("Microsoft YaHei UI", 8.5f);
            pvHead.TextAlign = ContentAlignment.MiddleLeft;
            pvHead.BackColor = Color.FromArgb(24, 25, 29);
            Panel pvBody = new Panel();
            pvBody.Dock = DockStyle.Fill;
            pvBody.Padding = new Padding(10, 6, 10, 8);
            pvBody.BackColor = Color.FromArgb(22, 23, 27);
            TextBox pv = new TextBox();
            pv.Multiline = true;
            pv.ReadOnly = true;
            pv.ScrollBars = ScrollBars.Vertical;
            pv.BorderStyle = BorderStyle.None;
            pv.BackColor = Color.FromArgb(22, 23, 27);
            pv.ForeColor = Color.FromArgb(225, 228, 232);
            pv.Font = new Font("Microsoft YaHei UI", 9.5f);
            pv.Dock = DockStyle.Fill;
            pv.WordWrap = true;
            pv.Text = "选中条目后显示完整内容";
            PictureBox pvImg = new PictureBox();
            pvImg.Dock = DockStyle.Fill;
            pvImg.SizeMode = PictureBoxSizeMode.Zoom;
            pvImg.BackColor = Color.FromArgb(22, 23, 27);
            pvImg.Visible = false;
            // ---- 译文框 + 翻译条 (2026-10-01: 预览直接翻译, 不碰剪贴板) ----
            // 场景: 有的软件不支持划词, 只能复制进剪贴板 → 在预览区点「翻译」直接看译文。
            // 复用现有翻译引擎 TranslateProvider() (local=Ollama 零key / openai / baidu, 设置页可配)。
            TextBox pvTrans = new TextBox();
            pvTrans.Multiline = true;
            pvTrans.ReadOnly = true;
            pvTrans.ScrollBars = ScrollBars.Vertical;
            pvTrans.BorderStyle = BorderStyle.None;
            pvTrans.BackColor = Color.FromArgb(22, 23, 27);
            pvTrans.ForeColor = Color.FromArgb(140, 200, 160);   // 淡绿: 与原文区分
            pvTrans.Font = new Font("Microsoft YaHei UI", 9.5f);
            pvTrans.Dock = DockStyle.Bottom;
            pvTrans.Height = 130;
            pvTrans.Visible = false;
            pvTrans.WordWrap = true;
            Panel pvOps = new Panel();
            pvOps.Dock = DockStyle.Bottom;
            pvOps.Height = 30;
            pvOps.BackColor = Color.FromArgb(24, 25, 29);
            Button pvBtnTr = new Button();
            pvBtnTr.Text = "翻译";
            pvBtnTr.FlatStyle = FlatStyle.Flat;
            pvBtnTr.FlatAppearance.BorderSize = 0;
            pvBtnTr.BackColor = Color.FromArgb(40, 42, 48);
            pvBtnTr.ForeColor = Color.FromArgb(225, 228, 232);
            pvBtnTr.Font = new Font("Microsoft YaHei UI", 8.5f);
            pvBtnTr.Size = new Size(56, 24);
            pvBtnTr.Location = new Point(10, 3);
            pvBtnTr.Cursor = Cursors.Hand;
            Button pvBtnRev = new Button();
            pvBtnRev.Text = "反转";
            pvBtnRev.FlatStyle = FlatStyle.Flat;
            pvBtnRev.FlatAppearance.BorderSize = 0;
            pvBtnRev.BackColor = Color.FromArgb(40, 42, 48);
            pvBtnRev.ForeColor = Color.FromArgb(225, 228, 232);
            pvBtnRev.Font = new Font("Microsoft YaHei UI", 8.5f);
            pvBtnRev.Size = new Size(56, 24);
            pvBtnRev.Location = new Point(70, 3);
            pvBtnRev.Cursor = Cursors.Hand;
            pvBtnRev.Enabled = false;                            // 翻出译文后才可用
            Label pvSt = new Label();
            pvSt.Text = "";
            pvSt.Size = new Size(360, 24);
            pvSt.Location = new Point(136, 4);
            pvSt.ForeColor = Color.FromArgb(110, 118, 130);
            pvSt.Font = new Font("Microsoft YaHei UI", 8.5f);
            pvSt.TextAlign = ContentAlignment.MiddleLeft;
            pvOps.Controls.Add(pvBtnTr);
            pvOps.Controls.Add(pvBtnRev);
            pvOps.Controls.Add(pvSt);

            bool pvTrBusy = false;
            string pvTrTo = "";      // 上次翻译的目标语言 ("en"/"zh"), 反转用
            // 当前预览条目的全文(仅文本条目; 图片/视频/文件返回 null)
            Func<string> pvTrSource = delegate()
            {
                int idx = lb.SelectedIndex;
                if (idx < 0 || idx >= view.Count) return null;
                string full = view[idx];
                if (full.StartsWith("[图片] ") || full.StartsWith("[视频] ") || full.StartsWith("[文件] ")) return null;
                return full;
            };
            // 长文保护: Ollama 本地模型上下文有限, 与预览显示同样截到 4000 字
            Func<string, string> pvTrClip = delegate(string s)
            {
                return s.Length > 4000 ? s.Substring(0, 4000) : s;
            };
            pvBtnTr.Click += delegate
            {
                if (pvTrBusy) return;
                string src = pvTrSource();
                if (src == null) { pvSt.Text = "图片/视频/文件条目不支持翻译"; return; }
                if (string.IsNullOrWhiteSpace(src)) { pvSt.Text = "内容为空"; return; }
                string to = PickHasCJK(src) ? "en" : "zh";       // 方向自动判(同划词翻译)
                string trSrc = pvTrClip(src);
                pvTrBusy = true;
                pvBtnTr.Enabled = false; pvBtnRev.Enabled = false;
                pvSt.Text = src.Length > 4000 ? "翻译中…(长文已截 4000 字)" : "翻译中…";
                pvTrans.Visible = true;
                pvTrans.Text = "翻译中…";
                ThreadPool.QueueUserWorkItem(delegate
                {
                    string outText;
                    try { outText = TranslateProvider().TranslateAsync(trSrc, to).Result; }
                    catch (Exception ex) { outText = "翻译失败: " + ex.Message; }
                    try
                    {
                        f.BeginInvoke((MethodInvoker)delegate
                        {
                            pvTrBusy = false;
                            pvBtnTr.Enabled = true; pvBtnRev.Enabled = true;
                            if (outText.StartsWith("翻译失败")) { pvSt.Text = "翻译失败"; }
                            else
                            {
                                pvSt.Text = "完成 (" + (to == "en" ? "中→英" : "英→中") + ")";
                                pvTrTo = to;
                            }
                            pvTrans.Text = outText;
                            pvTrans.SelectionStart = 0; pvTrans.SelectionLength = 0;
                        });
                    }
                    catch { }
                });
            };
            pvBtnRev.Click += delegate
            {
                // 反转: 以当前译文为源, 方向取反 (对齐划词卡片的反转翻译)
                if (pvTrBusy) return;
                string body = pvTrans.Text;
                if (string.IsNullOrWhiteSpace(body) || body == "翻译中…") return;
                string to = pvTrTo == "en" ? "zh" : "en";
                string trSrc = pvTrClip(body);
                pvTrBusy = true;
                pvBtnTr.Enabled = false; pvBtnRev.Enabled = false;
                pvSt.Text = "反转中…";
                ThreadPool.QueueUserWorkItem(delegate
                {
                    string outText;
                    try { outText = TranslateProvider().TranslateAsync(trSrc, to).Result; }
                    catch (Exception ex) { outText = "翻译失败: " + ex.Message; }
                    try
                    {
                        f.BeginInvoke((MethodInvoker)delegate
                        {
                            pvTrBusy = false;
                            pvBtnTr.Enabled = true; pvBtnRev.Enabled = true;
                            if (outText.StartsWith("翻译失败")) { pvSt.Text = "翻译失败"; }
                            else
                            {
                                pvSt.Text = "完成 (" + (to == "en" ? "中→英" : "英→中") + " 反转)";
                                pvTrTo = to;
                            }
                            pvTrans.Text = outText;
                            pvTrans.SelectionStart = 0; pvTrans.SelectionLength = 0;
                        });
                    }
                    catch { }
                });
            };

            pvBody.Controls.Add(pv);
            pvBody.Controls.Add(pvImg);
            // Dock 布局: 后加的先布局 → pv/pvImg(Fill) 先 Add, pvTrans/pvOps(Bottom) 后 Add;
            // pvOps 要贴最底 → 比 pvTrans 更晚 Add
            pvBody.Controls.Add(pvTrans);
            pvBody.Controls.Add(pvOps);
            preview.Controls.Add(pvBody);
            preview.Controls.Add(pvHead);
            // 点预览区 = 灯箱放大/播放 (对齐 dsh-input-tools: zoom-in → 光箱)
            Action openLightbox = delegate
            {
                if (previewPath == null || previewPath.Length == 0 || !File.Exists(previewPath)) return;
                string pth = previewPath; bool isV = previewIsVideo;
                Thread lt = new Thread(new ThreadStart(delegate { MediaLightboxShow(pth, isV); }));
                lt.SetApartmentState(ApartmentState.STA);
                lt.IsBackground = true;
                lt.Start();
            };
            pvImg.Click += delegate { openLightbox(); };
            pv.Click += delegate
            {
                // 文本预览点着不弹; 仅媒体(视频用文本兜底时)弹灯箱
                if (previewIsVideo && previewPath != null && previewPath.Length > 0) openLightbox();
            };

            // ── 布局一次挂载 ─────────────────────────────────────────
            // 顺序决定 Dock: 后加的先布局。要自上而下 = 标题/筛选/列表/预览/状态
            // 反推挂载序: 列表(填充) → 状态(底) → 预览(底) → 筛选(顶) → 标题(顶)
            f.Controls.Add(listHost);
            f.Controls.Add(status);
            f.Controls.Add(preview);
            f.Controls.Add(searchPanel);
            f.Controls.Add(title);

            syncPreview = delegate
            {
                // 切换条目: 清翻译区(2026-10-01, 防上一条的译文串到这一条)
                pvTrans.Visible = false; pvTrans.Text = "";
                pvSt.Text = ""; pvBtnRev.Enabled = false;
                pvTrTo = "";
                int idx = lb.SelectedIndex;
                // 释放旧图, 防句柄泄漏
                if (pvImg.Image != null) { var old = pvImg.Image; pvImg.Image = null; old.Dispose(); }
                if (idx < 0 || idx >= view.Count) { pv.Visible = true; pvImg.Visible = false; pv.Text = ""; return; }
                string full = view[idx];
                // 图片条目: "[图片] 路径" → 显示图
                if (full.StartsWith("[图片] ") || full.StartsWith("[视频] ") || full.StartsWith("[文件] "))
                {
                    string ipath = full.Substring(full.IndexOf(' ') + 1).Trim();
                    previewPath = File.Exists(ipath) ? ipath : "";
                    previewIsVideo = full.StartsWith("[视频] ");
                    // 视频: 先尝试抽帧预览
                    if (full.StartsWith("[视频] "))
                    {
                        string thumb = File.Exists(ipath) ? ClipVideoThumb(ipath) : "";
                        if (thumb.Length > 0 && File.Exists(thumb))
                        {
                            try
                            {
                                byte[] bytes = File.ReadAllBytes(thumb);
                                var ms = new MemoryStream(bytes);
                                pvImg.Image = Image.FromStream(ms);
                                pvImg.Visible = true;
                                pv.Visible = false;
                                pvImg.Cursor = Cursors.Hand;
                                return;
                            }
                            catch { }
                        }
                        pv.Text = "视频文件: " + ipath + "\r\n" +
                            (File.Exists(ipath) ? ("大小: " + new FileInfo(ipath).Length + " 字节  点此处播放") : "文件不存在") +
                            "\r\n(双击列表=粘贴路径)";
                        pv.Visible = true; pvImg.Visible = false;
                        return;
                    }
                    if (File.Exists(ipath))
                    {
                        try
                        {
                            // 拷进内存再 FromStream, 避免 Image.FromFile 锁住文件
                            byte[] bytes = File.ReadAllBytes(ipath);
                            var ms = new MemoryStream(bytes);
                            pvImg.Image = Image.FromStream(ms);
                            pvImg.Visible = true;
                            pv.Visible = false;
                            pvImg.Cursor = Cursors.Hand;
                            pv.Text = ipath;
                            return;
                        }
                        catch (Exception ex) { pv.Text = "图片加载失败: " + ex.Message + "\r\n" + ipath; }
                    }
                    else pv.Text = "文件不存在: " + ipath;
                    pv.Visible = true; pvImg.Visible = false;
                    return;
                }
                previewPath = ""; previewIsVideo = false;
                pvImg.Visible = false;
                pv.Visible = true;
                pv.Text = full.Length > 4000 ? full.Substring(0, 4000) + "\r\n…(过长已截断，共 " + full.Length + " 字)" : full;
                pv.SelectionStart = 0;
                pv.SelectionLength = 0;
            };
            refreshView(""); // 首次填充 (syncPreview 已就绪)

            // ---- 交互 ----
            // 写剪贴板: 文本=SetText; 图片条目=真正把图放进剪贴板(不是路径字符串); 文件=文件列表
            Action<string> clipSetSmart = delegate(string pick)
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        if (pick.StartsWith("[图片] "))
                        {
                            string p = pick.Substring(7).Trim();
                            if (File.Exists(p))
                            {
                                byte[] bytes = File.ReadAllBytes(p);
                                ClipDo(delegate
                                {
                                    using (var ms = new MemoryStream(bytes))
                                    using (var img = Image.FromStream(ms))
                                        ClipSetImage(new Bitmap(img));
                                }, "set-image");
                                return;
                            }
                        }
                        if (pick.StartsWith("[文件] ") || pick.StartsWith("[视频] "))
                        {
                            string p = pick.Substring(pick.IndexOf(' ') + 1).Trim();
                            if (File.Exists(p))
                            {
                                ClipDo(delegate
                                {
                                    var sc = new System.Collections.Specialized.StringCollection();
                                    sc.Add(p);
                                    Clipboard.SetFileDropList(sc);
                                }, "set-file");
                                return;
                            }
                        }
                        string txt = pick;
                        ClipDo(delegate { Clipboard.SetText(txt); }, "set-pick");
                        return;
                    }
                    catch (Exception ex)
                    {
                        Log("clip set try" + attempt + ": " + ex.Message);
                        System.Threading.Thread.Sleep(80);
                    }
                }
            };
            // 单击 = 只预览, 绝不碰剪贴板 (以前单击就复制, 浏览切换时把图纸/表格覆盖成文字, 是灾难)
            Action copyAction = delegate
            {
                int idx = lb.SelectedIndex;
                string pick = (idx >= 0 && idx < view.Count) ? view[idx] : null;
                if (pick == null) return;
                clipSetSmart(pick);
                sl.Text = "✓ 已复制 (" + pick.Length + " 字) → Ctrl+V 可粘贴";
            };
            // 双击 = 填入目标窗口 + 复制; 没有可填入框则只进剪贴板
            Action pasteAction = delegate
            {
                int idx = lb.SelectedIndex;
                string pick = (idx >= 0 && idx < view.Count) ? view[idx] : null;
                if (pick == null) return;
                clipSetSmart(pick); // 一定先落剪贴板(=复制)
                bool tryPaste = prevFg != IntPtr.Zero && prevFg != f.Handle;
                f.Close();
                if (!tryPaste)
                {
                    Log("clip dblclick: no target hwnd, copy only");
                    return;
                }
                try
                {
                    SetForegroundWindow(prevFg);
                    System.Threading.Thread.Sleep(150);
                    PressCombo("ctrl+v");
                    Log("clip dblclick: pasted to prev fg");
                }
                catch (Exception ex) { Log("paste err: " + ex.Message); }
            };
            Action togglePin = delegate
            {
                int idx = lb.SelectedIndex;
                if (idx < 0 || idx >= view.Count) return;
                string t = view[idx];
                bool nowPinned;
                lock (clipLock)
                {
                    if (clipPinned.Contains(t)) { clipPinned.Remove(t); nowPinned = false; }
                    else { clipPinned.Add(t); nowPinned = true; }
                }
                SaveClipHistory();
                refreshView(searchBox.Text);
                sl.Text = nowPinned ? "★ 已收藏，超出条数时不会被淘汰" : "已取消收藏";
            };
            // 🔴 单击=只看预览(不碰剪贴板); 双击=填入+复制; 右键=复制/粘贴/收藏
            lb.Click += delegate
            {
                sl.Text = "预览中 · 双击=填入+复制 · 右键=复制/收藏 · Ctrl+C=只复制";
            };
            lb.DoubleClick += delegate { pasteAction(); };
            lb.SelectedIndexChanged += delegate { syncPreview(); };
            lb.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyData == Keys.Enter) pasteAction();               // Enter = 填入+复制
                else if (e.KeyData == (Keys.C | Keys.Control)) { copyAction(); e.Handled = true; e.SuppressKeyPress = true; }
                else if (e.KeyData == Keys.Escape)                        // Esc: 先清筛选再关窗
                {
                    if (searchBox.Text.Length > 0) { searchBox.Text = ""; }
                    else f.Close();
                }
                else if (e.KeyData == (Keys.P | Keys.Control)) togglePin();
                else if (e.KeyData == Keys.Up || e.KeyData == Keys.Down) { /* 列表自带 */ }
                else if (e.KeyCode == Keys.Up || e.KeyCode == Keys.Down) { /* 让 ListBox 默认处理 */ }
            };
            searchBox.TextChanged += delegate { refreshView(searchBox.Text); };
            searchBox.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyData == Keys.Enter) { pasteAction(); e.Handled = true; e.SuppressKeyPress = true; }
                else if (e.KeyData == Keys.Escape)
                {
                    if (searchBox.Text.Length > 0) { searchBox.Text = ""; e.Handled = true; e.SuppressKeyPress = true; }
                    else f.Close();
                }
                else if (e.KeyCode == Keys.Down && lb.Items.Count > 0) { lb.Focus(); e.Handled = true; }
            };
            f.KeyPreview = true;
            f.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyData == Keys.Escape)
                {
                    if (searchBox.Text.Length > 0) { searchBox.Text = ""; e.Handled = true; e.SuppressKeyPress = true; }
                    else f.Close();
                }
                else if (e.KeyData == (Keys.P | Keys.Control)) { togglePin(); e.Handled = true; e.SuppressKeyPress = true; }
            };

            // 右键菜单: 复制 / 粘贴 / 收藏 / 删除 / 清空未收藏
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.BackColor = Color.FromArgb(40, 41, 46);
            menu.ForeColor = Color.FromArgb(225, 228, 232);
            menu.Items.Add("复制此项", null, delegate { copyAction(); });
            menu.Items.Add("粘贴此项", null, delegate { pasteAction(); });
            menu.Items.Add("收藏/取消收藏  (Ctrl+P)", null, delegate { togglePin(); });
            menu.Items.Add("删除此项", null, delegate
            {
                int idx = lb.SelectedIndex;
                if (idx >= 0 && idx < view.Count)
                {
                    string t = view[idx];
                    lock (clipLock)
                    {
                        clipHist.Remove(t);
                        clipPinned.Remove(t);
                    }
                    SaveClipHistory(); // 删除后落盘
                    snaps.Remove(t);
                    refreshView(searchBox.Text);
                    if (lb.Items.Count == 0) f.Close();
                }
            });
            menu.Items.Add("清空未收藏", null, delegate
            {
                int kept;
                lock (clipLock)
                {
                    for (int i = clipHist.Count - 1; i >= 0; i--)
                        if (!clipPinned.Contains(clipHist[i])) clipHist.RemoveAt(i);
                    kept = clipHist.Count;
                    lastClipText = "";
                }
                SaveClipHistory(); // 清空后落盘
                snaps.Clear();
                lock (clipLock) snaps.AddRange(clipHist);
                refreshView(searchBox.Text);
                sl.Text = kept > 0 ? ("已清空未收藏，保留收藏 " + kept + " 条") : "已清空";
            });
            menu.Items.Add("合并重复项(含近似)", null, delegate
            {
                int removed = 0;
                lock (clipLock) { removed = ClipHistMergeDupLocked(true); }
                SaveClipHistory();
                snaps.Clear();
                lock (clipLock) snaps.AddRange(clipHist);
                refreshView(searchBox.Text);
                sl.Text = removed > 0 ? ("✓ 已合并 " + removed + " 条重复/近似，剩 " + snaps.Count + " 条") : "没有重复项";
            });
            lb.ContextMenuStrip = menu;
            lb.MouseUp += delegate(object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Right)
                {
                    int idx = lb.IndexFromPoint(e.Location);
                    if (idx >= 0 && idx < lb.Items.Count) lb.SelectedIndex = idx;
                }
            };

            // 窗口关闭时清单例引用(下次热键可重新打开)
            f.FormClosed += delegate { if (clipHistWin == f) clipHistWin = null; };

            // 非模态: 用户要能点到别的输入框去粘贴。模态 ShowDialog 会把操作卡在本窗上
            f.Show();
            f.Activate();
        }
        catch (Exception ex) { Log("clip hist err: " + ex.Message); }
    }

    static void TrayNotify(string title, string msg)
    {
        try { if (TrayIcon != null) TrayIcon.ShowBalloonTip(2500, title, msg, ToolTipIcon.Info); } catch { }
    }

    // 简易输入框 (不依赖 Microsoft.VisualBasic); 取消返回 null
    static string ClipPrompt(string title, string hint, string initial)
    {
        using (Form f = new Form())
        {
            f.Text = title;
            f.FormBorderStyle = FormBorderStyle.FixedDialog;
            f.StartPosition = FormStartPosition.CenterScreen;
            f.ClientSize = new Size(520, 180);
            f.MinimizeBox = false; f.MaximizeBox = false; f.TopMost = true;
            Label lb = new Label();
            lb.Text = hint; lb.Location = new Point(12, 10); lb.Size = new Size(496, 70);
            TextBox tb = new TextBox();
            tb.Location = new Point(12, 85); tb.Size = new Size(496, 26); tb.Text = initial == null ? "" : initial;
            Button ok = new Button(); ok.Text = "确定"; ok.DialogResult = DialogResult.OK;
            ok.Location = new Point(332, 130); ok.Size = new Size(85, 28);
            Button cancel = new Button(); cancel.Text = "取消"; cancel.DialogResult = DialogResult.Cancel;
            cancel.Location = new Point(423, 130); cancel.Size = new Size(85, 28);
            f.Controls.Add(lb); f.Controls.Add(tb); f.Controls.Add(ok); f.Controls.Add(cancel);
            f.AcceptButton = ok; f.CancelButton = cancel;
            return f.ShowDialog() == DialogResult.OK ? tb.Text : null;
        }
    }

    [DllImport("winmm.dll")] static extern int mciSendString(string cmd, StringBuilder ret, int retLen, IntPtr hwnd);

    // ── 媒体灯箱(交互对齐 dsh-input-tools VideoLightbox/ImageLightbox) ──
    // 图片: 缩略图 zoom-in → 点开放大; 点图在「适应/1:1」间切换; 点黑边/×/Esc 关
    // 视频: 点开播放窗(可缩放); 点视频暂停/继续; 点黑边/×/Esc 关并停止
    static void MediaLightboxShow(string path, bool isVideo)
    {
        try
        {
            Form f = new Form();
            f.Text = isVideo ? "视频播放" : "图片预览";
            f.BackColor = Color.FromArgb(18, 18, 20);
            f.StartPosition = FormStartPosition.CenterScreen;
            f.Size = isVideo ? new Size(960, 600) : new Size(1000, 720);
            f.KeyPreview = true;
            f.TopMost = true;
            // 可缩放: 视频「再缩小」靠拖窗口边
            f.MinimumSize = new Size(320, 240);

            // 右上角 ×
            Button bx = new Button();
            bx.Text = "×";
            bx.FlatStyle = FlatStyle.Flat;
            bx.FlatAppearance.BorderSize = 0;
            bx.FlatAppearance.MouseOverBackColor = Color.FromArgb(200, 60, 60);
            bx.BackColor = Color.FromArgb(60, 60, 66);
            bx.ForeColor = Color.White;
            bx.Font = new Font("Microsoft YaHei UI", 14f, FontStyle.Bold);
            bx.Size = new Size(40, 40);
            bx.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            bx.Location = new Point(f.ClientSize.Width - 48, 10);
            bx.Click += delegate { f.Close(); };
            f.Controls.Add(bx);

            Label hint = new Label();
            hint.Text = isVideo ? "点视频=暂停/继续  ·  点黑边/×/Esc 关闭  ·  拖窗口可缩小" : "点图=适应/原始大小切换  ·  点黑边/×/Esc 关闭";
            hint.ForeColor = Color.FromArgb(150, 155, 165);
            hint.Font = new Font("Microsoft YaHei UI", 9f);
            hint.Height = 24;
            hint.Dock = DockStyle.Bottom;
            hint.TextAlign = ContentAlignment.MiddleCenter;
            f.Controls.Add(hint);

            if (isVideo)
            {
                // MCI 播放(系统解码); 点击暂停/继续; 窗口缩放时视频跟着缩
                string alias = "clipv" + Math.Abs(path.GetHashCode()).ToString("x8");
                Action stop = delegate
                {
                    try { mciSendString("stop " + alias, null, 0, IntPtr.Zero); mciSendString("close " + alias, null, 0, IntPtr.Zero); } catch { }
                };
                f.FormClosed += delegate { stop(); };
                f.Shown += delegate
                {
                    try
                    {
                        mciSendString("close " + alias, null, 0, IntPtr.Zero);
                        string cmd = "open \"" + path + "\" type mpegvideo alias " + alias;
                        int r = mciSendString(cmd, null, 0, IntPtr.Zero);
                        if (r != 0) r = mciSendString("open \"" + path + "\" alias " + alias, null, 0, IntPtr.Zero);
                        if (r != 0)
                        {
                            // 不再 ShellExecute 打开视频: 无关联程序时会弹 OpenWith 并卡死前台, 键盘全废
                            MessageBox.Show("无法用内置播放器打开该视频。\n请手动用播放器打开（不要交给系统选打开方式）:\n" + path, "视频预览");
                            f.Close();
                            return;
                        }
                        mciSendString("play " + alias, null, 0, IntPtr.Zero);
                        // 视频区: 客户区留出边距
                        Action layout = delegate
                        {
                            var rct = f.ClientRectangle;
                            mciSendString("put " + alias + " window at 8 36 " + Math.Max(80, rct.Width - 16) + " " + Math.Max(60, rct.Height - 70), null, 0, IntPtr.Zero);
                        };
                        layout();
                        f.Resize += delegate { layout(); };
                    }
                    catch (Exception ex) { MessageBox.Show("播放失败: " + ex.Message); f.Close(); }
                };
                bool paused = false;
                f.MouseDown += delegate(object s, MouseEventArgs e)
                {
                    // 点客户区中部(视频区) = 暂停/继续; 点靠边黑条 = 关闭
                    var rct = f.ClientRectangle;
                    bool inVideo = e.X > 20 && e.X < rct.Width - 20 && e.Y > 30 && e.Y < rct.Height - 40;
                    if (!inVideo) { f.Close(); return; }
                    try
                    {
                        if (paused) { mciSendString("resume " + alias, null, 0, IntPtr.Zero); paused = false; }
                        else { mciSendString("pause " + alias, null, 0, IntPtr.Zero); paused = true; }
                    }
                    catch { }
                };
            }
            else
            {
                PictureBox pb = new PictureBox();
                pb.Dock = DockStyle.Fill;
                pb.SizeMode = PictureBoxSizeMode.Zoom;
                pb.BackColor = Color.FromArgb(18, 18, 20);
                pb.Cursor = Cursors.Hand;
                byte[] bytes = File.ReadAllBytes(path);
                var ms = new MemoryStream(bytes);
                pb.Image = Image.FromStream(ms);
                f.Controls.Add(pb);
                pb.BringToFront();
                bx.BringToFront();
                hint.BringToFront();
                bool fit = true;
                pb.MouseClick += delegate(object s, MouseEventArgs e)
                {
                    if (e.Button != MouseButtons.Left) return;
                    fit = !fit;
                    pb.SizeMode = fit ? PictureBoxSizeMode.Zoom : PictureBoxSizeMode.CenterImage;
                    pb.Cursor = Cursors.Hand;
                };
                // 点窗体黑边关闭 (PictureBox 已处理点击缩放)
                f.MouseDown += delegate(object s, MouseEventArgs e)
                {
                    if (e.X < 20 || e.Y < 20 || e.X > f.ClientSize.Width - 20 || e.Y > f.ClientSize.Height - 40) f.Close();
                };
            }
            f.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Escape) f.Close();
                else if (!isVideo && e.KeyCode == Keys.Space) { /* 预留 */ }
            };
            f.ShowDialog();
        }
        catch (Exception ex) { Log("media lightbox err: " + ex.Message); }
    }

    // 热键接收窗口: 注册 Ctrl+Win+V, 收到 WM_HOTKEY 弹历史; 收到 WM_DISPLAYCHANGE 立即刷新任务栏(分辨率切换)
    class HotkeyForm : Form
    {
        public HotkeyForm()
        {
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.None;
            Opacity = 0;
            Size = new Size(1, 1);
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-100, -100);
        }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY && (int)m.WParam == HOTKEY_ID)
            {
                ShowClipHistory();
                return;
            }
            if (m.Msg == WM_HOTKEY && (int)m.WParam == SHOT_HOTKEY_ID)
            {
                ShowCaptureOverlay();
                return;
            }
            if (m.Msg == WM_HOTKEY && (int)m.WParam == FULLSHOT_HOTKEY_ID)
            {
                ThreadPool.QueueUserWorkItem(delegate { DoFullScreenShot(); });
                return;
            }
            if (m.Msg == WM_HOTKEY && (int)m.WParam == PIN_HOTKEY_ID)
            {
                DoPinFromClipboard();
                return;
            }
            if (m.Msg == WM_DISPLAYCHANGE)
            {
                // 分辨率/显示器变更: 任务栏窗口句柄与矩形都会变, 立即重建列表, 否则滚轮/中键失效
                try { RefreshTaskbarWindows(); Log("display change, taskbar refreshed: " + taskbarWnds.Length + " wnds"); }
                catch { }
            }
            base.WndProc(ref m);
        }
    }
    const int WM_DISPLAYCHANGE = 0x007E;

    // 截图三热键 (区域/全屏/贴图) 注册: 配置值优先, 被占用自动降级到默认候选链 (与剪贴板热键同款策略)
    // 降级/失败信息写 hotkeyFallbackMsg, 由调用方在合适线程气泡通知 (启动时托盘可能还没就绪, 静默)
    static string hotkeyFallbackMsg = null;
    static void RegisterShotHotkeys(IntPtr hwnd, string regionSpec, string fullSpec, string pinSpec)
    {
        hotkeyFallbackMsg = null;
        // ---- 区域截图 ----
        uint[][] scands; string[] scanmes;
        uint[] cfgShot = HotkeyParse(regionSpec);
        if (cfgShot != null)
        {
            scands = new uint[][] { cfgShot,
                new uint[] { MOD_WIN | MOD_SHIFT, 0x41 },
                new uint[] { MOD_CONTROL | MOD_SHIFT, 0x53 },
                new uint[] { MOD_WIN | MOD_SHIFT, 0x53 } };
            scanmes = new string[] { regionSpec, "Win+Shift+A", "Ctrl+Shift+S", "Win+Shift+S" };
        }
        else
        {
            scands = new uint[][] {
                new uint[] { MOD_WIN | MOD_SHIFT, 0x41 },
                new uint[] { MOD_CONTROL | MOD_SHIFT, 0x53 },
                new uint[] { MOD_WIN | MOD_SHIFT, 0x53 } };
            scanmes = new string[] { "Win+Shift+A", "Ctrl+Shift+S", "Win+Shift+S" };
        }
        bool shOk = false;
        for (int ci = 0; ci < scands.Length; ci++)
        {
            if (RegisterHotKey(hwnd, SHOT_HOTKEY_ID, scands[ci][0], scands[ci][1]))
            {
                shotHotkeyName = scanmes[ci];
                shOk = true;
                if (ci > 0) hotkeyFallbackMsg = "区域截图 " + regionSpec + " 被占用, 已降级 " + scanmes[ci];
                Log("shot hotkey registered: " + scanmes[ci] + (ci > 0 ? " (配置值被占用, 自动降级)" : ""));
                break;
            }
        }
        if (!shOk) { Log("shot hotkey register FAILED (all candidates busy)"); hotkeyFallbackMsg = "区域截图热键全部候选被占用"; }
        // ---- 全屏截图 ----
        uint[][] fcands; string[] fnames;
        uint[] cfgFull = HotkeyParse(fullSpec);
        if (cfgFull != null)
        {
            fcands = new uint[][] { cfgFull,
                new uint[] { MOD_CONTROL | MOD_ALT, 0x41 },
                new uint[] { MOD_CONTROL | MOD_SHIFT, 0x41 },
                new uint[] { MOD_CONTROL | MOD_ALT, 0x46 } };
            fnames = new string[] { fullSpec, "Ctrl+Alt+A", "Ctrl+Shift+A", "Ctrl+Alt+F" };
        }
        else
        {
            fcands = new uint[][] {
                new uint[] { MOD_CONTROL | MOD_ALT, 0x41 },
                new uint[] { MOD_CONTROL | MOD_SHIFT, 0x41 },
                new uint[] { MOD_CONTROL | MOD_ALT, 0x46 } };
            fnames = new string[] { "Ctrl+Alt+A", "Ctrl+Shift+A", "Ctrl+Alt+F" };
        }
        bool fOk = false;
        for (int ci = 0; ci < fcands.Length; ci++)
        {
            if (RegisterHotKey(hwnd, FULLSHOT_HOTKEY_ID, fcands[ci][0], fcands[ci][1]))
            {
                fullShotHotkeyName = fnames[ci];
                fOk = true;
                if (ci > 0) hotkeyFallbackMsg = (hotkeyFallbackMsg == null ? "" : hotkeyFallbackMsg + "; ") + "全屏截图 " + fullSpec + " 被占用, 已降级 " + fnames[ci];
                Log("fullscreen shot hotkey registered: " + fnames[ci] + (ci > 0 ? " (配置值被占用, 自动降级)" : ""));
                break;
            }
        }
        if (!fOk) Log("fullscreen shot hotkey register FAILED (all candidates busy)");
        // ---- 贴图 (PixPin F3 同款) ----
        uint[][] pcands; string[] pnames;
        uint[] cfgPin = HotkeyParse(pinSpec);
        if (cfgPin != null)
        {
            pcands = new uint[][] { cfgPin, new uint[] { 0, 0x72 }, new uint[] { MOD_CONTROL | MOD_ALT, 0x50 } };
            pnames = new string[] { pinSpec, "F3", "Ctrl+Alt+P" };
        }
        else
        {
            pcands = new uint[][] {
                new uint[] { 0, 0x72 },
                new uint[] { MOD_CONTROL | MOD_ALT, 0x50 } };
            pnames = new string[] { "F3", "Ctrl+Alt+P" };
        }
        bool pOk = false;
        for (int ci = 0; ci < pcands.Length; ci++)
        {
            if (RegisterHotKey(hwnd, PIN_HOTKEY_ID, pcands[ci][0], pcands[ci][1]))
            {
                pinHotkeyName = pnames[ci];
                pOk = true;
                if (ci > 0) hotkeyFallbackMsg = (hotkeyFallbackMsg == null ? "" : hotkeyFallbackMsg + "; ") + "贴图 " + pinSpec + " 被占用, 已降级 " + pnames[ci];
                Log("pin hotkey registered: " + pnames[ci] + (ci > 0 ? " (配置值被占用, 自动降级)" : ""));
                break;
            }
        }
        if (!pOk) Log("pin hotkey register FAILED (all candidates busy)");
    }

    // 无参重载: 按当前配置注册 (启动/配置保存用)
    static void RegisterShotHotkeys(IntPtr hwnd)
    {
        RegisterShotHotkeys(hwnd, Cfg("capture.hotkeyRegion", ""), Cfg("capture.hotkeyFull", ""), Cfg("capture.hotkeyPin", ""));
    }

    // 剪贴板历史热键: 候选组合自动降级 (Ctrl+Win+V 是 Win11 系统"切换声音输出"自带键, 故 Ctrl+Alt+V 优先)
    static void RegisterClipHotkey(IntPtr hwnd)
    {
        uint[][] cands = new uint[][]
        {
            new uint[] { MOD_CONTROL | MOD_ALT, 0x56 },   // Ctrl+Alt+V (优先, 用户确认空闲)
            new uint[] { MOD_CONTROL | MOD_WIN, 0x56 },   // Ctrl+Win+V (Win11 系统占用中, 备选)
            new uint[] { MOD_CONTROL | MOD_SHIFT, 0x56 }, // Ctrl+Shift+V
            new uint[] { MOD_WIN, 0x56 },                 // Win+V (系统剪贴板历史)
            new uint[] { MOD_CONTROL | MOD_WIN | MOD_ALT, 0x51 }, // Ctrl+Win+Alt+Q
        };
        string[] candNames = new string[] { "Ctrl+Alt+V", "Ctrl+Win+V", "Ctrl+Shift+V", "Win+V", "Ctrl+Win+Alt+Q" };
        for (int ci = 0; ci < cands.Length; ci++)
        {
            if (RegisterHotKey(hwnd, HOTKEY_ID, cands[ci][0], cands[ci][1]))
            {
                clipHotkeyName = candNames[ci];
                Log("clip hotkey registered: " + candNames[ci]);
                return;
            }
        }
        Log("clip hotkey register FAILED (all candidates busy)");
    }

    // 全部热键注销 (设置窗录制前调用: 旧热键还注册着, 按下去会直接触发动作而非被录制 — 用户实测事故)
    static void UnregisterShotHotkeys()
    {
        try
        {
            Form hk = hkForm;
            if (hk == null || !hk.IsHandleCreated) return;
            hk.Invoke(new MethodInvoker(delegate
            {
                try
                {
                    UnregisterHotKey(hk.Handle, HOTKEY_ID);
                    UnregisterHotKey(hk.Handle, SHOT_HOTKEY_ID);
                    UnregisterHotKey(hk.Handle, FULLSHOT_HOTKEY_ID);
                    UnregisterHotKey(hk.Handle, PIN_HOTKEY_ID);
                    Log("all hotkeys unregistered (录制模式)");
                }
                catch (Exception ex) { Log("hotkey unregister err: " + ex.Message); }
            }));
        }
        catch (Exception ex) { Log("hotkey unregister invoke err: " + ex.Message); }
    }

    // 按指定值热切换全部热键 (录制成功即刻生效 / 取消恢复原值 / 配置保存, 都走这里)
    static void ApplyShotHotkeys(string regionSpec, string fullSpec, string pinSpec)
    {
        try
        {
            Form hk = hkForm;
            if (hk == null || !hk.IsHandleCreated) { Log("hotkey apply skipped: 热键窗未就绪 (重启服务后生效)"); return; }
            try
            {
                hk.Invoke(new MethodInvoker(delegate
                {
                    UnregisterHotKey(hk.Handle, HOTKEY_ID);
                    UnregisterHotKey(hk.Handle, SHOT_HOTKEY_ID);
                    UnregisterHotKey(hk.Handle, FULLSHOT_HOTKEY_ID);
                    UnregisterHotKey(hk.Handle, PIN_HOTKEY_ID);
                    RegisterClipHotkey(hk.Handle);
                    RegisterShotHotkeys(hk.Handle, regionSpec, fullSpec, pinSpec);
                }));
                Log("hotkeys applied: clip=" + clipHotkeyName + " shot=" + shotHotkeyName + " full=" + fullShotHotkeyName + " pin=" + pinHotkeyName);
            }
            catch (Exception ex) { Log("hotkey apply err: " + ex.Message); }
        }
        catch (Exception ex) { Log("hotkey apply invoke err: " + ex.Message); }
    }

    // 配置保存后即时重注册截图三热键 (无需重启服务): 热键线程上 卸载→重注册
    static void ReapplyShotHotkeys()
    {
        ApplyShotHotkeys(Cfg("capture.hotkeyRegion", ""), Cfg("capture.hotkeyFull", ""), Cfg("capture.hotkeyPin", ""));
    }

    static Control hookSync; // 钩子线程的同步控件: 自愈重装经它 Invoke 回钩子线程 (回调必须在安装线程的消息循环里被调用)

    // 鼠标钩子独立线程入口 (拖卡根治): WH_MOUSE_LL 回调在安装线程同步执行 —
    // 若与遮罩 UI 同线程, 拖框时每帧重绘会阻塞回调 → 鼠标指针/事件全部排队 → 拖动巨卡 (实测复现)。
    // 专用线程 + 自己的消息循环: UI 再忙也不影响鼠标。
    static void InstallMouseHook()
    {
        try
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException); // 同热键线程: UI 异常不弹崩溃框杀进程
            hookSync = new Control();
            hookSync.CreateControl(); // 消息循环所在线程的句柄, 供 Invoke
            volHookProc = new LowLevelMouseProc(VolumeHookProc);
            volHook = SetWindowsHookEx(WH_MOUSE_LL, volHookProc, GetModuleHandle(null), 0);
            RefreshTaskbarWindows();
            Log("mouse hook installed on dedicated thread: handle=" + volHook + " taskbarWnds=" + taskbarWnds.Length);
            // 任务栏窗口列表兜底刷新线程(5s): WM_DISPLAYCHANGE 之外的双保险
            Thread rfr = new Thread(new ThreadStart(TaskbarRefreshLoop));
            rfr.IsBackground = true;
            rfr.Start();
            // 钩子自愈: 30s 心跳, 经 hookSync Invoke 回本线程安全重装
            // ⚠️ 绝不能在无消息循环的线程重装钩子 (回调会永远不被调用, 实测踩坑)
            Thread heal = new Thread(new ThreadStart(VolumeHookHealLoop));
            heal.IsBackground = true;
            heal.Start();
            Log("volume hook heal loop started");
            Application.Run(); // 钩子线程消息循环: 驱动钩子回调 + hookSync.Invoke
        }
        catch (Exception ex) { Log("mouse hook install err: " + ex.Message); }
    }

    // 钩子自愈: 低级钩子可被系统静默拔除(回调超时/系统压力) — 定期经钩子线程重装 + 刷新任务栏窗口快照
    static void VolumeHookHealLoop()
    {
        while (true)
        {
            Thread.Sleep(30000);
            try
            {
                KillStuckOpenWith(); // 卡死 OpenWith 会抢前台吃掉全部 Ctrl+C/V, 定时清
                // 任务栏窗口句柄/矩形定期刷新(分辨率变更/explorer 重启自适应)
                RefreshTaskbarWindows();
                // 重装钩子必须回到钩子线程执行 — 通过钩子线程同步控件 Invoke
                Control hs = hookSync;
                if (hs != null && hs.IsHandleCreated)
                {
                    hs.Invoke(new MethodInvoker(delegate
                    {
                        try
                        {
                            if (volHook != IntPtr.Zero) UnhookWindowsHookEx(volHook);
                            volHookProc = new LowLevelMouseProc(VolumeHookProc);
                            volHook = SetWindowsHookEx(WH_MOUSE_LL, volHookProc, GetModuleHandle(null), 0);
                            Log("volume hook healed: handle=" + volHook + " taskbarWnds=" + taskbarWnds.Length);
                        }
                        catch (Exception ex) { Log("volume hook heal err: " + ex.Message); }
                    }));
                }
            }
            catch { } // 钩子线程可能未就绪/已退出, 静默等下一轮
        }
    }

    // ---- 动: 键盘 ----
    static void KeyEvent(ushort vk, ushort scan, uint flags)
    {
        INPUT[] ins = new INPUT[1];
        ins[0].type = INPUT_KEYBOARD;
        ins[0].U.ki.wVk = vk;
        ins[0].U.ki.wScan = scan;
        ins[0].U.ki.dwFlags = flags;
        SendInput(1, ins, Marshal.SizeOf(typeof(INPUT)));
    }

    static void TypeText(string text) { TypeText(text, null); }
    // nl 默认 shift+enter: 记事本照常换行, 聊天/搜索框软换行不触发发送 (workbuddy 12:55 连发 4 条事故根治); nl="enter" 显式裸回车
    static void TypeText(string text, string nlMode)
    {
        bool soft = nlMode != "enter";
        text = text.Replace("\r\n", "\n");
        foreach (char c in text)
        {
            if (c == '\n')
            {
                if (soft) { KeyEvent(0x10, 0, 0); KeyEvent(0x0D, 0, 0); KeyEvent(0x0D, 0, KEYEVENTF_KEYUP); KeyEvent(0x10, 0, KEYEVENTF_KEYUP); }
                else { KeyEvent(0x0D, 0, 0); KeyEvent(0x0D, 0, KEYEVENTF_KEYUP); }
                continue;
            }
            if (c == '\t') { KeyEvent(0x09, 0, 0); KeyEvent(0x09, 0, KEYEVENTF_KEYUP); continue; } // Tab
            // Unicode 直发(中文/emoji 不依赖输入法)
            KeyEvent(0, (ushort)c, KEYEVENTF_UNICODE);
            KeyEvent(0, (ushort)c, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP);
        }
    }

    static ushort KeyToVk(string k)
    {
        k = k.ToLowerInvariant();
        switch (k)
        {
            case "enter": case "return": return 0x0D;
            case "tab": return 0x09;
            case "esc": case "escape": return 0x1B;
            case "space": return 0x20;
            case "backspace": case "bs": return 0x08;
            case "delete": case "del": return 0x2E;
            case "insert": case "ins": return 0x2D;
            case "home": return 0x24; case "end": return 0x23;
            case "pageup": case "pgup": return 0x21; case "pagedown": case "pgdn": return 0x22;
            case "up": return 0x26; case "down": return 0x28; case "left": return 0x25; case "right": return 0x27;
            case "printscreen": case "prtsc": return 0x2C;
            case "capslock": return 0x14;
            case "win": return 0x5B; case "menu": return 0x5D;
            case "shift": return 0x10; case "ctrl": case "control": return 0x11; case "alt": return 0x12;
        }
        if (k.Length == 1)
        {
            char c = k[0];
            if (c >= 'a' && c <= 'z') return (ushort)(c - 'a' + 0x41);
            if (c >= 'A' && c <= 'Z') return (ushort)(c - 'A' + 0x41);
            if (c >= '0' && c <= '9') return (ushort)(c - '0' + 0x30);
            switch (c)
            {
                case '.': return 0xBE; case ',': return 0xBC; case '/': return 0xBF;
                case '\\': return 0xDC; case '-': return 0xBD; case '=': return 0xBB;
                case ';': return 0xBA; case '\'': return 0xDE; case '[': return 0xDB;
                case ']': return 0xDD; case '`': return 0xC0;
            }
        }
        if (k.StartsWith("f") && k.Length <= 3)
        {
            int n; if (int.TryParse(k.Substring(1), out n) && n >= 1 && n <= 24) return (ushort)(0x6F + n);
        }
        return 0;
    }

    static void PressCombo(string spec)
    {
        string[] parts = spec.Split('+');
        ushort main = KeyToVk(parts[parts.Length - 1].Trim());
        List<ushort> mods = new List<ushort>();
        for (int i = 0; i < parts.Length - 1; i++)
        {
            string k = parts[i].Trim().ToLowerInvariant();
            ushort m = 0;
            if (k == "shift") m = 0x10;
            else if (k == "ctrl" || k == "control") m = 0x11;
            else if (k == "alt") m = 0x12;
            else if (k == "win") m = 0x5B;
            else if (k == "menu") m = 0x5D;
            if (m != 0) mods.Add(m);
        }
        if (main == 0) return;
        foreach (ushort m in mods) KeyEvent(m, 0, 0);
        KeyEvent(main, 0, 0);
        KeyEvent(main, 0, KEYEVENTF_KEYUP);
        for (int i = mods.Count - 1; i >= 0; i--) KeyEvent(mods[i], 0, KEYEVENTF_KEYUP);
    }

    static string JsonEscape(string s) { return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t"); }

    // 从 query 读 int, 失败返回 false
    static bool TryInt(Dictionary<string, string> q, string key, out int v) { return int.TryParse((q.ContainsKey(key) ? q[key] : ""), out v); }

    // ---- HTTP ----
    static void Handle(TcpClient client)
    {
        try
        {
            client.ReceiveTimeout = 5000;
            NetworkStream ns = client.GetStream();
            byte[] buf = new byte[16384];
            int got = 0;
            string req = "";
            while (got < buf.Length)
            {
                int n = ns.Read(buf, got, buf.Length - got);
                if (n <= 0) break;
                got += n;
                req = Encoding.ASCII.GetString(buf, 0, got);
                if (req.Contains("\r\n\r\n")) break;
            }
            string[] lines = req.Split(new string[] { "\r\n" }, StringSplitOptions.None);
            string[] parts = (lines.Length > 0 ? lines[0] : "").Split(' ');
            string target = parts.Length > 1 ? parts[1] : "/";
            string path = target.Split('?')[0];
            string query = target.Contains("?") ? target.Substring(target.IndexOf('?') + 1) : "";
            Dictionary<string, string> q = new Dictionary<string, string>();
            foreach (string kv in query.Split('&'))
            {
                if (kv.Length == 0) continue;
                string[] k = kv.Split('=');
                string key = Uri.UnescapeDataString(k[0]);
                string val = (k.Length > 1) ? Uri.UnescapeDataString(k[1]) : "";
                q[key] = val;
            }
            // POST body(Edge 扩展 /pick-inject 走 UTF-8 JSON, 不塞 query 避免编码/长度坑)
            string reqBody = "";
            {
                int hdrEnd = req.IndexOf("\r\n\r\n");
                int contentLength = 0;
                foreach (string line in lines)
                {
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        int.TryParse(line.Substring(15).Trim(), out contentLength);
                }
                if (hdrEnd >= 0 && contentLength > 0)
                {
                    int bodyStart = hdrEnd + 4;
                    int have = Math.Max(0, got - bodyStart);
                    while (have < contentLength && got < 262144)
                    {
                        int n = ns.Read(buf, got, Math.Min(8192, contentLength - have));
                        if (n <= 0) break;
                        got += n; have += n;
                    }
                    if (have > 0)
                    {
                        int take = Math.Min(have, contentLength);
                        reqBody = Encoding.UTF8.GetString(buf, bodyStart, take);
                    }
                }
            }

            bool headerOverflow = got >= buf.Length && req.IndexOf("\r\n\r\n") < 0; // R8-2: 16KB 截断不再静默假成功
            // ---- 🔴 token 鉴权 (2026-10-19 上线前全检立案): 回环来源的非豁免端点必须带正确 token ----
            // 防浏览器恶意网页 JS 对 127.0.0.1:18800 的 CSRF 式调用 (网页 JS 读不到本机 token 文件);
            // Tailscale 来源放行 (防火墙已收窄 100.64.0.0/10 + Tailscale WireGuard 认证; peers 跨机推送免改造);
            // 豁免: /health (agent 首探无敏感) / /img/* (DSH markdown <img> 标签带不了自定义头) / /pick-* (Edge 扩展读不了文件)
            bool exemptAuth = path == "/health" || path.StartsWith("/img/") || path.StartsWith("/pick-");
            bool loopbackSrc = false;
            try { loopbackSrc = System.Net.IPAddress.IsLoopback(((System.Net.IPEndPoint)client.Client.RemoteEndPoint).Address); } catch { }
            if (!exemptAuth && !headerOverflow)
            {
                string gotTok = q.ContainsKey("token") ? q["token"] : "";
                if (gotTok.Length == 0)
                {
                    foreach (string ln in lines)
                        if (ln.StartsWith("X-WDH-Token:", StringComparison.OrdinalIgnoreCase))
                        { gotTok = ln.Substring("X-WDH-Token:".Length).Trim(); break; }
                }
                // 2026-10-22: 兼容 Authorization: Bearer <token>（手机端 MCP 客户端只会发标准头）
                if (gotTok.Length == 0)
                {
                    foreach (string ln in lines)
                        if (ln.StartsWith("Authorization: Bearer ", StringComparison.OrdinalIgnoreCase))
                        { gotTok = ln.Substring("Authorization: Bearer ".Length).Trim(); break; }
                }
                if (HttpToken.Length == 0 || gotTok != HttpToken) // 🔴 空 token = 加载失败 → fail closed 全拒, 不许空==空放行
                {
                    byte[] r403 = Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"unauthorized: need X-WDH-Token header or ?token= (token file: %LOCALAPPDATA%\\\\win-desktop-helper\\\\http-token)\"}");
                    string h403 = "HTTP/1.1 403 Forbidden\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: " + r403.Length + "\r\nConnection: close\r\n\r\n";
                    byte[] hb403 = Encoding.ASCII.GetBytes(h403);
                    ns.Write(hb403, 0, hb403.Length);
                    ns.Write(r403, 0, r403.Length);
                    ns.Flush();
                    Log("auth fail " + path + " from " + client.Client.RemoteEndPoint);
                    return;
                }
            }
            bool needUserSession = path.StartsWith("/mouse") || path.StartsWith("/keyboard") || path == "/shot" || path.StartsWith("/app") || path == "/open-repo" || path.StartsWith("/record") || path.StartsWith("/ui") || path.StartsWith("/win") || path == "/longshot";
            bool control = path.StartsWith("/mouse") || path.StartsWith("/keyboard");
            int code = 200;
            string body = "";
            string logLine = target;

            try
            {
                if (headerOverflow)
                {
                    code = 413;
                    body = "{\"ok\":false,\"error\":\"request too large: URL 超过 16KB 已截断(不会静默部分生效)。长文本请分段传输或先落盘再按 path 引用\"}";
                }
                else if (needUserSession && MySession == 0)
                {
                    code = 503; body = "{\"ok\":false,\"error\":\"running in session 0, cannot access user desktop\"}";
                }
                else if (path == "/health")
                {
                    // 抄 web-access B2: /health 要暴露内部账本, Agent 才能判断"现有实例可直接复用, 别重启"。
                    // exePath/logPath 必须给 —— 手册记过两次「看错 log(仓库根那份是旧的, 真跑的是 AppData 副本)
                    // 得出完全相反的结论」, 这两字段就是治那个的。
                    body = "{\"ok\":true,\"pid\":" + Process.GetCurrentProcess().Id + ",\"session\":" + MySession +
                           ",\"shots\":" + ShotCount + ",\"uptimeSec\":" + (int)(DateTime.Now - StartTime).TotalSeconds +
                           ",\"elevated\":" + (IsElevated() ? "true" : "false") +
                           ",\"version\":\"" + APP_VERSION + "\",\"build\":\"" + BuildStamp() + "\"" +
                           ",\"exePath\":\"" + JsonEscape(System.Windows.Forms.Application.ExecutablePath) + "\"" +
                           ",\"logPath\":\"" + JsonEscape(LogPath) + "\"" +
                           ",\"uia\":{\"leakedTotal\":" + uiaLeakedTotal + ",\"globalFused\":" + (uiaLeakedTotal >= LEAK_LIMIT_TOTAL ? "true" : "false") +
                           ",\"limitPerProcess\":" + LEAK_LIMIT_PER_PROC + ",\"banned\":\"" + JsonEscape(string.Join(",", new List<string>(UiaBan.Keys).ToArray())) + "\"}" +
                           // 2026-10-22 P0-1: 输入子系统健康 — agent 动手前先看这个, 输入死了别信任何合成输入的 ok
                           ",\"input\":{\"probe\":\"" + inputProbeVerdict + "\",\"probeAt\":\"" + (inputProbeAt == DateTime.MinValue ? "" : inputProbeAt.ToString("yyyy-MM-ddTHH:mm:ss")) + "\"" +
                           ",\"effectWarnStreak\":" + inputEffectWarnStreak +
                           ",\"lastEffectWarnAt\":\"" + (inputEffectLastWarnAt == DateTime.MinValue ? "" : inputEffectLastWarnAt.ToString("yyyy-MM-ddTHH:mm:ss")) + "\"" +
                           ",\"detail\":\"" + JsonEscape(inputProbeDetail) + "\"}" +
                           ",\"res\":" + ResourceLedgerJson(false) +
                           "}";
                    // 回收器挂在首次 /health 上启动(省掉一处 Main 改动; /health 必然是 agent 最先打的端点之一)
                    if (resTimer == null) StartResourceGc();
                }
                else if (path == "/mcp")
                {
                    // 2026-10-22 老大拍板：MCP streamable-HTTP 直接内置（手机等远程 MCP 客户端直连 18800/mcp），
                    // 不再多挂一个网关服务。无状态实现：POST 进 JSON-RPC 出单个 JSON（协议允许）；
                    // GET(SSE 服务器推送)不提供 → 405；鉴权走上方统一 token 门（非豁免）。
                    // 复用 stdio 模式的 McpHandle；skillRead 用进程级静态——各客户端共享"已读手册"状态。
                    if (parts[0] != "POST")
                    {
                        code = 405;
                        body = "{\"ok\":false,\"error\":\"MCP streamable HTTP: POST JSON-RPC to /mcp; GET/SSE not offered\"}";
                    }
                    else if (reqBody.Length == 0)
                    {
                        code = 400; body = "{\"ok\":false,\"error\":\"empty body\"}";
                    }
                    else
                    {
                        try { mcpLastClient = ((System.Net.IPEndPoint)client.Client.RemoteEndPoint).Address.ToString(); } catch { mcpLastClient = "unknown"; }
                        bool sr = mcpHttpSkillRead;
                        string mresp = McpHandle(reqBody, ref sr);
                        if (sr) mcpHttpSkillRead = true;
                        if (mresp == null) { code = 202; body = ""; }  // notification: 无响应体
                        else body = mresp;
                    }
                }
                else if (path == "/uia")
                {
                    // UIA 识别自测 (模拟悬停全流程): ?x=&y= → WindowFromPoint 拿 hwnd → FromPoint 链, 不中回落 FromHandle 下钻
                    // diag=1: 额外列出该点上所有可见顶层窗口 (类名/rect/TOOLWINDOW/cloaked), 识别不到时一眼看到被谁挡
                    int ux, uy;
                    if (!TryInt(q, "x", out ux) || !TryInt(q, "y", out uy)) { code = 400; body = "{\"ok\":false,\"error\":\"need ?x=&y= (screen coords)\"}"; }
                    else
                    {
                        var swp = System.Diagnostics.Stopwatch.StartNew();
                        if (q.ContainsKey("drill"))
                        {
                            // 诊断: 指定窗口 FromHandle 逐层下钻 (查任务栏能不能到按钮级)
                            IntPtr dh = FindWindowW("Shell_TrayWnd", null);
                            if (q.ContainsKey("hwnd")) { long hv; if (long.TryParse(q["hwnd"], out hv)) dh = new IntPtr(hv); }
                            body = "{\"ok\":true,\"hwnd\":" + dh.ToInt64() + ",\"drill\":" + CaptureOverlay.UiaDrillDump(dh, new Point(ux, uy)) + "}";
                            Log("[uia-drill] " + ux + "," + uy + " hwnd=" + dh.ToInt64());
                        }
                        else if (q.ContainsKey("diag"))
                        {
                            var sbd = new System.Text.StringBuilder("{\"ok\":true,\"hit\":[");
                            bool first = true;
                            Action<IntPtr, string, RECT, bool, int> dump = delegate (IntPtr h, string c, RECT r, bool tw, int cl)
                            {
                                if (!first) sbd.Append(",");
                                first = false;
                                sbd.Append("{\"hwnd\":" + h.ToInt64() + ",\"class\":\"" + JsonEscape(c) + "\",\"r\":\"" + r.Left + "," + r.Top + " " + (r.Right - r.Left) + "x" + (r.Bottom - r.Top) + "\",\"toolwin\":" + (tw ? "true" : "false") + ",\"cloaked\":" + cl + "}");
                            };
                            IntPtr tray = FindWindowW("Shell_TrayWnd", null); // 任务栏无论盖不盖点都先 dump (rect 不含点=坐标系问题, rect 含点=枚举漏)
                            bool traySeenByEnum = false;
                            if (tray != IntPtr.Zero)
                            {
                                RECT tr; GetWindowRect(tray, out tr);
                                bool ttw = (GetWindowLong(tray, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0;
                                int tcl = 0; try { DwmGetWindowAttribute(tray, 14, out tcl, 4); } catch { }
                                sbd.Append("{\"hwnd\":" + tray.ToInt64() + ",\"class\":\"Shell_TrayWnd\",\"r\":\"" + tr.Left + "," + tr.Top + " " + (tr.Right - tr.Left) + "x" + (tr.Bottom - tr.Top) + "\",\"toolwin\":" + (ttw ? "true" : "false") + ",\"cloaked\":" + tcl + ",\"visible\":" + (IsWindowVisible(tray) ? "true" : "false") + ",\"enumSeen\":");
                                first = false;
                            }
                            EnumWindows(delegate (IntPtr h, IntPtr lp)
                            {
                                try
                                {
                                    if (h == tray) traySeenByEnum = true;
                                    if (!IsWindowVisible(h)) return true;
                                    RECT r;
                                    if (!GetWindowRect(h, out r)) return true;
                                    if (ux < r.Left || ux >= r.Right || uy < r.Top || uy >= r.Bottom) return true;
                                    StringBuilder cb = new StringBuilder(64); GetClassNameW(h, cb, 64);
                                    bool tw = (GetWindowLong(h, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0;
                                    int cl = 0; try { DwmGetWindowAttribute(h, 14, out cl, 4); } catch { }
                                    if (!first) sbd.Append(",");
                                    first = false;
                                    sbd.Append("{\"hwnd\":" + h.ToInt64() + ",\"class\":\"" + JsonEscape(cb.ToString()) + "\",\"r\":\"" + r.Left + "," + r.Top + " " + (r.Right - r.Left) + "x" + (r.Bottom - r.Top) + "\",\"toolwin\":" + (tw ? "true" : "false") + ",\"cloaked\":" + cl + "}");
                                }
                                catch { }
                                return true;
                            }, IntPtr.Zero);
                            if (tray != IntPtr.Zero) sbd.Append((IsWindowVisible(tray) ? "true" : "false") + "},\"trayEnumSeen\":" + (traySeenByEnum ? "true" : "false"));
                            sbd.Append("]}");
                            body = sbd.ToString();
                        }
                        else
                        {
                            IntPtr hw = WindowFromPointEx(new POINT { x = ux, y = uy }, IntPtr.Zero);
                            Point up = new Point(ux, uy);
                            // 直接用悬停真正走的同一条链 (UiaChainAt 内部已含 FromPoint→FromHandle 回落),
                            // 别在这再写一套 depth<=1 的判断 — 两套判据不一致会导致"自测看着浅、实际也浅"查不出问题
                            Rectangle[] ch = CaptureOverlay.UiaChainStatic(hw, up);
                            string src = "chain";
                            System.Text.StringBuilder sb2 = new System.Text.StringBuilder("{\"ok\":true,\"x\":" + ux + ",\"y\":" + uy + ",\"hwnd\":" + hw.ToInt64() + ",\"src\":\"" + src + "\",\"depth\":" + ch.Length + ",\"ms\":" + swp.ElapsedMilliseconds + ",\"chain\":[");
                            for (int i = 0; i < ch.Length; i++)
                            {
                                if (i > 0) sb2.Append(",");
                                sb2.Append("{\"i\":" + i + ",\"r\":\"" + ch[i].X + "," + ch[i].Y + " " + ch[i].Width + "x" + ch[i].Height + "\"}");
                            }
                            sb2.Append("]}");
                            body = sb2.ToString();
                            Log("[uia-probe] " + ux + "," + uy + " hwnd=" + hw.ToInt64() + " src=" + src + " depth=" + ch.Length + " " + swp.ElapsedMilliseconds + "ms");
                        }
                    }
                }
                else if (path == "/diag/resources")
                {
                    // 明细账本: 每个贴图窗多久了、本服务登记了哪些自造中间文件
                    if (q.ContainsKey("gc_pin_ttl_ms")) { long vttl; if (long.TryParse(q["gc_pin_ttl_ms"], out vttl) && vttl >= 0) PinTtlMs = vttl; }
                    body = "{\"ok\":true,\"pid\":" + Process.GetCurrentProcess().Id + ",\"detail\":" + ResourceLedgerJson(true) + "}";
                }
                else if (path == "/taskbar-volume")
                {
                    // 任务栏滚轮调音量: GET 查状态; ?enabled=0|1 开关; ?step=N 步进; ?reverse=1 反向; ?refresh=1 强制刷新任务栏列表
                    if (q.ContainsKey("refresh") && q["refresh"] == "1") RefreshTaskbarWindows();
                    if (q.ContainsKey("enabled")) { int v; if (int.TryParse(q["enabled"], out v)) volEnabled = v == 1 ? 1 : 0; }
                    if (q.ContainsKey("reverse")) { int v; if (int.TryParse(q["reverse"], out v)) volReverse = v == 1 ? 1 : 0; }
                    if (q.ContainsKey("step")) { int v; if (int.TryParse(q["step"], out v) && v >= 1 && v <= 20) volStep = v; }
                    // 任务栏矩形诊断: 输出每个窗口的 rect, 验证判定坐标系
                    StringBuilder dr = new StringBuilder();
                    IntPtr[] wnds = taskbarWnds;
                    for (int i = 0; i < wnds.Length; i++)
                    {
                        RECT r;
                        if (GetWindowRect(wnds[i], out r))
                            dr.Append("[").Append(i).Append("]").Append(r.Left).Append(",").Append(r.Top).Append(",").Append(r.Right).Append(",").Append(r.Bottom).Append(" ");
                    }
                    body = "{\"ok\":true,\"enabled\":" + volEnabled + ",\"reverse\":" + volReverse + ",\"step\":" + volStep +
                           ",\"triggers\":" + Interlocked.Read(ref volTriggers) + ",\"calls\":" + Interlocked.Read(ref volCalls) + ",\"taskbarWnds\":" + taskbarWnds.Length + ",\"rects\":\"" + dr.ToString() + "\",\"wheel\":{\"pt\":" + Interlocked.Read(ref volLastWheelPtX) + "," + Interlocked.Read(ref volLastWheelPtY) + ",\"hit\":" + Interlocked.Read(ref volLastWheelHit) + ",\"tick\":" + Interlocked.Read(ref volLastWheelTicks) + "},\"hook\":\"" + volHook + "\"}";
                }
                else if (path == "/pick-inject")
                {
                    // Edge 扩展划词注入(方案A): 只收文本, 球贴 GetCursorPos(零 DPI 换算)
                    string inj = q.ContainsKey("text") ? q["text"] : "";
                    if (reqBody.Length > 0)
                    {
                        // {"text":"..."} 简单抽字段, 避免整包 JSON 解析依赖
                        var m = System.Text.RegularExpressions.Regex.Match(reqBody, "\"text\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"");
                        if (m.Success) inj = m.Groups[1].Value.Replace("\\n", "\n").Replace("\\r", "\r").Replace("\\t", "\t").Replace("\\\"", "\"").Replace("\\\\", "\\");
                    }
                    string err = PickInject(inj);
                    if (err != null) { code = 400; body = "{\"ok\":false,\"error\":\"" + JsonEscape(err) + "\"}"; }
                    else body = "{\"ok\":true,\"via\":\"pick-inject\",\"chars\":" + (inj ?? "").Trim().Length + "}";
                }
                else if (path == "/pick-config")
                {
                    // 划词悬浮球配置: GET 查状态; ?enabled=0|1 开关; ?askModel/?askEndpoint/?askKey 改「问AI」后端; ?askPrompt 附加提示词(| 表示清空)
                    // 写回 shot-service.json (设置页同一份配置, 保存即两边可见)
                    int pen = -1;
                    if (q.ContainsKey("enabled")) { int v; if (int.TryParse(q["enabled"], out v)) pen = v == 1 ? 1 : 0; }
                    string sEp = q.ContainsKey("askEndpoint") ? q["askEndpoint"] : "";
                    string sKey = q.ContainsKey("askKey") ? q["askKey"] : "";
                    string sModel = q.ContainsKey("askModel") ? q["askModel"] : "";
                    string sPrompt = q.ContainsKey("askPrompt") ? q["askPrompt"] : "";
                    body = PickConfig(pen, sEp, sKey, sModel, sPrompt, 1);
                }
                else if (path == "/clipboard/history")
                {
                    // 剪贴板历史: GET 返回最近 N 条(默认全部, ?limit=N 截断)。给 AI 查询/复用粘贴内容
                    int lim = 0;
                    if (q.ContainsKey("limit")) int.TryParse(q["limit"], out lim);
                    List<string> snaps;
                    lock (clipLock) { snaps = new List<string>(clipHist); }
                    if (lim > 0 && lim < snaps.Count) snaps = snaps.GetRange(0, lim);
                    StringBuilder sb = new StringBuilder();
                    sb.Append("{\"ok\":true,\"count\":").Append(snaps.Count).Append(",\"items\":[");
                    for (int i = 0; i < snaps.Count; i++)
                    {
                        if (i > 0) sb.Append(",");
                        sb.Append("{\"index\":").Append(i).Append(",\"text\":\"").Append(JsonEscape(snaps[i])).Append("\"}");
                    }
                    sb.Append("]}");
                    body = sb.ToString();
                }
                else if (path == "/active") { body = ActiveWindowJson(); }
                else if (path == "/apps") { body = AppList(); Log("[apps] list"); }
                else if (path == "/find_text")
                {
                    if (!q.ContainsKey("text")) { code = 400; body = "{\"ok\":false,\"error\":\"need text\"}"; }
                    else
                    {
                        int rx = 0, ry = 0, rw2 = 0, rh2 = 0;
                        TryInt(q, "x", out rx); TryInt(q, "y", out ry); TryInt(q, "w", out rw2); TryInt(q, "h", out rh2);
                        body = FindTextOnScreen(q["text"], rx, ry, rw2, rh2);
                        Log("[find_text] " + q["text"]);
                    }
                }
                else if (path == "/ocr")
                {
                    if (!q.ContainsKey("path")) { code = 400; body = "{\"ok\":false,\"error\":\"need path\"}"; }
                    else { int wm = 0; TryInt(q, "wait", out wm); body = OcrFile(q["path"], wm); Log("[ocr] " + q["path"]); }
                }
                else if (path == "/pin")
                {
                    if (q.ContainsKey("close"))
                    {
                        // 自测收尾: 关掉所有 pin 窗口, 不留测试贴图糊屏 (老大铁律)
                        int closedN = 0;
                        List<IntPtr> handles;
                        lock (PinForm.Ledger) handles = new List<IntPtr>(PinForm.Ledger.Keys);
                        foreach (IntPtr h in handles)
                        {
                            try { PinForm pf = Control.FromHandle(h) as PinForm; if (pf != null) { pf.Close(); closedN++; } } catch { }
                            lock (PinForm.Ledger) PinForm.Ledger.Remove(h);
                        }
                        body = "{\"ok\":true,\"closed\":" + closedN + "}";
                        Log("[pin] close-all via http, closed=" + closedN);
                    }
                    else if (!q.ContainsKey("path")) { code = 400; body = "{\"ok\":false,\"error\":\"need path\"}"; }
                    else
                    {
                        int px = -1, py = -1; TryInt(q, "x", out px); TryInt(q, "y", out py);
                        body = PinFile(q["path"], px, py); Log("[pin] " + q["path"]);
                    }
                }
                else if (path == "/diag/threads")
                {
                    if (q.ContainsKey("reset"))
                    {
                        int n; lock (uiaLeaked) { n = uiaLeaked.Count; uiaLeaked.Clear(); }
                        Log("uia fuse manual reset, cleared " + n);
                        body = "{\"ok\":true,\"reset\":true,\"cleared\":" + n + "}";
                    }
                    else
                    {
                        string[] lt; lock (uiaLeaked) lt = uiaLeaked.ToArray();
                        body = "{\"ok\":true,\"uiaLeaked\":" + lt.Length + ",\"fused\":" + (lt.Length >= 3 ? "true" : "false") + ",\"entries\":[" + string.Join(",", System.Linq.Enumerable.Select(lt, (string x) => "\"" + JsonEscape(x) + "\"")) + "],\"hint\":\"泄漏线程需重启 shot-service 解除熔断; 或 ?reset=1 立即清零\"}";
                    }
                }
                else if (path.StartsWith("/img/"))
                {
                    // 托管 Screenshots 目录下的图片: /img/<文件名> → PNG 字节
                    // 用途: DSH 对话里助手消息的 Markdown 图片必须是绝对 http(s) 地址才渲染,
                    //       截图后用此端点提供 http://127.0.0.1:PORT/img/xxx.png 给 agent 引用
                    string fname = target.Substring("/img/".Length);
                    fname = Path.GetFileName(fname); // 防目录穿越
                    string fp = Path.Combine(ShotDir, fname);
                    if (File.Exists(fp))
                    {
                        byte[] imgBytes = File.ReadAllBytes(fp);
                        string ext = Path.GetExtension(fp).ToLowerInvariant();
                        string mime = ext == ".jpg" || ext == ".jpeg" ? "image/jpeg" : ext == ".gif" ? "image/gif" : ext == ".webp" ? "image/webp" : "image/png";
                        using (var fs = client.GetStream())
                        {
                            string imgHead = "HTTP/1.1 200 OK\r\nContent-Type: " + mime + "\r\nContent-Length: " + imgBytes.Length + "\r\nCache-Control: max-age=3600\r\nConnection: close\r\n\r\n";
                            byte[] imgHb = Encoding.ASCII.GetBytes(imgHead);
                            fs.Write(imgHb, 0, imgHb.Length);
                            fs.Write(imgBytes, 0, imgBytes.Length);
                            fs.Flush();
                        }
                        return; // 已手写响应, 不走公共 JSON 响应
                    }
                    else { code = 404; body = "{\"ok\":false,\"error\":\"image not found\"}"; }
                }
                else if (path == "/capture")
                {
                    // 区域截图遮罩的远程控制口 (自测/自动化用, 不弹泡):
                    //   /capture            唤起遮罩(异步, 立即返回)
                    //   /capture?state=1    查当前遮罩状态 {hasSel,x,y,w,h,tool,textMode,annotCount}
                    //   /capture?sel=x,y,w,h  预设选区(模拟框选完成, 不真的动鼠标)
                    //   /capture?key=left|right|up|down&mod=shift|ctrl|none  走与键盘完全相同的 ProcessCmdKey 路径
                    //   /capture?close=1    关掉遮罩(等同 Esc)
                    CaptureOverlay ov = CaptureOverlay.live;
                    if (q.ContainsKey("state"))
                    {
                        if (ov == null || ov.IsDisposed) body = "{\"ok\":false,\"error\":\"no overlay\"}";
                        else body = ov.DebugJson();
                    }
                    else if (q.ContainsKey("sel"))
                    {
                        if (ov == null || ov.IsDisposed) { code = 409; body = "{\"ok\":false,\"error\":\"no overlay\"}"; }
                        else
                        {
                            string[] p = q["sel"].Split(',');
                            int sx, sy, sw, sh;
                            if (p.Length != 4 || !int.TryParse(p[0], out sx) || !int.TryParse(p[1], out sy) || !int.TryParse(p[2], out sw) || !int.TryParse(p[3], out sh))
                            { code = 400; body = "{\"ok\":false,\"error\":\"sel=x,y,w,h\"}"; }
                            else body = ov.DebugSetSel(new Rectangle(sx, sy, sw, sh));
                        }
                    }
                    else if (q.ContainsKey("key"))
                    {
                        if (ov == null || ov.IsDisposed) { code = 409; body = "{\"ok\":false,\"error\":\"no overlay\"}"; }
                        else body = ov.DebugKey(q["key"], q.ContainsKey("mod") ? q["mod"] : "none");
                    }
                    else if (q.ContainsKey("addannot"))
                    {
                        if (ov == null || ov.IsDisposed) { code = 409; body = "{\"ok\":false,\"error\":\"no overlay\"}"; }
                        else body = ov.DebugAddAnnot(q["addannot"], q.ContainsKey("data") ? q["data"] : "0,0,10,10");
                    }
                    else if (q.ContainsKey("click"))
                    {
                        if (ov == null || ov.IsDisposed) { code = 409; body = "{\"ok\":false,\"error\":\"no overlay\"}"; }
                        else
                        {
                            int cx, cy;
                            string[] cp = q["click"].Split(',');
                            if (cp.Length == 2 && int.TryParse(cp[0], out cx) && int.TryParse(cp[1], out cy)) body = ov.DebugClick(cx, cy);
                            else { code = 400; body = "{\"ok\":false,\"error\":\"click=x,y\"}"; }
                        }
                    }
                    else if (q.ContainsKey("drag"))
                    {
                        if (ov == null || ov.IsDisposed) { code = 409; body = "{\"ok\":false,\"error\":\"no overlay\"}"; }
                        else
                        {
                            int dx2, dy2;
                            string[] dp = q["drag"].Split(',');
                            if (dp.Length == 2 && int.TryParse(dp[0], out dx2) && int.TryParse(dp[1], out dy2)) body = ov.DebugDrag(dx2, dy2);
                            else { code = 400; body = "{\"ok\":false,\"error\":\"drag=x,y\"}"; }
                        }
                    }
                    else if (q.ContainsKey("enddrag")) { if (ov != null) body = ov.DebugEndDrag(); else body = "{\"ok\":false}"; }
                    else if (q.ContainsKey("delsel")) { if (ov != null) body = ov.DebugDelSel(); else body = "{\"ok\":false}"; }
                    else if (q.ContainsKey("settool")) { if (ov != null) body = ov.DebugSetTool(q["settool"]); else body = "{\"ok\":false}"; }
                    else if (q.ContainsKey("undo")) { if (ov != null) body = ov.DebugUndoRedo(true); else body = "{\"ok\":false}"; }
                    else if (q.ContainsKey("redo")) { if (ov != null) body = ov.DebugUndoRedo(false); else body = "{\"ok\":false}"; }
                    else if (q.ContainsKey("wm")) { if (ov != null) body = ov.DebugWatermark(Uri.UnescapeDataString(q["wm"])); else body = "{\"ok\":false}"; }
                    else if (q.ContainsKey("act")) { if (ov != null) body = ov.DebugAct(q["act"]); else body = "{\"ok\":false}"; } // save/copy: 走按钮同一条函数 (验水印/新标注端到端)
                    else if (q.ContainsKey("close"))
                    {
                        if (ov != null && !ov.IsDisposed) { try { ov.Close(); } catch { } }
                        body = "{\"ok\":true,\"closed\":true}";
                    }
                    else
                    {
                        ShowCaptureOverlay(); // 内部走 BeginInvoke, 立即返回
                        body = "{\"ok\":true,\"started\":true}";
                    }
                    Log("[capture] " + target);
                }
                else if (path == "/guide")
                {
                    string guide = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SKILL.md");
                    if (File.Exists(guide)) body = File.ReadAllText(guide, Encoding.UTF8);
                    else { code = 404; body = "{\"ok\":false,\"error\":\"SKILL.md not found\"}"; }
                }
                else if (path == "/check-update")
                {
                    string v = LatestVersion();
                    bool upd = v != null && IsNewerVersion(v);
                    body = "{\"ok\":true,\"current\":\"" + APP_VERSION + "\",\"latest\":\"" + (v == null ? "unknown" : v) + "\",\"update\":" + (upd ? "true" : "false") + ",\"repo\":\"" + REPO_URL + "\"}";
                }
                else if (path == "/update")
                {
                    Thread t = new Thread(() => DoUpdateSilent(true));
                    t.IsBackground = true;
                    t.Start();
                    body = "{\"ok\":true,\"msg\":\"update started (silent)\"}";
                }
                else if (path == "/open-repo")
                {
                    try { Process.Start(REPO_URL); body = "{\"ok\":true}"; }
                    catch (Exception ex) { code = 500; body = "{\"ok\":false,\"error\":\"" + JsonEscape(ex.Message) + "\"}"; }
                }
                else if (path == "/window")
                {
                    if (!q.ContainsKey("title") && !q.ContainsKey("process")) { code = 400; body = "{\"ok\":false,\"error\":\"need title or process\"}"; }
                    else
                    {
                        string wj = WindowJsonByTitle(q.ContainsKey("title") ? q["title"] : "", q.ContainsKey("process") ? q["process"] : "");
                        if (wj == null) { code = 404; body = "{\"ok\":false,\"error\":\"window not found\"}"; }
                        else body = wj;
                    }
                }
                else if (path == "/monitors") { body = MonitorsJson(); }
                else if (path == "/shot")
                {
                    Rectangle r = VirtualScreen();
                    bool handled = false;
                    if (q.ContainsKey("window"))
                    {
                        IntPtr h = FindWindowByTitle(q["window"]);
                        if (h == IntPtr.Zero) { code = 404; body = "{\"ok\":false,\"error\":\"window not found\"}"; }
                        else
                        {
                            // 2026-10-22 P0-2 (Edge 实战): PrintWindow 连续回旧帧误导诊断 → 默认改"全屏截+窗口 rect 裁剪"
                            // (CopyFromScreen 永远是当前帧); PrintWindow 降为备选 pw=1 (窗口被遮挡时才需要, 能拍被盖住的画面)
                            RECT rc; GetWindowRect(h, out rc);
                            Rectangle wr = new Rectangle(rc.Left, rc.Top, rc.Right - rc.Left, rc.Bottom - rc.Top);
                            bool viaPw = q.ContainsKey("pw") && q["pw"] == "1";
                            string fp = viaPw ? DoShotWindow(h) : (wr.Width > 0 && wr.Height > 0 ? DoShot(wr) : DoShotWindow(h));
                            if (fp == null) { code = 500; body = "{\"ok\":false,\"error\":\"window rect invalid\"}"; }
                            else
                            {
                                Interlocked.Increment(ref ShotCount);
                                body = "{\"ok\":true,\"file\":\"" + JsonEscape(fp) + "\",\"url\":\"http://127.0.0.1:" + PORT + "/img/" + Uri.EscapeDataString(Path.GetFileName(fp)) + "\"" +
                                       ",\"via\":\"" + (viaPw ? "printwindow" : "crop") + "\",\"frame_ts\":\"" + FrameTsFrom(fp) + "\"" +
                                       ",\"rect\":{\"x\":" + wr.X + ",\"y\":" + wr.Y + ",\"w\":" + wr.Width + ",\"h\":" + wr.Height + "}" +
                                       (viaPw ? "" : ",\"hint\":\"默认=全屏截+裁剪(当前帧)。窗口被遮挡时会拍到挡在前面的内容 — 需要拍被遮挡窗口用 pw=1(PrintWindow, 注意可能旧帧)\"") + "}";
                            }
                            Log("[shot] window " + q["window"] + " via=" + (viaPw ? "pw" : "crop"));
                        }
                        handled = true;
                    }
                    else if (q.ContainsKey("x") && q.ContainsKey("y") && q.ContainsKey("w") && q.ContainsKey("h"))
                    {
                        int x, y, w, hh;
                        int.TryParse(q["x"], out x); int.TryParse(q["y"], out y);
                        int.TryParse(q["w"], out w); int.TryParse(q["h"], out hh);
                        r = new Rectangle(x, y, w, hh);
                    }
                    else if (q.ContainsKey("screen"))
                    {
                        int idx; int.TryParse(q["screen"], out idx);
                        if (idx >= 0 && idx < Screen.AllScreens.Length) r = Screen.AllScreens[idx].Bounds;
                    }
                    if (!handled && code == 200)
                    {
                        bool useAxes = q.ContainsKey("axes") && q["axes"] == "1";
                        string fp = useAxes ? DoShotAxes(r) : DoShot(r);
                        FileInfo fi = new FileInfo(fp);
                        Interlocked.Increment(ref ShotCount);
                        // url 字段: 供 DSH 助手消息用 Markdown 图片语法渲染 (http 绝对地址才显示)
                        string imgUrl = "http://127.0.0.1:" + PORT + "/img/" + Uri.EscapeDataString(Path.GetFileName(fp));
                        body = "{\"ok\":true,\"file\":\"" + JsonEscape(fp) + "\",\"url\":\"" + imgUrl + "\",\"frame_ts\":\"" + FrameTsFrom(fp) + "\",\"width\":" + r.Width + ",\"height\":" + r.Height +
                               ",\"bytes\":" + fi.Length + ",\"region\":{\"x\":" + r.X + ",\"y\":" + r.Y + ",\"w\":" + r.Width + ",\"h\":" + r.Height + "}" +
                               (useAxes ? ",\"axes\":true" : "") + "}";
                    }
                }
                else if (path == "/mouse/move")
                {
                    int x, y;
                    if (!TryInt(q, "x", out x) || !TryInt(q, "y", out y)) { code = 400; body = "{\"ok\":false,\"error\":\"need x,y\"}"; }
                    else { MouseMove(x, y); body = "{\"ok\":true,\"x\":" + x + ",\"y\":" + y + "}"; Log("[ctrl] mouse move " + x + "," + y); }
                }
                else if (path == "/mouse/click")
                {
                    int x = 0, y = 0; bool hasXY = TryInt(q, "x", out x) && TryInt(q, "y", out y);
                    string button = q.ContainsKey("button") ? q["button"].ToLowerInvariant() : "left";
                    bool dbl = q.ContainsKey("double") && q["double"] == "1";
                    bool triple = q.ContainsKey("triple") && q["triple"] == "1";
                    string mods = q.ContainsKey("mods") ? q["mods"].ToLowerInvariant() : "";
                    bool wantFront = q.ContainsKey("front") && q["front"] == "1";
                    bool landFront = false; string landJson = "";
                    if (hasXY)
                    {
                        IntPtr landRoot = GetAncestor(WindowFromPoint(new System.Drawing.Point(x, y)), 2);
                        if (landRoot == IntPtr.Zero) landRoot = WindowFromPoint(new System.Drawing.Point(x, y));
                        landJson = LandJson(landRoot, out landFront);
                    }
                    // UIPI 预检: 目标窗口若是管理员权限而自己是普通权限, 点击会被系统静默丢弃 → 直接拦下报错, 不假报 ok
                    string uipi = UipiCheck(hasXY ? WindowFromPoint(new System.Drawing.Point(x, y)) : GetForegroundWindow());
                    if (uipi != null) { code = 409; body = uipi; Log("[ctrl] mouse click BLOCKED by uipi"); }
                    else if (wantFront && hasXY && !landFront)
                    {
                        code = 409;
                        body = "{\"ok\":false,\"error\":\"落点窗口不是前台 —— 已拒点(front=1)。浏览器最小化时盲点/点错窗两案同源；先 activate 或 listall 核对再点\",\"at\":" + landJson + "}";
                        Log("[ctrl] mouse click BLOCKED front=1 land=" + landJson);
                    }
                    else
                    {
                        if (hasXY) MouseMove(x, y);
                        // 2026-10-22 P0-1/P1-4: 效果校验 + 真实按下时长 (与 MCP mouse_click 同规格)
                        int hx = x, hy = y;
                        if (!hasXY) { POINT cp; GetCursorPos(out cp); hx = cp.x; hy = cp.y; }
                        Rectangle efxR = CursorRegion(140);
                        Bitmap efxBefore = (q.ContainsKey("check") && q["check"] == "0") ? null : CaptureRect(efxR);
                        int holdMs = 30; if (q.ContainsKey("hold_ms")) { int hh; if (int.TryParse(q["hold_ms"], out hh) && hh >= 0 && hh <= 2000) holdMs = hh; }
                        byte[] mvks = ModsVks(mods);
                        foreach (byte vk in mvks) keybd_event(vk, 0, 0, UIntPtr.Zero); // 按住修饰键
                        MouseClick(button, triple ? 3 : (dbl ? 2 : 1), holdMs);
                        for (int i = mvks.Length - 1; i >= 0; i--) keybd_event(mvks[i], 0, 2, UIntPtr.Zero); // KEYEVENTF_KEYUP 逆序松开
                        string efx = EffectCheckJson(efxBefore, efxR, 300);
                        body = "{\"ok\":true,\"button\":\"" + button + "\"" + (dbl ? ",\"double\":true" : "") + (triple ? ",\"triple\":true" : "") +
                               (mods != "" ? ",\"mods\":\"" + JsonEscape(mods) + "\"" : "") +
                               (hasXY ? ",\"x\":" + x + ",\"y\":" + y : "") +
                               (landJson != "" ? ",\"at\":" + landJson : "") + efx + "}";
                        Log("[ctrl] mouse click " + button + (triple ? " triple" : (dbl ? " dbl" : "")) + (mods != "" ? " mods=" + mods : "") + (hasXY ? " @ " + x + "," + y : (landJson != "" ? " land=" + landJson : "")) + (efx.Contains("warning") ? " NO-EFFECT!" : ""));
                    }
                }
                else if (path == "/mouse/scroll")
                {
                    int d;
                    if (!TryInt(q, "delta", out d)) { code = 400; body = "{\"ok\":false,\"error\":\"need delta\"}"; }
                    else
                    {
                        int sxp = 0, syp = 0;
                        bool hasPt = TryInt(q, "x", out sxp) && TryInt(q, "y", out syp);
                        if (hasPt) MouseMove(sxp, syp); // 滚轮作用于光标处, 先移到目标
                        // 2026-10-22 P1-3: 滚轮被吞自动降级 PgUp/PgDn, 返回真实滚动结论
                        bool checkScroll = !(q.ContainsKey("check") && q["check"] == "0");
                        string sefx = checkScroll ? MouseScrollChecked(d) : null;
                        body = "{\"ok\":true,\"delta\":" + d + (hasPt ? ",\"x\":" + sxp + ",\"y\":" + syp : "") +
                               (sefx == null ? ",\"method\":\"wheel\",\"scrolled\":\"unchecked\"" : sefx) + "}";
                        Log("[ctrl] scroll " + d + (hasPt ? " @ " + sxp + "," + syp : "") + (sefx != null && sefx.Contains("warning") ? " NO-SCROLL!" : ""));
                    }
                }
                else if (path == "/keyboard/type")
                {
                    if (!q.ContainsKey("text")) { code = 400; body = "{\"ok\":false,\"error\":\"need text\"}"; }
                    else
                    {
                        string text = q["text"];
                        if (text.Length > 2000) { code = 400; body = "{\"ok\":false,\"error\":\"text too long (max 2000)\"}"; }
                        else
                        {
                            string uipi = UipiCheck(GetForegroundWindow());
                            if (uipi != null) { code = 409; body = uipi; Log("[ctrl] type BLOCKED by uipi"); }
                            else
                            {
                                int nl = 0; foreach (char cc in text) if (cc == '\n') nl++;
                                // 2026-10-22 P0-1: 效果校验
                                Rectangle efxR = InputCheckRegion();
                                Bitmap efxBefore = (text.Length == 0 || (q.ContainsKey("check") && q["check"] == "0")) ? null : CaptureRect(efxR);
                                TypeText(text, q.ContainsKey("nl") ? q["nl"] : "");
                                string efx = EffectCheckJson(efxBefore, efxR, 300);
                                body = "{\"ok\":true,\"chars\":" + text.Length + ",\"newlines\":" + nl + (nl > 0 ? ",\"warn\":\"newlines sent as Shift+Enter (soft newline, no submit). pass nl=enter for real Enter; for exact multi-line paste prefer clipboard_set+ctrl+v\"" : "") + ",\"front\":" + FrontBriefJson() + efx + "}"; Log("[ctrl] type " + text.Length + " chars" + (nl > 0 ? " (" + nl + " newlines!)" : "") + (efx.Contains("warning") ? " NO-EFFECT!" : ""));
                            }
                        }
                    }
                }
                else if (path == "/keyboard/press")
                {
                    if (!q.ContainsKey("keys")) { code = 400; body = "{\"ok\":false,\"error\":\"need keys\"}"; }
                    else
                    {
                        string uipi = UipiCheck(GetForegroundWindow());
                        if (uipi != null) { code = 409; body = uipi; Log("[ctrl] press BLOCKED by uipi (" + q["keys"] + ")"); }
                        else
                        {
                            // 2026-10-22 P0-1: 效果校验
                            Rectangle efxR = InputCheckRegion();
                            Bitmap efxBefore = (q.ContainsKey("check") && q["check"] == "0") ? null : CaptureRect(efxR);
                            PressCombo(q["keys"]);
                            string efx = EffectCheckJson(efxBefore, efxR, 300);
                            body = "{\"ok\":true,\"keys\":\"" + JsonEscape(q["keys"]) + "\",\"front\":" + FrontBriefJson() + efx + "}"; Log("[ctrl] press " + q["keys"] + (efx.Contains("warning") ? " NO-EFFECT!" : ""));
                        }
                    }
                }
                else if (path == "/app/run")
                {
                    if (!q.ContainsKey("path")) { code = 400; body = "{\"ok\":false,\"error\":\"need path\"}"; }
                    else
                    {
                        try { int aw = 0; TryInt(q, "wait", out aw); body = AppRun(q["path"], q.ContainsKey("args") ? q["args"] : "", aw, q.ContainsKey("process") ? q["process"] : ""); Log("[run] " + q["path"] + (aw > 0 ? " wait=" + aw : "")); }
                        catch (Exception ex) { code = 500; body = "{\"ok\":false,\"error\":\"" + JsonEscape(ex.Message) + "\"}"; }
                    }
                }
                else if (path == "/app/restore")
                {
                    long rh = 0; int rw = 0;
                    if (q.ContainsKey("hwnd")) long.TryParse(q["hwnd"], out rh);
                    if (q.ContainsKey("wait")) int.TryParse(q["wait"], out rw);
                    try
                    {
                        body = AppRestore(q.ContainsKey("process") ? q["process"] : "", q.ContainsKey("title") ? q["title"] : "", rh, q.ContainsKey("snap") ? q["snap"] : "", rw);
                        Log("[app_restore] " + body);
                    }
                    catch (Exception ex) { code = 500; body = "{\"ok\":false,\"error\":\"" + JsonEscape(ex.Message) + "\"}"; }
                }
                // ---- T2 自动化扩展: 窗口管理 / 鼠标扩展 / 键按住 / 剪贴板 / UIA (实现在 shot-automation.cs) ----
                else if (path.StartsWith("/win/"))
                {
                    string verb = path.Substring(5);
                    if (verb == "state")
                    {
                        // 零副作用状态断言: 不激活、不改焦点、不落盘、不碰 UIA —— 替掉"验证窗口状态请截一个像素"的土办法
                        body = WindowState(q);
                    }
                    else if (verb == "wait")
                    {
                        int tmo = 10000;
                        if (q.ContainsKey("timeout")) { int v; if (int.TryParse(q["timeout"], out v) && v > 0) tmo = v; }
                        body = WinWait(q.ContainsKey("title") ? q["title"] : "", tmo);
                    }
                    else if (verb == "listall")
                    {
                        int lp = 0; TryInt(q, "pid", out lp);
                        body = WinListAll((uint)Math.Max(0, lp));
                    }
                    else if (verb == "list")
                    {
                        int lp = 0; TryInt(q, "pid", out lp);
                        if (lp > 0) body = WinListByPid(lp);
                        else if (q.ContainsKey("title")) body = WinListByTitle(q["title"]);
                        else body = AppList();
                    }
                    else
                    {
                        IntPtr wh = IntPtr.Zero;
                        if (q.ContainsKey("title")) wh = FindWindowByTitle(q["title"]);
                        else if (q.ContainsKey("hwnd")) { try { wh = new IntPtr(long.Parse(q["hwnd"])); } catch { } }
                        if (wh == IntPtr.Zero) { code = 404; body = "{\"ok\":false,\"error\":\"window not found\"}"; }
                        else if (verb == "activate") body = WinActivate(wh);
                        else if (verb == "max") body = WinShow(wh, SW_MAXIMIZE, "maximized");
                        else if (verb == "min") body = WinShow(wh, SW_MINIMIZE, "minimized");
                        else if (verb == "restore") body = WinShow(wh, SW_RESTORE, "restored");
                        else if (verb == "snap")
                        {
                            int sc = 0, sl = 0, ss = 0, sr = 0, srw = 0, srs = 0;
                            int layoutKey = 0, zoneKey = 0;
                            bool hasFill = q.ContainsKey("fill") && q["fill"].Trim().Length > 0;
                            // fill 模式: 第一窗 Win+Z 选区后**不 Esc**(Snap Assist 等着点选填位)
                            bool escAfter = hasFill ? false : (!q.ContainsKey("esc") || q["esc"] == "1" || q["esc"] == "true");
                            TryInt(q, "cols", out sc); TryInt(q, "col", out sl); TryInt(q, "colspan", out ss);
                            TryInt(q, "rows", out sr); TryInt(q, "row", out srw); TryInt(q, "rowspan", out srs);
                            TryInt(q, "layout", out layoutKey); TryInt(q, "zone", out zoneKey);
                            body = WinSnap(wh, q.ContainsKey("pos") ? q["pos"] : "", q.ContainsKey("monitor") ? q["monitor"] : "", sc, sl, ss, sr, srw, srs, layoutKey, zoneKey, escAfter);
                            if (hasFill && body.Contains("\"ok\":true"))
                            {
                                Thread.Sleep(900); // 等 Snap Assist 就绪(过早 Enter 会空放, 实测偶发)
                                string fillRes = SnapAssistFill(q["fill"]);
                                body = body.Substring(0, body.Length - 1) + ",\"fill\":" + fillRes + "}";
                            }
                        }
                        else if (verb == "snapfill")
                        {
                            // Snap Assist 单步填位(方向键+Enter): 先 /win/snap 开 assist, 客户端逐步调用逐步验证
                            string nm = q.ContainsKey("name") ? q["name"] : "";
                            if (nm.Length == 0) { code = 400; body = "{\"ok\":false,\"error\":\"need name=标题/进程名子串\"}"; }
                            else body = SnapAssistFill(nm);
                        }
                        else if (verb == "close") body = WinClose(wh);
                        else if (verb == "move")
                        {
                            int mx, my, mw, mh;
                            if (TryInt(q, "x", out mx) && TryInt(q, "y", out my) && TryInt(q, "w", out mw) && TryInt(q, "h", out mh))
                                body = WinMove(wh, mx, my, mw, mh);
                            else { code = 400; body = "{\"ok\":false,\"error\":\"need x,y,w,h\"}"; }
                        }
                        else { code = 404; body = "{\"ok\":false,\"error\":\"unknown verb\"}"; }
                    }
                    Log("[win] " + target);
                }
                else if (path == "/tray/click")
                {
                    if (!q.ContainsKey("name") || q["name"] == "") { code = 400; body = "{\"ok\":false,\"error\":\"need name\"}"; }
                    else
                    {
                        string btn = q.ContainsKey("button") ? q["button"] : "left";
                        int dv = 0; TryInt(q, "double", out dv);
                        // 优先 relaunch: 再启动 exe = 单实例互斥拉前台, 比合成鼠标点托盘可靠(实测)
                        string rpath = null;
                        try { foreach (var pr in System.Diagnostics.Process.GetProcessesByName(q["name"])) { try { rpath = pr.MainModule.FileName; break; } catch {} } } catch {}
                        if (rpath != null && System.IO.File.Exists(rpath))
                        {
                            var rpsi = new System.Diagnostics.ProcessStartInfo(rpath) { UseShellExecute = true };
                            System.Threading.ThreadPool.QueueUserWorkItem(delegate { try { System.Diagnostics.Process.Start(rpsi); } catch {} });
                            System.Threading.Thread.Sleep(2500);
                            // 验证窗存在且泵通
                            var rr = new System.Text.StringBuilder();
                            rr.Append("{\"ok\":true,\"via\":\"relaunch\",\"name\":\"" + JsonEscape(q["name"]) + "\"");
                            body = rr.ToString() + ",\"hint\":\"已通过 relaunch 拉起\"}";
                        }
                        else if (q.ContainsKey("relaunch") && q["relaunch"] == "1")
                        {
                            body = TrayRelaunch(q["name"]);
                        }
                        else
                        {
                            body = TrayClick(q["name"], btn, dv == 1, q.ContainsKey("mode") && q["mode"] == "uiaclick");
                        }
                    }
                    Log("[tray] " + target);
                }
                else if (path == "/mouse/down" || path == "/mouse/up")
                {
                    string btn = q.ContainsKey("button") ? q["button"].ToLowerInvariant() : "left";
                    body = MouseDownUp(btn, path == "/mouse/down");
                    Log("[ctrl] mouse " + (path == "/mouse/down" ? "down " : "up ") + btn);
                }
                else if (path == "/mouse/drag")
                {
                    int x1, y1, x2, y2, ms;
                    if (TryInt(q, "x1", out x1) && TryInt(q, "y1", out y1) && TryInt(q, "x2", out x2) && TryInt(q, "y2", out y2))
                    {
                        if (!TryInt(q, "ms", out ms)) ms = 300;
                        body = MouseDrag(x1, y1, x2, y2, ms);
                        Log("[ctrl] drag " + x1 + "," + y1 + " -> " + x2 + "," + y2);
                    }
                    else { code = 400; body = "{\"ok\":false,\"error\":\"need x1,y1,x2,y2\"}"; }
                }
                else if (path == "/mouse/pos") { body = MousePos(); }
                else if (path == "/keyboard/hold")
                {
                    if (!q.ContainsKey("keys")) { code = 400; body = "{\"ok\":false,\"error\":\"need keys\"}"; }
                    else
                    {
                        int ms; if (!TryInt(q, "ms", out ms)) ms = 300;
                        body = KeyHold(q["keys"], ms);
                        Log("[ctrl] hold " + q["keys"] + " " + ms + "ms");
                    }
                }
                else if (path == "/clipboard/get") { body = ClipboardGet(); Log("[ctrl] clipboard get"); }
                else if (path == "/clipboard/set")
                {
                    // POST form "text=..." 或 query ?text=; 长文走 POST body
                    if (!q.ContainsKey("text") && reqBody != null && reqBody.Length > 0)
                    {
                        if (reqBody.StartsWith("text="))
                        {
                            string rawv = reqBody.Substring(5);
                            // form-urlencoded: 一次 Unescape
                            try { q["text"] = Uri.UnescapeDataString(rawv.Replace("+", " ")); }
                            catch { q["text"] = rawv; }
                        }
                        else q["text"] = reqBody;
                    }
                    if (!q.ContainsKey("text")) { code = 400; body = "{\"ok\":false,\"error\":\"need text\"}"; }
                    else
                    {
                        string ct = q["text"]; bool crn = false;
                        // 默认 \r\n→\n: 聊天框粘贴遇 \r(回车) 同样触发连发 (12:55 事故); keep_cr=1 保留原样
                        if (!(q.ContainsKey("keep_cr") && q["keep_cr"] == "1") && ct.IndexOf('\r') >= 0)
                        { ct = ct.Replace("\r\n", "\n").Replace("\r", "\n"); crn = true; }
                        if (q.ContainsKey("sync") && q["sync"] == "1")
                        {
                            // 🔴 只入库, 不写剪贴板: 保护本机原有待粘贴内容
                            clipJustSetFromSync = ct;
                            ClipSyncIngest(ct);
                            body = "{\"ok\":true,\"chars\":" + ct.Length + ",\"sync\":true,\"clipboard\":\"untouched\"}";
                            Log("[ctrl] clipboard sync ingest " + ct.Length + " chars");
                        }
                        else
                        {
                            body = ClipboardSetText(ct);
                            if (crn) body = body.Substring(0, body.Length - 1) + ",\"crNormalized\":true}";
                            Log("[ctrl] clipboard set " + ct.Length + " chars" + (crn ? " (CR normalized)" : ""));
                        }
                    }
                }
                else if (path == "/clipboard/pull")
                {
                    // 跨机拉取: ?peer=http://ip:18800  把对方当前剪贴板拉到本机
                    string peer = q.ContainsKey("peer") ? q["peer"] : (q.ContainsKey("from") ? q["from"] : "");
                    body = ClipSyncPullFrom(peer);
                    Log("[ctrl] clipboard pull " + peer);
                }
                else if (path == "/clipboard/push")
                {
                    // 跨机推送: ?peer=...&text=...  或 POST text= 推到指定 peer(不带 peer=推全部 peers)
                    string peer = q.ContainsKey("peer") ? q["peer"] : "";
                    string ct2 = q.ContainsKey("text") ? q["text"] : reqBody;
                    if (ct2 != null && ct2.StartsWith("text=")) ct2 = Uri.UnescapeDataString(ct2.Substring(5).Replace("+", " "));
                    if (string.IsNullOrEmpty(ct2)) { code = 400; body = "{\"ok\":false,\"error\":\"need text\"}"; }
                    else
                    {
                        string savedPeers = clipPeers; int savedPush = clipSyncPush;
                        if (peer.Length > 0) { clipPeers = peer; clipSyncPush = 1; }
                        else clipSyncPush = 1;
                        ClipSyncPushToPeers(ct2);
                        clipPeers = savedPeers; clipSyncPush = savedPush;
                        body = "{\"ok\":true,\"chars\":" + ct2.Length + ",\"to\":\"" + JsonEscape(peer.Length > 0 ? peer : clipPeers) + "\"}";
                        Log("[ctrl] clipboard push " + ct2.Length + " chars to " + (peer.Length > 0 ? peer : "(all peers)"));
                    }
                }
                // UiCall 第 4 参传 q: 启用按进程隔离的熔断记账 + UIA 应用策略拦截 (P1-2)
                else if (path == "/ui/tree") { body = UiCall("tree", delegate { return UiTree(q); }, 8000, q); Log("[ui] tree " + target); }
                // click 预算 8s -> 13s: 内含 verify(500ms) + expect 轮询(默认 2.5s, expect_timeout 最高 7s), 8s 会把轮询掐在半路
                else if (path == "/ui/click") { body = UiCall("click", delegate { return UiClick(q); }, 13000, q); Log("[ui] click " + target); }
                else if (path == "/ui/find") { body = UiCall("find", delegate { return UiFind(q); }, 8000, q); Log("[ui] find " + target); }
                else if (path == "/ui/select") { body = UiCall("select", delegate { return UiSelect(q); }, 8000, q); Log("[ui] select " + target); }
                else if (path == "/ui/set") { body = UiCall("set", delegate { return UiSet(q); }, 8000, q); Log("[ui] set " + target); }
                else if (path == "/ui/read") { body = UiCall("read", delegate { return UiRead(q); }, 8000, q); Log("[ui] read " + target); }
                else if (path == "/ui/readall") { body = UiCall("readall", delegate { return UiReadAll(q); }, 8000, q); Log("[ui] readall " + target); }
                else if (path == "/wait_for")
                {
                    // 等"内容出现/消失"。与 /win/wait(只等窗口出现)互补 —— "结果即证据"的服务端原语:
                    // Agent 一次调用拿到结论, 不必自己 sleep+轮询把整棵 UIA 树反复灌进上下文。
                    // 上限 60s 与服务端内部硬上限一致; 上游 DSH 现为 180s(~/.dsh/mcp-servers.json 2026-09-19 由 30s 放开), 足够跑满。
                    int wft = 8000; if (q.ContainsKey("timeout")) { int vwf; if (int.TryParse(q["timeout"], out vwf) && vwf > 0) wft = vwf; }
                    if (wft > 60000) wft = 60000;
                    q["timeout"] = wft.ToString();
                    body = UiCall("wait_for", delegate { return WaitFor(q); }, wft + 4000, q);
                    Log("[wait_for] " + target + " budget=" + wft + "ms");
                }
                else if (path == "/record/start")
                {
                    int rx = 0, ry = 0, rw = 0, rh = 0, rf = 10;
                    TryInt(q, "x", out rx); TryInt(q, "y", out ry); TryInt(q, "w", out rw); TryInt(q, "h", out rh); TryInt(q, "fps", out rf);
                    string rfmt; if (!q.TryGetValue("fmt", out rfmt) || rfmt != "gif") rfmt = "mp4";
                    body = RecordStart(rx, ry, rw, rh, rf, rfmt); // RecordStart 内部: w/h<=0 用全屏, fps 越界用默认
                    if (body.Contains("\"ok\":true")) ShowRecBorder(); // agent 发起的录制也给用户红框可见性
                    Log("[rec] start " + target);
                }
                else if (path == "/record/stop") { body = RecordStop(); CaptureOverlay.CloseRecordHud(); CloseRecBorder(); Log("[rec] stop"); }
                else if (path == "/record/status") { body = RecordStatus(); }
                else if (path == "/longshot")
                {
                    // AI 直达长截图: x,y,w,h 必填(屏幕物理坐标), dir=down/up/left/right, max_screens/timeout_ms 可选
                    int lx = 0, ly = 0, lw = 0, lh = 0, lms = 0, ltmo = 0;
                    TryInt(q, "x", out lx); TryInt(q, "y", out ly); TryInt(q, "w", out lw); TryInt(q, "h", out lh);
                    TryInt(q, "max_screens", out lms); TryInt(q, "timeout_ms", out ltmo);
                    string ldir = q.ContainsKey("dir") ? q["dir"] : "down";
                    if (lw <= 0 || lh <= 0) { code = 400; body = "{\"ok\":false,\"error\":\"need x,y,w,h (屏幕物理坐标)\"}"; }
                    else body = LongShotAutoJson(lx, ly, lw, lh, ldir, lms, ltmo);
                    Log("[longshot] http " + ldir + " " + lx + "," + ly + " " + lw + "x" + lh);
                }
                else if (path == "/app/exit")
                {
                    // 优雅退出: 录制中会先触发 ProcessExit 钩子关 stdin 让 ffmpeg 落盘 (需显式 confirm 防误触)
                    if (!q.ContainsKey("confirm") || q["confirm"] != "1") { code = 400; body = "{\"ok\":false,\"error\":\"need confirm=1\"}"; }
                    else { Log("app exit requested via http"); body = "{\"ok\":true,\"bye\":true}"; new Thread(new ThreadStart(delegate { Thread.Sleep(300); Environment.Exit(0); })) { IsBackground = true }.Start(); }
                }
                else if (path == "/app/runas")
                {
                    if (!q.ContainsKey("path")) { code = 400; body = "{\"ok\":false,\"error\":\"need path (UAC 由用户确认)\"}"; }
                    else { body = AppRunAs(q["path"], q.ContainsKey("args") ? q["args"] : ""); Log("[runas] " + q["path"]); }
                }
                else { code = 404; body = "{\"ok\":false,\"error\":\"not found\"}"; }
            }
            catch (Exception ex) { code = 500; body = "{\"ok\":false,\"error\":\"" + JsonEscape(ex.GetType().Name + ": " + ex.Message) + "\"}"; Log("handler err: " + ex.Message); }

            if (code == 200 && body == "") { code = 404; body = "{\"ok\":false,\"error\":\"not found\"}"; }
            string reason = code == 200 ? "OK" : code == 404 ? "Not Found" : code == 400 ? "Bad Request" : code == 500 ? "Internal Server Error" : "Service Unavailable";
            byte[] resp = Encoding.UTF8.GetBytes(body);
            string contentType = path == "/guide" ? "text/plain; charset=utf-8" : "application/json; charset=utf-8";
            string head = "HTTP/1.1 " + code + " " + reason + "\r\n" +
                          "Content-Type: " + contentType + "\r\n" +
                          "Content-Length: " + resp.Length + "\r\n" +
                          "Connection: close\r\n\r\n";
            byte[] hb = Encoding.ASCII.GetBytes(head);
            ns.Write(hb, 0, hb.Length);
            ns.Write(resp, 0, resp.Length);
            ns.Flush();
            Log("req " + code + " " + (control ? "[ctrl]" : "") + logLine);
        }
        catch (Exception ex) { Log("handle err: " + ex.Message); }
        finally { client.Close(); }
    }

    // 启动时从 shot-service.json 加载运行时配置 (设置页写入; 热键类重启生效, 音量/条数此处为初值)
    static void LoadRuntimeSettings()
    {
        try
        {
            string dir = Cfg("capture.dir", "");
            if (!string.IsNullOrWhiteSpace(dir))
            {
                dir = Environment.ExpandEnvironmentVariables(dir);
                if (dir.Length > 2) ShotDir = dir;
            }
            int cm; if (int.TryParse(Cfg("clipboard.max", "50"), out cm) && cm >= 5 && cm <= 500) clipMax = cm;
            int ce; if (int.TryParse(Cfg("clipboard.enabled", "1"), out ce)) clipEnabled = ce == 1 ? 1 : 0;
            clipIgnoreApps = Cfg("clipboard.ignoreApps", "keepass,keepassxc,1password,bitwarden,lastpass,dashlane,enpass,roboform,keeper");
            clipPeers = Cfg("clipboard.peers", "");
            int sp; if (int.TryParse(Cfg("clipboard.syncPush", "0"), out sp)) clipSyncPush = sp == 1 ? 1 : 0;
            int ve; if (int.TryParse(Cfg("volume.enabled", "1"), out ve)) volEnabled = ve == 1 ? 1 : 0;
            int vs; if (int.TryParse(Cfg("volume.step", "2"), out vs) && vs >= 1 && vs <= 20) volStep = vs;
            int vr; if (int.TryParse(Cfg("volume.reverse", "0"), out vr)) volReverse = vr == 1 ? 1 : 0;
            int pe; if (int.TryParse(Cfg("pick.enabled", "1"), out pe)) pickEnabled = pe == 1 ? 1 : 0;
            Log("runtime settings: dir=" + ShotDir + " clipMax=" + clipMax + " clipEnabled=" + clipEnabled +
                " clipIgnore=" + clipIgnoreApps + " peers=[" + clipPeers + "] syncPush=" + clipSyncPush +
                " vol[en=" + volEnabled + " step=" + volStep + " rev=" + volReverse + "]" +
                " pick[en=" + pickEnabled + " ask=" + Cfg("pick.askModel", "GwV4F") + "]");
        }
        catch (Exception ex) { Log("load runtime settings err: " + ex.Message); }
    }

    // 解析热键串 "Ctrl+Alt+S" -> {mods, vk}; 非法返回 null
    static uint[] HotkeyParse(string spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return null;
        try
        {
            uint mods = 0; ushort vk = 0;
            string[] parts = spec.Split('+');
            for (int i = 0; i < parts.Length; i++)
            {
                string k = parts[i].Trim();
                if (k.Length == 0) return null;
                string lk = k.ToLowerInvariant();
                if (lk == "ctrl" || lk == "control") mods |= MOD_CONTROL;
                else if (lk == "shift") mods |= MOD_SHIFT;
                else if (lk == "alt") mods |= MOD_ALT;
                else if (lk == "win") mods |= MOD_WIN;
                else
                {
                    if (i != parts.Length - 1) return null;
                    vk = KeyToVk(lk);
                    if (vk == 0) return null;
                }
            }
            if (vk == 0) return null;
            return new uint[] { mods, vk };
        }
        catch { return null; }
    }

    // 断言写日志监听器: Debug.Assert 失败只落 shot-service.log, 不弹框不挂 UI 线程
    sealed class AssertLogListener : System.Diagnostics.TraceListener
    {
        public override void Write(string message) { Log("ASSERT: " + message); }
        public override void WriteLine(string message) { Log("ASSERT: " + message); }
        public override void Fail(string message, string detailMessage)
        {
            Log("ASSERT FAIL: " + message + (string.IsNullOrEmpty(detailMessage) ? "" : " | " + detailMessage));
        }
    }

    // ==================== 自动提权 (2026-09-07) ====================
    // 起因: 目标机上常有管理员权限运行的应用(WorkBuddy/ZCode 等)。UIPI 会**静默丢弃**普通权限进程
    // 合成的键鼠输入 → 所有 mouse/keyboard 工具返回 ok 却毫无效果(右键菜单不弹/快捷键无反应/点击不换焦点)。
    // 所以本程序必须默认以管理员运行, 否则对管理员窗口等于残废。
    // 体验目标: 完全自动化 —— 用户登录后即以管理员常驻, 新客户装机也不需要任何手工操作。
    //   ① 计划任务已注册 → schtasks /run 静默拉起提权实例, 当前普通实例立即退出 (无 UAC)
    //   ② 任务不存在(首次运行) → runas 提权重启自己(本机 ConsentPromptBehaviorAdmin=0 静默; 客户机弹一次)
    //      提权实例负责注册 ONLOGON 最高权限任务 → 之后永久静默
    //   ③ 任务注册失败 → 退化写注册表 AppCompatFlags\Layers = RUNASADMIN (每次启动请求管理员, 本机仍静默)
    const string TASK_NAME = "WinDesktopHelper";

    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr h, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool GetTokenInformation(IntPtr token, int cls, IntPtr info, int len, out int retLen);
    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "OpenProcess")] static extern IntPtr OpenProcessLimited(uint access, bool inherit, int pid); // EntryPoint 必须显式指定, 否则找 OpenProcessLimited 这个不存在的导出
    [DllImport("kernel32.dll", EntryPoint = "CloseHandle")] static extern bool CloseHandleX(IntPtr h);

    static bool TokenElevated(IntPtr hProc)
    {
        IntPtr t;
        if (!OpenProcessToken(hProc, 0x0008, out t)) return false;
        try
        {
            int e = 0, len = 0;
            IntPtr buf = Marshal.AllocHGlobal(4);
            bool ok = false;
            try { ok = GetTokenInformation(t, 20, buf, 4, out len); if (ok) e = Marshal.ReadInt32(buf); }
            finally { Marshal.FreeHGlobal(buf); }
            return ok && e != 0;
        }
        finally { try { CloseHandleX(t); } catch { } }
    }
    static bool IsElevated()
    {
        try { return TokenElevated(Process.GetCurrentProcess().Handle); } catch { return false; }
    }
    // 判断别的进程是否管理员: 打不开句柄(权限不足/已退出)一律返回 false — 只用来做"已有一个提权实例就别抢"的保守判断
    static bool IsProcessElevated(int pid)
    {
        IntPtr h = IntPtr.Zero;
        try
        {
            h = OpenProcessLimited(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
            if (h == IntPtr.Zero) return false;
            return TokenElevated(h);
        }
        catch { return false; }
        finally { if (h != IntPtr.Zero) try { CloseHandleX(h); } catch { } }
    }

    static bool RunSchtasks(string args, out string outText)
    {
        outText = "";
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", args);
            psi.CreateNoWindow = true; psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
            using (Process p = Process.Start(psi))
            {
                outText = p.StandardOutput.ReadToEnd();
                p.WaitForExit(5000);
                return p.ExitCode == 0;
            }
        }
        catch (Exception ex) { outText = ex.Message; return false; }
    }

    // 中文用户名路径塞进 cmd/.bat 会被 OEM 码页解乱（阿丹 UTF-8 → GBK 解成 闃夸腹）。
    // 能拿到纯 ASCII 的 8.3 短路径就用短路径；拿不到则原样返回（上层应用 Encoding.Default 写 bat）。
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern int GetShortPathNameW(string lpszLongPath, StringBuilder lpszShortPath, int cchBuffer);

    static string PathSafeForCmd(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        bool pureAscii = true;
        foreach (char c in path) { if (c > 127) { pureAscii = false; break; } }
        if (pureAscii) return path;
        try
        {
            var sb = new StringBuilder(512);
            int n = GetShortPathNameW(path, sb, sb.Capacity);
            if (n > 0 && n < sb.Capacity)
            {
                string s = sb.ToString();
                pureAscii = true;
                foreach (char c in s) { if (c > 127) { pureAscii = false; break; } }
                if (pureAscii) return s;
            }
        }
        catch { }
        return path;
    }

    static bool TaskExists() { string o; return RunSchtasks("/query /tn \"" + TASK_NAME + "\"", out o); }
    static bool TaskCreate(string exe)
    {
        string o;
        bool ok = RunSchtasks("/create /tn \"" + TASK_NAME + "\" /tr \"\\\"" + exe + "\\\"\" /sc ONLOGON /rl HIGHEST /f", out o);
        Log("schtasks create -> " + ok + (ok ? "" : (" : " + o.Trim().Replace("\r", " ").Replace("\n", " "))));
        return ok;
    }
    // 兜底: 注册表兼容性层 RUNASADMIN (进程每次启动都会请求管理员, 本机策略=0 时静默)
    static bool MarkRunAsAdmin(string exe)
    {
        try
        {
            using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers"))
            {
                if (k == null) return false;
                k.SetValue(exe, "RUNASADMIN", Microsoft.Win32.RegistryValueKind.String);
                Log("fallback: AppCompatFlags Layers RUNASADMIN set for " + exe);
                return true;
            }
        }
        catch (Exception ex) { Log("MarkRunAsAdmin err: " + ex.Message); return false; }
    }
    static bool RelaunchAsAdmin(string[] args)
    {
        try
        {
            string exe = Process.GetCurrentProcess().MainModule.FileName;
            ProcessStartInfo psi = new ProcessStartInfo(exe);
            psi.UseShellExecute = true;
            psi.Verb = "runas";
            string a = "";
            if (args != null) foreach (string s in args) if (!string.IsNullOrEmpty(s)) a += (a == "" ? "" : " ") + "\"" + s + "\"";
            psi.Arguments = a;
            Process.Start(psi);
            Log("relaunch as admin requested (verb=runas)");
            return true;
        }
        catch (Exception ex) { Log("relaunch as admin failed: " + ex.Message); return false; }
    }

    // 落点窗口回报: mouse_click 坐标点击时报告命中的顶层窗口(process/title/front)
    static string LandJson(IntPtr root, out bool front)
    {
        front = false;
        if (root == IntPtr.Zero) return "{\"process\":\"\",\"title\":\"\",\"front\":false}";
        int pid = 0; GetWindowThreadProcessId(root, out pid);
        string proc = ""; try { proc = Process.GetProcessById(pid).ProcessName; } catch { }
        StringBuilder sb = new StringBuilder(256);
        string title = GetWindowTextW(root, sb, 256) > 0 ? sb.ToString() : "";
        front = root == GetForegroundWindow();
        return "{\"hwnd\":" + root.ToInt64() + ",\"pid\":" + pid + ",\"process\":\"" + JsonEscape(proc) + "\",\"title\":\"" + JsonEscape(title.Length > 60 ? title.Substring(0, 60) : title) + "\",\"front\":" + (front ? "true" : "false") + "}";
    }

    // 输入拦截预检: 目标窗口是管理员权限、而自己是普通权限 → 系统会把合成输入**静默丢掉**,
    // 不检测的话工具会返回 ok 而实际什么都没发生(2026-09-07 实测: 右键开始菜单/Win+X/Alt+F4 全废却全报 ok)
    static string UipiCheck(IntPtr targetHwnd)
    {
        if (IsElevated()) return null;                 // 自己是管理员, 任何窗口都能操作
        if (targetHwnd == IntPtr.Zero) return null;
        int pid = 0;
        try
        {
            GetWindowThreadProcessId(targetHwnd, out pid);
            if (pid <= 0 || pid == Process.GetCurrentProcess().Id) return null;
            if (!IsProcessElevated(pid)) return null;
        }
        catch { return null; }
        return "{\"ok\":false,\"error\":\"uipi blocked: 目标窗口(pid=" + pid + ")以管理员权限运行, 而本程序是普通权限 —— 系统会把合成的键鼠输入静默丢弃(工具会假报 ok 但毫无效果)\"" +
               ",\"fix\":\"以管理员重启 shot-service: 结束进程后从资源管理器运行一次(程序会自动提权), 或命令行 schtasks /run /tn WinDesktopHelper\"" +
               ",\"hint\":\"本程序默认应自动以管理员常驻; 出现本错误说明提权失败(如 UAC 被拒绝)\"}";
    }
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(System.Drawing.Point p);

    [STAThread]
    public static void Main(string[] args)
    {
        // DPI 感知必须最先设: 任何窗口创建之后再设会静默失败 (时好时坏的根源)。
        // 优先 Per-Monitor V2 (不绑定启动时机, 任何时刻启动都按当前显示器真实 DPI 渲染)。
        // (2026-09-07 踩坑: 改为开机计划任务提权启动后, 启动太早, 旧的 SetProcessDPIAware 绑错 DPI,
        //  整个进程所有窗口被系统拉大——托盘菜单/设置窗全都巨大。PMv2 一刀根治)
        try
        {
            if (!SetProcessDpiAwarenessContext(new IntPtr(-4))) throw new InvalidOperationException("pmv2 rejected");
        }
        catch
        {
            try { if (SetProcessDpiAwareness(2) != 0) throw new InvalidOperationException("shcore rejected"); }
            catch { try { SetProcessDPIAware(); } catch { } }
        }

        // 断言不再弹模态框 (服务弹 Debug.Assert 框会挂死整个 UI 线程, 还读不到内容) — 全部改写日志
        try
        {
            System.Diagnostics.Trace.AutoFlush = true;
            System.Diagnostics.Trace.Listeners.Clear();
            System.Diagnostics.Trace.Listeners.Add(new AssertLogListener());
        }
        catch { }
        // 构建指纹: exe 文件的修改时间+大小 = 用户编译时刻。跑的是不是刚编的, 一眼可验 (堵"改了没变化"坑)
        string build = BuildStamp();
        bool allowTray = true, watchMode = false;
        foreach (string a in args)
        {
            string x = (a ?? "").ToLowerInvariant();
            if (x == "-notray") allowTray = false;
            else if (x == "-watch") watchMode = true;
        }

        // ---- 自动提权: 必须以管理员运行, 否则对管理员窗口(WorkBuddy/ZCode 等)的键鼠输入会被 UIPI 静默丢弃 ----
        bool elevated = IsElevated();
        string selfExe = "";
        try { selfExe = Process.GetCurrentProcess().MainModule.FileName; } catch { }
        if (!elevated)
        {
            if (!string.IsNullOrEmpty(selfExe) && TaskExists())
            {
                // 计划任务已注册 → 静默拉起提权实例(无 UAC), 当前普通实例退出
                // 自愈: 若 90s 内已 /run 过却仍是普通权限, 说明任务机制在本机失效(被禁用/组策略限制)
                //        → 自动退化成注册表 RUNASADMIN 再重启(老大给 WorkBuddy/ZCode 提权用的就是这招)
                long last = 0;
                try
                {
                    using (Microsoft.Win32.RegistryKey rk = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\WinDesktopHelper"))
                    { if (rk != null) long.TryParse((rk.GetValue("LastTaskRun") ?? "0").ToString(), out last); }
                }
                catch { }
                long nowTicks = DateTime.Now.Ticks;
                bool ranRecently = last > 0 && (nowTicks - last) < TimeSpan.TicksPerSecond * 90;
                if (!ranRecently)
                {
                    try
                    {
                        using (Microsoft.Win32.RegistryKey rk = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\WinDesktopHelper"))
                        { if (rk != null) rk.SetValue("LastTaskRun", nowTicks.ToString(), Microsoft.Win32.RegistryValueKind.String); }
                    }
                    catch { }
                    Log("not elevated & task exists -> schtasks /run (silent elevate), 本实例退出");
                    string so; RunSchtasks("/run /tn \"" + TASK_NAME + "\"", out so);
                    return;
                }
                Log("schtasks /run 已试过但仍未提权 -> 任务机制失效, 退化 RUNASADMIN 并重启");
                MarkRunAsAdmin(selfExe);
                if (RelaunchAsAdmin(args)) return;
            }
            Log("not elevated & no task -> relaunch as admin (首次一次 UAC; 本机 ConsentPromptBehaviorAdmin=0 静默)");
            if (RelaunchAsAdmin(args)) return;
            Log("WARNING: 提权失败, 降级为普通权限运行 —— 对管理员窗口的键鼠操作会被系统静默丢弃");
        }
        else if (!string.IsNullOrEmpty(selfExe) && !TaskExists())
        {
            // 已提权但任务未注册(首次) → 注册 ONLOGON 最高权限任务, 之后登录即静默管理员常驻; 失败则退化注册表 RUNASADMIN
            if (!TaskCreate(selfExe)) MarkRunAsAdmin(selfExe);
        }

        // 单实例互斥: 已有实例则自动顶替(结束旧进程后接管) — 堵死"忘了 Stop-Process, 新 exe 静默退出,
        // 用户跑的还是旧代码"这个反复踩坑的部署漏洞 (2026-09-05)
        bool createdNew;
        try
        {
            instanceMutex = new Mutex(true, watchMode ? WATCHDOG_MUTEX : MUTEX_NAME, out createdNew);
            if (!createdNew)
            {
                // 已有一个管理员实例在跑、而自己是普通实例 → 别抢(抢了会把提权实例 kill 掉, 反而降级)
                bool otherElevated = false;
                try
                {
                    foreach (Process p in Process.GetProcessesByName("shot-service"))
                    {
                        if (p.Id == Process.GetCurrentProcess().Id) continue;
                        if (IsProcessElevated(p.Id)) { otherElevated = true; break; }
                    }
                }
                catch { }
                if (otherElevated && !elevated) { Log("已有一个管理员实例在运行, 本普通实例退出(不接管, 避免把提权实例顶掉)"); return; }
                Log("another instance running, auto take-over: killing old process (build of old=unknown)");
                try
                {
                    string self = Process.GetCurrentProcess().MainModule.FileName;
                    foreach (Process p in Process.GetProcessesByName("shot-service"))
                    {
                        if (p.Id == Process.GetCurrentProcess().Id) continue;
                        try { p.Kill(); Log("take-over: killed old pid=" + p.Id); } catch (Exception ex2) { Log("take-over: kill pid=" + p.Id + " err: " + ex2.Message); }
                    }
                }
                catch (Exception ex2) { Log("take-over enum err: " + ex2.Message); }
                bool took = false;
                for (int i = 0; i < 50 && !took; i++) // 最多等 5s 让旧进程退出/互斥释放
                {
                    Thread.Sleep(100);
                    try
                    {
                        if (instanceMutex != null) { try { instanceMutex.Dispose(); } catch { } }
                        instanceMutex = new Mutex(true, MUTEX_NAME, out createdNew);
                        took = createdNew;
                    }
                    catch { }
                }
                if (!took)
                {
                    Log("take-over FAILED: old instance still holds mutex, exiting");
                    if (allowTray && !watchMode)
                        MessageBox.Show("检测到旧实例仍在运行且无法自动结束。\n请手动结束 shot-service.exe 后再启动。", "Win Desktop Helper", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                Log("take-over OK: new build " + build + " is now the running instance");
            }
        }
        catch (Exception ex) { Log("mutex err: " + ex.Message); }

        // 全局异常兜底: 托盘常驻程序任何 UI 异常只记日志+气泡, 绝不弹 .NET 崩溃框 (双击复制时序曾触发 ObjectDisposedException)
        try
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) =>
            {
                Log("ui exception (caught): " + e.Exception.GetType().Name + ": " + e.Exception.Message + "\r\n" + e.Exception.StackTrace);
                try { TrayNotify("出错了(已拦截)", e.Exception.Message); } catch { }
            };
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                Exception ex = e.ExceptionObject as Exception;
                Log("fatal exception: " + (ex != null ? ex.GetType().Name + ": " + ex.Message : e.ExceptionObject));
            };
        }
        catch { }

        // DPI 感知已在 Main 最顶设置 (必须在任何窗口创建之前, 见文件头说明)
        // .NET 4.8 默认 TLS1.0, GitHub API 需 TLS1.2 (否则更新检测失败)
        try { System.Net.ServicePointManager.SecurityProtocol = System.Net.SecurityProtocolType.Tls12; } catch { }
        Log("shot-service v" + APP_VERSION + " build=" + build + " session=" + MySession + " pid=" + Process.GetCurrentProcess().Id +
            " mode=" + (watchMode ? "watch" : "service") + (allowTray ? " tray=on" : " tray=off"));
        LoadRuntimeSettings();
        HttpToken = LoadOrCreateHttpToken();
        try { if (!Directory.Exists(ShotDir)) Directory.CreateDirectory(ShotDir); } catch { }

        if (watchMode) { RunWatch(); return; }    // 自愈守护 (替代 shot-watcher.exe)
        EnsureWatchdog();   // 拉起 -watch 看门狗(崩溃自愈常驻); 已在跑则跳过
        SyncDisplayVersion(); // 同步"应用和功能"里的显示版本 (自更新/覆盖 exe 不重跑安装器, 元数据会停在首次安装的版本)

        Thread srv = new Thread(new ThreadStart(ServerLoop));
        srv.IsBackground = true;
        srv.Start();

        // 鼠标钩子独立线程 (拖卡根治): 回调在专用线程消息循环执行, 与截图遮罩 UI 线程彻底解耦
        try
        {
            Thread hookT = new Thread(new ThreadStart(InstallMouseHook));
            hookT.IsBackground = true;
            hookT.Start();
            Log("mouse hook thread started");
            PickInit(); // 划词悬浮球(豆包替代): 专属 STA 线程, 剪贴板取词需要 STA
        }
        catch (Exception ex) { Log("mouse hook thread err: " + ex.Message); }

        // 热键窗 (UI 线程): 剪贴板历史热键 + 区域/全屏截图热键
        try
        {
            Thread volT = new Thread(new ThreadStart(delegate
            {
                try
                {
                    // 🔴 本线程自己的 WinForms 异常模式: 新线程默认 ThrowException = 未处理异常弹 .NET 崩溃框杀进程
                    // (19:24 DrawLines 崩溃/本次 NRE 崩溃都死在这: overlay 跑本线程, 兜底没覆盖)
                    // 设成 CatchException 后, 本线程 UI 异常走全局 Application.ThreadException (只记日志+气球, 不杀进程)
                    Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                    HotkeyForm hk = new HotkeyForm();
                    hkForm = hk;
                    hk.CreateControl();
                    RegisterClipHotkey(hk.Handle);
                    RegisterShotHotkeys(hk.Handle);
                    Application.Run(hk);
                }
                catch (Exception ex) { Log("hotkey form err: " + ex.Message); Application.Run(); }
            }));
            volT.SetApartmentState(ApartmentState.STA);
            volT.IsBackground = true;
            volT.Start();
            Log("hotkey thread started");
        }
        catch (Exception ex) { Log("hotkey thread err: " + ex.Message); }

        // 剪贴板历史监听: 独立 STA 线程轮询(Clipboard 需 STA); 先加载持久化历史
        try
        {
            LoadClipHistory();
            Thread clipT = new Thread(new ThreadStart(ClipWatcherLoop));
            clipT.SetApartmentState(ApartmentState.STA);
            clipT.IsBackground = true;
            clipT.Start();
            OcrWarmup(); // X2: 后台预热, 首次 /ocr 不再冷启动超时
            Log("clipboard watcher started");
        }
        catch (Exception ex) { Log("clip watcher thread err: " + ex.Message); }

        if (allowTray)
        {
            try { InitTray(); } catch (Exception ex) { Log("InitTray FAILED (服务继续可用, 只是没托盘): " + ex.Message); }
            Thread upChk = new Thread(new ThreadStart(CheckUpdateSilent));
            upChk.IsBackground = true;
            upChk.Start();
            Application.Run();
        }
        else { while (true) Thread.Sleep(60000); }
    }

    // 🔴 HTTP token (2026-10-19 鉴权): 回环来源非豁免端点必须带 X-WDH-Token / ?token=。
    // 文件放 %LOCALAPPDATA%\win-desktop-helper\http-token (用户目录 NTFS ACL 天然仅当前用户可读);
    // 首次启动生成 (32 hex), 之后复用 —— bridge / 自测 curl 读它带 token, 网页 JS 读不到 = CSRF 被挡。
    static string HttpToken = "";
    static string LoadOrCreateHttpToken()
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "win-desktop-helper");
            string fp = Path.Combine(dir, "http-token");
            if (File.Exists(fp))
            {
                string t = File.ReadAllText(fp).Trim();
                if (t.Length >= 16) return t;
            }
            Directory.CreateDirectory(dir);
            string nt = Guid.NewGuid().ToString("N"); // 32 hex
            File.WriteAllText(fp, nt);
            try { File.WriteAllText(fp + ".howto", "HTTP 鉴权 token: 请求带 X-WDH-Token 头或 ?token= (豁免: /health /img/* /pick-*)\r\n"); } catch { }
            Log("http token generated -> " + fp);
            return nt;
        }
        catch (Exception ex) { Log("token load err: " + ex.Message); return ""; } // 空 token = 校验必然失败? 不: 空串放行会让鉴权形同虚设
    }

    static void ServerLoop()
    {
        TcpListener listener = null;
        try
        {
            // 绑 0.0.0.0: 跨机同步(peers)要能从 Tailscale/局域网连进来; 以前只绑 Loopback 别的机器连不上
            listener = new TcpListener(IPAddress.Any, PORT);
            listener.Start();
            Log("listening on 0.0.0.0:" + PORT);
        }
        catch (Exception ex) { Log("listen failed: " + ex.Message); return; }
        while (true)
        {
            try
            {
                TcpClient c = listener.AcceptTcpClient();
                Thread t = new Thread(new ParameterizedThreadStart(delegate(object o) { Handle((TcpClient)o); }));
                t.IsBackground = true;
                t.Start(c);
            }
            catch (Exception ex) { Log("accept err: " + ex.Message); Thread.Sleep(500); }
        }
    }

    // ---- 更新检测 / 项目主页 ----
    // 最新版本: 请求 releases/latest 的 302 重定向, 从 Location 尾部取 tag (vX.Y.Z) — 零 API 调用零限流
    static string LatestVersion()
    {
        try
        {
            var req = (HttpWebRequest)WebRequest.Create(LATEST_URL);
            req.UserAgent = "win-desktop-helper/" + APP_VERSION;
            req.AllowAutoRedirect = false;
            req.Timeout = 30000;
            using (var resp = (HttpWebResponse)req.GetResponse())
            {
                string loc = resp.Headers["Location"];
                if (!string.IsNullOrEmpty(loc))
                {
                    string tag = loc.TrimEnd('/');
                    int i = tag.LastIndexOf('/');
                    if (i >= 0 && i < tag.Length - 1) return tag.Substring(i + 1);
                }
            }
        }
        catch (Exception ex) { Log("update check err: " + ex.Message); }
        return null;
    }

    static bool IsNewerVersion(string remote)
    {
        string r = (remote ?? "").TrimStart('v', 'V');
        string[] rp = r.Split('.');
        string[] lp = APP_VERSION.Split('.');
        for (int i = 0; i < Math.Max(rp.Length, lp.Length); i++)
        {
            int rv = 0, lv = 0;
            if (i < rp.Length) int.TryParse(rp[i], out rv);
            if (i < lp.Length) int.TryParse(lp[i], out lv);
            if (rv != lv) return rv > lv;
        }
        return false;
    }

    // 启动时静默检查: 有新版 → 自动静默更新
    static void CheckUpdateSilent()
    {
        string v = LatestVersion();
        if (v != null && IsNewerVersion(v))
        {
            try { TrayIcon.ShowBalloonTip(6000, "发现新版本 v" + v.TrimStart('v', 'V'), "正在自动静默更新，完成后自动恢复...", ToolTipIcon.Info); } catch { }
            Thread.Sleep(2500);
            DoUpdateSilent();
        }
    }

    // 自动静默更新: 下载最新 setup, 用独立(detached)安装器替换自身并拉起新版。
    // 历史坑(几十个版本更新抽风根因): 旧实现让安装器 PrepareToInstall 用 taskkill /IM shot-service.exe /F /T 杀自身,
    //   但安装器是 shot-service 的子进程, /T 把整棵树(含安装器自己)一起杀 -> exe 永远替换不完 -> 死循环直到进程丢失。
    //   修复(双层):
    //   1) setup.iss 去掉 /T, 只杀 shot-service.exe 本体, 不再误杀安装器;
    //   2) 本函数: 下载后退出自身释放 exe 文件锁, 经由 cmd start 拉起 detached 安装器(不属于本进程树, 绝不会被误杀),
    //      安装器替换 exe 后由 iss [Run] 拉起新版; 并加 30 分钟失败冷却, 杜绝自动重试风暴。
    static int updatingFlag = 0; // 防重入(启动自动检查与手动触发可能并发)
    static DateTime ReadUpdateGuard()
    {
        try
        {
            string f = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wdh-update-guard.txt");
            if (File.Exists(f)) { long t; if (long.TryParse(File.ReadAllText(f).Trim(), out t)) return new DateTime(t, DateTimeKind.Utc); }
        }
        catch { }
        return DateTime.MinValue;
    }
    static void WriteUpdateGuard()
    {
        try
        {
            string f = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wdh-update-guard.txt");
            File.WriteAllText(f, DateTime.UtcNow.Ticks.ToString());
        }
        catch { }
    }
    static void DoUpdateSilent(bool isManual = false)
    {
        if (Interlocked.Exchange(ref updatingFlag, 1) == 1) return;
        try
        {
            string v = LatestVersion();
            if (string.IsNullOrEmpty(v)) { Log("update: latest lookup failed, skip"); return; }
            if (!IsNewerVersion(v)) { Log("update: already latest (" + APP_VERSION + "), skip"); return; } // 已最新不重装
            // 失败冷却: 自动更新近 30 分钟内已尝试过且仍不是新版 -> 不再自动重试, 避免死循环 (手动点击不受限)
            if (!isManual && (DateTime.UtcNow - ReadUpdateGuard()).TotalMinutes < 30)
            {
                Log("update: cooldown active, skip auto retry (use tray menu /update to force)"); return;
            }
            WriteUpdateGuard(); // 记录本次尝试, 即便失败也进入冷却, 防止刷屏式重试
            string ver = v.TrimStart('v', 'V');
            // 直链拼装: 文件名带版本号是发布约定 (setup.iss OutputBaseFilename=win-desktop-helper-setup-X.Y.Z)
            string url = REPO_URL + "/releases/download/" + v + "/win-desktop-helper-setup-" + ver + ".exe";
            string tmp = Path.Combine(Path.GetTempPath(), "wdh-update-setup.exe");
            using (var wc = new WebClient())
            {
                wc.Headers.Add("User-Agent", "win-desktop-helper/" + APP_VERSION);
                wc.DownloadFile(url, tmp); // 直链普通 HTTPS, 跟随 CDN 302, 无认证无 API 限流
            }
            string dir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            // 独立安装器脚本: 等文件锁释放 -> 静默安装(替换 exe) -> 自删。
            // 安装器由 cmd start 拉起, 不属于本进程树, 绝不会被 PrepareToInstall 的 taskkill 误杀; 替换完由 iss [Run] 拉起新版。
            // 【严重编码坑 2026-09-11】File.WriteAllText 默认 UTF-8；中文用户名路径写入 .bat 后，
            // cmd.exe 按系统 OEM/ANSI 码页(中文 Windows=GBK)读文件 → "阿丹" 变成 "闃夸腹"，
            // 安装器收到 /DIR=C:\Users\闃夸腹\... 会【新建乱码目录】。
            // 修法: ① 路径尽量转 8.3 纯 ASCII 短路径 ② bat 必须用 Encoding.Default 写(与 cmd 同码页)。
            string dirCmd = PathSafeForCmd(dir);
            string insCmd = PathSafeForCmd(tmp);
            string bat = Path.Combine(Path.GetTempPath(), "wdh-update-" + DateTime.Now.Ticks.ToString("x") + ".bat");
            var sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine("timeout /t 3 /nobreak >nul 2>&1");
            sb.AppendLine("taskkill /F /IM shot-service.exe >nul 2>&1");
            sb.AppendLine("set \"INS=" + insCmd + "\"");
            sb.AppendLine("set \"DIR=" + dirCmd + "\"");
            sb.AppendLine("start \"\" /wait \"%INS%\" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /DIR=\"%DIR%\"");
            sb.AppendLine("del /f /q \"%~f0\" >nul 2>&1");
            File.WriteAllText(bat, sb.ToString(), Encoding.Default);
            try { foreach (var p in Process.GetProcessesByName("shot-watcher")) { try { p.Kill(); } catch { } } } catch { }
            Process.Start(new ProcessStartInfo("cmd.exe", "/c \"" + bat + "\"") { CreateNoWindow = true, UseShellExecute = false });
            Log("update: self-updater launched (detached installer -> " + dir + (dirCmd != dir ? " via short " + dirCmd : "") + "), exiting self to release file lock");
            Thread.Sleep(500);
            Environment.Exit(0); // 退出自身释放 exe 锁, 安装器才能替换; 新版由 iss [Run] 拉起
        }
        catch (Exception ex) { Log("update err: " + ex.Message); }
        finally { Interlocked.Exchange(ref updatingFlag, 0); }
    }

    // 同步"应用和功能/程序和功能"列表里显示的版本号。
    // 根因: DisplayName/DisplayVersion 是 Inno Setup 安装器【首次安装】时写进 HKCU\...\Uninstall\{GUID}_is1 的;
    //   之后无论自更新、手工覆盖 exe、还是远程部署, 都只替换 shot-service.exe 而不重跑安装器,
    //   于是列表永远停在首次安装的版本 (2026-10-23 实测: 程序 0.0.28, 列表显示 0.0.21)。
    // 做法: 启动即自愈 —— 遍历卸载键, 按 DisplayName 认出自己, 版本不一致才写; 一致则零写入, 幂等。
    static void SyncDisplayVersion()
    {
        try
        {
            using (Microsoft.Win32.RegistryKey root = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", true))
            {
                if (root == null) return;
                foreach (string sub in root.GetSubKeyNames())
                {
                    using (Microsoft.Win32.RegistryKey k = root.OpenSubKey(sub, true))
                    {
                        if (k == null) continue;
                        string dn = k.GetValue("DisplayName") as string;
                        if (string.IsNullOrEmpty(dn) || dn.IndexOf("Win Desktop Helper", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        string dv = k.GetValue("DisplayVersion") as string;
                        string want = "Win Desktop Helper version " + APP_VERSION;
                        if (string.Equals(dv, APP_VERSION, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(dn, want, StringComparison.Ordinal)) return; // 已一致, 不动
                        k.SetValue("DisplayVersion", APP_VERSION, Microsoft.Win32.RegistryValueKind.String);
                        k.SetValue("DisplayName", want, Microsoft.Win32.RegistryValueKind.String);
                        Log("sync display version: " + (dv ?? "(null)") + " -> " + APP_VERSION + " (key " + sub + ")");
                        return;
                    }
                }
            }
        }
        catch (Exception ex) { Log("sync display version err: " + ex.Message); }
    }

    // ---- 模式: -watch 自愈守护 (替代独立 shot-watcher.exe) ----
    static bool ServiceAlive()
    {
        try { using (TcpClient c = new TcpClient("127.0.0.1", PORT)) { return true; } }
        catch { }
        return false;
    }

    // 更新锁: 部署/自更新期间存在, 看门狗见锁即跳过拉起, 绝不挡覆盖
    static bool UpdatingLocked()
    {
        try { return File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "updating.lock")); }
        catch { return false; }
    }

    // service 模式启动后拉起看门狗常驻(同会话); 已存在则跳过。看门狗互持有 WATCHDOG_MUTEX 保证单例
    static void EnsureWatchdog()
    {
        try
        {
            bool created;
            using (new Mutex(true, WATCHDOG_MUTEX, out created)) { }
            if (!created) return;   // 看门狗已在跑, 不重复拉
            var psi = new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, "-watch");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            Process.Start(psi);
            Log("watchdog: launched -watch child");
        }
        catch (Exception ex) { Log("watchdog launch err: " + ex.Message); }
    }

    static void RunWatch()
    {
        DateTime last = DateTime.MinValue;
        while (true)
        {
            if (UpdatingLocked()) { Thread.Sleep(5000); continue; }   // 更新中: 不打扰, 不拉起
            if (!ServiceAlive() && (DateTime.Now - last).TotalMilliseconds > 15000)
            {
                try { Process.Start(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "shot-service.exe")); last = DateTime.Now; Log("watch: relaunch shot-service"); }
                catch (Exception ex) { Log("watch relaunch fail: " + ex.Message); }
            }
            Thread.Sleep(30000);
        }
    }

    // ---- 模式: -mcp MCP stdio server (与 mcp-bridge.js 等价, 一个 exe 内置, 无需 node) ----
    // winexe 无控制台, .NET Console 不可用 → 用原生句柄读写 stdin/stdout
    [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int nStdHandle); // -10=stdin -11=stdout
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool ReadFile(IntPtr h, byte[] buf, uint n, out uint read, IntPtr ov);
    [DllImport("kernel32.dll")] static extern bool WriteFile(IntPtr h, byte[] buf, uint n, out uint written, IntPtr ov);

    static string McpParam(Dictionary<string, object> a, string key) { object v; return (a != null && a.TryGetValue(key, out v) && v != null) ? v.ToString() : ""; }
    static int McpParamInt(Dictionary<string, object> a, string key) { int n; int.TryParse(McpParam(a, key), out n); return n; }

    static void RunMcp()
    {
        IntPtr hIn = GetStdHandle(-10), hOut = GetStdHandle(-11);
        byte[] buf = new byte[65536];
        StringBuilder pending = new StringBuilder();
        bool skillRead = false;
        while (true)
        {
            uint read;
            if (!ReadFile(hIn, buf, (uint)buf.Length, out read, IntPtr.Zero) || read == 0) break;
            pending.Append(Encoding.UTF8.GetString(buf, 0, (int)read));
            string s = pending.ToString();
            pending.Clear();
            int nl;
            while ((nl = s.IndexOf('\n')) >= 0)
            {
                string line = s.Substring(0, nl).TrimEnd('\r');
                s = s.Substring(nl + 1);
                if (line.Trim().Length == 0) continue;
                string resp = McpHandle(line, ref skillRead);
                if (resp != null)
                {
                    byte[] ob = Encoding.UTF8.GetBytes(resp + "\n");
                    uint w; WriteFile(hOut, ob, (uint)ob.Length, out w, IntPtr.Zero);
                }
            }
            pending.Append(s);
        }
    }

    static string McpHandle(string line, ref bool skillRead)
    {
        try
        {
            var ser = new System.Web.Script.Serialization.JavaScriptSerializer();
            var msg = ser.Deserialize<Dictionary<string, object>>(line);
            object idObj; msg.TryGetValue("id", out idObj);
            // 2026-10-22 修两处: ① initialize 响应原本少一个收尾 } (根对象没闭合——stdio 模式从未被真用过所以没暴露);
            // ② id 兼容字符串型 (手机端客户端可能发 "id":"xxx"), 数字型保持裸值
            string idJson;
            if (idObj == null) idJson = "null";
            else if (idObj is int || idObj is long || idObj is double || idObj is decimal) idJson = idObj.ToString();
            else idJson = "\"" + JsonEscape(idObj.ToString()) + "\"";
            string method = msg.ContainsKey("method") ? msg["method"].ToString() : "";
            Dictionary<string, object> prms = (msg.ContainsKey("params") && msg["params"] is Dictionary<string, object>)
                ? (Dictionary<string, object>)msg["params"] : new Dictionary<string, object>();

            if (method == "initialize")
                return "{\"jsonrpc\":\"2.0\",\"id\":" + idJson + ",\"result\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{\"tools\":{\"listChanged\":false}},\"serverInfo\":{\"name\":\"win-desktop-helper\",\"version\":\"" + APP_VERSION + "\"}}}";
            if (method == "ping") return "{\"jsonrpc\":\"2.0\",\"id\":" + idJson + ",\"result\":{}}";
            if (method == "notifications/initialized" || method == "notifications/cancelled") return null;
            if (method == "tools/list")
                return "{\"jsonrpc\":\"2.0\",\"id\":" + idJson + ",\"result\":{\"tools\":" + McpToolsJson() + "}}";
            if (method == "tools/call")
            {
                string name = prms.ContainsKey("name") ? prms["name"].ToString() : "";
                Dictionary<string, object> args = (prms.ContainsKey("arguments") && prms["arguments"] is Dictionary<string, object>)
                    ? (Dictionary<string, object>)prms["arguments"] : new Dictionary<string, object>();
                return "{\"jsonrpc\":\"2.0\",\"id\":" + idJson + ",\"result\":" + McpCall(name, args, ref skillRead) + "}";
            }
            return "{\"jsonrpc\":\"2.0\",\"id\":" + idJson + ",\"error\":{\"code\":-32601,\"message\":\"method not found\"}}";
        }
        catch (Exception ex) { Log("mcp parse err: " + ex.Message); return null; }
    }

    static string McpText(string s, bool isError) { return "{\"content\":[{\"type\":\"text\",\"text\":\"" + JsonEscape(s) + "\"}],\"isError\":" + (isError ? "true" : "false") + "}"; }

    // 2026-10-22: HTTP /mcp 用的进程级"已读手册"状态（stdio 模式是每会话局部 ref，HTTP 无连接会话）
    static bool mcpHttpSkillRead = false;

    // 文本 + 可选图片本体（<8MB）——对齐 mcp-bridge.js 的行为：本地路径对远程客户端（手机）不可读，
    // 截图类工具必须把 PNG 塞进 MCP image content 才有用
    static string McpContent(string s, string imgFile, bool isError)
    {
        string img = "";
        try
        {
            if (imgFile != null && imgFile.Length > 0)
            {
                FileInfo fi = new FileInfo(imgFile);
                if (fi.Exists && fi.Length < 8L * 1024 * 1024)
                {
                    string mime = imgFile.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || imgFile.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ? "image/jpeg"
                        : imgFile.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) ? "image/webp"
                        : imgFile.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) ? "image/gif"
                        : imgFile.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase) ? "image/bmp"
                        : "image/png";
                    img = ",{\"type\":\"image\",\"data\":\"" + Convert.ToBase64String(File.ReadAllBytes(imgFile)) + "\",\"mimeType\":\"" + mime + "\"}";
                }
            }
        }
        catch (Exception ex) { Log("mcp img embed err: " + ex.Message); }
        return "{\"content\":[{\"type\":\"text\",\"text\":\"" + JsonEscape(s) + "\"}" + img + "],\"isError\":" + (isError ? "true" : "false") + "}";
    }

    // ---- 2026-10-22 远程文件/命令工具的公共件 ----
    // 审计: delete/覆盖类必须记账。时间在 Log 前缀里, 这里补 操作+来源客户端+明细
    static string mcpLastClient = "local";
    static void FileAudit(string op, string detail) { Log("AUDIT[" + op + "] client=" + mcpLastClient + " " + detail); }

    // MCP 布尔参数兼容: JSON true / "true" / "1" 都算开
    static bool McpFlag(Dictionary<string, object> a, string key)
    {
        object v; if (a == null || !a.TryGetValue(key, out v) || v == null) return false;
        if (v is bool) return (bool)v;
        string s = v.ToString();
        return s == "1" || s.Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    static Encoding TextEnc(string name)
    {
        if (name == "" || name == "utf-8" || name == "utf8") return Encoding.UTF8;
        try { return Encoding.GetEncoding(name); } catch { return Encoding.UTF8; }
    }

    // 隐藏窗口跑子进程, 异步收 stdout/stderr(防死锁), 超时杀整棵进程树, 返回 exit code
    static int RunProc(string exe, string args, string cwd, System.Text.StringBuilder so, System.Text.StringBuilder se,
                       int timeoutMs, int capChars, string encName, out bool timedOut)
    {
        timedOut = false;
        Encoding oe;
        try { oe = (encName == "" || encName == "gbk") ? Encoding.GetEncoding(936) : TextEnc(encName); } catch { oe = Encoding.GetEncoding(936); }
        var psi = new ProcessStartInfo();
        psi.FileName = exe; psi.Arguments = args; psi.WorkingDirectory = cwd;
        psi.UseShellExecute = false; psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
        psi.StandardOutputEncoding = oe; psi.StandardErrorEncoding = oe;
        var p = new Process(); p.StartInfo = psi;
        p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null && so.Length < capChars) so.AppendLine(e.Data); };
        p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null && se.Length < capChars) se.AppendLine(e.Data); };
        p.Start();
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        if (!p.WaitForExit(timeoutMs))
        {
            timedOut = true;
            try { Process.Start(new ProcessStartInfo("taskkill.exe", "/PID " + p.Id + " /T /F") { UseShellExecute = false, CreateNoWindow = true }); }
            catch { try { p.Kill(); } catch { } }
            try { p.WaitForExit(3000); } catch { }
        }
        else
        {
            p.WaitForExit(); // 无参重载: 等 async 输出管线排干, 否则 stdout/stderr 会丢 (.NET 经典坑)
        }
        int code = 0; try { code = p.ExitCode; } catch { }
        try { p.Dispose(); } catch { }
        return code;
    }

    // nssm 服务名单: 注册表里 ImagePath 含 nssm.exe 的服务 (需管理员, 本服务默认提权)
    static List<string> NssmServiceNames()
    {
        var names = new List<string>();
        try
        {
            var rk = Microsoft.Win32.Registry.LocalMachine.OpenSubKey("SYSTEM\\CurrentControlSet\\Services");
            if (rk == null) return names;
            foreach (string sub in rk.GetSubKeyNames())
            {
                try
                {
                    var sk = rk.OpenSubKey(sub);
                    if (sk == null) continue;
                    object ip = sk.GetValue("ImagePath");
                    if (ip != null && ip.ToString().ToLower().IndexOf("nssm") >= 0) names.Add(sub);
                    sk.Close();
                }
                catch { }
            }
            rk.Close();
        }
        catch { }
        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names;
    }

    // 目录递归复制 (file_op copy 用)
    static void DirCopy(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string f in Directory.GetFiles(src)) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
        foreach (string d in Directory.GetDirectories(src)) DirCopy(d, Path.Combine(dst, Path.GetFileName(d)));
    }

    static string McpCall(string name, Dictionary<string, object> a, ref bool skillRead)
    {
        if (name == "get_skill")
        {
            skillRead = true;
            string fp = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SKILL.md");
            string txt = File.Exists(fp) ? File.ReadAllText(fp, Encoding.UTF8) : "(SKILL.md 缺失，无法读取操作手册)";
            return McpText(txt + "\n\n—— 请遵守以上 SKILL 纪律。执行中若踩坑，务必用 update_skill 把经验写回 SKILL.md（全体 agent 共享），不要只写进自己的记忆。", false);
        }
        if (name == "update_skill")
        {
            try
            {
                string fp = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SKILL.md");
                string t = McpParam(a, "title"); if (t == "") t = "经验补充";
                File.AppendAllText(fp, "\n## " + t + "\n\n" + McpParam(a, "entry") + "\n", Encoding.UTF8);
                return McpText("已写入共享 SKILL.md: " + fp, false);
            }
            catch (Exception ex) { return McpText("写入失败: " + ex.Message, true); }
        }
        if (!skillRead) return McpText("⚠️ 本服务强制要求：首次操作前必须先调用 get_skill 获取 SKILL 操作手册与安全纪律。请先调用 get_skill 再重试。踩坑后用 update_skill 写回共享 SKILL.md。", true);
        try
        {
            switch (name)
            {
                case "screen_capture":
                {
                    Rectangle r = VirtualScreen();
                    if (McpParam(a, "screen") != "") { int idx = McpParamInt(a, "screen"); if (idx >= 0 && idx < Screen.AllScreens.Length) r = Screen.AllScreens[idx].Bounds; }
                    else if (McpParam(a, "x") != "" && McpParam(a, "y") != "" && McpParam(a, "w") != "" && McpParam(a, "h") != "") r = new Rectangle(McpParamInt(a, "x"), McpParamInt(a, "y"), McpParamInt(a, "w"), McpParamInt(a, "h"));
                    else if (McpParam(a, "window") != "")
                    {
                        IntPtr h = FindWindowByTitle(McpParam(a, "window"));
                        if (h == IntPtr.Zero) return McpText("{\"ok\":false,\"error\":\"window not found\"}", true);
                        RECT rc; GetWindowRect(h, out rc); r = new Rectangle(rc.Left, rc.Top, rc.Right - rc.Left, rc.Bottom - rc.Top);
                    }
                    string fp = McpParam(a, "axes") == "1" ? DoShotAxes(r) : DoShot(r);
                    FileInfo fi = new FileInfo(fp);
                    // 2026-10-22 P0-2: 帧时间戳 — 调用方核对 frame_ts 可发现拿到的是旧帧
                    string frameMeta = ",\"frame_ts\":\"" + FrameTsFrom(fp) + "\",\"via\":\"crop\"";
                    // 2026-10-22: 远程客户端（手机）读不到本地路径，把图本体一起返回（image=0 只给路径）
                    if (McpParam(a, "image") == "0")
                        return McpText("{\"ok\":true,\"file\":\"" + JsonEscape(fp) + "\",\"width\":" + r.Width + ",\"height\":" + r.Height + ",\"bytes\":" + fi.Length + frameMeta + (McpParam(a, "axes") == "1" ? ",\"axes\":true,\"origin\":{\"x\":" + r.X + ",\"y\":" + r.Y + "}" : "") + "}", false);
                    return McpContent("{\"ok\":true,\"file\":\"" + JsonEscape(fp) + "\",\"width\":" + r.Width + ",\"height\":" + r.Height + ",\"bytes\":" + fi.Length + frameMeta + (McpParam(a, "axes") == "1" ? ",\"axes\":true,\"origin\":{\"x\":" + r.X + ",\"y\":" + r.Y + "}" : "") + "}", fp, false);
                }
                case "window_info":
                {
                    string wj = WindowJsonByTitle(McpParam(a, "title"), McpParam(a, "process"));
                    return wj == null ? McpText("{\"ok\":false,\"error\":\"window not found\"}", true) : McpText(wj, false);
                }
                case "active_window": return McpText(ActiveWindowJson(), false);
                case "monitors": return McpText(MonitorsJson(), false);
                case "mouse_move": { int x = McpParamInt(a, "x"), y = McpParamInt(a, "y"); MouseMove(x, y); return McpText("{\"ok\":true,\"x\":" + x + ",\"y\":" + y + "}", false); }
                case "mouse_click":
                {
                    string button = McpParam(a, "button"); if (button == "") button = "left";
                    bool dbl = McpParam(a, "double") == "1";
                    bool triple = McpParam(a, "triple") == "1";
                    string mods = McpParam(a, "mods");
                    if (McpParam(a, "x") != "" && McpParam(a, "y") != "") MouseMove(McpParamInt(a, "x"), McpParamInt(a, "y"));
                    // 2026-10-22 P0-1: 效果校验 — 点击后屏幕零变化 → warning, 不许再静默报 ok
                    Rectangle efxR = CursorRegion(140);
                    Bitmap efxBefore = McpParam(a, "check") == "0" ? null : CaptureRect(efxR);
                    int holdMs = 30; if (McpParam(a, "hold_ms") != "") { int hh = McpParamInt(a, "hold_ms"); if (hh >= 0 && hh <= 2000) holdMs = hh; } // P1-4
                    byte[] mvks = ModsVks(mods);
                    foreach (byte vk in mvks) keybd_event(vk, 0, 0, UIntPtr.Zero);
                    MouseClick(button, triple ? 3 : (dbl ? 2 : 1), holdMs);
                    for (int i = mvks.Length - 1; i >= 0; i--) keybd_event(mvks[i], 0, 2, UIntPtr.Zero);
                    string efx = EffectCheckJson(efxBefore, efxR, 300);
                    return McpText("{\"ok\":true,\"button\":\"" + button + "\"" + (dbl ? ",\"double\":true" : "") + (triple ? ",\"triple\":true" : "") + (mods != "" ? ",\"mods\":\"" + JsonEscape(mods) + "\"" : "") + (McpParam(a, "hold_ms") != "" ? ",\"holdMs\":" + holdMs : "") + efx + "}", false);
                }
                case "mouse_scroll":
                {
                    int d = McpParamInt(a, "delta");
                    string mx = McpParam(a, "x"), my = McpParam(a, "y");
                    if (mx != "" && my != "") MouseMove(int.Parse(mx), int.Parse(my));
                    // 2026-10-22 P1-3: 滚轮被吞自动降级 PgUp/PgDn, 返回真实滚动结论
                    string scrollEfx = McpParam(a, "check") == "0" ? null : MouseScrollChecked(d);
                    if (scrollEfx == null) return McpText("{\"ok\":true,\"delta\":" + d + (mx != "" ? ",\"x\":" + mx + ",\"y\":" + my : "") + ",\"method\":\"wheel\",\"scrolled\":\"unchecked\"}", false);
                    return McpText("{\"ok\":true,\"delta\":" + d + (mx != "" ? ",\"x\":" + mx + ",\"y\":" + my : "") + scrollEfx + "}", false);
                }
                case "keyboard_type":
                {
                    string t = McpParam(a, "text"); int mnl = 0; foreach (char cc in t) if (cc == '\n') mnl++;
                    Rectangle efxR = InputCheckRegion();
                    Bitmap efxBefore = (t.Length == 0 || McpParam(a, "check") == "0") ? null : CaptureRect(efxR);
                    TypeText(t, McpParam(a, "nl"));
                    string efx = EffectCheckJson(efxBefore, efxR, 300);
                    return McpText("{\"ok\":true,\"chars\":" + t.Length + ",\"newlines\":" + mnl + ",\"front\":" + FrontBriefJson() + efx + "}", false);
                }
                case "keyboard_press":
                {
                    string k = McpParam(a, "keys");
                    Rectangle efxR = InputCheckRegion();
                    Bitmap efxBefore = McpParam(a, "check") == "0" ? null : CaptureRect(efxR);
                    PressCombo(k);
                    string efx = EffectCheckJson(efxBefore, efxR, 300);
                    return McpText("{\"ok\":true,\"keys\":\"" + JsonEscape(k) + "\"" + efx + "}", false);
                }
                case "input_probe": return McpText(InputProbe(), false);
                case "app_run":
                {
                    int waitMs = 0; int.TryParse(McpParam(a, "wait"), out waitMs);
                    return McpText(AppRun(McpParam(a, "path"), McpParam(a, "args"), waitMs, McpParam(a, "process")), false);
                }
                case "app_restore":
                {
                    long rh2 = 0; int rw2 = 0;
                    long.TryParse(McpParam(a, "hwnd"), out rh2);
                    int.TryParse(McpParam(a, "wait"), out rw2);
                    return McpText(AppRestore(McpParam(a, "process"), McpParam(a, "title"), rh2, McpParam(a, "snap"), rw2), false);
                }
                case "taskbar_volume":
                {
                    // 任务栏滚轮调音量: enabled=0|1(开关) step=音量步进 reverse=1 反向; 不带参会查询状态
                    if (McpParam(a, "enabled") == "0" || McpParam(a, "enabled") == "1") volEnabled = McpParam(a, "enabled") == "1" ? 1 : 0;
                    if (McpParam(a, "step") != "") { int v; if (int.TryParse(McpParam(a, "step"), out v) && v >= 1 && v <= 20) volStep = v; }
                    if (McpParam(a, "reverse") == "1") volReverse = 1;
                    if (McpParam(a, "reverse") == "0") volReverse = 0;
                    return McpText("{\"ok\":true,\"enabled\":" + volEnabled + ",\"reverse\":" + volReverse + ",\"step\":" + volStep + ",\"taskbarWnds\":" + taskbarWnds.Length + "}", false);
                }
                case "pick_config":
                {
                    // 划词悬浮球: enabled=0|1 开关(立即生效); askEndpoint/askKey/askModel 改「问AI」后端; askPrompt 附加提示词; 不带参=查询
                    // 写回 shot-service.json 持久化(设置页同步可见)。任一参数留空=不改动该项
                    int pen = -1; string ev = McpParam(a, "enabled");
                    if (ev == "0") pen = 0; else if (ev == "1") pen = 1;
                    return McpText(PickConfig(pen, McpParam(a, "askEndpoint"), McpParam(a, "askKey"), McpParam(a, "askModel"), McpParam(a, "askPrompt"), 1), false);
                }
                case "find_text": return McpText(FindTextOnScreen(McpParam(a, "text"),
                    McpParamInt(a, "x"), McpParamInt(a, "y"), McpParamInt(a, "w"), McpParamInt(a, "h")), false);
                case "ocr_image": return McpText(OcrFile(McpParam(a, "path"), McpParamInt(a, "wait")), false);
                case "pin_image":
                {
                    int px = -1, py = -1; int.TryParse(McpParam(a, "x"), out px); int.TryParse(McpParam(a, "y"), out py);
                    return McpText(PinFile(McpParam(a, "path"), px, py), false);
                }
                case "clipboard_get": return McpText(ClipboardGet(), false);
                case "read_file":
                {
                    // 2026-10-22: 手机/远程客户端读不到本地路径, 把文件内容(或图片本体)直接经 MCP 返回
                    string p = McpParam(a, "path");
                    if (p == "") return McpText("{\"ok\":false,\"error\":\"path required\"}", true);
                    FileInfo rfi = new FileInfo(p);
                    if (!rfi.Exists) return McpText("{\"ok\":false,\"error\":\"file not found: " + JsonEscape(p) + "\"}", true);
                    string rext = rfi.Extension.ToLower();
                    bool rimg = rext == ".png" || rext == ".jpg" || rext == ".jpeg" || rext == ".gif" || rext == ".webp" || rext == ".bmp";
                    if (rimg)
                    {
                        if (rfi.Length >= 8L * 1024 * 1024) return McpText("{\"ok\":false,\"error\":\"image too large (>8MB): " + rfi.Length + " bytes\"}", true);
                        return McpContent("{\"ok\":true,\"file\":\"" + JsonEscape(p) + "\",\"bytes\":" + rfi.Length + "}", p, false);
                    }
                    // 2026-10-22 行范围模式: offset_line/max_lines 翻页读, 流式实现, >20MB 大文件也能按行读
                    int roff = McpParamInt(a, "offset_line");
                    int rlines = McpParamInt(a, "max_lines");
                    if (roff > 1 || rlines > 0)
                    {
                        if (rlines <= 0) rlines = 500;
                        if (rlines > 20000) rlines = 20000;
                        if (roff <= 0) roff = 1;
                        Encoding renc2 = TextEnc(McpParam(a, "encoding"));
                        var lsb = new System.Text.StringBuilder();
                        int lnum = 0, taken = 0;
                        using (StreamReader lrd = new StreamReader(p, renc2))
                        {
                            string lline;
                            while ((lline = lrd.ReadLine()) != null)
                            {
                                lnum++;
                                if (lnum < roff) continue;
                                if (taken >= rlines) break;
                                lsb.AppendLine(lline); taken++;
                            }
                        }
                        return McpText("[lines " + roff + "-" + (roff + taken - 1) + "]" + (taken == rlines ? " (可能还有后续行, 翻页继续传 offset_line=" + (roff + taken) + ")" : "") + "\n" + lsb.ToString(), false);
                    }
                    if (rfi.Length > 20L * 1024 * 1024) return McpText("{\"ok\":false,\"error\":\"file too large (>20MB): 传 offset_line=1&max_lines=500 按行翻页读\"}", true);
                    int rmax = 20000;
                    if (McpParam(a, "max_chars") != "") { int t = McpParamInt(a, "max_chars"); if (t > 0) rmax = t; }
                    string rencN = McpParam(a, "encoding");
                    string rtxt;
                    try { rtxt = File.ReadAllText(p, TextEnc(rencN)); }
                    catch { rtxt = File.ReadAllText(p, Encoding.GetEncoding(936)); } // UTF-8 失败落 GBK(中文Windows老文件)
                    if (rtxt.Length > rmax) rtxt = rtxt.Substring(0, rmax) + "\n\n...(已截断, 原文共 " + rtxt.Length + " 字符, 可用 max_chars 调大或传 offset_line/max_lines 按行翻页)";
                    return McpText(rtxt, false);
                }
                case "list_dir":
                {
                    // 2026-10-22: read_file 的姊妹工具, 手机端先看目录里有什么再读, 不用猜路径
                    string p = McpParam(a, "path");
                    if (p == "") return McpText("{\"ok\":false,\"error\":\"path required\"}", true);
                    if (!Directory.Exists(p)) return McpText("{\"ok\":false,\"error\":\"directory not found: " + JsonEscape(p) + "\"}", true);
                    int lmax = 500;
                    if (McpParam(a, "limit") != "") { int lt = McpParamInt(a, "limit"); if (lt > 0) lmax = lt; }
                    try
                    {
                        var ldi = new DirectoryInfo(p);
                        var ldirs = ldi.GetDirectories();
                        var lfiles = ldi.GetFiles();
                        var lines = new List<string> { "path: " + p + "  |  total: " + (ldirs.Length + lfiles.Length) + " (dirs " + ldirs.Length + ", files " + lfiles.Length + ")" };
                        foreach (var d in ldirs) lines.Add("dir   " + d.LastWriteTime.ToString("yyyy-MM-dd HH:mm") + "  " + d.Name + "/");
                        foreach (var f in lfiles) lines.Add("file  " + f.Length.ToString().PadLeft(12) + "B  " + f.LastWriteTime.ToString("yyyy-MM-dd HH:mm") + "  " + f.Name);
                        string lnote = "";
                        if (lines.Count > lmax + 1)
                        {
                            lnote = "\n\n...(仅显示前 " + lmax + " 项, 共 " + (ldirs.Length + lfiles.Length) + " 项, 可用 limit 调大)";
                            lines = lines.GetRange(0, lmax + 1);
                        }
                        return McpText(string.Join("\n", lines) + lnote, false);
                    }
                    catch (Exception lex) { return McpText("{\"ok\":false,\"error\":\"list failed: " + JsonEscape(lex.Message) + "\"}", true); }
                }
                case "run_cmd":
                {
                    // 2026-10-22: 远程端盲跑是最大痛点(app_run 只回 pid) —— 这里带 stdout/stderr/exit 回传
                    string ccmd = McpParam(a, "command");
                    if (ccmd == "") return McpText("{\"ok\":false,\"error\":\"command required (例: {\\\"command\\\": \\\"git -C C:/repo status\\\"}\"}", true);
                    int cto = 30000; if (McpParam(a, "timeout_ms") != "") { int t = McpParamInt(a, "timeout_ms"); if (t > 0) cto = Math.Min(t, 300000); }
                    int ccap = 60000; if (McpParam(a, "max_chars") != "") { int t = McpParamInt(a, "max_chars"); if (t > 0) ccap = Math.Min(t, 200000); }
                    string cshell = McpParam(a, "shell"); if (cshell != "powershell") cshell = "cmd";
                    string ccwd = McpParam(a, "cwd");
                    if (ccwd == "" || !Directory.Exists(ccwd)) ccwd = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    string cexe, cargs;
                    if (cshell == "powershell") { cexe = "powershell.exe"; cargs = "-NoProfile -ExecutionPolicy Bypass -Command " + ccmd; }
                    else { cexe = Environment.GetEnvironmentVariable("ComSpec"); cargs = "/c " + ccmd; }
                    var cso = new System.Text.StringBuilder(); var cse = new System.Text.StringBuilder();
                    var csw = System.Diagnostics.Stopwatch.StartNew();
                    bool ctimed;
                    int ccode = RunProc(cexe, cargs, ccwd, cso, cse, cto, ccap, McpParam(a, "encoding"), out ctimed);
                    csw.Stop();
                    string cout = cso.ToString().TrimEnd(), cerr = cse.ToString().TrimEnd();
                    if (cout.Length > ccap) cout = cout.Substring(0, ccap) + "\n...(stdout 截断, 可调 max_chars)";
                    if (cerr.Length > 20000) cerr = cerr.Substring(0, 20000) + "\n...(stderr 截断)";
                    string cj = "{\"ok\":true,\"exit\":" + ccode + (ctimed ? ",\"timedOut\":true,\"hint\":\"超时已杀进程树, 可调 timeout_ms(上限300000)或分段跑\"" : "") +
                                ",\"durationMs\":" + csw.ElapsedMilliseconds + ",\"shell\":\"" + cshell + "\",\"cwd\":\"" + JsonEscape(ccwd) + "\"" +
                                ",\"stdout\":\"" + JsonEscape(cout) + "\",\"stderr\":\"" + JsonEscape(cerr) + "\"}";
                    return McpText(cj, ctimed);
                }
                case "write_file":
                {
                    string wpath = McpParam(a, "path");
                    string wcontent = McpParam(a, "content");
                    if (wpath == "") return McpText("{\"ok\":false,\"error\":\"path required\"}", true);
                    if (wcontent.Length > 10 * 1024 * 1024) return McpText("{\"ok\":false,\"error\":\"content 太大(" + wcontent.Length + " chars > 10MB): 分段传(append=1 追加)或用 run_cmd 落盘\"}", true);
                    bool wappend = McpFlag(a, "append");
                    bool wdirs = McpFlag(a, "create_dirs");
                    bool wbackup; object wbv;
                    if (a != null && a.TryGetValue("backup", out wbv) && wbv != null) wbackup = McpFlag(a, "backup"); else wbackup = true;
                    string wdir = "";
                    try { wdir = Path.GetDirectoryName(Path.GetFullPath(wpath)); } catch { }
                    if (wdir != "" && !Directory.Exists(wdir))
                    {
                        if (!wdirs) return McpText("{\"ok\":false,\"error\":\"父目录不存在: " + JsonEscape(wdir) + " (自动创建请带 create_dirs=1)\"}", true);
                        Directory.CreateDirectory(wdir);
                    }
                    string wbak = "";
                    if (!wappend && File.Exists(wpath))
                    {
                        if (wbackup)
                        {
                            wbak = wpath + ".bak-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                            File.Copy(wpath, wbak, true);
                        }
                        FileAudit("write_file.overwrite", "path=" + wpath + " backup=" + (wbak == "" ? "off" : wbak));
                    }
                    Encoding wenc = TextEnc(McpParam(a, "encoding"));
                    if (wappend) File.AppendAllText(wpath, wcontent, wenc);
                    else File.WriteAllText(wpath, wcontent, wenc);
                    return McpText("{\"ok\":true,\"path\":\"" + JsonEscape(wpath) + "\",\"bytes\":" + wenc.GetByteCount(wcontent) + (wappend ? ",\"append\":true" : "") + (wbak != "" ? ",\"backup\":\"" + JsonEscape(wbak) + "\"" : "") + "}", false);
                }
                case "file_op":
                {
                    string fverb = McpParam(a, "verb");
                    string fsrc = McpParam(a, "path");
                    if (fverb == "" || fsrc == "") return McpText("{\"ok\":false,\"error\":\"verb 和 path 必填 (verb=copy/move/rename/mkdir/delete)\"}", true);
                    if (fverb == "mkdir")
                    {
                        Directory.CreateDirectory(fsrc);
                        return McpText("{\"ok\":true,\"verb\":\"mkdir\",\"path\":\"" + JsonEscape(fsrc) + "\"}", false);
                    }
                    if (fverb == "delete")
                    {
                        if (!File.Exists(fsrc) && !Directory.Exists(fsrc)) return McpText("{\"ok\":false,\"error\":\"not found: " + JsonEscape(fsrc) + "\"}", true);
                        string pfull;
                        try { pfull = Path.GetFullPath(fsrc).TrimEnd('\\'); } catch { return McpText("{\"ok\":false,\"error\":\"path 非法\"}", true); }
                        string plow = pfull.ToLower();
                        if (plow.Length <= 2) return McpText("{\"ok\":false,\"error\":\"拒绝删除盘根: " + JsonEscape(fsrc) + "\"}", true);
                        string[] noDel = { "c:\\windows", "c:\\program files", "c:\\program files (x86)", "c:\\users" };
                        foreach (string nd in noDel)
                            if (plow == nd) return McpText("{\"ok\":false,\"error\":\"拒绝删除系统目录本身: " + JsonEscape(fsrc) + "\"}", true);
                        if (!McpFlag(a, "confirm"))
                        {
                            // dry-run: 只报清单不删
                            var would = new List<string>();
                            int wcnt = 0;
                            if (File.Exists(fsrc)) { wcnt = 1; would.Add(fsrc); }
                            else
                            {
                                try { foreach (string wf in Directory.GetFiles(fsrc, "*", SearchOption.AllDirectories)) { wcnt++; if (would.Count < 100) would.Add(wf); } } catch { }
                                try { foreach (string wd in Directory.GetDirectories(fsrc, "*", SearchOption.AllDirectories)) { wcnt++; if (would.Count < 100) would.Add(wd + "/"); } } catch { }
                            }
                            string wjson = "";
                            for (int wi = 0; wi < would.Count; wi++) wjson += (wi > 0 ? "," : "") + "\"" + JsonEscape(would[wi]) + "\"";
                            return McpText("{\"ok\":true,\"dryRun\":true,\"wouldDeleteCount\":" + wcnt + ",\"sample\":[" + wjson + "],\"hint\":\"确认删除请重发并带 confirm=1\"}", false);
                        }
                        FileAudit("file_op.delete", "path=" + fsrc);
                        if (File.Exists(fsrc)) File.Delete(fsrc); else Directory.Delete(fsrc, true);
                        return McpText("{\"ok\":true,\"verb\":\"delete\",\"path\":\"" + JsonEscape(fsrc) + "\"}", false);
                    }
                    // copy / move / rename
                    string fdst = McpParam(a, "dst");
                    if (fverb == "rename")
                    {
                        string fnn = McpParam(a, "name");
                        if (fnn == "") return McpText("{\"ok\":false,\"error\":\"rename 需要 name=新名字\"}", true);
                        fdst = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(fsrc)) ?? "", fnn);
                    }
                    if (fdst == "") return McpText("{\"ok\":false,\"error\":\"" + fverb + " 需要 dst=目标路径 (rename 用 name)\"}", true);
                    if (!File.Exists(fsrc) && !Directory.Exists(fsrc)) return McpText("{\"ok\":false,\"error\":\"源不存在: " + JsonEscape(fsrc) + "\"}", true);
                    bool fover = McpFlag(a, "overwrite");
                    bool fexists = File.Exists(fdst) || Directory.Exists(fdst);
                    if (fexists && !fover) return McpText("{\"ok\":false,\"error\":\"目标已存在: " + JsonEscape(fdst) + " (覆盖请带 overwrite=1)\"}", true);
                    if (fexists) FileAudit("file_op." + fverb + ".overwrite", "src=" + fsrc + " dst=" + fdst);
                    else FileAudit("file_op." + fverb, "src=" + fsrc + " dst=" + fdst);
                    if (fverb == "copy")
                    {
                        if (Directory.Exists(fsrc)) DirCopy(fsrc, fdst);
                        else File.Copy(fsrc, fdst, fover);
                    }
                    else
                    {
                        if (Directory.Exists(fsrc))
                        {
                            if (fexists) return McpText("{\"ok\":false,\"error\":\"目录 " + fverb + " 目标已存在无法覆盖, 先删/改名目标\"}", true);
                            Directory.Move(fsrc, fdst);
                        }
                        else
                        {
                            if (fexists) File.Delete(fdst);
                            File.Move(fsrc, fdst);
                        }
                    }
                    return McpText("{\"ok\":true,\"verb\":\"" + fverb + "\",\"src\":\"" + JsonEscape(fsrc) + "\",\"dst\":\"" + JsonEscape(fdst) + "\"}", false);
                }
                case "search_files":
                {
                    string sroot = McpParam(a, "path");
                    if (sroot == "" || !Directory.Exists(sroot)) return McpText("{\"ok\":false,\"error\":\"path 必须是存在的目录\"}", true);
                    string spat = McpParam(a, "pattern"); if (spat == "") spat = "*";
                    string skw = McpParam(a, "content");
                    int sdepth = 5; if (McpParam(a, "max_depth") != "") { int t = McpParamInt(a, "max_depth"); if (t >= 0) sdepth = Math.Min(t, 20); }
                    DateTime snewer = DateTime.MinValue;
                    string snt = McpParam(a, "newer_than");
                    if (snt != "" && !DateTime.TryParse(snt, out snewer)) return McpText("{\"ok\":false,\"error\":\"newer_than 格式应为 yyyy-MM-dd\"}", true);
                    var nameHits = new List<string>();
                    var contentHits = new List<string>();
                    var dstack = new Stack<string>(); var zstack = new Stack<int>();
                    int scanned = 0, dirSkipped = 0;
                    dstack.Push(Path.GetFullPath(sroot)); zstack.Push(0);
                    while (dstack.Count > 0 && nameHits.Count < 200 && contentHits.Count < 100)
                    {
                        string sdir = dstack.Pop(); int sdep = zstack.Pop();
                        var sdi = new DirectoryInfo(sdir);
                        try
                        {
                            foreach (FileInfo sf in sdi.GetFiles(spat))
                            {
                                scanned++;
                                if (snewer != DateTime.MinValue && sf.LastWriteTime < snewer) continue;
                                if (skw == "")
                                {
                                    if (nameHits.Count < 200) nameHits.Add(sf.FullName + "  " + sf.Length + "B  " + sf.LastWriteTime.ToString("yyyy-MM-dd HH:mm"));
                                }
                                else if (sf.Length > 0 && sf.Length < 2L * 1024 * 1024)
                                {
                                    try
                                    {
                                        int lno = 0;
                                        foreach (string sl in File.ReadLines(sf.FullName))
                                        {
                                            lno++;
                                            if (sl.IndexOf(skw, StringComparison.OrdinalIgnoreCase) >= 0)
                                            {
                                                contentHits.Add(sf.FullName + ":" + lno + ":" + sl.Trim());
                                                if (contentHits.Count >= 100) break;
                                            }
                                        }
                                    }
                                    catch { }
                                    if (contentHits.Count >= 100) break;
                                }
                            }
                        }
                        catch { }
                        if (sdep < sdepth)
                        {
                            try { foreach (DirectoryInfo ssd in sdi.GetDirectories()) { dstack.Push(ssd.FullName); zstack.Push(sdep + 1); } }
                            catch { dirSkipped++; }
                        }
                    }
                    var sout = new System.Text.StringBuilder();
                    sout.Append("search in " + sroot + " pattern=" + spat + (skw != "" ? " content=\"" + skw + "\"" : "") + " maxDepth=" + sdepth + " scanned=" + scanned);
                    if (dirSkipped > 0) sout.Append(" (跳过不可读目录 " + dirSkipped + ")");
                    if (skw == "")
                    {
                        sout.Append("\nname hits: " + nameHits.Count + (nameHits.Count >= 200 ? "(截断, 收窄 pattern)" : ""));
                        foreach (string l in nameHits) sout.Append("\n" + l);
                    }
                    else
                    {
                        sout.Append("\ncontent hits: " + contentHits.Count + (contentHits.Count >= 100 ? "(截断)" : ""));
                        foreach (string l in contentHits) sout.Append("\n" + l);
                    }
                    return McpText(sout.ToString(), false);
                }
                case "file_hash":
                {
                    string hpath = McpParam(a, "path");
                    if (hpath == "" || !File.Exists(hpath)) return McpText("{\"ok\":false,\"error\":\"path 必须是存在的文件\"}", true);
                    string halgo = McpParam(a, "algo").ToLower();
                    System.Security.Cryptography.HashAlgorithm hh;
                    if (halgo == "sha256") hh = System.Security.Cryptography.SHA256.Create();
                    else if (halgo == "" || halgo == "md5") { halgo = "md5"; hh = System.Security.Cryptography.MD5.Create(); }
                    else return McpText("{\"ok\":false,\"error\":\"algo 只支持 md5 / sha256\"}", true);
                    string hhex;
                    using (hh)
                    {
                        using (System.IO.FileStream hfs = File.OpenRead(hpath))
                        {
                            var hsb = new System.Text.StringBuilder();
                            foreach (byte hbb in hh.ComputeHash(hfs)) hsb.Append(hbb.ToString("x2"));
                            hhex = hsb.ToString();
                        }
                    }
                    return McpText("{\"ok\":true,\"file\":\"" + JsonEscape(hpath) + "\",\"algo\":\"" + halgo + "\",\"hash\":\"" + hhex + "\",\"bytes\":" + new FileInfo(hpath).Length + "}", false);
                }
                case "sys_info":
                {
                    var ssb = new System.Text.StringBuilder();
                    ssb.AppendLine("host: " + Environment.MachineName + " | user: " + Environment.UserName + " | session: " + Process.GetCurrentProcess().SessionId + " | elevated: " + (IsElevated() ? "yes" : "no") + " | service uptimeSec: " + (int)(DateTime.Now - StartTime).TotalSeconds);
                    // nssm 服务清单 + 状态
                    var snames = NssmServiceNames();
                    var smap = new Dictionary<string, string>();
                    var sso = new System.Text.StringBuilder(); var sse = new System.Text.StringBuilder(); bool sto;
                    RunProc("sc.exe", "query state= all", Environment.SystemDirectory, sso, sse, 20000, 500000, "gbk", out sto);
                    string scur = null;
                    foreach (string sln in sso.ToString().Split('\n'))
                    {
                        string st = sln.TrimEnd();
                        if (st.StartsWith("SERVICE_NAME:")) scur = st.Substring(13).Trim();
                        else if (scur != null && st.IndexOf("STATE", StringComparison.Ordinal) >= 0)
                        {
                            int ci = st.IndexOf(':');
                            if (ci >= 0)
                            {
                                string sst = st.Substring(ci + 1).Trim();
                                int sp2 = sst.IndexOf(' ');
                                if (sp2 > 0) sst = sst.Substring(sp2 + 1).Trim();
                                smap[scur] = sst;
                            }
                        }
                    }
                    ssb.AppendLine("--- nssm services: " + snames.Count);
                    int srun = 0;
                    foreach (string sn in snames)
                    {
                        string sstt; smap.TryGetValue(sn, out sstt);
                        if (sstt == null) sstt = "?";
                        if (sstt == "RUNNING") srun++;
                        ssb.AppendLine("  " + sstt.PadRight(9) + " " + sn);
                    }
                    ssb.AppendLine("  running: " + srun + " / " + snames.Count);
                    // 端口占用
                    var pso = new System.Text.StringBuilder(); var pse = new System.Text.StringBuilder(); bool pto;
                    RunProc("netstat.exe", "-ano", Environment.SystemDirectory, pso, pse, 20000, 400000, "gbk", out pto);
                    string portsW = McpParam(a, "ports");
                    var wantPorts = new List<string>();
                    foreach (string pt in portsW.Split(',')) { string pt2 = pt.Trim(); if (pt2 != "") wantPorts.Add(pt2); }
                    ssb.AppendLine("--- listening ports" + (wantPorts.Count > 0 ? " (filter: " + portsW + ")" : "") + ":");
                    int pshown = 0;
                    var pidName = new Dictionary<string, string>();
                    foreach (string pln in pso.ToString().Split('\n'))
                    {
                        if (pln.IndexOf("LISTENING", StringComparison.Ordinal) < 0) continue;
                        string[] cols = pln.Trim().Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        if (cols.Length < 4) continue;
                        string laddr = cols[1]; string lpid = cols[cols.Length - 1];
                        int lci = laddr.LastIndexOf(':');
                        string lport = lci >= 0 ? laddr.Substring(lci + 1) : "";
                        if (wantPorts.Count > 0 && !wantPorts.Contains(lport)) continue;
                        if (!pidName.ContainsKey(lpid)) { string pn = "?"; try { pn = Process.GetProcessById(int.Parse(lpid)).ProcessName; } catch { } pidName[lpid] = pn; }
                        ssb.AppendLine("  " + cols[0] + "  " + laddr.PadRight(24) + " pid " + lpid + " (" + pidName[lpid] + ")");
                        if (++pshown >= 150) { ssb.AppendLine("  ...(截断, 可传 ports= 逗号列表过滤)"); break; }
                    }
                    // 磁盘
                    ssb.AppendLine("--- disks:");
                    foreach (DriveInfo drv in DriveInfo.GetDrives())
                    {
                        if (!drv.IsReady || drv.DriveType != DriveType.Fixed) continue;
                        ssb.AppendLine("  " + drv.Name + " free " + (drv.AvailableFreeSpace / 1073741824.0).ToString("F1") + "GB / " + (drv.TotalSize / 1073741824.0).ToString("F1") + "GB");
                    }
                    return McpText(ssb.ToString(), false);
                }
                case "clipboard_history":
                {
                    int lim = McpParamInt(a, "limit");
                    List<string> snaps;
                    lock (clipLock) { snaps = new List<string>(clipHist); }
                    if (lim > 0 && lim < snaps.Count) snaps = snaps.GetRange(0, lim);
                    StringBuilder sb = new StringBuilder();
                    sb.Append("{\"ok\":true,\"count\":").Append(snaps.Count).Append(",\"items\":[");
                    for (int i = 0; i < snaps.Count; i++)
                    {
                        if (i > 0) sb.Append(",");
                        sb.Append("{\"index\":").Append(i).Append(",\"text\":\"").Append(JsonEscape(snaps[i])).Append("\"}");
                    }
                    sb.Append("]}");
                    return McpText(sb.ToString(), false);
                }
                // ---- T2 automation tools ----
                case "win_manage":
                {
                    string verb = McpParam(a, "verb");
                    if (verb == "wait")
                    {
                        int tmo = McpParamInt(a, "timeout"); if (tmo <= 0) tmo = 10000;
                        return McpText(WinWait(McpParam(a, "title"), tmo), false);
                    }
                    if (verb == "listall")
                    {
                        int lpid = McpParamInt(a, "pid");
                        return McpText(WinListAll((uint)Math.Max(0, lpid)), false);
                    }
                    if (verb == "list")
                    {
                        int lp = McpParamInt(a, "pid");
                        if (lp > 0) return McpText(WinListByPid(lp), false);
                        string kw = McpParam(a, "title");
                        if (kw != "") return McpText(WinListByTitle(kw), false);
                        return McpText(AppList(), false);
                    }
                    IntPtr wh = IntPtr.Zero;
                    long hv = 0; long.TryParse(McpParam(a, "hwnd"), out hv);
                    if (hv > 0)
                    {
                        wh = new IntPtr(hv);
                        if (!IsWindow(wh)) return McpText("{\"ok\":false,\"error\":\"hwnd invalid: 窗口已关闭或句柄已失效, 请重新 list_apps 采样\"}", true);
                    }
                    else
                    {
                        string ttl2 = McpParam(a, "title");
                        if (ttl2 == "") return McpText("{\"ok\":false,\"error\":\"need hwnd or title: 推荐 hwnd(list_apps 采样), title 会变且可能误匹配\"}", true);
                        wh = FindWindowByTitle(ttl2);
                    }
                    if (wh == IntPtr.Zero) return McpText("{\"ok\":false,\"error\":\"window not found: 标题没匹配到, 建议改用 hwnd(list_apps 采样)\"}", true);
                    if (verb == "activate") return McpText(WinActivate(wh), false);
                    if (verb == "max") return McpText(WinShow(wh, SW_MAXIMIZE, "maximized"), false);
                    if (verb == "min") return McpText(WinShow(wh, SW_MINIMIZE, "minimized"), false);
                    if (verb == "restore") return McpText(WinShow(wh, SW_RESTORE, "restored"), false);
                    if (verb == "close") return McpText(WinClose(wh), false);
                    if (verb == "snap")
                    {
                        string fillNames = McpParam(a, "fill");
                        bool escAfter = fillNames.Length > 0 ? false : (McpParam(a, "esc") == "" || McpParam(a, "esc") == "1" || McpParam(a, "esc") == "true");
                        string snapBody = WinSnap(wh, McpParam(a, "pos"), McpParam(a, "monitor"),
                            McpParamInt(a, "cols"), McpParamInt(a, "col"), McpParamInt(a, "colspan"),
                            McpParamInt(a, "rows"), McpParamInt(a, "row"), McpParamInt(a, "rowspan"),
                            McpParamInt(a, "layout"), McpParamInt(a, "zone"), escAfter);
                        if (fillNames.Length > 0 && snapBody.Contains("\"ok\":true"))
                        {
                            Thread.Sleep(500);
                            snapBody = snapBody.Substring(0, snapBody.Length - 1) + ",\"fill\":" + SnapAssistFill(fillNames) + "}";
                        }
                        return McpText(snapBody, false);
                    }
                    if (verb == "move") return McpText(WinMove(wh, McpParamInt(a, "x"), McpParamInt(a, "y"), McpParamInt(a, "w"), McpParamInt(a, "h")), false);
                    return McpText("unknown verb (activate/max/min/restore/close/move/wait/list)", true);
                }
                case "tray_click":
                    return McpText(TrayClick(McpParam(a, "name"), McpParam(a, "button") == "" ? "left" : McpParam(a, "button"),
                        McpParam(a, "double") == "1" || McpParam(a, "double") == "true"), false);
                case "mouse_down": return McpText(MouseDownUp(McpParam(a, "button") == "" ? "left" : McpParam(a, "button"), true), false);
                case "mouse_up": return McpText(MouseDownUp(McpParam(a, "button") == "" ? "left" : McpParam(a, "button"), false), false);
                case "mouse_drag":
                    return McpText(MouseDrag(McpParamInt(a, "x1"), McpParamInt(a, "y1"), McpParamInt(a, "x2"), McpParamInt(a, "y2"),
                        McpParam(a, "ms") == "" ? 300 : McpParamInt(a, "ms")), false);
                case "mouse_pos": return McpText(MousePos(), false);
                case "keyboard_hold":
                {
                    int ms = McpParam(a, "ms") == "" ? 300 : McpParamInt(a, "ms");
                    return McpText(KeyHold(McpParam(a, "keys"), ms), false);
                }
                case "clipboard_set": return McpText(ClipboardSetText(McpParam(a, "text")), false);
                case "ui_tree":
                {
                    Dictionary<string, string> q2 = new Dictionary<string, string>();
                    foreach (var kv in new[] { "title", "hwnd", "max" }) { string v = McpParam(a, kv); if (v != "") q2[kv] = v; }
                    return McpText(UiCall("tree", delegate { return UiTree(q2); }, 8000), false);
                }
                case "ui_click":
                {
                    Dictionary<string, string> q2 = new Dictionary<string, string>();
                    foreach (var kv in new[] { "title", "hwnd", "i", "name", "type", "ref", "mode", "verify", "nohit", "expect", "force" }) { string v = McpParam(a, kv); if (v != "") q2[kv] = v; }
                    return McpText(UiCall("click", delegate { return UiClick(q2); }, 8000), false);
                }
                case "ui_find":
                {
                    Dictionary<string, string> q2 = new Dictionary<string, string>();
                    foreach (var kv in new[] { "title", "hwnd", "name", "type" }) { string v = McpParam(a, kv); if (v != "") q2[kv] = v; }
                    return McpText(UiCall("find", delegate { return UiFind(q2); }, 8000), false);
                }
                case "ui_select":
                {
                    Dictionary<string, string> q2 = new Dictionary<string, string>();
                    foreach (var kv in new[] { "title", "hwnd", "i", "name", "start", "end" }) { string v = McpParam(a, kv); if (v != "") q2[kv] = v; }
                    return McpText(UiCall("select", delegate { return UiSelect(q2); }, 8000), false);
                }
                case "ui_set":
                {
                    Dictionary<string, string> q2 = new Dictionary<string, string>();
                    foreach (var kv in new[] { "title", "hwnd", "i", "name", "value" }) { string v = McpParam(a, kv); if (v != "") q2[kv] = v; }
                    return McpText(UiCall("set", delegate { return UiSet(q2); }, 8000), false);
                }
                case "ui_read":
                {
                    Dictionary<string, string> q2 = new Dictionary<string, string>();
                    foreach (var kv in new[] { "title", "hwnd", "i", "name" }) { string v = McpParam(a, kv); if (v != "") q2[kv] = v; }
                    return McpText(UiCall("read", delegate { return UiRead(q2); }, 8000), false);
                }
                case "ui_readall":
                {
                    Dictionary<string, string> q2 = new Dictionary<string, string>();
                    foreach (var kv in new[] { "title", "hwnd", "max" }) { string v = McpParam(a, kv); if (v != "") q2[kv] = v; }
                    return McpText(UiCall("readall", delegate { return UiReadAll(q2); }, 8000), false);
                }
                case "record_start":
                {
                    int rx = 0, ry = 0, rw = 0, rh = 0, rf = 10;
                    int.TryParse(McpParam(a, "x"), out rx); int.TryParse(McpParam(a, "y"), out ry);
                    int.TryParse(McpParam(a, "w"), out rw); int.TryParse(McpParam(a, "h"), out rh);
                    int.TryParse(McpParam(a, "fps"), out rf);
                    string fmt2 = McpParam(a, "fmt"); if (fmt2 != "gif") fmt2 = "mp4";
                    return McpText(RecordStart(rx, ry, rw, rh, rf, fmt2), false);
                }
                case "record_stop": return McpText(RecordStop(), false);
                case "record_status": return McpText(RecordStatus(), false);
                case "longshot":
                {
                    // AI 直达: 区域自动滚动长截图, 存文件返回 path
                    int lx = McpParamInt(a, "x"), ly = McpParamInt(a, "y"), lw = McpParamInt(a, "w"), lh = McpParamInt(a, "h");
                    if (lw <= 0 || lh <= 0) return McpText("{\"ok\":false,\"error\":\"need x,y,w,h (屏幕物理坐标), dir=down/up/left/right\"}", false);
                    return McpText(LongShotAutoJson(lx, ly, lw, lh, McpParam(a, "dir"), McpParamInt(a, "max_screens"), McpParamInt(a, "timeout_ms")), false);
                }
                case "app_runas": return McpText(AppRunAs(McpParam(a, "path"), McpParam(a, "args")), false);
                default: return McpText("unknown tool: " + name, true);
            }
        }
        catch (Exception ex) { return McpText("error: " + ex.Message, true); }
    }

    static string McpToolsJson()
    {
        return "[" +
            "{\"name\":\"screen_capture\",\"description\":\"截取用户桌面指定区域，返回 PNG 文件路径。region=all 全屏(默认)；screen=0 指定显示器；x,y,w,h 任意矩形；window=窗口标题关键词\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"region\":{\"type\":\"string\"},\"screen\":{\"type\":\"number\"},\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"w\":{\"type\":\"number\"},\"h\":{\"type\":\"number\"},\"window\":{\"type\":\"string\"}}}}," +
            "{\"name\":\"window_info\",\"description\":\"按窗口标题/进程名查询窗口 {hwnd,title,process,rect}，操作前定位用。优先级: 标题全等>标题前缀>标题包含>仅进程名。警告: title 模糊匹配会误伤(如 title=微信 命中含该词的浏览器标签页), 建议同时给 process 或先用 list_apps 拿 hwnd。查不到返回 ok:false\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"title\":{\"type\":\"string\"},\"process\":{\"type\":\"string\",\"description\":\"进程名过滤, 如 Weixin / msedge, 忽略大小写可带 .exe\"}}}}," +
            "{\"name\":\"active_window\",\"description\":\"获取当前活动窗口信息 {title,process,rect}\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{}}}," +
            "{\"name\":\"monitors\",\"description\":\"列出显示器元数据（分辨率/主屏/设备名）\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{}}}," +
            "{\"name\":\"mouse_move\",\"description\":\"移动鼠标到物理像素坐标\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\"]}}," +
            "{\"name\":\"mouse_click\",\"description\":\"点击。button=left|right|middle，double=1 双击，triple=1 三击选整行(坐标务必行内 rect.x+20 以上, 左边缘2px触发全选实测坑)，mods=shift/ctrl/alt 按住修饰键点击(选范围/多选)，hold_ms=按下时长(默认30ms真实按下时长; 瞬时点击只触发hover不激活时加大到120)。返回 at=落点顶层窗口(process/title/front)；front=1 时落点非前台直接拒点；effect=点击后300ms屏幕对比(零变化带 warning:input_sent_but_no_effect — 见到它立即跑 input_probe)；check=0 关效果校验\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"button\":{\"type\":\"string\"},\"double\":{\"type\":\"number\"},\"triple\":{\"type\":\"number\"},\"mods\":{\"type\":\"string\"},\"front\":{\"type\":\"number\"},\"hold_ms\":{\"type\":\"number\"},\"check\":{\"type\":\"number\"}}}}," +
            "{\"name\":\"mouse_scroll\",\"description\":\"滚轮：正数=向上滚，负数=向下滚（典型 ±120/格）。可选 x,y 先移动到目标坐标再滚。滚完自动屏幕对比校验，滚轮被吞(Edge设置页textarea等)自动降级 PageUp/PageDn 并在 method=keys_fallback 里如实报；scrolled:false=两种都没滚动\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"delta\":{\"type\":\"number\"},\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"check\":{\"type\":\"number\"}},\"required\":[\"delta\"]}}," +
            "{\"name\":\"keyboard_type\",\"description\":\"向当前聚焦输入框打字。中文/emoji 直接支持（Unicode 事件，不依赖输入法）。≤2000 字符。返回 effect=打字后300ms屏幕对比(零变化带 warning:input_sent_but_no_effect)；check=0 关校验\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"text\":{\"type\":\"string\"},\"nl\":{\"type\":\"string\"},\"check\":{\"type\":\"number\"}},\"required\":[\"text\"]}}," +
            "{\"name\":\"keyboard_press\",\"description\":\"按组合键，如 ctrl+shift+a / enter / alt+f4 / win / ctrl+s\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"keys\":{\"type\":\"string\"}},\"required\":[\"keys\"]}}," +
            "{\"name\":\"app_run\",\"description\":\"运行程序/打开（exe/快捷方式/URL）。GUI 会在用户桌面可见。多进程应用(微信/Electron)启动后会换进程换窗, 返回的 hwnd 可能是过渡态: 建议 wait=3000 + process=进程名, 服务端会等窗口 rect 稳定后再返回并带 stable 标记\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"path\":{\"type\":\"string\"},\"args\":{\"type\":\"string\"},\"wait\":{\"type\":\"number\",\"description\":\"找到窗口后额外等待稳定的毫秒数(建议 3000), 0=不等待(旧行为)\"},\"process\":{\"type\":\"string\",\"description\":\"只认该进程名的窗口, 如 Weixin\"}},\"required\":[\"path\"]}}," +
            "{\"name\":\"taskbar_volume\",\"description\":\"任务栏滚轮调音量（常驻功能）。enabled=0/1 开关，step=每次滚轮音量变化百分比(1-20,默认2)，reverse=1 反向(滚轮上=减小)。不带参返回当前状态。\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"enabled\":{\"type\":\"number\"},\"step\":{\"type\":\"number\"},\"reverse\":{\"type\":\"number\"}}}}," +
            "{\"name\":\"pick_config\",\"description\":\"划词悬浮球配置。enabled=0/1 开关划词功能(立即生效并持久化); askEndpoint/askKey/askModel 改「问AI」后端(默认 litellm :4000 / GwV4F); askPrompt 问AI附加提示词(定制回答风格, 传 | 清空回默认)。不带参返回当前状态。翻译引擎在设置页「翻译」节配置。\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"enabled\":{\"type\":\"number\"},\"askEndpoint\":{\"type\":\"string\"},\"askKey\":{\"type\":\"string\"},\"askModel\":{\"type\":\"string\"},\"askPrompt\":{\"type\":\"string\"}}}}," +
            "{\"name\":\"clipboard_history\",\"description\":\"读取剪贴板历史（常驻监听，最多50条，最新在前）。limit=返回条数(可选)。给AI复用刚复制的内容。\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"limit\":{\"type\":\"number\"}}}}," +
            "{\"name\":\"win_manage\",\"description\":\"窗口管理。verb=activate|max|min|restore|snap|close|move|wait|list|listall。snap: 三均分用 pos=zthirdleft|zthirdmid|zthirdright(系统Win+Z+Esc)；半屏/四分 sysleft|sysright|systopleft|…(Win+方向+Esc)；无前缀=MoveWindow 画矩形。layout=/zone= 覆盖 Win+Z 数字键\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"verb\":{\"type\":\"string\"},\"hwnd\":{\"type\":\"number\"},\"title\":{\"type\":\"string\"},\"pid\":{\"type\":\"number\"},\"pos\":{\"type\":\"string\"},\"monitor\":{\"type\":\"string\"},\"cols\":{\"type\":\"number\"},\"col\":{\"type\":\"number\"},\"colspan\":{\"type\":\"number\"},\"rows\":{\"type\":\"number\"},\"row\":{\"type\":\"number\"},\"rowspan\":{\"type\":\"number\"},\"layout\":{\"type\":\"number\"},\"zone\":{\"type\":\"number\"},\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"w\":{\"type\":\"number\"},\"h\":{\"type\":\"number\"},\"timeout\":{\"type\":\"number\"}},\"required\":[\"verb\"]}}," +
            "{\"name\":\"mouse_down\",\"description\":\"按住鼠标键不松。button=left(默认)/right/middle。与mouse_up配对可自定义拖拽\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"button\":{\"type\":\"string\"}}}}," +
            "{\"name\":\"mouse_up\",\"description\":\"松开鼠标键。button=left(默认)/right/middle\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"button\":{\"type\":\"string\"}}}}," +
            "{\"name\":\"mouse_drag\",\"description\":\"左键拖拽一条龙: 从x1,y1按住平滑拖到x2,y2再松开。ms=总时长毫秒(默认300)\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"x1\":{\"type\":\"number\"},\"y1\":{\"type\":\"number\"},\"x2\":{\"type\":\"number\"},\"y2\":{\"type\":\"number\"},\"ms\":{\"type\":\"number\"}},\"required\":[\"x1\",\"y1\",\"x2\",\"y2\"]}}," +
            "{\"name\":\"mouse_pos\",\"description\":\"查当前鼠标光标物理像素坐标\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{}}}," +
            "{\"name\":\"keyboard_hold\",\"description\":\"按住组合键ms毫秒再松开(如按住win拖窗口)。keys格式同keyboard_press\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"keys\":{\"type\":\"string\"},\"ms\":{\"type\":\"number\"}},\"required\":[\"keys\"]}}," +
            "{\"name\":\"clipboard_set\",\"description\":\"写文本到剪贴板(替代手动复制)\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"text\":{\"type\":\"string\"}},\"required\":[\"text\"]}}," +
            "{\"name\":\"clipboard_get\",\"description\":\"直读当前剪贴板(多格式): text=文本/image=PNG路径+md5(Read看图/OCR通道)/files=文件路径列表\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{}}}," +
            "{\"name\":\"ocr_image\",\"description\":\"对截图文件跑OCR(qwen3-vl本地)。path=PNG(须截图目录内), 返回chars+text; 可选wait毫秒\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"path\":{\"type\":\"string\"},\"wait\":{\"type\":\"number\"}},\"required\":[\"path\"]}}," +
            "{\"name\":\"pin_image\",\"description\":\"图片文件钉到桌面(贴图窗,同截图工具条贴图): 左键拖动/滚轮缩放/双击关闭。path=PNG, x/y缺省居中\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"path\":{\"type\":\"string\"},\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"}},\"required\":[\"path\"]}}," +
            "{\"name\":\"ui_readall\",\"description\":\"批量读整棵元素树的 Name/Value(输入框内容)/类型 — 找输入框里的值/页面文本时用这个, 比 ui_read 逐个快。title=窗口标题, max=上限(默认300)\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"title\":{\"type\":\"string\"},\"hwnd\":{\"type\":\"number\"},\"max\":{\"type\":\"number\"}}}}," +
            "{\"name\":\"record_start\",\"description\":\"开始录屏/录GIF。x,y,w,h=区域(默认全屏), fps=帧率(默认10,上限30), fmt=mp4|gif(gif上限120s自动停, 停止后需数秒编码)。无音频。用 record_stop 结束\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"w\":{\"type\":\"number\"},\"h\":{\"type\":\"number\"},\"fps\":{\"type\":\"number\"},\"fmt\":{\"type\":\"string\",\"enum\":[\"mp4\",\"gif\"]}}}}," +
            "{\"name\":\"record_stop\",\"description\":\"停止录屏/录GIF, 返回文件路径\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{}}}," +
            "{\"name\":\"record_status\",\"description\":\"查录屏状态(是否在录/已录秒数/文件)\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{}}}," +
            "{\"name\":\"app_runas\",\"description\":\"以管理员运行程序(触发UAC, 用户点确认才执行; AI无法静默提权)。path=程序, args=参数\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"path\":{\"type\":\"string\"},\"args\":{\"type\":\"string\"}},\"required\":[\"path\"]}}," +
            "{\"name\":\"ui_click\",\"description\":\"按ui_tree索引语义点击元素(Invoke/Toggle/Expand/Select优先,无模式退坐标中心)。title=窗口标题,i=元素索引\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"title\":{\"type\":\"string\"},\"hwnd\":{\"type\":\"number\"},\"i\":{\"type\":\"number\"}},\"required\":[\"i\"]}}," +
            "{\"name\":\"ui_set\",\"description\":\"按索引直接写输入框值(ValuePattern,不走键盘输入法)。title=窗口标题,i=索引,value=文本\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"title\":{\"type\":\"string\"},\"hwnd\":{\"type\":\"number\"},\"i\":{\"type\":\"number\"},\"value\":{\"type\":\"string\"}},\"required\":[\"i\",\"value\"]}}," +
            "{\"name\":\"ui_read\",\"description\":\"按索引读元素Name/Value/类名/类型(比OCR准)。title=窗口标题,i=索引\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"title\":{\"type\":\"string\"},\"hwnd\":{\"type\":\"number\"},\"i\":{\"type\":\"number\"}},\"required\":[\"i\"]}}," +
            "{\"name\":\"get_skill\",\"description\":\"【必须先调用】获取本服务 SKILL 操作手册（铁律/避坑/流程）。所有工具首次调用前强制先读本 SKILL，否则报错。踩坑必须 update_skill 写回，禁止只写记忆。\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{}}}," +
            "{\"name\":\"update_skill\",\"description\":\"【踩坑必写】把新踩坑经验写回共享 SKILL.md（全体 agent 共享，立即生效）。title=小节标题，entry=markdown 正文\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"title\":{\"type\":\"string\"},\"entry\":{\"type\":\"string\"}},\"required\":[\"title\",\"entry\"]}}," +
            "{\"name\":\"read_file\",\"description\":\"读本地文件内容(远程客户端/手机读不到电脑本地路径,用这个取)。文本返回text(默认截前20000字符,max_chars可调); offset_line+max_lines 按行翻页读(大日志/大文件>20MB必用, 例 offset_line=1&max_lines=500, 返回头带翻页提示); encoding 默认utf-8(乱码传gbk); 图片(png/jpg/jpeg/gif/webp/bmp且<8MB)直接返回图片content。path=绝对路径\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"path\":{\"type\":\"string\"},\"max_chars\":{\"type\":\"number\"},\"offset_line\":{\"type\":\"number\"},\"max_lines\":{\"type\":\"number\"},\"encoding\":{\"type\":\"string\"}},\"required\":[\"path\"]}}," +
            "{\"name\":\"list_dir\",\"description\":\"列目录内容(read_file的姊妹工具: 手机端看不到电脑文件系统, 先用这个看目录里有什么再读, 不用猜路径)。返回子目录/文件名单+大小+修改时间, 默认前500项(limit可调)。path=绝对路径\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"path\":{\"type\":\"string\"},\"limit\":{\"type\":\"number\"}},\"required\":[\"path\"]}}," +
            "{\"name\":\"run_cmd\",\"description\":\"在用户会话隐藏窗口执行命令并回传 stdout/stderr/exit code(比 app_run 强: 有输出不是盲跑)。shell=cmd(默认)/powershell; timeout_ms 默认30000上限300000; max_chars 截断上限(默认60000); cwd 工作目录(默认用户主目录); encoding 输出编码默认gbk(乱码时传utf-8)。注意: 以本服务权限(管理员)执行, 删库跑路请自重\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"command\":{\"type\":\"string\"},\"shell\":{\"type\":\"string\"},\"timeout_ms\":{\"type\":\"number\"},\"max_chars\":{\"type\":\"number\"},\"cwd\":{\"type\":\"string\"},\"encoding\":{\"type\":\"string\"}},\"required\":[\"command\"]}}," +
            "{\"name\":\"write_file\",\"description\":\"写文本文件。path+content; append=1 追加; create_dirs=1 自动建父目录(默认关, 父目录不存在会报错提示); encoding 默认utf-8(支持gbk)。>10MB 拒绝(分段 append)。覆盖已有文件前自动备份为 path.bak-<时间戳>, backup=0 关备份\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"path\":{\"type\":\"string\"},\"content\":{\"type\":\"string\"},\"append\":{\"type\":\"boolean\"},\"create_dirs\":{\"type\":\"boolean\"},\"backup\":{\"type\":\"boolean\"},\"encoding\":{\"type\":\"string\"}},\"required\":[\"path\",\"content\"]}}," +
            "{\"name\":\"file_op\",\"description\":\"文件操作五合一: verb=copy/move/rename/mkdir/delete。copy/move 用 path(源)+dst(目标), 已存在需 overwrite=1; rename 用 path+name(新名字, 同目录); mkdir 用 path(可多级); delete 必须带 confirm=1 才真删(否则只返回将被删的清单=dry-run), 目录递归删。系统目录(C:/Windows 等)与盘根拒绝删。delete/move/copy 记审计日志\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"verb\":{\"type\":\"string\",\"enum\":[\"copy\",\"move\",\"rename\",\"mkdir\",\"delete\"]},\"path\":{\"type\":\"string\"},\"dst\":{\"type\":\"string\"},\"name\":{\"type\":\"string\"},\"overwrite\":{\"type\":\"boolean\"},\"confirm\":{\"type\":\"number\"}},\"required\":[\"verb\",\"path\"]}}," +
            "{\"name\":\"search_files\",\"description\":\"按文件名通配递归搜文件, 可选内容grep。path=起始目录; pattern=文件名通配(如 *.toml, 默认*); content=可选关键字(命中返回 文件:行号:行内容, 截前100条, 只扫<2MB文本); max_depth 默认5(0-20); newer_than=只要此日期后修改的(格式 yyyy-MM-dd)。文件名命中截前200条\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"path\":{\"type\":\"string\"},\"pattern\":{\"type\":\"string\"},\"content\":{\"type\":\"string\"},\"max_depth\":{\"type\":\"number\"},\"newer_than\":{\"type\":\"string\"}},\"required\":[\"path\"]}}," +
            "{\"name\":\"file_hash\",\"description\":\"算文件哈希校验一致性(写完文件后核对用)。algo=md5(默认)/sha256, 流式计算任意大小文件\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"path\":{\"type\":\"string\"},\"algo\":{\"type\":\"string\",\"enum\":[\"md5\",\"sha256\"]}},\"required\":[\"path\"]}}," +
            "{\"name\":\"sys_info\",\"description\":\"只读系统快照: nssm服务清单+状态 / 端口占用(ports=可选逗号列表如 80,443,18800, 缺省给全部LISTENING)/ 磁盘剩余空间 / 会话号+权限 / 服务uptime。手机端判断\\\"能不能动手\\\"先调这个\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"ports\":{\"type\":\"string\"}}}}," +
            "{\"name\":\"input_probe\",\"description\":\"输入链路自检(2026-10-22 合成输入静默失效1.5h教训): 点任务栏开始按钮→等开始菜单弹出→Esc收起, 10秒内给 verdict=alive|dead 结论。什么时候跑: ①click/type 返回 effect.warning=input_sent_but_no_effect ②/health 里 effectWarnStreak>0 ③动手前怀疑输入不对劲。verdict=dead 时: 所有合成输入的 ok:true 都不可信, 改 UIA/键盘流逐个验证或重启服务\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{}}}," +
            "{\"name\":\"tray_click\",\"description\":\"托盘唤回(Win+B 键盘流)。name=图标名；Enter 单击；勿 double=1（会把刚显示的窗再藏回去）；找不到如实 ok:false 带焦点轨迹。点击后重新 window_info(process=...) 或 win_manage listall 验证\",\"inputSchema\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"name\":{\"type\":\"string\"},\"button\":{\"type\":\"string\"},\"double\":{\"type\":\"number\"}},\"required\":[\"name\"]}}" +
            "]";
    }

    // ---- 托盘（默认显示；右键菜单；隐藏后重启服务恢复） ----
    // NotifyIcon.Text 有 63 字符硬上限, 超了直接抛异常 -> 整个托盘初始化失败 -> 服务起不来 (2026-09-07 踩过: 加了【管理员】标记就超了)
    // 所以这里统一截断, 宁可少显示几个字符也绝不让它把服务带崩
    static string TrayTip()
    {
        string s = "Win Desktop Helper v" + APP_VERSION + (IsElevated() ? "【管理员】" : "【普通权限】") + "\n" + BuildStamp() + " | :18800"; // [2026-10-16] 去掉"build "前缀: 63 字符上限内 :18800 才显示得全(之前被截成 :188)
        return s.Length > 62 ? s.Substring(0, 62) : s;
    }
    static void InitTray()
    {
        TrayIcon = new NotifyIcon();
        TrayIcon.Icon = BuildIcon();
        TrayIcon.Text = TrayTip(); // NotifyIcon.Text 超 63 字符会抛异常崩掉托盘初始化, 统一走 TrayTip() 截断
        TrayIcon.Visible = true;
        ContextMenuStrip menu = new ContextMenuStrip();
        // 版本行带构建指纹: 打开菜单一眼确认跑的是不是刚编的 exe (部署自验证)
        menu.Items.Add("v" + APP_VERSION + "  " + (IsElevated() ? "管理员" : "普通权限(受限)") + "  build " + BuildStampShort(), null, null).Enabled = false; // 只读版本+权限显示 (短: 菜单不拉宽; 完整信息悬停图标看 tooltip)

        // 截图 二级菜单 (M1: 区域截图为核心能力, 折叠但置顶)
        ToolStripMenuItem mShot = new ToolStripMenuItem("截图");
        mShot.DropDownItems.Add("区域截图 (框选)", null, delegate { ShowCaptureOverlay(); });
        mShot.DropDownItems.Add("全屏截图", null, delegate
        {
            // 不弹气泡 (用户要求): 保存路径已复制到剪贴板, 打开截图目录即可见
            try { string fp = DoShot(VirtualScreen()); Log("tray shot: " + fp); Clipboard.SetText(fp); }
            catch (Exception ex) { Log("tray shot err: " + ex.Message); }
        });
        mShot.DropDownItems.Add("打开截图目录", null, delegate { try { if (Directory.Exists(ShotDir)) Process.Start("explorer.exe", "\"" + ShotDir + "\""); } catch { } });
        menu.Items.Add(mShot);
        // 剪贴板历史入口: 只有热键太隐蔽(用户找不到/忘了键位), 菜单里给个显眼入口, 并显示当前实际生效的热键
        menu.Items.Add("剪贴板历史 (" + (clipHotkeyName == "" ? "Ctrl+Alt+V" : clipHotkeyName) + ")", null, delegate
        {
            try { ShowClipHistory(); } catch (Exception ex) { Log("clip history menu err: " + ex.Message); }
        });

        // 跨机同步 (Tailscale/局域网 peers, 解 UU 远程复制难)
        ToolStripMenuItem mSync = new ToolStripMenuItem("跨机同步");
        mSync.DropDownItems.Add("推送到其他电脑", null, delegate
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    string txt = "";
                    string gr = ClipboardGet();
                    // 从 get 结果抠 text, 或直接取剪贴板文本
                    Thread sta = new Thread(new ThreadStart(delegate
                    {
                        try { if (Clipboard.ContainsText()) txt = Clipboard.GetText(); } catch { }
                    }));
                    sta.SetApartmentState(ApartmentState.STA); sta.IsBackground = true; sta.Start(); sta.Join(2000);
                    if (txt.Length == 0) { TrayNotify("跨机同步", "当前剪贴板没有文本"); return; }
                    ClipSyncPushToPeers(txt);
                    TrayNotify("跨机同步", "已推送到 " + (clipPeers.Trim().Length == 0 ? "(未配置 peers)" : clipPeers) + " (" + txt.Length + " 字)");
                }
                catch (Exception ex) { Log("sync push menu err: " + ex.Message); }
            });
        });
        // 每个 peer 一个拉取项
        Action buildPullMenus = delegate
        {
            // 清掉旧的拉取项(保留前两项)
            while (mSync.DropDownItems.Count > 2) mSync.DropDownItems.RemoveAt(2);
            string[] ps = (clipPeers == null ? "" : clipPeers).Split('|');
            for (int i = 0; i < ps.Length; i++)
            {
                string peer = ps[i].Trim();
                if (peer.Length == 0) continue;
                string label = "从 " + peer + " 拉取";
                mSync.DropDownItems.Add(label, null, delegate
                {
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        string r = ClipSyncPullFrom(peer);
                        bool ok = r != null && r.StartsWith("{\"ok\":true");
                        TrayNotify("跨机同步", ok ? ("已从 " + peer + " 拉取到本机剪贴板") : ("拉取失败: " + (r == null ? "" : r)));
                    });
                });
            }
        };
        buildPullMenus();
        mSync.DropDownItems.Add(new ToolStripSeparator());
        mSync.DropDownItems.Add("设置 peers…", null, delegate
        {
            string cur = clipPeers;
            string input = ClipPrompt("跨机同步 · peers", "每行或用 | 分隔一台电脑的 helper 地址\n例: http://100.119.140.33:18800|http://100.108.133.82:18800\n(走 Tailscale IP, 两台都需装 win-desktop-helper)", cur);
            if (input != null)
            {
                clipPeers = input.Replace("\r\n", "|").Replace("\n", "|").Trim();
                try
                {
                    // 写进 shot-service.json
                    var d = LoadCfgDict();
                    d["capture.dir"] = Cfg("capture.dir", "");
                    d["capture.hotkeyRegion"] = Cfg("capture.hotkeyRegion", "");
                    d["capture.hotkeyFull"] = Cfg("capture.hotkeyFull", "");
                    d["capture.hotkeyPin"] = Cfg("capture.hotkeyPin", "");
                    d["clipboard.enabled"] = Cfg("clipboard.enabled", "1");
                    d["clipboard.max"] = Cfg("clipboard.max", "50");
                    d["clipboard.ignoreApps"] = Cfg("clipboard.ignoreApps", "");
                    d["clipboard.peers"] = clipPeers;
                    d["clipboard.syncPush"] = clipSyncPush == 1 ? "1" : "0";
                    d["volume.enabled"] = Cfg("volume.enabled", "1");
                    d["volume.step"] = Cfg("volume.step", "2");
                    d["volume.reverse"] = Cfg("volume.reverse", "0");
                    d["pick.enabled"] = Cfg("pick.enabled", "1");
                    d["pick.askEndpoint"] = Cfg("pick.askEndpoint", "");
                    d["pick.askKey"] = Cfg("pick.askKey", "");
                    d["pick.askModel"] = Cfg("pick.askModel", "GwV4F");
                    d["pick.askPrompt"] = Cfg("pick.askPrompt", "");
                    d["translate.provider"] = Cfg("translate.provider", "local");
                    d["translate.endpoint"] = Cfg("translate.endpoint", "");
                    d["translate.model"] = Cfg("translate.model", "");
                    d["translate.apiKey"] = Cfg("translate.apiKey", "");
                    d["translate.to"] = Cfg("translate.to", "zh");
                    d["translate.baiduAppId"] = Cfg("translate.baiduAppId", "");
                    d["translate.baiduKey"] = Cfg("translate.baiduKey", "");
                    d["ocr.provider"] = Cfg("ocr.provider", "qwen3vl");
                    d["ocr.endpoint"] = Cfg("ocr.endpoint", "");
                    d["ocr.model"] = Cfg("ocr.model", "");
                    d["ocr.apiKey"] = Cfg("ocr.apiKey", "");
                    d["ocr.apiKeys"] = Cfg("ocr.apiKeys", "");
                    SaveCfgDict(d);
                }
                catch (Exception ex) { Log("peers save err: " + ex.Message); }
                buildPullMenus();
                TrayNotify("跨机同步", "peers 已更新: " + clipPeers);
            }
        });
        mSync.DropDownItems.Add(clipSyncPush == 1 ? "✓ 自动推送(点此关)" : "自动推送(点此开)", null, delegate
        {
            clipSyncPush = clipSyncPush == 1 ? 0 : 1;
            try
            {
                var d = LoadCfgDict();
                d["capture.dir"] = Cfg("capture.dir", "");
                d["capture.hotkeyRegion"] = Cfg("capture.hotkeyRegion", "");
                d["capture.hotkeyFull"] = Cfg("capture.hotkeyFull", "");
                d["capture.hotkeyPin"] = Cfg("capture.hotkeyPin", "");
                d["clipboard.enabled"] = Cfg("clipboard.enabled", "1");
                d["clipboard.max"] = Cfg("clipboard.max", "50");
                d["clipboard.ignoreApps"] = Cfg("clipboard.ignoreApps", "");
                d["clipboard.peers"] = clipPeers;
                d["clipboard.syncPush"] = clipSyncPush == 1 ? "1" : "0";
                d["volume.enabled"] = Cfg("volume.enabled", "1");
                d["volume.step"] = Cfg("volume.step", "2");
                d["volume.reverse"] = Cfg("volume.reverse", "0");
                d["pick.enabled"] = Cfg("pick.enabled", "1");
                d["pick.askEndpoint"] = Cfg("pick.askEndpoint", "");
                d["pick.askKey"] = Cfg("pick.askKey", "");
                d["pick.askModel"] = Cfg("pick.askModel", "GwV4F");
                d["pick.askPrompt"] = Cfg("pick.askPrompt", "");
                d["translate.provider"] = Cfg("translate.provider", "local");
                d["translate.endpoint"] = Cfg("translate.endpoint", "");
                d["translate.model"] = Cfg("translate.model", "");
                d["translate.apiKey"] = Cfg("translate.apiKey", "");
                d["translate.to"] = Cfg("translate.to", "zh");
                d["translate.baiduAppId"] = Cfg("translate.baiduAppId", "");
                d["translate.baiduKey"] = Cfg("translate.baiduKey", "");
                d["ocr.provider"] = Cfg("ocr.provider", "qwen3vl");
                d["ocr.endpoint"] = Cfg("ocr.endpoint", "");
                d["ocr.model"] = Cfg("ocr.model", "");
                d["ocr.apiKey"] = Cfg("ocr.apiKey", "");
                d["ocr.apiKeys"] = Cfg("ocr.apiKeys", "");
                SaveCfgDict(d);
            }
            catch (Exception ex) { Log("syncPush save err: " + ex.Message); }
            TrayNotify("跨机同步", clipSyncPush == 1 ? "自动推送已开：本机复制会推到 peers" : "自动推送已关");
        });
        menu.Items.Add(mSync);

        // 工具 二级菜单 (MCP/更新/日志等低频项折叠)
        ToolStripMenuItem mTools = new ToolStripMenuItem("工具");
        mTools.DropDownItems.Add("检查更新", null, delegate
        {
            try
            {
                string v = LatestVersion();
                if (v == null) MessageBox.Show("无法连接 GitHub，请检查网络", "Win Desktop Helper", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                else if (IsNewerVersion(v)) { MessageBox.Show("发现新版本 v" + v.TrimStart('v', 'V') + "，正在自动静默更新...", "Win Desktop Helper", MessageBoxButtons.OK, MessageBoxIcon.Information); Thread.Sleep(800); DoUpdateSilent(true); }
                else MessageBox.Show("已是最新版本 v" + APP_VERSION, "Win Desktop Helper", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex) { MessageBox.Show("检查失败: " + ex.Message, "Win Desktop Helper", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        });
        mTools.DropDownItems.Add("打开日志", null, delegate { try { if (File.Exists(LogPath)) Process.Start("notepad.exe", "\"" + LogPath + "\""); } catch { } });
        mTools.DropDownItems.Add("以管理员重启", null, delegate
        {
            try
            {
                // UAC 由用户确认; 确认后退出当前实例, 新实例以管理员拉起 (iss [Run] 的自启仍是普通权限)
                string exe = Process.GetCurrentProcess().MainModule.FileName;
                var psi = new ProcessStartInfo(exe); psi.UseShellExecute = true; psi.Verb = "runas";
                Process.Start(psi);
                Log("elevate restart requested");
                Thread.Sleep(800);
                Environment.Exit(0);
            }
            catch (System.ComponentModel.Win32Exception) { TrayNotify("已取消", "未提升管理员权限, 服务保持普通权限运行"); }
            catch (Exception ex) { Log("elevate restart err: " + ex.Message); TrayNotify("重启失败", ex.Message); }
        });
        mTools.DropDownItems.Add("复制 MCP 接入配置", null, delegate
        {
            try
            {
                string bridge = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "mcp-bridge.js").Replace("\\", "/");
                string txt = "【Win Desktop Helper MCP 接入配置】\n\n" +
                    "[Claude Desktop] claude_desktop_config.json 的 mcpServers 加:\n" +
                    "  \"win-desktop-helper\": { \"command\": \"node\", \"args\": [\"" + bridge + "\"] }\n\n" +
                    "[DSH] ~/.dsh/mcp-servers.json 的 servers 数组加:\n" +
                    "  { \"id\":\"win-desktop-helper\", \"serverName\":\"win-desktop-helper\", \"transport\":\"stdio\",\n" +
                    "    \"command\":\"node\", \"args\":[\"" + bridge + "\"], \"enabled\":true }\n" +
                    "    （若 DSH 要求绝对路径，把 command 改成 node.exe 全路径，如 C:/Program Files/nodejs/node.exe）\n\n" +
                    "[通用] command=node, args=[" + bridge + "]";
                Clipboard.SetText(txt);
                TrayIcon.ShowBalloonTip(2000, "已复制 MCP 配置", "粘贴到 Claude Desktop / DSH mcp-servers.json 即可接入", ToolTipIcon.Info);
            }
            catch (Exception ex) { Log("tray mcp cfg err: " + ex.Message); }
        });
        mTools.DropDownItems.Add("项目主页 (GitHub)", null, delegate { try { Process.Start(REPO_URL); } catch { } });
        menu.Items.Add(mTools);

        // M3: 设置/百度翻译登录入口 (用户自助填 appid/key, 存 json 热生效)
        menu.Items.Add("设置...", null, delegate { try { ShowSettingsForm(); } catch (Exception ex) { Log("settings err: " + ex.Message); } });

        // 录屏停止入口 (退出程序不再等于录屏失控: 录制中 ProcessExit 兜底落盘; 这里给显式停止)
        ToolStripMenuItem mRecStop = new ToolStripMenuItem("⏹ 停止录制", null, delegate
        {
            try
            {
                string r = RecordStop();
                CaptureOverlay.CloseRecordHud();
                CloseRecBorder();
                Log("record stop via tray: " + r);
                string file = "";
                int p1 = r.IndexOf("\"file\":\"");
                if (p1 >= 0) { int p2 = r.IndexOf("\"", p1 + 9); file = r.Substring(p1 + 9, p2 - p1 - 9); }
                TrayNotify("录屏已保存", string.IsNullOrEmpty(file) ? r : file);
            }
            catch (Exception ex) { Log("tray rec stop err: " + ex.Message); }
        });
        menu.Items.Add(mRecStop);
        menu.Opening += delegate { mRecStop.Enabled = recording; }; // 打开菜单时按录制状态亮/灰

        menu.Items.Add("隐藏托盘图标", null, delegate { TrayIcon.Visible = false; Log("tray hidden (restart service to show again)"); });
        menu.Items.Add("退出服务", null, delegate { Log("tray exit requested"); Environment.Exit(0); });
        TrayIcon.ContextMenuStrip = menu;
        TrayIcon.DoubleClick += delegate
        {
            try { string fp = DoShot(VirtualScreen()); Log("tray dblclick shot: " + fp); Clipboard.SetText(fp); }
            catch (Exception ex) { Log("tray dblclick err: " + ex.Message); }
        };
        // 启动气泡报构建指纹: 用户每次启动肉眼确认"跑的是不是刚编的" (部署自验证)
        TrayNotify("已启动 v" + APP_VERSION + (IsElevated() ? "（管理员）" : "（普通权限，受限）"), "build " + BuildStamp() + " — 与编译时间一致即新代码生效");
        Log("tray icon ready, build=" + BuildStamp());
        try { KillStuckOpenWith(); } catch { } // 启动即清一次卡死的 OpenWith
        try
        {
            Thread clipClean = new Thread(new ThreadStart(ClipCleanupLoop));
            clipClean.IsBackground = true;
            clipClean.Start();
            Log("clip cleanup loop started (daily 00:01)");
        }
        catch (Exception ex) { Log("clip cleanup start err: " + ex.Message); }
    }

    // 代码绘制托盘图标: 深蓝圆底 + 白色镜头圈 + 青色核心
    static Icon BuildIcon()
    {
        Bitmap bmp = new Bitmap(32, 32);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (SolidBrush bg = new SolidBrush(Color.FromArgb(45, 90, 210))) g.FillEllipse(bg, 2, 2, 28, 28);
            using (Pen rim = new Pen(Color.White, 3f)) g.DrawEllipse(rim, 7, 7, 18, 18);
            using (SolidBrush core = new SolidBrush(Color.FromArgb(120, 220, 255))) g.FillEllipse(core, 13, 13, 6, 6);
        }
        IntPtr h = bmp.GetHicon();
        Icon ic = (Icon)Icon.FromHandle(h).Clone();
        DestroyIcon(h);
        bmp.Dispose();
        return ic;
    }
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
}