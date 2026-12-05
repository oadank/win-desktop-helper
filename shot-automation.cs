using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

// T2 自动化能力扩展: 窗口管理 / 鼠标按住拖拽 / 键按住 / 剪贴板写入 / UIA 元素树
// 与 shot-service.cs 同属 ShotService 类(partial), 共享 Log/FindWindowByTitle/KeyEvent/JsonEscape 等
// 编译需追加引用 (GAC): UIAutomationClient.dll + UIAutomationTypes.dll
partial class ShotService
{
    // ==================== 窗口管理 ====================
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool MoveWindow(IntPtr h, int x, int y, int w, int hh, bool repaint);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);

    const int SW_MAXIMIZE = 3, SW_MINIMIZE = 6, SW_RESTORE = 9, SW_SHOW = 5;
    const uint WM_CLOSE = 0x0010;

    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);
    [DllImport("user32.dll")] static extern IntPtr SetFocus(IntPtr hWnd); // 键盘焦点 (≠前台; Esc 能否收到靠它, 2026-10-18)

    // 置前: Windows 前台锁会拒绝后台进程的 SetForegroundWindow —
    // 三级策略: 直接置前 -> AttachThreadInput 挂前台输入队列再置前 -> 模拟 ALT 松开解锁再置前
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int idx);
    const int GWL_EXSTYLE = -20;
    const int WS_EX_TOOLWINDOW = 0x80;

    [DllImport("user32.dll")] static extern IntPtr ChildWindowFromPointEx(IntPtr parent, POINT pt, uint flags); // CWP_SKIPINVISIBLE|CWP_SKIPTRANSPARENT
    [DllImport("user32.dll")] static extern bool ScreenToClient(IntPtr h, ref POINT pt);
    const uint CWP_SKIPINVISIBLE = 0x1, CWP_SKIPTRANSPARENT = 0x2;

    // 光标处的检测目标窗口 (跳过自己/工具窗/最小化/cloaked 幻影/桌面), 并下钻到最深层子窗口。
    // PixPin 同款灵敏度的关键 = 子窗口下钻: Electron/浏览器/IDE 的侧栏/正文/输入区都是子 HWND,
    // 只回顶层时整个应用一个大框 (实测 zcode 高亮全窗); 下钻后高亮贴到内容区。深度上限防病态嵌套。
    static IntPtr WindowFromPointEx(POINT p, IntPtr exclude) { return WindowFromPointEx(p, exclude, true, null); }
    // deep=false: 只回顶层窗口 (PixPin「UI 检测 = 仅窗口」档)
    // path: 顺路收集下钻经过的每一层 HWND (顶层 → 最深), 供「滚轮切换父子元素」用
    static IntPtr WindowFromPointEx(POINT p, IntPtr exclude, bool deep, System.Collections.Generic.List<IntPtr> path)
    {
        IntPtr top = IntPtr.Zero;
        // 任务栏特判 (2026-10-17 实测): EnumWindows 枚举不到 Shell_TrayWnd (diag trayEnumSeen=false),
        // 任务栏识别全靠这里 — 用常驻快照 (RefreshTaskbarWindows 5s 自刷新) 先查
        IntPtr[] tbs = taskbarWnds;
        foreach (IntPtr tw in tbs)
        {
            try
            {
                if (tw == exclude || tw == IntPtr.Zero || !IsWindowVisible(tw)) continue;
                RECT tr;
                if (!GetWindowRect(tw, out tr)) continue;
                if (p.x >= tr.Left && p.x < tr.Right && p.y >= tr.Top && p.y < tr.Bottom) { top = tw; break; }
            }
            catch { }
        }
        if (top == IntPtr.Zero) EnumWindows(delegate (IntPtr h, IntPtr lp)
        {
            try
            {
                if (h == exclude || !IsWindowVisible(h)) return true;
                StringBuilder cn0 = new StringBuilder(64);
                GetClassNameW(h, cn0, 64);
                string cname0 = cn0.ToString();
                bool isShellBar = cname0 == "Shell_TrayWnd"; // 主任务栏: 带 TOOLWINDOW 样式但合法目标 (PixPin 可框可标)
                if (!isShellBar && (GetWindowLong(h, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return true;
                // 不再按"自家进程"整锅排除: 否则截图永远认不到自家窗口 (实测: 对着自家设置窗连大框都不出, PixPin 能认到里面的输入框)。
                // 自家浮窗里该排的各有归属: 遮罩=调用方 exclude 参数; 工具条/属性栏/下拉=遮罩的子 Panel (非顶级窗, 本就不进枚举);
                // 贴图窗/结果窗 = 合法截图目标, 该认就认。
                RECT r;
                if (!GetWindowRect(h, out r)) return true;
                if (r.Left < -30000) return true; // 最小化
                if (p.x >= r.Left && p.x < r.Right && p.y >= r.Top && p.y < r.Bottom)
                {
                    int cloaked;
                    if (DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return true; // UWP 幻影窗: rect 在但不可见
                    if (cname0 == "Progman" || cname0 == "WorkerW") return true; // 桌面: 高亮全屏无意义
                    top = h; return false;
                }
            }
            catch { }
            return true;
        }, IntPtr.Zero);
        if (top == IntPtr.Zero) return IntPtr.Zero;
        if (path != null) path.Add(top);
        if (!deep) return top;
        // 子窗口下钻: ChildWindowFromPointEx 的 pt 是父窗口客户区坐标, 每层都要 ScreenToClient
        IntPtr cur = top;
        for (int i = 0; i < 12; i++)
        {
            POINT cp = p; ScreenToClient(cur, ref cp);
            IntPtr child = ChildWindowFromPointEx(cur, cp, CWP_SKIPINVISIBLE | CWP_SKIPTRANSPARENT);
            if (child == IntPtr.Zero || child == cur) break;
            RECT cr;
            if (!GetWindowRect(child, out cr) || cr.Right <= cr.Left || cr.Bottom <= cr.Top) break;
            cur = child;
            if (path != null) path.Add(cur);
        }
        return cur;
    }

    // 冻结修复用: 窗口放置状态
    [StructLayout(LayoutKind.Sequential)]
    struct WpRect { public int left, top, right, bottom; }
    [StructLayout(LayoutKind.Sequential)]
    struct WINDOWPLACEMENT
    {
        public uint length; public uint flags; public uint showCmd;
        public System.Drawing.Point ptMinPosition, ptMaxPosition; public WpRect rcNormalPosition;
    }
    [DllImport("user32.dll")] static extern bool GetWindowPlacement(IntPtr h, ref WINDOWPLACEMENT lpwndpl);
    [DllImport("user32.dll")] static extern bool SetWindowPlacement(IntPtr h, ref WINDOWPLACEMENT lpwndpl);
    [DllImport("user32.dll")] static extern bool RedrawWindow(IntPtr h, IntPtr lprc, IntPtr hrgn, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")] static extern IntPtr GetWindowLongPtr64(IntPtr h, int nIndex);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")] static extern IntPtr SetWindowLongPtr64(IntPtr h, int nIndex, IntPtr dwNewLong);
    const int GWL_STYLE = -16;
    const long WS_VISIBLE = 0x10000000L, WS_EX_TRANSPARENT = 0x20L, WS_EX_NOACTIVATE = 0x08000000L;
    const uint RDW_INVALIDATE = 0x0001, RDW_UPDATENOW = 0x0100, RDW_ALLCHILDREN = 0x0080, RDW_FRAME = 0x0400;

    // 唤回窗口并真正解冻。外部硬 ShowWindow 显示 Electron 隐藏窗, 应用内部状态常常没同步:
    // 残留 WS_EX_TRANSPARENT(鼠标穿透, 看得见点不动) / WS_EX_NOACTIVATE / 缺 WS_VISIBLE / 放置状态还是隐藏。
    static string WinActivate(IntPtr h)
    {
        if (h == IntPtr.Zero) return "{\"ok\":false,\"error\":\"window not found\"}";
        bool wasHidden = !IsWindowVisible(h);
        bool wasIconic = IsIconic(h);
        var fixes = new List<string>();

        // 1) 清掉"看得见点不动"的样式残留
        try
        {
            long exv = GetWindowLongPtr64(h, GWL_EXSTYLE).ToInt64();
            long remove = 0;
            if ((exv & WS_EX_TRANSPARENT) != 0) { remove |= WS_EX_TRANSPARENT; fixes.Add("cleared_WS_EX_TRANSPARENT(鼠标穿透,点不动的主因)"); }
            if ((exv & WS_EX_NOACTIVATE) != 0) { remove |= WS_EX_NOACTIVATE; fixes.Add("cleared_WS_EX_NOACTIVATE(拒绝激活)"); }
            if (remove != 0) SetWindowLongPtr64(h, GWL_EXSTYLE, new IntPtr(exv & ~remove));
            long st = GetWindowLongPtr64(h, GWL_STYLE).ToInt64();
            if ((st & WS_VISIBLE) == 0) { SetWindowLongPtr64(h, GWL_STYLE, new IntPtr(st | WS_VISIBLE)); fixes.Add("added_WS_VISIBLE"); }
        }
        catch { }

        // 2) 用 SetWindowPlacement 恢复: 走应用自己的窗口过程, 比裸 ShowWindow 更容易让内部状态跟上
        if (wasHidden || wasIconic)
        {
            try
            {
                WINDOWPLACEMENT wp = new WINDOWPLACEMENT();
                wp.length = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(WINDOWPLACEMENT));
                if (GetWindowPlacement(h, ref wp)) { wp.showCmd = 1; wp.flags = 0; SetWindowPlacement(h, ref wp); fixes.Add("SetWindowPlacement(SW_SHOWNORMAL)"); }
            }
            catch { }
            ShowWindow(h, SW_RESTORE);
            ShowWindow(h, SW_SHOW);
        }
        // 3) 强制重绘解冻 (不重绘的话画面可能是旧帧, 像冻住)
        try { RedrawWindow(h, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_UPDATENOW | RDW_ALLCHILDREN | RDW_FRAME); } catch { }

        bool ok = SetForegroundWindow(h);
        string via = "direct";
        if (!ok)
        {
            IntPtr fg = GetForegroundWindow();
            uint fgPid; uint fgTid = GetWindowThreadProcessId(fg, out fgPid);
            uint myTid = GetCurrentThreadId();
            if (fgTid != 0 && fgTid != myTid)
            {
                AttachThreadInput(myTid, fgTid, true);
                ok = SetForegroundWindow(h);
                AttachThreadInput(myTid, fgTid, false);
                via = "attach";
            }
        }
        if (!ok)
        {
            keybd_event(0x12, 0, 0, UIntPtr.Zero);           // ALT down: 解除前台锁
            ok = SetForegroundWindow(h);
            keybd_event(0x12, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            via = "alt";
        }
        Log("win activate: " + h + " ok=" + ok + " via=" + via + " fixes=" + string.Join("|", fixes.ToArray()));
        Thread.Sleep(250);
        IntPtr nowFg = GetForegroundWindow();
        bool front = nowFg == h;
        // 2026-10-22 P1-5 (Edge 实战): activated:true,foreground:true 但窗口实际没到前台, 出现过 2 次。
        // 复核不符时重试一次 (ALT 解前台锁 + SetForegroundWindow), 结果如实报, 不再让假 activated 出门。
        bool retried = false;
        if (!front)
        {
            retried = true;
            keybd_event(0x12, 0, 0, UIntPtr.Zero);
            ok = SetForegroundWindow(h);
            keybd_event(0x12, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            Thread.Sleep(200);
            nowFg = GetForegroundWindow();
            front = nowFg == h;
            if (front) via += "+retry";
            Log("win activate retry: h=" + h + " ok=" + ok + " front=" + front);
        }
        string fixStr = fixes.Count > 0 ? ",\"fixes\":[\"" + string.Join("\",\"", fixes.ToArray()) + "\"]" : "";
        string warn = "";
        if (!front)
            warn = ",\"warn\":\"激活后前台窗口不是它(当前前台 hwnd=" + nowFg.ToInt64() + ", 已重试 1 次仍失败) — 这次唤回是假的, 点它会没反应。换 tray_click 走应用自身恢复, 或关掉重开\"" +
                   ",\"retried\":true";
        else if (retried)
            warn = ",\"retried\":true";
        else if (wasHidden)
            warn = ",\"warn\":\"这个窗口激活前是隐藏态。已清穿透样式+强制重绘, 若仍点不动: 用 tray_click 双击托盘图标让应用自己恢复, 或关闭重开(隐藏态唤回的应用内部状态可能没跟上)\"";
        return "{\"ok\":true,\"activated\":" + (ok ? "true" : "false") + ",\"via\":\"" + via + "\",\"foreground\":" + (front ? "true" : "false") + ",\"wasHidden\":" + (wasHidden ? "true" : "false") + fixStr + warn + "}";
    }

    static string WinShow(IntPtr h, int cmd, string name)
    {
        if (h == IntPtr.Zero) return "{\"ok\":false,\"error\":\"window not found\"}";
        bool ok = ShowWindow(h, cmd);
        return "{\"ok\":true,\"" + name + "\":" + (ok ? "true" : "false") + "}";
    }

    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    static string WinClose(IntPtr h)
    {
        if (h == IntPtr.Zero) return "{\"ok\":false,\"error\":\"window not found\"}";
        if (!IsWindow(h)) return "{\"ok\":false,\"error\":\"invalid handle\"}"; // W3: 无效句柄曾报 closed:true
        // PostMessage 不等目标线程: SendMessage(WM_CLOSE) 会同步等待, 遇未保存对话框/忙窗口把 HTTP 挂 35s (实测)
        if (!PostMessage(h, WM_CLOSE, IntPtr.Zero, IntPtr.Zero)) return "{\"ok\":false,\"error\":\"post failed\"}";
        // 校验 2s 内窗口真消失, 返回值反映真实结果
        for (int t = 0; t < 10; t++)
        {
            Thread.Sleep(200);
            if (!IsWindow(h) || !IsWindowVisible(h)) return "{\"ok\":true,\"closed\":true}";
        }
        Log("win close: window still alive (可能未保存对话框)");
        return "{\"ok\":true,\"closed\":false,\"hint\":\"window still alive - 可能有未保存对话框, 用 ui_find name=保存 定位处理\"}";
    }

    static string WinMove(IntPtr h, int x, int y, int w, int hh)
    {
        if (h == IntPtr.Zero) return "{\"ok\":false,\"error\":\"window not found\"}";
        if (!IsWindow(h)) return "{\"ok\":false,\"error\":\"invalid handle\"}";
        if (w < 50 || hh < 50) return "{\"ok\":false,\"error\":\"w/h must be >= 50\"}"; // W1: 零宽高曾被静默吞
        var vs = System.Windows.Forms.SystemInformation.VirtualScreen;
        bool clamped = false;
        if (x < vs.X) { x = vs.X; clamped = true; }
        if (y < vs.Y) { y = vs.Y; clamped = true; }
        if (x + w > vs.Right) { x = Math.Max(vs.X, vs.Right - w); clamped = true; }
        if (y + hh > vs.Bottom) { y = Math.Max(vs.Y, vs.Bottom - hh); clamped = true; } // W1: 负坐标 clamp 到可视区, 窗口不再飞丢
        bool iconic = false;
        try { iconic = IsIconic(h); } catch { }
        if (iconic) { ShowWindow(h, 9); Thread.Sleep(150); } // W2: 最小化窗口 SetWindowPos 无效, 先 restore 再 move
        bool ok = MoveWindow(h, x, y, w, hh, true);
        RECT rc; GetWindowRect(h, out rc);
        return "{\"ok\":true,\"moved\":" + (ok ? "true" : "false") + (clamped ? ",\"clamped\":true" : "") + (iconic ? ",\"restoredFirst\":true" : "") +
               ",\"rect\":{\"x\":" + rc.Left + ",\"y\":" + rc.Top + ",\"w\":" + (rc.Right - rc.Left) + ",\"h\":" + (rc.Bottom - rc.Top) + "}}";
    }

    [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr h);

    // ==================== Win+Z 系统 Snap Layouts（三均分/任意布局真系统吸附） ====================
    // 老大确认: Win+Z = 系统全部贴边选项。三均分没有官方 Win+方向快捷键，必须走 Win+Z。
    // 本机实测(2026-09-11): **三均分 layout=6** zone=1/2/3=左/中/右; layout=9 是中间大两边小, 勿当三均分。
    // 键盘流: 激活窗 → Win+Z → 数字选布局 → 数字选区域。
    // Esc **只在明确取消时**发; 连续多窗贴靠默认不 Esc(否则会掐掉 Snap Assist, 下一窗接不上)。
    // 布局/区域序号随窗宽、Win11 小版本变化 —— 可用 layout=/zone= 覆盖。
    static void KbdTap(byte vk)
    {
        keybd_event(vk, 0, 0, UIntPtr.Zero);
        Thread.Sleep(15);
        keybd_event(vk, 0, 2, UIntPtr.Zero);
        Thread.Sleep(40);
    }
    static void KbdEsc()
    {
        keybd_event(0x1B, 0, 0, UIntPtr.Zero);
        keybd_event(0x1B, 0, 2, UIntPtr.Zero);
        Thread.Sleep(60);
    }
    static void KbdWinZ()
    {
        keybd_event(0x5B, 0, 0, UIntPtr.Zero);
        Thread.Sleep(20);
        KbdTap(0x5A); // Z
        keybd_event(0x5B, 0, 2, UIntPtr.Zero);
        Thread.Sleep(400); // 等 Snap Layouts 条出现
    }
    static byte DigitVk(int n)
    {
        if (n < 1) n = 1;
        if (n > 9) n = 9;
        return (byte)(0x30 + n); // VK_0..VK_9
    }

    // ==================== Snap Assist 方向键填位（老大方案 2026-09-11, 零鼠标零坐标） ====================
    // 老大定论: 每窗各自 Win+Z = 独立窗不联动; 正确 = 第一个窗 Win+Z 选布局, Snap Assist 悬浮其余窗缩略图,
    // **方向键移动焦点 + Enter 确认**（点缩略图会点错位, 弃用鼠标）。实现: 读 FocusedElement.Name 匹配目标 → Enter。
    // 焦点扫描序列 →×6 ↓ ↑ ←×6, 卡死(同名连读×3)用 Tab 跳出, 9s 超时带轨迹报错。
    static string SnapAssistKbdOne(string match)
    {
        try
        {
            var trail = new StringBuilder();
            string last = "";
            int stuck = 0;
            byte[] seq = { 0x27,0x27,0x27,0x27,0x27,0x27, 0x28, 0x26, 0x25,0x25,0x25,0x25,0x25,0x25 };
            int i = 0;
            int deadline = Environment.TickCount + 9000;
            while (Environment.TickCount < deadline)
            {
                var fe = System.Windows.Automation.AutomationElement.FocusedElement;
                string n = ""; try { n = fe.Current.Name ?? ""; } catch { }
                if (trail.Length < 400) trail.Append("[").Append(JsonEscape(n.Length > 24 ? n.Substring(0, 24) : n)).Append("]");
                if (!string.IsNullOrEmpty(n) && n.IndexOf(match, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    // 只对 XAML 缩略图回车(hwnd==0)。本体窗的 UIA 元素带真 hwnd —— Enter 它=白按(还会拉前台)
                    int fh = 0; try { fh = fe.Current.NativeWindowHandle; } catch { }
                    if (fh != 0) { KbdTap(seq[i < seq.Length ? i : 0]); i++; Thread.Sleep(150); continue; }
                    KbdTap(0x0D); // Enter 确认该缩略图
                    Thread.Sleep(650); // 等落位 / assist 进入下一格
                    Log("snapassist kbd: matched [" + (n.Length > 40 ? n.Substring(0, 40) : n) + "] -> Enter");
                    return "{\"ok\":true,\"matched\":\"" + JsonEscape(n.Length > 60 ? n.Substring(0, 60) : n) + "\"}";
                }
                if (n == last) stuck++; else stuck = 0;
                last = n;
                if (stuck >= 3) { KbdTap(0x09); stuck = 0; Thread.Sleep(140); continue; } // Tab 跳出卡死
                if (i >= seq.Length) { KbdTap(0x09); i = 0; }
                KbdTap(seq[i]); i++;
                Thread.Sleep(150);
            }
            return "{\"ok\":false,\"error\":\"方向键扫描超时没匹配 '" + JsonEscape(match) + "', 焦点轨迹: " + trail.ToString() + "\"}";
        }
        catch (Exception ex) { return "{\"ok\":false,\"error\":\"" + JsonEscape(ex.Message) + "\"}"; }
    }

    // 依次方向键选填 fill 列表; 返回逐项结果
    static string SnapAssistFill(string namesRaw)
    {
        var results = new List<string>();
        string[] names = (namesRaw ?? "").Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (string raw in names)
        {
            string m = raw.Trim();
            if (m.Length == 0) continue;
            string r = SnapAssistKbdOne(m);
            results.Add(r);
            if (r.Contains("\"ok\":false")) { KbdEsc(); break; } // 失败即 Esc: 焦点可能已掉回普通 app, 别让方向键继续在里面乱走
        }
        return "{\"ok\":true,\"fills\":[" + string.Join(",", results) + "]}";
    }

    // Win+Z 键盘流。layoutKey/zoneKey: 0=按 pos 预设; 1-9=显式数字键。escAfter=1 才在结尾 Esc。
    static string WinSnapZ(IntPtr h, string pos, string mon, int layoutKey, int zoneKey, bool escAfter)
    {
        if (h == IntPtr.Zero) return "{\"ok\":false,\"error\":\"window not found\"}";
        if (!IsWindow(h)) return "{\"ok\":false,\"error\":\"invalid handle: 窗口已关闭, 重新 list_apps 采样\"}";
        pos = (pos ?? "").ToLowerInvariant();
        // 预设 → (默认布局号, 默认区域号)。
        // 老大实测定论(2026-09-11): Win+Z 飞出条 1-3 = 动态预设组(把当前 app 自动摆位占格, 一次动多个窗, 不可控);
        // 4-9 = 纯区域分割(不占位)。自动化一律用 4-9!
        //   4=左右两半  5=左大右窄  6=三列均分  7=上下两半  8=2x2四格  9=三列中间大
        int lay = layoutKey, zone = zoneKey;
        if (lay <= 0 || zone <= 0)
        {
            int dLay = 0, dZone = 0;
            switch (pos)
            {
                case "zleft": case "sysleft": dLay = 4; dZone = 1; break;
                case "zright": case "sysright": dLay = 4; dZone = 2; break;
                case "zthirdleft": case "thirdleft": dLay = 6; dZone = 1; break;
                case "zthirdmid": case "thirdmid": case "thirdmiddle": dLay = 6; dZone = 2; break;
                case "zthirdright": case "thirdright": dLay = 6; dZone = 3; break;
                case "ztopleft": case "systopleft": dLay = 8; dZone = 1; break;
                case "ztopright": case "systopright": dLay = 8; dZone = 2; break;
                case "zbottomleft": case "sysbottomleft": dLay = 8; dZone = 3; break;
                case "zbottomright": case "sysbottomright": dLay = 8; dZone = 4; break;
                case "ztop": case "zbottom":
                    return "{\"ok\":false,\"error\":\"纯上下两半不在 4-9 纯分割格里(7=左半+右半上下分)。上/下用 sys 系或 zkbd+layout/zone 手选\"}";
                case "zkbd": default: break;
            }
            if (lay <= 0) lay = dLay;
            if (zone <= 0) zone = dZone;
        }
        if (lay <= 0) lay = 6; // 缺省三列均分(纯分割, 非预设组)
        if (zone <= 0) zone = 1;

        try { if (IsIconic(h)) { ShowWindow(h, SW_RESTORE); Thread.Sleep(150); } } catch { }
        WinActivate(h);
        Thread.Sleep(150);
        KbdWinZ();
        KbdTap(DigitVk(lay));
        Thread.Sleep(220);
        KbdTap(DigitVk(zone));
        // 区域选中后窗常停在 Snap Assist 悬浮预览 —— 不收口=系统不算贴牢(老大: 浮着, 和邻窗不是吸附组)
        // escAfter 默认 true: 这里 Esc = **提交并关掉 Snap Assist**, 不是取消本次贴靠
        // 连续贴多窗时每窗各走完整 Win+Z+Esc, 不要靠 Snap Assist 点选(自动化点不准缩略图)
        Thread.Sleep(350);
        if (escAfter) KbdEsc();
        Thread.Sleep(120);
        RECT rc; GetWindowRect(h, out rc);
        int nowMon = Array.IndexOf(System.Windows.Forms.Screen.AllScreens, System.Windows.Forms.Screen.FromHandle(h)) + 1;
        Log("win snap Win+Z: " + h + " pos=" + pos + " layout=" + lay + " zone=" + zone + " mon=" + nowMon + (escAfter ? " Esc" : " noEsc"));
        return "{\"ok\":true,\"pos\":\"" + JsonEscape(pos) + "\",\"mode\":\"zkbd\",\"layout\":" + lay + ",\"zone\":" + zone +
               ",\"esc\":" + (escAfter ? "true" : "false") +
               ",\"monitor\":" + nowMon + ",\"rect\":{\"x\":" + rc.Left + ",\"y\":" + rc.Top +
               ",\"w\":" + (rc.Right - rc.Left) + ",\"h\":" + (rc.Bottom - rc.Top) + "}}";
    }

    // 窗口贴靠(分屏) —— 把 Win+方向键那套变成工具默认能力
    //   pos: left 左半屏 / right 右半屏 / top 上半 / bottom 下半
    //        topleft 左上 / top right / bottomleft / bottomright (四分之一屏)
    //        max 最大化 / min 最小化 / restore 还原
    //        sysleft|sysright|…  真系统 Win+方向 + Esc
    //        zthirdleft|zthirdmid|zthirdright / zkbd  真系统 Win+Z Snap Layouts + Esc
    //   layout=/zone=  Win+Z 布局/区域数字键(1-9, 缺省按 pos 预设; 三列常=布局3)
    //   monitor: 1..n 指定第几块屏 / next 下一块 / prev 上一块 (不给 = 窗口当前所在屏)
    // 半屏用 MoveWindow 直接算, 比模拟按键稳: 不受前台焦点限制, 多屏可精确指定, 且返回实际 rect 可验证
    static string WinSnap(IntPtr h, string pos, string mon, int cols, int col, int cspan, int rows, int row, int rspan)
    {
        return WinSnap(h, pos, mon, cols, col, cspan, rows, row, rspan, 0, 0, true);
    }
    static string WinSnap(IntPtr h, string pos, string mon, int cols, int col, int cspan, int rows, int row, int rspan, int layoutKey, int zoneKey)
    {
        return WinSnap(h, pos, mon, cols, col, cspan, rows, row, rspan, layoutKey, zoneKey, true);
    }
    static string WinSnap(IntPtr h, string pos, string mon, int cols, int col, int cspan, int rows, int row, int rspan, int layoutKey, int zoneKey, bool escAfter)
    {
        if (h == IntPtr.Zero) return "{\"ok\":false,\"error\":\"window not found\"}";
        if (!IsWindow(h)) return "{\"ok\":false,\"error\":\"invalid handle: 窗口已关闭, 重新 list_apps 采样\"}";
        pos = (pos == "" ? "max" : pos).ToLowerInvariant();
        var screens = System.Windows.Forms.Screen.AllScreens;
        int monIdx = -1;
        if (mon != "")
        {
            int mi;
            if (int.TryParse(mon, out mi) && mi >= 1 && mi <= screens.Length) monIdx = mi - 1;
            else if (mon == "next" || mon == "prev")
            {
                int ci = Array.IndexOf(screens, System.Windows.Forms.Screen.FromHandle(h));
                if (ci < 0) ci = 0;
                monIdx = mon == "next" ? (ci + 1) % screens.Length : (ci - 1 + screens.Length) % screens.Length;
            }
            else return "{\"ok\":false,\"error\":\"monitor 无效: 填 1.." + screens.Length + " 或 next/prev (本机 " + screens.Length + " 块屏)\"}";
        }
        var sc = monIdx >= 0 ? screens[monIdx] : System.Windows.Forms.Screen.FromHandle(h);
        var wa = sc.WorkingArea;
        int x = wa.X, y = wa.Y, w = wa.Width, hh = wa.Height;
        int halfW = wa.Width / 2, restW = wa.Width - halfW, halfH = wa.Height / 2, restH = wa.Height - halfH;

        // Win+Z 系统 Snap Layouts: 三均分等系统布局（真吸附 + Esc）
        // 触发: pos=z* / zkbd / zthird* / 布局键显式给了 layout=
        if (pos.StartsWith("z") || layoutKey > 0)
        {
            return WinSnapZ(h, pos, mon, layoutKey, zoneKey, escAfter);
        }

        // 网格模式: cols/col/colspan + rows/row/rowspan —— 一套参数覆盖 Win11 Snap Layouts 全部布局 + 任意比例
        //   横三等分: cols=3 col=1|2|3      竖屏上中下: rows=3 row=1|2|3
        //   2/3 左:   cols=3 col=1 colspan=2        四等分: cols=2 rows=2 col/row 组合
        //   左半+右上: cols=2 col=1 / cols=4 col=3 rows=2 row=1
        //   真系统三均分请用 pos=zthirdleft|zthirdmid|zthirdright（Win+Z）, 网格是 MoveWindow 画矩形
        bool gridMode = cols > 0 || col > 0 || cspan > 0 || rows > 0 || row > 0 || rspan > 0;
        if (gridMode && !pos.StartsWith("z"))
        {
            if (cols < 1) cols = 1;
            if (rows < 1) rows = 1;
            if (col < 1) col = 1;
            if (row < 1) row = 1;
            if (cspan < 1) cspan = 1;
            if (rspan < 1) rspan = 1;
            if (cols > 12 || rows > 12) return "{\"ok\":false,\"error\":\"cols/rows 最大 12\"}";
            if (col > cols) return "{\"ok\":false,\"error\":\"col 必须 <= cols (你填了 col=" + col + " cols=" + cols + ")\"}";
            if (row > rows) return "{\"ok\":false,\"error\":\"row 必须 <= rows (你填了 row=" + row + " rows=" + rows + ")\"}";
            if (col + cspan - 1 > cols) return "{\"ok\":false,\"error\":\"col+colspan-1 不能超过 cols\"}";
            if (row + rspan - 1 > rows) return "{\"ok\":false,\"error\":\"row+rowspan-1 不能超过 rows\"}";
            int cw = wa.Width / cols, ch = wa.Height / rows;
            int gx = wa.X + (col - 1) * cw;
            int gw = (col + cspan - 1 == cols) ? (wa.Width - (col - 1) * cw) : cspan * cw;
            int gy = wa.Y + (row - 1) * ch;
            int gh = (row + rspan - 1 == rows) ? (wa.Height - (row - 1) * ch) : rspan * ch;
            bool gi = false, gz = false;
            try { gi = IsIconic(h); } catch { }
            try { gz = IsZoomed(h); } catch { }
            if (gi || gz) { ShowWindow(h, SW_RESTORE); Thread.Sleep(150); }
            MoveWindow(h, gx, gy, gw, gh, true);
            Thread.Sleep(180);
            RECT grc; GetWindowRect(h, out grc);
            Log("win snap grid: " + h + " " + cols + "x" + rows + " cell " + col + "," + row + " span " + cspan + "x" + rspan);
            return "{\"ok\":true,\"pos\":\"grid\",\"mode\":\"move\",\"monitor\":" + (Array.IndexOf(screens, System.Windows.Forms.Screen.FromHandle(h)) + 1) +
                   ",\"monitors\":" + screens.Length +
                   ",\"grid\":{\"cols\":" + cols + ",\"col\":" + col + ",\"colspan\":" + cspan + ",\"rows\":" + rows + ",\"row\":" + row + ",\"rowspan\":" + rspan + "}" +
                   ",\"target\":{\"x\":" + gx + ",\"y\":" + gy + ",\"w\":" + gw + ",\"h\":" + gh + "}" +
                   ",\"rect\":{\"x\":" + grc.Left + ",\"y\":" + grc.Top + ",\"w\":" + (grc.Right - grc.Left) + ",\"h\":" + (grc.Bottom - grc.Top) + "}}";
        }

        string mode = "move";
        switch (pos)
        {
            case "left": w = halfW; break;
            case "right": x = wa.X + halfW; w = restW; break;
            case "top": hh = halfH; break;
            case "bottom": y = wa.Y + halfH; hh = restH; break;
            case "topleft": w = halfW; hh = halfH; break;
            case "topright": x = wa.X + halfW; w = restW; hh = halfH; break;
            case "bottomleft": w = halfW; y = wa.Y + halfH; hh = restH; break;
            case "bottomright": x = wa.X + halfW; w = restW; y = wa.Y + halfH; hh = restH; break;
            case "max": case "maximize": mode = "max"; break;
            case "min": case "minimize": mode = "min"; break;
            case "restore": mode = "restore"; break;
            case "sysleft": case "sysright": case "systop": case "sysbottom":
            case "systopleft": case "systopright": case "sysbottomleft": case "sysbottomright":
                // 真·系统吸附: Win+方向(半屏/四分) → Esc 关 Snap Assist
                // 三均分请用 zthirdleft|zthirdmid|zthirdright (Win+Z)
                mode = "syskbd";
                break;
            case "zleft": case "zright": case "zthirdleft": case "zthirdmid": case "zthirdright":
            case "ztopleft": case "ztopright": case "zbottomleft": case "zbottomright": case "zkbd":
            case "thirdleft": case "thirdmid": case "thirdright":
                return WinSnapZ(h, pos, mon, layoutKey, zoneKey, escAfter);
            default: return "{\"ok\":false,\"error\":\"pos 无效: left/right/top/bottom/topleft/topright/bottomleft/bottomright/max/min/restore/sysleft|sysright|systop|sysbottom|systopleft|systopright|sysbottomleft|sysbottomright (sys*=真系统吸附+Esc)\"}";
        }
        bool iconic = false, zoomed = false;
        try { iconic = IsIconic(h); } catch { }
        try { zoomed = IsZoomed(h); } catch { }
        if (mode == "min") ShowWindow(h, SW_MINIMIZE);
        else if (mode == "syskbd")
        {
            // 真·系统吸附: 先激活目标窗, 再 Win+方向; Esc 仅 escAfter=1 时(取消/防 Snap Assist 拉其它窗)
            if (iconic || zoomed) { ShowWindow(h, SW_RESTORE); Thread.Sleep(150); }
            SetForegroundWindow(h);
            Thread.Sleep(80);
            string vkArrow = "0x25"; // left
            if (pos == "sysright" || pos == "systopright" || pos == "sysbottomright") vkArrow = "0x27";
            else if (pos == "systop" || pos == "systopleft" || pos == "systopright") vkArrow = "0x26";
            else if (pos == "sysbottom" || pos == "sysbottomleft" || pos == "sysbottomright") vkArrow = "0x28";
            // Win+方向: 先按 Win, 再主键, 再松主键, 再松 Win
            keybd_event(0x5B, 0, 0, UIntPtr.Zero);
            System.Threading.Thread.Sleep(20);
            ushort av = (ushort)System.Convert.ToUInt16(vkArrow, 16);
            keybd_event((byte)av, 0, 0, UIntPtr.Zero);
            keybd_event((byte)av, 0, 2, UIntPtr.Zero);
            System.Threading.Thread.Sleep(120);
            keybd_event(0x5B, 0, 2, UIntPtr.Zero);
            System.Threading.Thread.Sleep(350);
            if (escAfter)
            {
                keybd_event(0x1B, 0, 0, UIntPtr.Zero); keybd_event(0x1B, 0, 2, UIntPtr.Zero);
                System.Threading.Thread.Sleep(80);
            }
            Thread.Sleep(180);
            RECT src; GetWindowRect(h, out src);
            int nowMonS = Array.IndexOf(screens, System.Windows.Forms.Screen.FromHandle(h)) + 1;
            Log("win snap syskbd: " + h + " pos=" + pos + " mon=" + nowMonS + (escAfter ? " Esc" : " noEsc"));
            return "{\"ok\":true,\"pos\":\"" + pos + "\",\"mode\":\"syskbd\",\"esc\":" + (escAfter ? "true" : "false") +
                   ",\"monitor\":" + nowMonS + ",\"monitors\":" + screens.Length +
                   ",\"rect\":{\"x\":" + src.Left + ",\"y\":" + src.Top + ",\"w\":" + (src.Right - src.Left) + ",\"h\":" + (src.Bottom - src.Top) + "}}";
        }
        else
        {
            if (iconic || zoomed) { ShowWindow(h, SW_RESTORE); Thread.Sleep(150); } // 最小化/最大化状态下 MoveWindow 无效
            if (mode == "max") ShowWindow(h, SW_MAXIMIZE);
            else MoveWindow(h, x, y, w, hh, true);
        }
        Thread.Sleep(180);
        RECT rc; GetWindowRect(h, out rc);
        int nowMon = Array.IndexOf(screens, System.Windows.Forms.Screen.FromHandle(h)) + 1;
        Log("win snap: " + h + " pos=" + pos + " mon=" + nowMon);
        return "{\"ok\":true,\"pos\":\"" + pos + "\",\"mode\":\"" + mode + "\",\"monitor\":" + nowMon + ",\"monitors\":" + screens.Length +
               ",\"target\":{\"x\":" + x + ",\"y\":" + y + ",\"w\":" + w + ",\"h\":" + hh + "}" +
               ",\"rect\":{\"x\":" + rc.Left + ",\"y\":" + rc.Top + ",\"w\":" + (rc.Right - rc.Left) + ",\"h\":" + (rc.Bottom - rc.Top) + "}}";
    }

    // 等待窗口出现 (轮询 FindWindowByTitle)
    static string WinWait(string title, int timeoutMs)
    {
        if (timeoutMs <= 0) timeoutMs = 10000;
        if (timeoutMs > 60000) timeoutMs = 60000;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            IntPtr h = FindWindowByTitle(title);
            if (h != IntPtr.Zero)
            {
                RECT rc; GetWindowRect(h, out rc);
                return "{\"ok\":true,\"found\":true,\"waitedMs\":" + sw.ElapsedMilliseconds +
                       ",\"hwnd\":" + h.ToInt64() + ",\"rect\":{\"x\":" + rc.Left + ",\"y\":" + rc.Top +
                       ",\"w\":" + (rc.Right - rc.Left) + ",\"h\":" + (rc.Bottom - rc.Top) + "}}";
            }
            Thread.Sleep(200);
        }
        return "{\"ok\":true,\"found\":false,\"waitedMs\":" + timeoutMs + "}";
    }

    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int val, int size); // attr 14 = DWMWA_CLOAKED

    // 应用列表: 可见顶层窗口按 Z 序 (排除 cloaked UWP/工具窗/无标题), front=是否前台 — 对标 computer-use list_apps
    static string AppList()
    {
        IntPtr fg = GetForegroundWindow();
        var list = new List<string>();
        EnumWindows(delegate (IntPtr h, IntPtr lp)
        {
            if (!IsWindowVisible(h) || !IsWindow(h)) return true;
            int cloaked;
            if (DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return true; // 虚拟桌面隐藏/挂起的 UWP
            if (((long)GetWindowLong(h, -20) & 0x80) != 0) return true; // WS_EX_TOOLWINDOW
            StringBuilder sb = new StringBuilder(256); GetWindowTextW(h, sb, 256);
            string title = sb.ToString(); if (title.Length == 0) return true;
            uint pid; GetWindowThreadProcessId(h, out pid);
            string proc = "";
            try { proc = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName; } catch { }
            RECT rc; GetWindowRect(h, out rc);
            list.Add("{\"hwnd\":" + h.ToInt64() + ",\"pid\":" + pid + ",\"process\":\"" + JsonEscape(proc) +
                     "\",\"title\":\"" + JsonEscape(title) + "\",\"front\":" + (h == fg ? "true" : "false") +
                     ",\"rect\":{\"x\":" + rc.Left + ",\"y\":" + rc.Top + ",\"w\":" + (rc.Right - rc.Left) + ",\"h\":" + (rc.Bottom - rc.Top) + "}}");
            return true;
        }, IntPtr.Zero);
        return "{\"ok\":true,\"count\":" + list.Count + ",\"apps\":[" + string.Join(",", list.ToArray()) + "]}";
    }

    // 按标题关键词枚举全部匹配窗口 (window_info 只回第一个, 这个回全部 — 对标 list_windows)
    static string WinListByTitle(string keyword)
    {
        var list = new List<string>();
        EnumWindows(delegate (IntPtr h, IntPtr lp)
        {
            if (!IsWindowVisible(h) || !IsWindow(h)) return true;
            StringBuilder sb = new StringBuilder(256); GetWindowTextW(h, sb, 256);
            string title = sb.ToString();
            if (title.Length == 0 || title.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0) return true;
            uint pid; GetWindowThreadProcessId(h, out pid);
            string proc = "";
            try { proc = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName; } catch { }
            RECT rc; GetWindowRect(h, out rc);
            list.Add("{\"hwnd\":" + h.ToInt64() + ",\"pid\":" + pid + ",\"process\":\"" + JsonEscape(proc) +
                     "\",\"title\":\"" + JsonEscape(title) +
                     "\",\"rect\":{\"x\":" + rc.Left + ",\"y\":" + rc.Top + ",\"w\":" + (rc.Right - rc.Left) + ",\"h\":" + (rc.Bottom - rc.Top) + "}}");
            return true;
        }, IntPtr.Zero);
        return "{\"ok\":true,\"title\":\"" + JsonEscape(keyword) + "\",\"count\":" + list.Count + ",\"windows\":[" + string.Join(",", list.ToArray()) + "]}";
    }

    // 按进程枚举可见窗口 (EnumWindows 过滤 pid)
    static string WinListByPid(int pid)
    {
        var list = new List<string>();
        EnumWindows(delegate (IntPtr h, IntPtr lp)
        {
            if (!IsWindowVisible(h)) return true;
            uint wp; GetWindowThreadProcessId(h, out wp);
            if ((int)wp != pid) return true;
            StringBuilder sb = new StringBuilder(256);
            GetWindowTextW(h, sb, 256);
            string title = sb.ToString();
            if (title.Length == 0) return true;
            RECT rc; GetWindowRect(h, out rc);
            list.Add("{\"title\":\"" + JsonEscape(title) + "\",\"hwnd\":" + h.ToInt64() +
                     ",\"rect\":{\"x\":" + rc.Left + ",\"y\":" + rc.Top + ",\"w\":" + (rc.Right - rc.Left) + ",\"h\":" + (rc.Bottom - rc.Top) + "}}");
            return true;
        }, IntPtr.Zero);
        return "{\"ok\":true,\"pid\":" + pid + ",\"count\":" + list.Count + ",\"windows\":[" + string.Join(",", list.ToArray()) + "]}";
    }

    // ==================== 鼠标按住/拖拽 / 光标位置 ====================
    static string MouseDownUp(string button, bool down)
    {
        uint flag;
        if (button == "right") flag = down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP;
        else if (button == "middle") flag = down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP;
        else flag = down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP;
        mouse_event(flag, 0, 0, 0, UIntPtr.Zero);
        return "{\"ok\":true,\"button\":\"" + button + "\",\"action\":\"" + (down ? "down" : "up") + "\"}";
    }

    // 拖拽一条龙: down -> 分步 move -> up
    static string MouseDrag(int x1, int y1, int x2, int y2, int ms)
    {
        if (ms < 50) ms = 50;
        if (ms > 5000) ms = 5000;
        int steps = Math.Max(6, Math.Min(60, ms / 16));
        SetCursorPos(x1, y1);
        Thread.Sleep(80);
        mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(60);
        for (int i = 1; i <= steps; i++)
        {
            int x = x1 + (x2 - x1) * i / steps;
            int y = y1 + (y2 - y1) * i / steps;
            SetCursorPos(x, y);
            Thread.Sleep(ms / steps);
        }
        Thread.Sleep(60);
        mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
        return "{\"ok\":true,\"from\":{\"x\":" + x1 + ",\"y\":" + y1 + "},\"to\":{\"x\":" + x2 + ",\"y\":" + y2 + "}}";
    }

    static string MousePos()
    {
        POINT p;
        GetCursorPos(out p);
        return "{\"ok\":true,\"x\":" + p.x + ",\"y\":" + p.y + "}";
    }

    // ==================== 键按住 ====================
    static string KeyHold(string spec, int ms)
    {
        if (ms < 50) ms = 50;
        if (ms > 10000) ms = 10000;
        // 复用 PressCombo 的解析: 修饰符们 + 主键, 按住 ms 后释放
        string[] parts = spec.Split('+');
        ushort main = KeyToVk(parts[parts.Length - 1].Trim());
        if (main == 0) return "{\"ok\":false,\"error\":\"bad key: " + JsonEscape(spec) + "\"}";
        var mods = new List<ushort>();
        for (int i = 0; i < parts.Length - 1; i++)
        {
            string k = parts[i].Trim().ToLowerInvariant();
            ushort m = 0;
            if (k == "shift") m = 0x10;
            else if (k == "ctrl" || k == "control") m = 0x11;
            else if (k == "alt") m = 0x12;
            else if (k == "win") m = 0x5B;
            if (m != 0) mods.Add(m);
        }
        foreach (ushort m in mods) KeyEvent(m, 0, 0);
        KeyEvent(main, 0, 0);
        Thread.Sleep(ms);
        KeyEvent(main, 0, KEYEVENTF_KEYUP);
        for (int i = mods.Count - 1; i >= 0; i--) KeyEvent(mods[i], 0, KEYEVENTF_KEYUP);
        return "{\"ok\":true,\"keys\":\"" + JsonEscape(spec) + "\",\"heldMs\":" + ms + "}";
    }

    // ==================== 剪贴板写入 (STA 线程安全) ====================
    static string ClipboardSetText(string text)
    {
        string err = null;
        // 串到全局剪贴板锁, 防与 watcher/历史UI 抢 OpenClipboard 导致系统粘贴挂死
        ClipDo(delegate
        {
            try { Clipboard.SetText(text); }
            catch (Exception ex) { err = ex.Message; }
        }, "set-text");
        if (err != null) return "{\"ok\":false,\"error\":\"" + JsonEscape(err) + "\"}";
        return "{\"ok\":true,\"chars\":" + text.Length + "}";
    }

    // 剪贴板图片统一入库: PNG 字节 MD5 作文件名 — 同图去重(3点采样漏检根治) + 重复读零落盘(轮询刷盘根治)
    static string SaveClipboardImage(Image img, out string hash)
    {
        hash = "";
        using (System.IO.MemoryStream ms = new System.IO.MemoryStream())
        {
            img.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            byte[] data = ms.ToArray();
            using (System.Security.Cryptography.MD5 md5 = System.Security.Cryptography.MD5.Create())
                hash = BitConverter.ToString(md5.ComputeHash(data)).Replace("-", "");
            string path = System.IO.Path.Combine(ShotDir, "clip_" + hash + ".png");
            if (!System.IO.File.Exists(path)) { try { System.IO.File.WriteAllBytes(path, data); } catch (Exception ex) { Log("clip img save err: " + ex.Message); } }
            return path;
        }
    }

    // 直读当前剪贴板 (多格式): text / image(存PNG返回路径, AI用Read看图) / files(复制的文件路径列表)
    static string ClipboardGet()
    {
        string result = null;
        Thread t = new Thread(new ThreadStart(delegate
        {
            try
            {
                if (System.Windows.Forms.Clipboard.ContainsImage())
                {
                    Image img = System.Windows.Forms.Clipboard.GetImage();
                    if (img != null)
                    {
                        string hash;
                        string path = SaveClipboardImage(img, out hash); // MD5 命名: 同图复用不刷盘
                        string name = System.IO.Path.GetFileName(path);
                        long bytes = new System.IO.FileInfo(path).Length;
                        result = "{\"ok\":true,\"type\":\"image\",\"file\":\"" + JsonEscape(path) +
                                 "\",\"url\":\"http://127.0.0.1:" + 18800 + "/img/" + JsonEscape(name) +
                                 "\",\"w\":" + img.Width + ",\"h\":" + img.Height + ",\"bytes\":" + bytes + ",\"md5\":\"" + hash + "\"}";
                        img.Dispose();
                    }
                }
                else if (System.Windows.Forms.Clipboard.ContainsFileDropList())
                {
                    var files = System.Windows.Forms.Clipboard.GetFileDropList();
                    var arr = new List<string>();
                    foreach (string f in files) arr.Add("\"" + JsonEscape(f) + "\"");
                    result = "{\"ok\":true,\"type\":\"files\",\"count\":" + arr.Count + ",\"files\":[" + string.Join(",", arr.ToArray()) + "]}";
                }
                else if (System.Windows.Forms.Clipboard.ContainsText())
                {
                    string txt = System.Windows.Forms.Clipboard.GetText();
                    result = "{\"ok\":true,\"type\":\"text\",\"chars\":" + txt.Length + ",\"text\":\"" + JsonEscape(txt) + "\"}";
                }
                else result = "{\"ok\":true,\"type\":\"empty\"}";
            }
            catch (Exception ex) { result = "{\"ok\":false,\"error\":\"" + JsonEscape(ex.Message) + "\"}"; }
        }));
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
        t.Join(3000);
        return result ?? "{\"ok\":false,\"error\":\"clipboard read timeout\"}";
    }

    // ==================== UI Automation 元素树 ====================
    // 端点:
    //   /ui/tree?title=记事本[&max=400]  -> [{i,type,name,enabled,rect,patterns}]
    //   /ui/click?title=xx&i=12          -> Invoke/Toggle/ExpandCollapse, 失败退坐标点击
    //   /ui/set?title=xx&i=12&value=xxx  -> ValuePattern.SetValue (输入框直写)
    //   /ui/read?title=xx&i=12           -> Name/Value/文本
    // 元素索引 = FindAll(Descendants) 平铺顺序, 供 tree -> click/set 引用

    // ==================== 大 DOM 防挂死 (workbuddy D6: Electron 窗口 FindAll 全树物化永久阻塞, max 无效) ====================
    // TreeWalker 逐节点计数即停: max 真正限制遍历成本; 路由层再包 UiCall 硬超时双保险
    static readonly System.Windows.Automation.TreeWalker UaWalker = System.Windows.Automation.TreeWalker.ControlViewWalker;

    static List<System.Windows.Automation.AutomationElement> WalkLimited(System.Windows.Automation.AutomationElement root, int max)
    {
        var list = new List<System.Windows.Automation.AutomationElement>();
        var stack = new Stack<System.Windows.Automation.AutomationElement>();
        PushChildrenReversed(root, stack);
        while (stack.Count > 0 && list.Count < max)
        {
            var e = stack.Pop();
            list.Add(e);
            PushChildrenReversed(e, stack);
        }
        return list;
    }

    static void PushChildrenReversed(System.Windows.Automation.AutomationElement parent, Stack<System.Windows.Automation.AutomationElement> stack)
    {
        var kids = new List<System.Windows.Automation.AutomationElement>();
        System.Windows.Automation.AutomationElement c = null;
        try { c = UaWalker.GetFirstChild(parent); } catch { }
        while (c != null && kids.Count < 2000)
        {
            kids.Add(c);
            try { c = UaWalker.GetNextSibling(c); } catch { c = null; }
        }
        for (int i = kids.Count - 1; i >= 0; i--) stack.Push(kids[i]);
    }

    // ===== UIA 熔断与进程策略 (P1-2 / 抄 web-access B8: 隔离粒度按进程, 不再全服务连坐) =====
    // 旧写法: 全局攒够 3 个泄漏线程就拒绝一切 /ui/* —— 一个 Electron 窗口超时, 微信记事本跟着一起死,
    // 唯一出路是重启 exe。现改为按进程记账: 肇事进程自己进小黑屋, 别的窗口照常用; 另设全局兜底防无上限泄漏。
    static readonly Dictionary<string, int> uiaLeakedByProc = new Dictionary<string, int>();
    static int uiaLeakedTotal = 0;
    const int LEAK_LIMIT_PER_PROC = 2;   // 同一进程攒够 2 个泄漏线程 → 只拒绝该进程的新 ui 调用
    const int LEAK_LIMIT_TOTAL = 8;      // 全局兜底: 累计 8 个说明已经不是个别应用的问题

    // 已知"UIA 一调必挂/必超时"的应用: 拦在入口, 省下那 8 秒, 也不再让它把别人拖进熔断。
    // 依据 = 手册 D8 实测 (2026-09-18): WorkBuddy 主窗口一次 ui_find(name=) 就把全服务打到 "UIA fused: 3 leaked worker threads"。
    static readonly Dictionary<string, string> UiaBan = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        { "workbuddy", "手册 D8 实测: 主窗口 UIA 必超时, 一次 ui_find 就把全服务拖进熔断" }
    };

    // 从 query 里解析目标进程名 (零 UIA 调用, 纯 Win32, 不会因为解析本身挂死)
    static string UiProcNameOf(Dictionary<string, string> q)
    {
        try
        {
            string hs = UiResolveHwnd(q);
            if (hs == null || hs == "") return "";
            long hv = 0; if (!long.TryParse(hs, out hv) || hv <= 0) return "";
            IntPtr h = new IntPtr(hv);
            if (!IsWindow(h)) return "";
            uint tp = 0; GetWindowThreadProcessId(h, out tp);
            if (tp == 0) return "";
            return System.Diagnostics.Process.GetProcessById((int)tp).ProcessName ?? "";
        }
        catch { }
        return "";
    }

    // 入口守卫: 返回 null = 放行; 返回 JSON = 直接当结果发回 (含指路, 不静默失败)
    static string UiGuard(string toolName, Dictionary<string, string> q)
    {
        string proc = UiProcNameOf(q);
        if (proc != "")
        {
            string why;
            if (UiaBan.TryGetValue(proc, out why))
                return "{\"ok\":false,\"blocked_by_policy\":true,\"severity\":\"self_heal\",\"process\":\"" + JsonEscape(proc) +
                       "\",\"error\":\"" + JsonEscape(proc) + " 的 UIA 已被本服务按实测结论禁用 (" + why + ") —— 这次调用没有发出, 不会拖慢服务, 也不会把别的窗口带进熔断。" +
                       "改走: (1) screen_capture 截图+读图定位; (2) mouse_click 点控件中心; (3) 窗口点不动/看不见用 app_restore 或 tray_click 恢复; (4) 确认可解除限制就删掉 shot-automation.cs 里 UiaBan 表中的这一行\"}";
            int leaked;
            lock (uiaLeakedByProc) { uiaLeakedByProc.TryGetValue(proc, out leaked); }
            if (leaked >= LEAK_LIMIT_PER_PROC)
                return "{\"ok\":false,\"fused_for_process\":true,\"severity\":\"self_heal\",\"process\":\"" + JsonEscape(proc) +
                       "\",\"leaked\":" + leaked + ",\"error\":\"" + JsonEscape(proc) + " 已有 " + leaked + " 个 UIA 超时线程未退出, 本进程的 /ui/* 暂时拒绝 (其它窗口不受影响)。" +
                       "降级: screen_capture 截图+坐标操作, 或 app_restore 恢复该应用后再试; 该应用恢复 UIA 能力前不要重复重试\"}";
        }
        if (uiaLeakedTotal >= LEAK_LIMIT_TOTAL)
            return "{\"ok\":false,\"fused_global\":true,\"severity\":\"need_user\",\"leaked\":" + uiaLeakedTotal +
                   ",\"error\":\"累计 " + uiaLeakedTotal + " 个 UIA 泄漏线程, 已超过全局上限 —— 这已经不是单个应用的问题。" +
                   "need_user: 请让用户重启托盘上的 Win Desktop Helper (托盘菜单退出后重新运行), 期间改用截图+坐标路线\"}";
        return null;
    }

    // UIA 调用硬超时: 超时返回降级提示 (后台线程 IsBackground, 进程退出不受影响)
    static readonly List<string> uiaLeaked = new List<string>(); // 超时未死线程登记 (tool@时间), /diag/threads 可查
    static int uiaLeakedCount { get { lock (uiaLeaked) return uiaLeaked.Count; } }

    static string UiCall(string toolName, Func<string> fn, int ms)
    {
        return UiCall(toolName, fn, ms, null);   // 无 q 的旧调用: 不做进程策略, 仍受全局上限保护
    }

    static string UiCall(string toolName, Func<string> fn, int ms, Dictionary<string, string> q)
    {
        string denied = q == null ? null : UiGuard(toolName, q);
        if (denied != null) { Log("ui guard deny " + toolName); return denied; }
        string outp = null;
        Thread th = new Thread(new ThreadStart(delegate
        {
            try { outp = fn(); }
            catch (Exception ex) { outp = "{\"ok\":false,\"error\":\"" + JsonEscape(ex.GetType().Name + ": " + ex.Message) + "\"}"; }
        }));
        th.IsBackground = true;
        th.Start();
        if (!th.Join(ms))
        {
            string proc = q == null ? "" : UiProcNameOf(q);
            if (proc == "") proc = "unknown";
            lock (uiaLeaked) uiaLeaked.Add(toolName + "@" + DateTime.Now.ToString("HH:mm:ss"));
            lock (uiaLeakedByProc)
            {
                int c; uiaLeakedByProc.TryGetValue(proc, out c);
                uiaLeakedByProc[proc] = c + 1;
            }
            uiaLeakedTotal++;
            int myc; lock (uiaLeakedByProc) uiaLeakedByProc.TryGetValue(proc, out myc);
            Log("uia timeout " + toolName + " >" + ms + "ms proc=" + proc + " procLeaked=" + myc + " totalLeaked=" + uiaLeakedTotal);
            return "{\"ok\":false,\"severity\":\"self_heal\",\"leaked_for_process\":" + myc + ",\"leaked_total\":" + uiaLeakedTotal +
                   ",\"error\":\"UIA timeout " + ms + "ms - 疑似大DOM(Electron/聊天应用)。降级: screen_capture 截图+坐标操作, 或更小 max, 或 ui_find 精确 name。" +
                   (myc >= LEAK_LIMIT_PER_PROC ? "该进程已攒 " + myc + " 个超时线程, 后续 /ui/* 会被直接拦下(不再白等 8 秒)" : "") + "\"}";
        }
        return outp ?? "{\"ok\":false,\"error\":\"uia internal\"}";
    }

    static string UiResolveHwnd(Dictionary<string, string> q)
    {
        if (q.ContainsKey("title"))
        {
            IntPtr h = FindWindowByTitle(q["title"]);
            return h.ToInt64() == 0 ? null : h.ToInt64().ToString();
        }
        if (q.ContainsKey("hwnd")) return q["hwnd"];
        return null;
    }

    static string UiTree(Dictionary<string, string> q)
    {
        try
        {
            string hwndStr = UiResolveHwnd(q);
            if (hwndStr == null) return "{\"ok\":false,\"error\":\"window not found\"}";
            IntPtr h = new IntPtr(long.Parse(hwndStr));
            var root = System.Windows.Automation.AutomationElement.FromHandle(h);
            int max = 400;
            if (q.ContainsKey("max")) { int v; if (int.TryParse(q["max"], out v) && v > 0 && v < 5000) max = v; }
            var all = WalkLimited(root, max + 1); // 计数即停 (D6: FindAll 全物化在大DOM永久阻塞)
            var items = new List<string>();
            int n = Math.Min(all.Count, max);
            for (int i = 0; i < n; i++)
            {
                var e = all[i];
                string ctl, name = "";
                try { ctl = e.Current.ControlType.ProgrammaticName.Replace("ControlType.", ""); } catch { ctl = "?"; }
                try { name = e.Current.Name ?? ""; } catch { }
                bool en = true; System.Windows.Rect r2 = new System.Windows.Rect(0, 0, 0, 0);
                try { en = e.Current.IsEnabled; } catch { }
                try { r2 = e.Current.BoundingRectangle; } catch { }
                if (r2.X < -30000 || r2.Width < 0) r2 = new System.Windows.Rect(0, 0, 0, 0); // 最小化/无矩形元素返回 -21亿, 归零
                // value: 编辑类控件读当前内容 (Edit/Document/ComboBox); focused: 是否持有键盘焦点
                string val = null; bool focused = false;
                if (ctl == "Edit" || ctl == "Document" || ctl == "ComboBox")
                {
                    try { object vp; if (e.TryGetCurrentPattern(System.Windows.Automation.ValuePattern.Pattern, out vp)) { val = ((System.Windows.Automation.ValuePattern)vp).Current.Value; if (val != null && val.Length > 200) val = val.Substring(0, 200); } } catch { }
                }
                try { focused = e.Current.HasKeyboardFocus; } catch { }
                var pats = new List<string>();
                try
                {
                    foreach (var pat in e.GetSupportedPatterns())
                    {
                        string pn = pat.ProgrammaticName;
                        if (pn.EndsWith("PatternIdentifiers")) pn = pn.Substring(0, pn.Length - "PatternIdentifiers".Length);
                        else if (pn.EndsWith("Pattern")) pn = pn.Substring(0, pn.Length - "Pattern".Length);
                        pats.Add(pn.ToLowerInvariant());
                    }
                }
                catch { }
                if (name.Length > 80) name = name.Substring(0, 80);
                items.Add("{\"i\":" + i + ",\"type\":\"" + JsonEscape(ctl) + "\",\"name\":\"" + JsonEscape(name) +
                          "\",\"enabled\":" + (en ? "true" : "false") + ",\"focused\":" + (focused ? "true" : "false") +
                          ",\"value\":" + (val == null ? "null" : "\"" + JsonEscape(val) + "\"") +
                          ",\"rect\":{\"x\":" + (int)r2.X + ",\"y\":" + (int)r2.Y + ",\"w\":" + (int)r2.Width + ",\"h\":" + (int)r2.Height + "}" +
                          ",\"ref\":\"" + RefOf(e) + "\",\"pid\":" + PidOf(e) +
                          ",\"offscreen\":" + (UiaOffscreen(e) ? "true" : "false") +
                          ",\"patterns\":\"" + JsonEscape(string.Join(",", pats.ToArray())) + "\"}");
            }
            return "{\"ok\":true,\"hwnd\":" + h.ToInt64() + ",\"count\":" + n + (all.Count > n ? ",\"truncated\":true,\"hint\":\"树没走完, 只返回前 " + max + " 个元素 —— 加大 max= 参数(本端点上限5000)或换更小的窗口缩小范围\"" : "") +
                   ",\"elements\":[" + string.Join(",", items.ToArray()) + "]}";
        }
        catch (Exception ex)
        {
            return "{\"ok\":false,\"error\":\"" + JsonEscape(ex.GetType().Name + ": " + ex.Message) + "\"}";
        }
    }

    // ===== 元素稳定引用 ref (对标 ZCode CUA 的 el.ref) =====
    // 索引 i 跨调用必漂移, 坐标靠模型目视必偏; ref 取 UIA RuntimeId —— 同一元素在窗口生命周期内不变。
    // 命中 ref 缓存直接复用元素对象, 不再重新遍历, 也就没有"点到隔壁"的可能。
    static Dictionary<string, System.Windows.Automation.AutomationElement> UiRefCache =
        new Dictionary<string, System.Windows.Automation.AutomationElement>();
    static readonly Dictionary<string, DateTime> UiRefSeen = new Dictionary<string, DateTime>();
    static object UiRefLock = new object();
    // P0-3: 旧实现这个缓存**只增不减**, 长会话能把整棵 UIA 树常驻内存(每个条目还拽着一个跨进程 RCW)。
    const long REF_TTL_MS = 15 * 60 * 1000;   // 15 分钟没再碰过的元素引用直接丢
    const int REF_MAX = 4000;                 // 硬上限, 防单会话无限膨胀
    static int UiRefTrim()
    {
        int dropped = 0;
        lock (UiRefLock)
        {
            DateTime cutoff = DateTime.Now.AddMilliseconds(-REF_TTL_MS);
            List<string> dead = null;
            foreach (KeyValuePair<string, DateTime> kv in UiRefSeen)
            {
                if (kv.Value < cutoff) { if (dead == null) dead = new List<string>(); dead.Add(kv.Key); }
            }
            if (dead != null)
            {
                for (int i = 0; i < dead.Count; i++) { UiRefCache.Remove(dead[i]); UiRefSeen.Remove(dead[i]); }
                dropped = dead.Count;
            }
            if (UiRefCache.Count > REF_MAX)
            {
                List<KeyValuePair<string, DateTime>> ordered = new List<KeyValuePair<string, DateTime>>(UiRefSeen);
                ordered.Sort(delegate(KeyValuePair<string, DateTime> x, KeyValuePair<string, DateTime> y) { return x.Value.CompareTo(y.Value); });
                int need = UiRefCache.Count - REF_MAX;
                for (int i = 0; i < ordered.Count && need > 0; i++) { UiRefCache.Remove(ordered[i].Key); UiRefSeen.Remove(ordered[i].Key); need--; dropped++; }
            }
        }
        return dropped;
    }
    static int UiRefCount { get { lock (UiRefLock) return UiRefCache.Count; } }

    static string RefOf(System.Windows.Automation.AutomationElement e)
    {
        try
        {
            int[] rid = e.GetRuntimeId();
            if (rid != null && rid.Length > 0)
            {
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < rid.Length; i++) { if (i > 0) sb.Append('.'); sb.Append(rid[i]); }
                string r = sb.ToString();
                lock (UiRefLock) { UiRefCache[r] = e; UiRefSeen[r] = DateTime.Now; }
                return r;
            }
        }
        catch { }
        return "";
    }

    static int PidOf(System.Windows.Automation.AutomationElement e)
    {
        try { return e.Current.ProcessId; } catch { return 0; }
    }

    // 落点归属校验 (对标 ZCode CUA 的 assertClickElementOwnerPid): 坐标点击前先用 hit-test 看这个位置
    // 真正命中谁。命中元素不属于目标进程 = 目标被别的窗口盖住, 点了会落到别人身上 —— 直接拒绝, 不静默乱点。
    static string HitGuard(int x, int y, System.Windows.Automation.AutomationElement target, Dictionary<string, string> q)
    {
        if (q.ContainsKey("nohit") && q["nohit"] == "1") return "";
        int want = PidOf(target);
        System.Windows.Automation.AutomationElement hit = null;
        try { hit = System.Windows.Automation.AutomationElement.FromPoint(new System.Windows.Point(x, y)); } catch { }
        if (hit == null) return "";
        int hp = PidOf(hit);
        string hn = "";
        try { hn = hit.Current.Name ?? ""; } catch { }
        if (want <= 0 || hp <= 0 || hp == want) return "";
        return "{\"ok\":false,\"blocked\":true,\"error\":\"落点归属校验失败: 坐标 " + x + "," + y +
               " 实际命中 pid=" + hp + " 的元素 '" + JsonEscape(hn) + "', 目标元素属于 pid=" + want +
               " —— 目标被别的窗口盖住了, 这一下会点到别人身上(已拦下没点)。先 win_manage activate 把目标窗口置前, 再 ui_find 重新采样 ref\"}";
    }

    static System.Windows.Automation.AutomationElement UiElement(Dictionary<string, string> q)
    {
        // ref 优先: ui_find/ui_tree 返回的 ref 直达元素, 不需要 hwnd 也不需要重新遍历
        string refId = q.ContainsKey("ref") ? q["ref"] : "";
        if (refId != "")
        {
            lock (UiRefLock)
            {
                System.Windows.Automation.AutomationElement cached;
                if (UiRefCache.TryGetValue(refId, out cached) && cached != null)
                {
                    try { string _t = cached.Current.Name; return cached; }
                    catch { UiRefCache.Remove(refId); }
                }
            }
            return null; // ref 失效(元素被销毁/窗口重建) — 调用方要重新 ui_find
        }
        string hwndStr = UiResolveHwnd(q);
        if (hwndStr == null) return null;
        IntPtr h = new IntPtr(long.Parse(hwndStr));
        var root = System.Windows.Automation.AutomationElement.FromHandle(h);
        // 按名称定位 (name= 优先于 i=): 一条命令直达 "点'保存'按钮" — 精确匹配优先, 否则包含匹配(忽略大小写)
        string nm = q.ContainsKey("name") ? q["name"] : "";
        if (nm != "")
        {
            string typeFilter = q.ContainsKey("type") ? q["type"] : "";
            var all = WalkLimited(root, 1200); // E1: 服务端 FindFirst 也是全树物化(泄漏同源), 统一 walk 计数即停
            System.Windows.Automation.AutomationElement exact = null, contains = null;
            for (int i = 0; i < all.Count; i++)
            {
                var e = all[i];
                string en = "";
                try { en = e.Current.Name ?? ""; } catch { }
                if (en.Length == 0) continue;
                if (typeFilter != "")
                {
                    string ct = "";
                    try { ct = e.Current.ControlType.ProgrammaticName.Replace("ControlType.", ""); } catch { }
                    if (!ct.Equals(typeFilter, StringComparison.OrdinalIgnoreCase)) continue;
                }
                if (en.Equals(nm, StringComparison.OrdinalIgnoreCase)) { exact = e; break; }
                if (contains == null && en.IndexOf(nm, StringComparison.OrdinalIgnoreCase) >= 0) contains = e;
            }
            return exact ?? contains;
        }
        int idx;
        if (!TryInt(q, "i", out idx)) return null;
        var list = WalkLimited(root, idx < 0 ? 1 : idx + 1); // 取到第 idx 个即停
        if (idx < 0 || idx >= list.Count) return null;
        return list[idx];
    }

    // 按名称/类型查元素 (只查不点): name= 与 type= 至少一个; 返回全部匹配 {i,name,type,rect,enabled}
    // 注意: i 是当次遍历序号, 仅本次响应内有效, 跨调用必须重新查 (UIA 树会变)
    static string UiFind(Dictionary<string, string> q)
    {
        try
        {
            string hwndStr = UiResolveHwnd(q);
            if (hwndStr == null) return "{\"ok\":false,\"error\":\"window not found\"}";
            IntPtr h = new IntPtr(long.Parse(hwndStr));
            var root = System.Windows.Automation.AutomationElement.FromHandle(h);
            string nm = q.ContainsKey("name") ? q["name"] : "";
            string typeFilter = q.ContainsKey("type") ? q["type"] : "";
            if (nm == "" && typeFilter == "") return "{\"ok\":false,\"error\":\"need name and/or type\"}";
            var all = WalkLimited(root, 1500); // E1: 唯一路径 = 计数即停遍历 (服务端 FindAll 全树物化会永久阻塞泄漏线程)
            var items = new List<string>();
            for (int i = 0; i < all.Count; i++)
            {
                var e = all[i];
                string en = "";
                try { en = e.Current.Name ?? ""; } catch { }
                if (nm != "" && en.IndexOf(nm, StringComparison.OrdinalIgnoreCase) < 0) continue;
                string ct = "";
                try { ct = e.Current.ControlType.ProgrammaticName.Replace("ControlType.", ""); } catch { ct = "?"; }
                if (typeFilter != "" && !ct.Equals(typeFilter, StringComparison.OrdinalIgnoreCase)) continue;
                bool enb = true; System.Windows.Rect r2 = new System.Windows.Rect(0, 0, 0, 0);
                try { enb = e.Current.IsEnabled; } catch { }
                try { r2 = e.Current.BoundingRectangle; } catch { }
                if (r2.X < -30000 || r2.Width < 0) r2 = new System.Windows.Rect(0, 0, 0, 0);
                items.Add("{\"i\":" + i + ",\"name\":\"" + JsonEscape(en) + "\",\"type\":\"" + JsonEscape(ct) +
                          "\",\"enabled\":" + (enb ? "true" : "false") +
                          ",\"rect\":{\"x\":" + (int)r2.X + ",\"y\":" + (int)r2.Y + ",\"w\":" + (int)r2.Width + ",\"h\":" + (int)r2.Height + "}" +
                          ",\"ref\":\"" + RefOf(e) + "\",\"pid\":" + PidOf(e) +
                          ",\"offscreen\":" + (UiaOffscreen(e) ? "true" : "false") + "}");
            }
            return "{\"ok\":true,\"name\":\"" + JsonEscape(nm) + "\",\"type\":\"" + JsonEscape(typeFilter) + "\",\"count\":" + items.Count + ",\"elements\":[" + string.Join(",", items.ToArray()) + "]}";
        }
        catch (Exception ex) { return "{\"ok\":false,\"error\":\"" + JsonEscape(ex.GetType().Name + ": " + ex.Message) + "\"}"; }
    }

    // 设置编辑控件选区 (EM_SETSEL): title/name/i 定位控件, start/end=字符范围(必须都给, 非负); 仅 Win32 Edit/RichEdit 系支持
    // 越界 clamp 回 clamped:true; start>end 交换回 swapped:true; 相等=光标 collapsed:true — 杜绝假成功
    static string UiSelect(Dictionary<string, string> q)
    {
        try
        {
            var e = UiElement(q);
            if (e == null) return "{\"ok\":false,\"error\":\"element not found (bad i/name/window)\"}";
            int start = 0, end = 0;
            bool hs = q.ContainsKey("start") && int.TryParse(q["start"], out start);
            bool he = q.ContainsKey("end") && int.TryParse(q["end"], out end);
            if (!hs || !he) return "{\"ok\":false,\"error\":\"need both start and end (integers; equal values = collapsed caret)\"}";
            if (start < 0 || end < 0) return "{\"ok\":false,\"error\":\"start/end must be >= 0\"}";
            IntPtr ch = IntPtr.Zero;
            try { ch = new IntPtr(e.Current.NativeWindowHandle); } catch { }
            if (ch == IntPtr.Zero) return "{\"ok\":false,\"error\":\"element has no native handle (用 click 定起点 + click mods=shift 定终点代替)\"}";
            bool swapped = false, clamped = false;
            if (start > end) { int x = start; start = end; end = x; swapped = true; }
            int len = -1; // 文本长度 (Edit/Document 走 ValuePattern)
            try
            {
                object vp;
                if (e.TryGetCurrentPattern(System.Windows.Automation.ValuePattern.Pattern, out vp))
                {
                    string v = ((System.Windows.Automation.ValuePattern)vp).Current.Value;
                    if (v != null) len = v.Length;
                }
            }
            catch { }
            if (len >= 0 && end > len) { end = len; clamped = true; }
            string elname = "";
            try { elname = e.Current.Name ?? ""; } catch { }
            if (start == end)
            {
                SendMessage(ch, 0x00B1, (IntPtr)start, (IntPtr)start); // EM_SETSEL 同位 = 光标定位
                SendMessage(ch, 0x00B7, IntPtr.Zero, IntPtr.Zero);
                return "{\"ok\":true,\"collapsed\":true,\"caret\":" + start + (clamped ? ",\"clamped\":true" : "") + ",\"name\":\"" + JsonEscape(elname) + "\"}";
            }
            SendMessage(ch, 0x00B1, (IntPtr)start, (IntPtr)end);
            SendMessage(ch, 0x00B7, IntPtr.Zero, IntPtr.Zero);
            Log("ui select [" + start + "," + end + ") " + elname);
            return "{\"ok\":true,\"start\":" + start + ",\"end\":" + end + (swapped ? ",\"swapped\":true" : "") + (clamped ? ",\"clamped\":true" : "") + ",\"name\":\"" + JsonEscape(elname) + "\"}";
        }
        catch (Exception ex) { return "{\"ok\":false,\"error\":\"" + JsonEscape(ex.GetType().Name + ": " + ex.Message) + "\"}"; }
    }

    // 元素区域像素指纹(MD5): 点击前后对比, 解决 "点了但界面没变化" 的静默失败
    static string RegionHashOf(System.Windows.Automation.AutomationElement e)
    {
        try
        {
            var r = e.Current.BoundingRectangle;
            int x = (int)r.X, y = (int)r.Y, w = (int)r.Width, h = (int)r.Height;
            if (w <= 0 || h <= 0) return "";
            using (var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(x, y, 0, 0, new Size(w, h));
                using (var ms = new System.IO.MemoryStream())
                {
                    bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                    var md5 = System.Security.Cryptography.MD5.Create();
                    return BitConverter.ToString(md5.ComputeHash(ms.ToArray())).Replace("-", "");
                }
            }
        }
        catch { return ""; }
    }

    // 从元素向上找到真实 Win32 窗口, 拿屏幕坐标 rect (元素 rect 可能是窗口相对坐标, 如冻结态 ZCode/Electron)
    static bool WinRectOf(System.Windows.Automation.AutomationElement e, out int wx, out int wy, out int ww, out int wh)
    {
        wx = wy = ww = wh = 0;
        try
        {
            var cur = e;
            for (int i = 0; i < 30 && cur != null; i++)
            {
                int h = 0;
                try { h = (int)cur.Current.NativeWindowHandle; } catch { }
                if (h != 0)
                {
                    RECT r;
                    if (GetWindowRect((IntPtr)h, out r) && r.Right > r.Left && r.Bottom > r.Top)
                    { wx = r.Left; wy = r.Top; ww = r.Right - r.Left; wh = r.Bottom - r.Top; return true; }
                }
                var par = System.Windows.Automation.TreeWalker.ControlViewWalker.GetParent(cur);
                if (par == System.Windows.Automation.AutomationElement.RootElement || par == null) break;
                cur = par;
            }
        }
        catch { }
        return false;
    }

    // 整窗像素指纹: 对比区域是元素所在整窗中间 80%, 而不是按钮自身 — 按钮自身外观不变时(如切页签)区域对比会误报"没反应"
    static string WindowHashOf(System.Windows.Automation.AutomationElement e)
    {
        int wx, wy, ww, wh;
        if (!WinRectOf(e, out wx, out wy, out ww, out wh)) return RegionHashOf(e);
        int mx = wx + ww / 10, my = wy + wh / 10, mw = ww * 8 / 10, mh = wh * 8 / 10;
        if (mw <= 0 || mh <= 0) return RegionHashOf(e);
        try
        {
            using (var bmp = new Bitmap(mw, mh, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(mx, my, 0, 0, new Size(mw, mh));
                using (var ms = new System.IO.MemoryStream())
                {
                    bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                    var md5 = System.Security.Cryptography.MD5.Create();
                    return BitConverter.ToString(md5.ComputeHash(ms.ToArray())).Replace("-", "");
                }
            }
        }
        catch { return ""; }
    }

    // verify=1 时的附加返回: changed=点击前后界面是否真的变了
    static string VerifyExtra(System.Windows.Automation.AutomationElement e, string before)
    {
        if (before == "") return "";
        Thread.Sleep(500);
        string after = WindowHashOf(e);
        bool changed = after != "" && after != before;
        return ",\"verify\":{\"changed\":" + (changed ? "true" : "false") + ",\"before\":\"" + before + "\",\"after\":\"" + after + "\"}"
             + (changed ? "" : ",\"warn\":\"点了但界面像素没变(可能被遮挡/应用不响应 UIA/窗口没真激活/元素位置已漂移) — 改 mode=coord 真实鼠标点, 或先 win_manage activate 真正激活窗口, 再重采样确认元素还在原位\"");
    }

    // 元素中心若不在所属窗口 rect 内 = UIA 返回了窗口相对坐标(冻结态 Electron 等), 按窗口偏移平移到屏幕坐标
    static int AdjustToWindow(System.Windows.Automation.AutomationElement e, int cx, int cy, System.Windows.Rect elRect, out int outY)
    {
        outY = cy;
        int wx, wy, ww, wh;
        if (!WinRectOf(e, out wx, out wy, out ww, out wh) || ww < 10) return cx;
        if (cx >= wx - 2 && cx <= wx + ww + 2 && cy >= wy - 2 && cy <= wy + wh + 2) return cx; // 已在窗口内
        int nx = wx + (int)elRect.X + (int)elRect.Width / 2;
        int ny = wy + (int)elRect.Y + (int)elRect.Height / 2;
        if (nx >= wx - 2 && nx <= wx + ww + 2 && ny >= wy - 2 && ny <= wy + wh + 2)
        {
            Log("ui click coord adjusted: " + cx + "," + cy + " -> " + nx + "," + ny + " (窗口相对坐标)");
            outY = ny;
            return nx;
        }
        return cx; // 平移后也不在窗口内, 交给 HitGuard 拦
    }

    static bool UiaOffscreen(System.Windows.Automation.AutomationElement e)
    {
        try
        {
            object o = e.GetCurrentPropertyValue(System.Windows.Automation.AutomationElement.IsOffscreenProperty);
            if (o is bool) return (bool)o;
        }
        catch { }
        return false;
    }

    // ===== "结果即证据"就绪等待原语 (P0-4 / 抄 web-access B1: 盯到真看见为止, 不等一秒就下结论) =====
    // 旧写法致命伤: expect 是 Sleep(900) 后扫一次 —— 慢渲染(Electron 切页/聊天应用进会话)必然误判 found:false,
    // 而 Agent 看到"没找到"的典型反应是回头再点一次 —— 正好撞上手册 :746 严禁的连点事故。
    // 现在: ① 快路径走 UIA 服务端精确名过滤(不遍历) ② 命中不了再限成本模糊扫 ③ 未命中就轮询到超时, 回报耗时与采样数。
    static int PidOfQuery(Dictionary<string, string> q)
    {
        try
        {
            string hs = UiResolveHwnd(q);
            if (hs == null) return 0;
            long hv = 0; if (!long.TryParse(hs, out hv) || hv <= 0) return 0;
            IntPtr h = new IntPtr(hv);
            if (!IsWindow(h)) return 0;
            uint tp = 0; GetWindowThreadProcessId(h, out tp);
            return (int)tp;
        }
        catch { }
        return 0;
    }

    // 进程名解析有成本, 按 pid 缓存"是否属于 UIA 禁用应用"
    static readonly Dictionary<int, bool> banPidCache = new Dictionary<int, bool>();
    static bool PidBanned(int p)
    {
        if (p <= 0) return false;
        bool cached; if (banPidCache.TryGetValue(p, out cached)) return cached;
        string nm = "";
        try { nm = System.Diagnostics.Process.GetProcessById(p).ProcessName ?? ""; } catch { }
        bool banned = nm.Length > 0 && UiaBan.ContainsKey(nm);
        banPidCache[p] = banned;
        return banned;
    }

    // 在指定进程(0=全部)的顶层窗口里找目标文字。返回命中的元素 Name, 没找到返回 null。
    // 两条硬约束 (2026-09-19 实测教训: 不带窗口定位时它去扫全盘, 撞上 Electron 大 DOM 必然超时):
    //   ① 一律跳过 UIA 禁用应用的窗口 —— 否则 wait_for 会绕过 UiaBan 白烧 8 秒
    //   ② 每个窗口限量扫描 + 单窗耗时上限, 超了直接放弃这一窗, 成本有界
    static int ScanTreeForText_bannedSkipped = 0;
    static string ScanTreeForText(int pid, string expect, int maxPerWindow, int perWindowBudgetMs)
    {
        ScanTreeForText_bannedSkipped = 0;
        try
        {
            var wc = pid > 0
                ? (System.Windows.Automation.Condition)new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.ProcessIdProperty, pid)
                : (System.Windows.Automation.Condition)System.Windows.Automation.Condition.TrueCondition;
            var wins = System.Windows.Automation.AutomationElement.RootElement.FindAll(System.Windows.Automation.TreeScope.Children, wc);
            foreach (System.Windows.Automation.AutomationElement w in wins)
            {
                int ep = pid > 0 ? pid : PidOf(w);
                if (PidBanned(ep)) { ScanTreeForText_bannedSkipped++; continue; }
                DateTime w0 = DateTime.Now;
                try
                {
                    var hit = w.FindFirst(System.Windows.Automation.TreeScope.Subtree,
                        new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.NameProperty, expect));
                    if (hit != null) { string n = hit.Current.Name ?? ""; if (n.Length > 0) return n; }
                }
                catch { }
                // 精确查已把本窗预算用完就不再模糊扫 —— 成本必须有界, 否则一个慢窗口拖死整轮
                if ((DateTime.Now - w0).TotalMilliseconds > perWindowBudgetMs) continue;
                foreach (System.Windows.Automation.AutomationElement e in WalkLimited(w, maxPerWindow))
                {
                    string n;
                    try { n = e.Current.Name ?? ""; } catch { continue; }
                    if (n.Length == 0) continue;
                    if (n.IndexOf(expect, StringComparison.OrdinalIgnoreCase) >= 0)
                        return n;
                }
            }
        }
        catch { }
        return null;
    }

    static string Clip60(string s)
    {
        if (s == null) return "";
        return s.Length > 60 ? s.Substring(0, 60) : s;
    }

    // 核心等待循环。返回一个完整 JSON 对象字符串。hit 通过 out 告诉调用方成没成。
    static string WaitResultJson(string expect, int pid, int timeoutMs, int pollMs, bool disappear, out bool hit)
    {
        if (timeoutMs <= 0) timeoutMs = 8000;
        if (timeoutMs > 60000) timeoutMs = 60000;   // 内部硬上限; 路由层另把 /wait_for 压在 25s(上游 MCP 调用预算 30s, 给更久只会先被掐)
        if (pollMs <= 0) pollMs = 400;
        DateTime t0 = DateTime.Now;
        int samples = 0;
        string matched = null;
        hit = false;
        while (true)
        {
            samples++;
            matched = ScanTreeForText(pid, expect, 250, 1200);
            bool present = matched != null;
            if (present != disappear) { hit = true; break; }   // disappear=1 时"没找到"才是达成
            double left = (DateTime.Now - t0).TotalMilliseconds;
            if (left + pollMs > timeoutMs) break;
            Thread.Sleep(pollMs);
        }
        int waited = (int)(DateTime.Now - t0).TotalMilliseconds;
        string mode = disappear ? "disappear" : "appear";
        if (hit)
            return "{\"ok\":true,\"satisfied\":true,\"mode\":\"" + mode + "\",\"text\":\"" + JsonEscape(expect) + "\"" +
                   (matched == null ? "" : ",\"matched\":\"" + JsonEscape(Clip60(matched)) + "\"") +
                   ",\"waitedMs\":" + waited + ",\"samples\":" + samples + "}";
        return "{\"ok\":false,\"satisfied\":false,\"severity\":\"self_heal\",\"mode\":\"" + mode + "\",\"text\":\"" + JsonEscape(expect) + "\"" +
               ",\"waitedMs\":" + waited + ",\"samples\":" + samples + ",\"pid\":" + pid +
               ",\"hint\":\"等了 " + waited + "ms 采样 " + samples + " 次仍没看到" + (disappear ? "目标消失" : "目标内容") +
               "。三种可能: (1) 上一步操作确实没生效 — 重新采样看界面真实状态, 别原样重试; (2) 目标文字写错了/在别的窗口 — 用 list_apps 确认 hwnd 再指定; " +
               "(3) 该应用 UIA 读不到内容(Electron 画布渲染/终端类) — 改走 screen_capture + ocr_image 判断\"}";
    }

    // GET /wait_for?text=..&hwnd=..&timeout=..&poll=..&disappear=0|1  (等"内容"出现, 与 /win/wait 等"窗口出现"互补)
    static string WaitFor(Dictionary<string, string> q)
    {
        try
        {
            string expect = q.ContainsKey("text") ? q["text"] : "";
            if (string.IsNullOrEmpty(expect))
                return "{\"ok\":false,\"severity\":\"self_heal\",\"error\":\"缺少要等的文字: text=目标内容(子串匹配); 可选 hwnd=/title= 限定窗口, timeout=毫秒(默认8000,上限60000), poll=毫秒(默认400), disappear=1 改成等它消失\"}";
            int pid = PidOfQuery(q);
            // 2026-09-19 实测: 不带定位时 pid=0 → 遍历桌面全部顶层窗口 → 撞 Electron 大 DOM 必超时并白记泄漏线程。
            // 所以定位是硬性要求, 不再"贴心地"帮你扫全盘 —— 那种默认行为比报错更坏。
            bool hasLoc = (q.ContainsKey("hwnd") && q["hwnd"] != "") || (q.ContainsKey("title") && q["title"] != "");
            if (pid <= 0)
                return hasLoc
                    ? "{\"ok\":false,\"severity\":\"self_heal\",\"error\":\"窗口没定位到 — 传了 hwnd/title 但解析不出进程。桌面是共享的, 句柄会变: 重新 list_apps 按 process= 取当前 hwnd 再来\"}"
                    : "{\"ok\":false,\"severity\":\"self_heal\",\"error\":\"必须带窗口定位: hwnd=(推荐, 从 list_apps 现取) 或 title=关键词。不带定位会遍历桌面全部顶层窗口, 撞上 Electron 大 DOM 必然超时, 还白记一个泄漏线程(2026-09-19 实测踩过, 见 patterns/self.md)\"}";
            int timeout = 0, poll = 0;
            if (q.ContainsKey("timeout")) int.TryParse(q["timeout"], out timeout);
            if (q.ContainsKey("poll")) int.TryParse(q["poll"], out poll);
            bool disappear = q.ContainsKey("disappear") && (q["disappear"] == "1" || q["disappear"].ToLowerInvariant() == "true");
            bool hit;
            string r = WaitResultJson(expect, pid, timeout, poll, disappear, out hit);
            Log("[wait_for] \"" + (expect.Length > 30 ? expect.Substring(0, 30) : expect) + "\" pid=" + pid + " satisfied=" + hit);
            return r;
        }
        catch (Exception ex)
        {
            return "{\"ok\":false,\"error\":\"" + JsonEscape(ex.GetType().Name + ": " + ex.Message) + "\"}";
        }
    }

    [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint ms, out IntPtr lpbk);

    // GET /win/state?hwnd=|title= —— 零副作用窗口状态断言 (抄 web-access B4: 探测动作本身不许改状态)
    // 治的病: 手册里写着"验证窗口状态请用 screen_capture 裁一个像素" —— 那是拿截图(重、还落盘)当断言用。
    // 这里不 activate、不改焦点、不落盘、**完全不碰 UIA**(所以 Electron 冻结窗也能秒回)。
    // 诚实标注: responsive 只测"窗口线程还理不理消息"，测不出 Electron 渲染层已死(那种黑屏请看截图字节数那条判据)。
    static string WindowState(Dictionary<string, string> q)
    {
        try
        {
            string hs = UiResolveHwnd(q);
            if (hs == null)
                return "{\"ok\":false,\"severity\":\"self_heal\",\"error\":\"窗口没找到 — 先 list_apps 按 process= 取当前 hwnd(桌面是共享的, 上一轮的句柄可能已失效)\"}";
            long hv = 0;
            if (!long.TryParse(hs, out hv) || hv <= 0)
                return "{\"ok\":false,\"severity\":\"self_heal\",\"error\":\"hwnd 非法: " + JsonEscape(hs) + "\"}";
            IntPtr h = new IntPtr(hv);
            if (!IsWindow(h))
                return "{\"ok\":false,\"stale_handle\":true,\"severity\":\"self_heal\",\"hwnd\":" + hv +
                       ",\"error\":\"这个句柄已经不存在了 — 窗口被关或被重建(Electron/多进程应用常见)。重新 list_apps 采样, 别拿旧句柄重试\"}";
            RECT r; bool haveRect = GetWindowRect(h, out r);
            bool iconic = IsIconic(h);
            int style = GetWindowLong(h, -16);   // GWL_STYLE
            int ex = GetWindowLong(h, -20);      // GWL_EXSTYLE
            bool front = GetForegroundWindow() == h;
            IntPtr ignored;
            bool responsive = SendMessageTimeout(h, 0x0000 /*WM_NULL*/, IntPtr.Zero, IntPtr.Zero, 0x0002 /*SMTO_ABORTIFHUNG*/, 1000, out ignored) != IntPtr.Zero;
            uint tp = 0; GetWindowThreadProcessId(h, out tp);
            string proc = "";
            try { if (tp > 0) proc = System.Diagnostics.Process.GetProcessById((int)tp).ProcessName ?? ""; } catch { }
            string title = "";
            try { var sb = new StringBuilder(512); GetWindowTextW(h, sb, 512); title = sb.ToString(); } catch { }
            return "{\"ok\":true,\"hwnd\":" + hv + ",\"pid\":" + tp + ",\"process\":\"" + JsonEscape(proc) +
                   "\",\"title\":\"" + JsonEscape(title) + "\"" +
                   ",\"visible\":" + (IsWindowVisible(h) ? "true" : "false") +
                   ",\"minimized\":" + (iconic ? "true" : "false") +
                   ",\"maximized\":" + ((style & 0x0002) != 0 ? "true" : "false") +
                   ",\"foreground\":" + (front ? "true" : "false") +
                   ",\"responsive\":" + (responsive ? "true" : "false") +
                   ",\"style\":{\"layered\":" + ((ex & 0x00080000) != 0 ? "true" : "false") +
                   ",\"transparent\":" + ((ex & 0x00000020) != 0 ? "true" : "false") +
                   ",\"noactivate\":" + ((ex & 0x08000000) != 0 ? "true" : "false") +
                   ",\"toolwindow\":" + ((ex & 0x00000080) != 0 ? "true" : "false") + "}" +
                   (haveRect ? ",\"rect\":{\"x\":" + r.Left + ",\"y\":" + r.Top + ",\"w\":" + (r.Right - r.Left) + ",\"h\":" + (r.Bottom - r.Top) + "}" : "") +
                   ",\"note\":\"本调用零副作用: 没有激活、没有改焦点、没有落盘、没有走 UIA\"}";
        }
        catch (Exception ex2)
        {
            return "{\"ok\":false,\"error\":\"" + JsonEscape(ex2.GetType().Name + ": " + ex2.Message) + "\"}";
        }
    }

    // 点击后校验"预期内容是否真的出现" —— 防"点了界面也变了, 但变得不对"
    // 实测事故: AI 点会话列表项报 ok 且 verify.changed=true, 但界面根本没进那个会话
    // 返回以逗号开头的片段, 直接拼进 ui_click 的返回 JSON 里。expect_timeout= 可调(默认 2500ms, 上限 7000ms
    // —— ui_click 外层 UiCall 预算 8s, 得给点击本身和 verify 留出时间)。
    static string ExpectCheckJson(string expect, int pid, int timeoutMs)
    {
        if (string.IsNullOrEmpty(expect)) return "";
        int tmo = timeoutMs > 0 ? timeoutMs : 2500;
        if (tmo > 7000) tmo = 7000;
        bool hit;
        string full = WaitResultJson(expect, pid, tmo, 300, false, out hit);
        int ob = full.IndexOf('{');
        int cb = full.LastIndexOf('}');
        if (ob < 0 || cb <= ob) return "";
        return ",\"expect\":{" + full.Substring(ob + 1, cb - ob - 1) + "}";
    }

    // ui_click 包装: 点完按 expect= 校验预期内容是否出现, 结果并进返回 JSON
    static string UiClick(Dictionary<string, string> q)
    {
        string r = UiClickInner(q);
        string exp = q.ContainsKey("expect") ? q["expect"] : "";
        if (exp == "" || r.IndexOf("\"ok\":true") < 0) return r;
        int pid = 0;
        int k = r.IndexOf("\"pid\":");
        if (k >= 0)
        {
            string num = r.Substring(k + 6);
            int c = num.IndexOfAny(new char[] { ',', '}' });
            if (c > 0) int.TryParse(num.Substring(0, c), out pid);
        }
        if (pid == 0 && q.ContainsKey("hwnd"))
        {
            long hv = 0; long.TryParse(q["hwnd"], out hv);
            if (hv > 0)
            {
                IntPtr wh = new IntPtr(hv);
                if (IsWindow(wh)) { uint tp = 0; GetWindowThreadProcessId(wh, out tp); pid = (int)tp; }
            }
        }
        int k2 = r.LastIndexOf('}');
        if (k2 < 0) return r;
        int eto = 0;
        if (q.ContainsKey("expect_timeout")) int.TryParse(q["expect_timeout"], out eto);
        string expJson = ExpectCheckJson(exp, pid, eto);
        // 轮询本身可能把耗时顶到 UiCall 预算边缘, 回报给 Agent 好判断"是内容没来还是我等得不够"
        if (expJson.Length > 0 && eto > 7000) expJson = expJson + ",\"expect_timeout_clamped\":7000";
        return r.Substring(0, k2) + expJson + "}";
    }

    static string UiClickInner(Dictionary<string, string> q)
    {
        try
        {
            var e = UiElement(q);
            if (e == null) return "{\"ok\":false,\"error\":\"element not found (bad index or window)\"}";
            string name = "";
            try { name = e.Current.Name ?? ""; } catch { }
            string elRef = RefOf(e);
            int elPid = PidOf(e);
            // 可见性校验: 视口外的元素点了不生效(实测 AI 点会话列表里滚出视口的项, 返回 ok 但界面没进那个会话)
            bool force = q.ContainsKey("force") && (q["force"] == "1" || q["force"].ToLowerInvariant() == "true");
            if (!force)
            {
                bool off = UiaOffscreen(e);
                string geoWhy = "";
                try
                {
                    IntPtr wh = IntPtr.Zero;
                    if (q.ContainsKey("hwnd")) { long hv = 0; long.TryParse(q["hwnd"], out hv); if (hv > 0) wh = new IntPtr(hv); }
                    var rr = e.Current.BoundingRectangle;
                    if (wh != IntPtr.Zero && IsWindow(wh))
                    {
                        RECT wr; GetWindowRect(wh, out wr);
                        double ecx = rr.X + rr.Width / 2.0, ecy = rr.Y + rr.Height / 2.0;
                        if (ecx < wr.Left || ecx > wr.Right || ecy < wr.Top || ecy > wr.Bottom)
                            geoWhy = "元素中心(" + (int)ecx + "," + (int)ecy + ") 落在窗口矩形(" + wr.Left + "," + wr.Top + " -> " + wr.Right + "," + wr.Bottom + ") 之外";
                    }
                }
                catch { }
                if (off || geoWhy != "")
                    return "{\"ok\":false,\"error\":\"元素当前不在可视区, 点了不会生效 — " + JsonEscape(geoWhy != "" ? geoWhy : "UIA 报告 offscreen(可能滚出视口/被折叠)") + "。先滚动或展开让它可见再点; 确认是误判就传 force=1\",\"name\":\"" + JsonEscape(name) + "\",\"ref\":\"" + elRef + "\",\"offscreen\":true}";
            }
            // 名字校验: 请求 name 与点中的元素名对不上 = 点偏了(实测 i 漂移后点中别的控件还返回 ok)
            string reqName = q.ContainsKey("name") ? q["name"] : "";
            if (reqName != "" && name.IndexOf(reqName, StringComparison.OrdinalIgnoreCase) < 0)
                return "{\"ok\":false,\"error\":\"定位校验失败: 要点的 name='" + JsonEscape(reqName) + "', 实际点中的是 '" + JsonEscape(name) + "' (i 跨调用会漂移, 请改用 name= 定位)\"}";
            bool doVerify = q.ContainsKey("verify") && q["verify"] == "1";
            string hashBefore = doVerify ? WindowHashOf(e) : "";
            bool forceCoord = q.ContainsKey("mode") && q["mode"] == "coord";
            if (forceCoord)
            {
                System.Windows.Rect rf = e.Current.BoundingRectangle;
                int fx = (int)(rf.X + rf.Width / 2), fy = (int)(rf.Y + rf.Height / 2);
                fx = AdjustToWindow(e, fx, fy, rf, out fy);
                string guard = HitGuard(fx, fy, e, q);
                if (guard != "") return guard;
                SetCursorPos(fx, fy);
                Thread.Sleep(60);
                MouseClick("left", 1);
                Log("ui click coord(forced): " + name + " @ " + fx + "," + fy);
                return "{\"ok\":true,\"via\":\"coord\",\"forced\":true,\"x\":" + fx + ",\"y\":" + fy + ",\"name\":\"" + JsonEscape(name) + "\",\"ref\":\"" + elRef + "\",\"pid\":" + elPid + VerifyExtra(e, hashBefore) + "}";
            }
            // 优先语义模式
            object pat;
            if (e.TryGetCurrentPattern(System.Windows.Automation.InvokePattern.Pattern, out pat))
            {
                ((System.Windows.Automation.InvokePattern)pat).Invoke();
                Log("ui click invoke: " + name);
                // 2026-09-07: 微信「进入微信」按钮 invoke 返回成功但界面毫无变化 — invoke 成功 ≠ 真的点了
                return "{\"ok\":true,\"via\":\"invoke\",\"name\":\"" + JsonEscape(name) + "\",\"ref\":\"" + elRef + "\",\"pid\":" + elPid + ",\"warn\":\"invoke 成功不代表界面已变化(部分应用如微信不响应 UIA Invoke)。若界面无变化, 用 ui_find 拿 rect 后 mouse_click 中心, 或 ui_click 传 mode=coord\"" + VerifyExtra(e, hashBefore) + "}";
            }
            if (e.TryGetCurrentPattern(System.Windows.Automation.TogglePattern.Pattern, out pat))
            { ((System.Windows.Automation.TogglePattern)pat).Toggle(); Log("ui click toggle: " + name); return "{\"ok\":true,\"via\":\"toggle\",\"name\":\"" + JsonEscape(name) + "\"}"; }
            if (e.TryGetCurrentPattern(System.Windows.Automation.ExpandCollapsePattern.Pattern, out pat))
            { ((System.Windows.Automation.ExpandCollapsePattern)pat).Expand(); Log("ui click expand: " + name); return "{\"ok\":true,\"via\":\"expand\",\"name\":\"" + JsonEscape(name) + "\"}"; }
            if (e.TryGetCurrentPattern(System.Windows.Automation.SelectionItemPattern.Pattern, out pat))
            { ((System.Windows.Automation.SelectionItemPattern)pat).Select(); Log("ui click select: " + name); return "{\"ok\":true,\"via\":\"select\",\"name\":\"" + JsonEscape(name) + "\"}"; }
            // 退坐标点击中心
            System.Windows.Rect r2 = e.Current.BoundingRectangle;
            int cx = (int)(r2.X + r2.Width / 2), cy = (int)(r2.Y + r2.Height / 2);
            cx = AdjustToWindow(e, cx, cy, r2, out cy);
            string guard2 = HitGuard(cx, cy, e, q);
            if (guard2 != "") return guard2;
            SetCursorPos(cx, cy);
            Thread.Sleep(60);
            MouseClick("left", 1);
            Log("ui click coord: " + name + " @ " + cx + "," + cy);
            return "{\"ok\":true,\"via\":\"coord\",\"x\":" + cx + ",\"y\":" + cy + ",\"name\":\"" + JsonEscape(name) + "\",\"ref\":\"" + elRef + "\",\"pid\":" + elPid + VerifyExtra(e, hashBefore) + "}";
        }
        catch (Exception ex)
        {
            return "{\"ok\":false,\"error\":\"" + JsonEscape(ex.GetType().Name + ": " + ex.Message) + "\"}";
        }
    }

    static string UiSet(Dictionary<string, string> q)
    {
        try
        {
            var e = UiElement(q);
            if (e == null) return "{\"ok\":false,\"error\":\"element not found (bad index or window)\"}";
            string val = q.ContainsKey("value") ? q["value"] : "";
            object pat;
            if (e.TryGetCurrentPattern(System.Windows.Automation.ValuePattern.Pattern, out pat))
            {
                ((System.Windows.Automation.ValuePattern)pat).SetValue(val);
                // 假成功防线: React 受控组件会吞掉 SetValue(返回 ok 但内容没进), 必须读回验证
                Thread.Sleep(200);
                string got = "";
                try { got = ((System.Windows.Automation.ValuePattern)e.GetCurrentPattern(System.Windows.Automation.ValuePattern.Pattern)).Current.Value ?? ""; } catch { }
                if (got != val)
                    return "{\"ok\":false,\"via\":\"value\",\"error\":\"SetValue 返回成功但读回不一致(写入 " + val.Length + " 字, 实际 " + got.Length + " 字) — 目标是受控输入框, 别用 ui_set, 改 clipboard_set + ui_click 聚焦 + keyboard_press ctrl+v + ui_read 验证\"}";
                return "{\"ok\":true,\"via\":\"value\",\"len\":" + val.Length + ",\"verified\":true}";
            }
            return "{\"ok\":false,\"error\":\"element has no ValuePattern (不可直写, 用 clipboard_set + ctrl+v)\"}";
        }
        catch (Exception ex)
        {
            return "{\"ok\":false,\"error\":\"" + JsonEscape(ex.GetType().Name + ": " + ex.Message) + "\"}";
        }
    }

    static string UiRead(Dictionary<string, string> q)
    {
        try
        {
            var e = UiElement(q);
            if (e == null) return "{\"ok\":false,\"error\":\"element not found (bad index or window)\"}";
            string name = "", val = "", cls = "", ctl = "";
            try { name = e.Current.Name ?? ""; } catch { }
            try { cls = e.Current.ClassName ?? ""; } catch { }
            try { ctl = e.Current.ControlType.ProgrammaticName.Replace("ControlType.", ""); } catch { }
            try
            {
                object pat;
                if (e.TryGetCurrentPattern(System.Windows.Automation.ValuePattern.Pattern, out pat))
                    val = ((System.Windows.Automation.ValuePattern)pat).Current.Value ?? "";
            }
            catch { }
            if (val.Length > 4000) val = val.Substring(0, 4000);
            if (name.Length > 2000) name = name.Substring(0, 2000);
            return "{\"ok\":true,\"name\":\"" + JsonEscape(name) + "\",\"value\":\"" + JsonEscape(val) +
                   "\",\"class\":\"" + JsonEscape(cls) + "\",\"type\":\"" + JsonEscape(ctl) + "\"}";
        }
        catch (Exception ex)
        {
            return "{\"ok\":false,\"error\":\"" + JsonEscape(ex.GetType().Name + ": " + ex.Message) + "\"}";
        }
    }

    // ==================== 屏幕录制 (抓帧管道 -> ffmpeg) ====================
    // mp4: 帧流直灌 ffmpeg -> h264。gif: 帧先落盘 raw (palettegen/paletteuse 两遍编码会回吃整段帧, 直灌管道会把整段视频吃进内存), 停止后 ffmpeg 两遍出 GIF
    static System.Diagnostics.Process recProc;
    static System.IO.StreamWriter recStdin;
    static System.IO.FileStream recRaw;   // gif 模式: 原始帧落盘
    static string recRawPath;
    static string recFmt = "mp4";         // mp4 | gif
    static DateTime recMaxEnd = DateTime.MaxValue; // gif 120s 上限 (防 raw 落盘无限膨胀)
    static Thread recThread;
    static volatile bool recording;
    static string recPath;
    static Rectangle recRect;
    static DateTime recStart;
    static int recFps;

    static readonly object recLock = new object();
    static string RecordStart(int x, int y, int w, int h, int fps, string fmt)
    {
        HookRecExitStop(); // 进程退出时自动收尾录屏 (兜底: 不让 ffmpeg 孤儿/文件烂尾)
        bool fpsNorm = false, sizeClamped = false;
        lock (recLock) // R2: 检查+置位+启动整段互斥 (并发六连曾全回 ok 共用同一路径, ffmpeg 成孤儿)
        {
        if (recording) return "{\"ok\":false,\"error\":\"already recording\",\"file\":\"" + JsonEscape(recPath) + "\"}";
        recFmt = (fmt == "gif") ? "gif" : "mp4";
        // R1: 像素上限 4M, 超限回退虚拟屏 — 100000x100000(40GB Bitmap) 一条 URL 打挂进程
        bool wantFull = (w <= 0 || h <= 0);
        if (wantFull || (long)w * h > 4000000L)
        {
            var vs0 = VirtualScreen(); x = vs0.X; y = vs0.Y; w = vs0.Width; h = vs0.Height; sizeClamped = !wantFull; // 显式传超限才标 clamp, 默认全屏不算
        }
        if (w % 2 != 0) w--;
        if (h % 2 != 0) h--;
        if (fps <= 0 || fps > 30) { fps = 10; fpsNorm = true; }
        recRect = new Rectangle(x, y, w, h);
        recFps = fps;
        string ts = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss-fff");
        recRaw = null; recRawPath = null;
        recMaxEnd = (recFmt == "gif") ? DateTime.Now.AddSeconds(120) : DateTime.MaxValue; // gif 上限 120s
        if (recFmt == "gif")
        {
            // GIF: 帧落盘 raw, 停止后两遍编码 (palettegen 全局调色板 + bayer 抖动, 颜色渐变不出现色带)
            recPath = System.IO.Path.Combine(ShotDir, "rec_" + ts + ".gif");
            recRawPath = System.IO.Path.Combine(ShotDir, "rec_" + ts + ".raw");
            try { recRaw = new System.IO.FileStream(recRawPath, System.IO.FileMode.Create, System.IO.FileAccess.Write, System.IO.FileShare.None, 1 << 20); }
            catch (Exception ex) { return "{\"ok\":false,\"error\":\"gif raw open failed: " + JsonEscape(ex.Message) + "\"}"; }
        }
        else
        {
            recPath = System.IO.Path.Combine(ShotDir, "rec_" + ts + ".mp4"); // 毫秒防同名
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("ffmpeg",
                    "-hide_banner -loglevel error -f rawvideo -pixel_format bgra -video_size " + w + "x" + h +
                    " -framerate " + fps + " -i - -c:v libx264 -preset ultrafast -crf 26 -pix_fmt yuv420p -y \"" + recPath + "\"");
                psi.UseShellExecute = false;
                psi.RedirectStandardInput = true;
                psi.CreateNoWindow = true;
                recProc = System.Diagnostics.Process.Start(psi);
                recStdin = recProc.StandardInput;
            }
            catch (Exception ex)
            {
                return "{\"ok\":false,\"error\":\"ffmpeg start failed: " + JsonEscape(ex.Message) + "\"}";
            }
        }
        recording = true;
        recStart = DateTime.Now;
        recThread = new Thread(new ThreadStart(RecordLoop));
        recThread.IsBackground = true;
        recThread.Start();
        Log("record start: " + recRect.ToString() + " fps=" + fps + " fmt=" + recFmt);
        return "{\"ok\":true,\"fmt\":\"" + recFmt + "\",\"file\":\"" + JsonEscape(recPath) + "\",\"fps\":" + fps + (fpsNorm ? ",\"fpsNormalized\":true" : "") +
               ",\"video_size\":\"" + w + "x" + h + "\"" + (sizeClamped ? ",\"sizeClamped\":true" : "") + (recFmt == "gif" ? ",\"maxDurationSec\":120" : "") + "}";
        }
    }

    static void RecordLoop()
    {
        int bw = recRect.Width, bh = recRect.Height;
        Bitmap frame0 = null;
        try { frame0 = new Bitmap(bw, bh, System.Drawing.Imaging.PixelFormat.Format32bppArgb); }
        catch (Exception ex) { Log("record alloc fail: " + ex.Message); lock (recLock) { recording = false; } try { if (recStdin != null) recStdin.Close(); } catch { } return; } // R1: OOM 不再 fail-fast 带走进程
        using (Bitmap frame = frame0)
        {
            byte[] row = new byte[bw * 4];
            while (recording)
            {
                try
                {
                    using (Graphics g = Graphics.FromImage(frame))
                        g.CopyFromScreen(recRect.X, recRect.Y, 0, 0, recRect.Size);
                    var bd = frame.LockBits(new Rectangle(0, 0, bw, bh), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    try
                    {
                        IntPtr ptr = bd.Scan0;
                        for (int y = 0; y < bh; y++)
                        {
                            Marshal.Copy(new IntPtr(ptr.ToInt64() + y * bd.Stride), row, 0, row.Length);
                            if (recRaw != null) recRaw.Write(row, 0, row.Length); // gif: 落盘
                            else { recStdin.BaseStream.Write(row, 0, row.Length); recStdin.BaseStream.Flush(); } // mp4: 灌 ffmpeg
                        }
                    }
                    finally { frame.UnlockBits(bd); }
                }
                catch (Exception ex) { Log("record frame err: " + ex.Message); break; }
                Thread.Sleep(1000 / recFps);
                if (recording && DateTime.Now > recMaxEnd)
                {
                    // gif 120s 上限自动停: 自线程收尾 (RecordStop 内部已防自 join), 编码完成后气泡通知
                    Log("gif max duration reached, auto stop");
                    recording = false;
                    string rr = RecordStop();
                    CaptureOverlay.RunOnHk(delegate
                    {
                        try { CaptureOverlay.CloseRecordHud(); } catch { }
                        try { CloseRecBorder(); } catch { }
                        try { ShowTrayInfo("GIF 到 2 分钟上限已自动保存: " + recPath.Replace("\\", "/")); } catch { }
                    });
                    break;
                }
            }
        }
        try { if (recStdin != null) { recStdin.BaseStream.Flush(); recStdin.BaseStream.Close(); } } catch { }
    }

    static string RecordStop()
    {
        if (!recording) return "{\"ok\":false,\"error\":\"not recording\"}";
        recording = false;
        if (recThread != null && recThread != Thread.CurrentThread) recThread.Join(6000); // 自线程(120s自动停)调进来不 join 自己
        bool isGif = (recFmt == "gif");
        long bytes = 0;
        double dur = (DateTime.Now - recStart).TotalSeconds;
        if (isGif)
        {
            // GIF: raw 落盘完 -> ffmpeg 两遍编码 (palettegen 全局调色板 -> paletteuse bayer 抖动)
            try { recRaw.Flush(); recRaw.Close(); } catch { }
            string err = "";
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("ffmpeg",
                    "-hide_banner -loglevel error -f rawvideo -pixel_format bgra -video_size " + recRect.Width + "x" + recRect.Height +
                    " -framerate " + recFps + " -i \"" + recRawPath +
                    "\" -vf \"fps=" + recFps + ",split[a][b];[a]palettegen=max_colors=128[p];[b][p]paletteuse=dither=bayer:bayer_scale=4\" -loop 0 -y \"" + recPath + "\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                var p = System.Diagnostics.Process.Start(psi);
                if (!p.WaitForExit(180000)) { try { p.Kill(); } catch { } err = "gif encode timeout"; }
                p.Dispose();
            }
            catch (Exception ex) { err = "gif encode failed: " + JsonEscape(ex.Message); }
            try { System.IO.File.Delete(recRawPath); } catch { } // raw 中间产物用完即删
            recRaw = null; recRawPath = null; recThread = null;
            try { var fi = new System.IO.FileInfo(recPath); bytes = fi.Length; } catch { }
            Log("record stop(gif): " + recPath + " " + bytes + "B " + (int)dur + "s" + (err != "" ? " ERR:" + err : ""));
            if (err != "") return "{\"ok\":false,\"fmt\":\"gif\",\"error\":\"" + err + "\",\"file\":\"" + JsonEscape(recPath) + "\"}";
            return "{\"ok\":true,\"fmt\":\"gif\",\"file\":\"" + JsonEscape(recPath) + "\",\"bytes\":" + bytes + ",\"durationSec\":" + (int)dur + "}";
        }
        try { recStdin.BaseStream.Close(); } catch { }
        bool exited = recProc.WaitForExit(15000);
        if (!exited) { try { recProc.Kill(); } catch { } }
        try { var fi = new System.IO.FileInfo(recPath); bytes = fi.Length; } catch { }
        Log("record stop: " + recPath + " " + bytes + "B " + (int)dur + "s");
        recProc.Dispose(); recProc = null; recStdin = null; recThread = null;
        return "{\"ok\":true,\"fmt\":\"mp4\",\"file\":\"" + JsonEscape(recPath) + "\",\"bytes\":" + bytes + ",\"durationSec\":" + (int)dur + "}";
    }

    static string RecordStatus()
    {
        if (!recording) return "{\"ok\":true,\"recording\":false}";
        return "{\"ok\":true,\"recording\":true,\"fmt\":\"" + recFmt + "\",\"file\":\"" + JsonEscape(recPath) + "\",\"elapsedSec\":" + (int)(DateTime.Now - recStart).TotalSeconds + ",\"fps\":" + recFps + "}";
    }

    // ---- 录屏可视化: 录制区域红框环 (画在区域外圈 4px, 不遮镜头不入镜; 点击穿透) ----
    static Form recBorder;

    sealed class ClickThroughBorderForm : Form
    {
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00000080  // WS_EX_TOOLWINDOW: 不进 Alt+Tab
                            | 0x00000020  // WS_EX_TRANSPARENT: 鼠标点击穿透
                            | 0x00080000  // WS_EX_LAYERED
                            | 0x08000000; // WS_EX_NOACTIVATE: 不抢焦点
                return cp;
            }
        }
    }

    static void ShowRecBorder()
    {
        CloseRecBorder();
        RunOnUi(delegate
        {
            try
            {
                Form f = new ClickThroughBorderForm();
                f.FormBorderStyle = FormBorderStyle.None;
                f.StartPosition = FormStartPosition.Manual;
                Rectangle b = recRect; b.Inflate(4, 4); // 红框环在录制区外圈
                f.Bounds = b;
                f.TopMost = true;
                f.ShowInTaskbar = false;
                f.BackColor = Color.FromArgb(235, 50, 50);
                System.Drawing.Drawing2D.GraphicsPath gp = new System.Drawing.Drawing2D.GraphicsPath();
                gp.AddRectangle(new Rectangle(0, 0, b.Width, b.Height));
                gp.AddRectangle(new Rectangle(4, 4, b.Width - 8, b.Height - 8)); // 挖空中间, 只留 4px 红环
                f.Region = new Region(gp);
                f.Show();
                recBorder = f;
            }
            catch (Exception ex) { Log("rec border err: " + ex.Message); }
        });
    }

    // 回 UI 线程执行 (录屏窗体须在创建过消息循环的线程; 与 CaptureOverlay.RunOnHk 同款, 这里独立一份给 ShotService 静态方法用)
    static void RunOnUi(Action a)
    {
        try
        {
            Form hk = hkForm;
            if (hk != null && hk.IsHandleCreated) hk.BeginInvoke(new MethodInvoker(delegate { try { a(); } catch (Exception ex) { Log("hk ui err: " + ex.Message); } }));
            else { try { a(); } catch (Exception ex) { Log("hk ui fallback err: " + ex.Message); } }
        }
        catch { }
    }

    static void CloseRecBorder()
    {
        Form f = recBorder; recBorder = null;
        if (f == null || f.IsDisposed) return;
        try { f.BeginInvoke(new MethodInvoker(delegate { try { f.Close(); } catch { } })); }
        catch { try { f.Close(); } catch { } }
    }

    // 进程退出保护: 托盘"退出服务"/管理员重启 时若在录屏, 立即关 stdin 让 ffmpeg 收 EOF 封装落盘 (ProcessExit 仅 2s, 不能等 Join)
    static bool recExitHooked;
    public static void HookRecExitStop()
    {
        if (recExitHooked) return;
        recExitHooked = true;
        AppDomain.CurrentDomain.ProcessExit += delegate
        {
            try
            {
                if (!recording) return;
                recording = false;
                try { recStdin.BaseStream.Close(); } catch { }
                try { recRaw.Close(); } catch { } // gif: raw 落盘收尾 (来不及编码, 但帧不丢用户可手动转)
                Log("record finalize on process exit: " + recPath);
            }
            catch { }
        };
    }

    // ==================== UIA 批量读值 ====================
    static string UiReadAll(Dictionary<string, string> q)
    {
        try
        {
            string hwndStr = UiResolveHwnd(q);
            if (hwndStr == null) return "{\"ok\":false,\"error\":\"window not found\"}";
            IntPtr h = new IntPtr(long.Parse(hwndStr));
            var root = System.Windows.Automation.AutomationElement.FromHandle(h);
            int max = 300;
            if (q.ContainsKey("max")) { int v; if (int.TryParse(q["max"], out v) && v > 0 && v < 2000) max = v; }
            var all = WalkLimited(root, max + 1);
            var items = new List<string>();
            int n = Math.Min(all.Count, max);
            for (int i = 0; i < n; i++)
            {
                var e = all[i];
                string name = ""; string val = ""; string ctl = "";
                bool en = true;
                try { name = e.Current.Name ?? ""; } catch { }
                try { ctl = e.Current.ControlType.ProgrammaticName.Replace("ControlType.", ""); } catch { }
                try { en = e.Current.IsEnabled; } catch { }
                try
                {
                    object pat;
                    if (e.TryGetCurrentPattern(System.Windows.Automation.ValuePattern.Pattern, out pat))
                        val = ((System.Windows.Automation.ValuePattern)pat).Current.Value ?? "";
                }
                catch { }
                if (name.Length > 200) name = name.Substring(0, 200);
                if (val.Length > 1000) val = val.Substring(0, 1000);
                items.Add("{\"i\":" + i + ",\"type\":\"" + JsonEscape(ctl) + "\",\"name\":\"" + JsonEscape(name) + "\",\"value\":\"" + JsonEscape(val) + "\",\"enabled\":" + (en ? "true" : "false") + "}");
            }
            return "{\"ok\":true,\"hwnd\":" + h.ToInt64() + ",\"count\":" + n + (all.Count > n ? ",\"truncated\":true,\"hint\":\"树没走完, 只返回前 " + max + " 个元素 —— 加大 max= 参数(本端点上限2000)或换更小的窗口缩小范围\"" : "") + ",\"elements\":[" + string.Join(",", items.ToArray()) + "]}";
        }
        catch (Exception ex)
        {
            return "{\"ok\":false,\"error\":\"" + JsonEscape(ex.GetType().Name + ": " + ex.Message) + "\"}";
        }
    }

    // ==================== 按需提权 (UAC 由用户确认, 不静默) ====================
    static string AppRunAs(string path, string args)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(path, args == null ? "" : args);
            psi.UseShellExecute = true;
            psi.Verb = "runas";
            System.Diagnostics.Process.Start(psi);
            Log("[runas] " + path + " " + args);
            return "{\"ok\":true,\"note\":\"elevated (user confirmed UAC)\"}";
        }
        catch (System.ComponentModel.Win32Exception wex)
        {
            return "{\"ok\":false,\"error\":\"user cancelled or denied UAC (code \" + wex.ErrorCode + \")\"}";
        }
        catch (Exception ex)
        {
            return "{\"ok\":false,\"error\":\"" + JsonEscape(ex.Message) + "\"}";
        }
    }

    // ==================== 输入效果校验 + input_probe (2026-10-22 P0-1, Edge 同步排障实战教训) ====================
    // 教训: 合成输入静默失效 1.5 小时, mouse/keyboard 全部返回 ok:true 且落点归属校验正确, 但屏幕零反应。
    // 根因: "返回 ok" 只证明指令发出去了, 不证明屏幕收到了 — 合成输入链路必须有端到端自检。
    static string inputProbeVerdict = "unknown";        // alive / dead / degraded / unknown
    static DateTime inputProbeAt = DateTime.MinValue;
    static string inputProbeDetail = "";
    static int inputEffectWarnStreak = 0;               // 连续"发了但没效果"次数 (效果校验成功一次即清零)
    static DateTime inputEffectLastWarnAt = DateTime.MinValue;

    static Bitmap CaptureRect(Rectangle r)
    {
        try
        {
            Rectangle vs = VirtualScreen();
            r.Intersect(vs);
            if (r.Width <= 0 || r.Height <= 0) return null;
            Bitmap bmp = new Bitmap(r.Width, r.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
                g.CopyFromScreen(r.X, r.Y, 0, 0, new Size(r.Width, r.Height));
            return bmp;
        }
        catch { return null; }
    }

    // LockBits 采样比对 (GetPixel 太慢), 返回变化像素占比 0~1; 不可比对返回 -1 (校验缺席, 不判假)
    static double DiffRatio(Bitmap a, Bitmap b)
    {
        if (a == null || b == null || a.Width != b.Width || a.Height != b.Height) return -1;
        try
        {
            Rectangle whole = new Rectangle(0, 0, a.Width, a.Height);
            System.Drawing.Imaging.BitmapData da = a.LockBits(whole, System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            System.Drawing.Imaging.BitmapData db = b.LockBits(whole, System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                int bytes = Math.Abs(da.Stride) * a.Height;
                byte[] ba = new byte[bytes]; byte[] bb = new byte[bytes];
                System.Runtime.InteropServices.Marshal.Copy(da.Scan0, ba, 0, bytes);
                System.Runtime.InteropServices.Marshal.Copy(db.Scan0, bb, 0, bytes);
                int changed = 0, total = 0;
                for (int y = 0; y < a.Height; y += 3)
                {
                    int row = y * da.Stride;
                    for (int x = 0; x < a.Width; x += 3)
                    {
                        int o = row + x * 4; total++;
                        int diff = Math.Abs(ba[o] - bb[o]) + Math.Abs(ba[o + 1] - bb[o + 1]) + Math.Abs(ba[o + 2] - bb[o + 2]);
                        if (diff > 24) changed++;
                    }
                }
                return total == 0 ? -1 : (double)changed / total;
            }
            finally { a.UnlockBits(da); b.UnlockBits(db); }
        }
        catch { return -1; }
    }

    // 效果校验区域: 前台窗口中央裁剪区 (上限 1200x800); 拿不到前台窗口 → 光标周围 360x360
    static Rectangle InputCheckRegion()
    {
        Rectangle vs = VirtualScreen();
        IntPtr fg = GetForegroundWindow();
        RECT rc;
        if (fg != IntPtr.Zero && IsWindowVisible(fg) && GetWindowRect(fg, out rc))
        {
            Rectangle r = new Rectangle(rc.Left, rc.Top, rc.Right - rc.Left, rc.Bottom - rc.Top);
            if (r.Width > 60 && r.Height > 60)
            {
                int cw = Math.Min(1200, r.Width), ch = Math.Min(800, r.Height);
                r = new Rectangle(r.X + (r.Width - cw) / 2, r.Y + (r.Height - ch) / 2, cw, ch);
                r.Intersect(vs);
                return r;
            }
        }
        POINT p; GetCursorPos(out p);
        Rectangle cr = new Rectangle(p.x - 180, p.y - 180, 360, 360);
        cr.Intersect(vs);
        return cr;
    }

    // 动作后 waitMs 毫秒比对屏幕: 变化 <0.3% → warning:"input_sent_but_no_effect"。
    // 返回带前导逗号的 JSON 片段, 直接拼进响应体; 校验不可用返回 "" (不阻塞正常返回)。
    static string EffectCheckJson(Bitmap before, Rectangle region, int waitMs)
    {
        if (before == null) return "";
        try
        {
            Thread.Sleep(waitMs);
            using (Bitmap after = CaptureRect(region))
            {
                double dr = DiffRatio(before, after);
                if (dr < 0) return "";
                if (dr < 0.003)
                {
                    inputEffectWarnStreak++;
                    inputEffectLastWarnAt = DateTime.Now;
                    Log("[input-effect] NO EFFECT ratio=" + dr.ToString("F4") + " streak=" + inputEffectWarnStreak);
                    return ",\"effect\":{\"changed\":" + dr.ToString("F4") + ",\"warning\":\"input_sent_but_no_effect\",\"hint\":\"合成输入可能静默失效(本机 2026-10-22 踩过 1.5h): 立即跑 input_probe 自检确认输入链路死活; 若确认失效改用键盘流/UIA 路径\"}";
                }
                inputEffectWarnStreak = 0;
                return ",\"effect\":{\"changed\":" + dr.ToString("F4") + "}";
            }
        }
        catch { return ""; }
        finally { try { before.Dispose(); } catch { } }
    }

    // 光标周围小区域捕获 (click 用)
    static Rectangle CursorRegion(int half)
    {
        POINT p; GetCursorPos(out p);
        Rectangle r = new Rectangle(p.x - half, p.y - half, half * 2, half * 2);
        r.Intersect(VirtualScreen());
        return r;
    }

    // 窗口类辅助信号 (2026-10-22 实测: 本机 Win11 开始菜单不在 EnumWindows 可见列表, 只能当 bonus)
    static IntPtr FindStartMenuWindow()
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows(delegate(IntPtr h, IntPtr lp)
        {
            if (!IsWindowVisible(h)) return true;
            var sbC = new StringBuilder(128);
            if (GetClassNameW(h, sbC, 128) <= 0) return true;
            string cls = sbC.ToString();
            if (cls == "XamlExplorerHostIslandWindow") { found = h; return false; }
            if (cls == "Windows.UI.Core.CoreWindow")
            {
                string t = WindowTitle(h);
                if (t.IndexOf("开始", StringComparison.Ordinal) >= 0 || t.IndexOf("Start", StringComparison.OrdinalIgnoreCase) >= 0)
                { found = h; return false; }
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    // ---- input_probe: 触发开始菜单 → 截屏对比判定是否弹出, 10 秒内给输入链路死活结论 ----
    // 2026-10-22 实测: 本机 Win11 开始菜单窗口不在 EnumWindows 可见列表 (类名检测不可靠) → 以截屏 diff 为准,
    // 窗口检测只作辅助信号。开始菜单弹出区 = 主屏左下 (720x900)。
    static string InputProbe()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string method = "uia_start_button";
        try
        {
            // 0) 开始菜单若已开着先 Esc 收掉, 再取干净基线
            KeyEvent(0x1B, 0, 0); KeyEvent(0x1B, 0, KEYEVENTF_KEYUP);
            Thread.Sleep(500);
            Rectangle vs = Screen.PrimaryScreen.Bounds;
            Rectangle menuR = new Rectangle(vs.X, vs.Bottom - 900, 760, 900);
            menuR.Intersect(vs);
            Bitmap before = CaptureRect(menuR);
            try
            {
                bool menuOpen = false;
                // 1) UIA 定位任务栏「开始」按钮 (找得到就点按钮=测鼠标链路)
                System.Drawing.Point pt = new System.Drawing.Point(-1, -1);
                try
                {
                    var root = System.Windows.Automation.AutomationElement.RootElement;
                    var tray = root.FindFirst(System.Windows.Automation.TreeScope.Children,
                        new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.ClassNameProperty, "Shell_TrayWnd"));
                    if (tray != null)
                    {
                        foreach (var el in WalkLimited(tray, 300))
                        {
                            try
                            {
                                string n = el.Current.Name ?? "";
                                if ((n == "开始" || n.Equals("Start", StringComparison.OrdinalIgnoreCase)) &&
                                    (el.Current.ControlType == System.Windows.Automation.ControlType.Button))
                                {
                                    System.Windows.Rect br = el.Current.BoundingRectangle;
                                    pt = new System.Drawing.Point((int)(br.X + br.Width / 2), (int)(br.Y + br.Height / 2));
                                    break;
                                }
                            }
                            catch { }
                        }
                    }
                }
                catch { }
                string clickEfx = "";
                if (pt.X < 0)
                {
                    method = "winkey_fallback"; // UIA 定位失败 → 退 Win 键 (测键盘链路)
                    KeyEvent(0x5B, 0, 0); KeyEvent(0x5B, 0, KEYEVENTF_KEYUP);
                }
                else
                {
                    SetCursorPos(pt.X, pt.Y);
                    Thread.Sleep(120);
                    Bitmap cBefore = CaptureRect(CursorRegion(140));
                    MouseClick("left", 1, 60);
                    clickEfx = EffectCheckJson(cBefore, CursorRegion(140), 200);
                }
                // 2) 轮询 2.4s: 窗口类检测 或 截屏 diff (开始菜单区变化≥4%) 任一命中即弹出
                for (int i = 0; i < 12 && !menuOpen; i++)
                {
                    Thread.Sleep(200);
                    if (FindStartMenuWindow() != IntPtr.Zero) { menuOpen = true; break; }
                    using (Bitmap now = CaptureRect(menuR))
                    {
                        double dr = DiffRatio(before, now);
                        if (dr >= 0.04) menuOpen = true;
                    }
                }
                // 3) 收菜单
                KeyEvent(0x1B, 0, 0); KeyEvent(0x1B, 0, KEYEVENTF_KEYUP);
                Thread.Sleep(300);
                // 4) 结论: 弹出=alive; 没弹出但点击有屏幕反应=alive(菜单判定失败, 降级如实报); 全无反应=dead
                bool clickNoEffect = clickEfx.Contains("input_sent_but_no_effect");
                inputProbeVerdict = menuOpen ? "alive" : (clickNoEffect && method != "winkey_fallback" ? "dead" : "alive_or_menu_unverified");
                inputProbeDetail = (method == "uia_start_button" ? "click@" + pt.X + "," + pt.Y : "winkey") +
                    " menu=" + (menuOpen ? "opened(diff/window)" : "not_detected") +
                    (clickEfx != "" ? " clickEffect=" + clickEfx.Substring(1, Math.Min(60, clickEfx.Length - 1)) : "");
                inputProbeAt = DateTime.Now;
                Log("[input-probe] " + inputProbeVerdict + " " + inputProbeDetail + " " + (int)sw.ElapsedMilliseconds + "ms");
                string hint = "";
                if (inputProbeVerdict == "dead")
                    hint = ",\"hint\":\"输入链路死(点击零效果+菜单未弹): 过去这次 1.5h 自愈原因不明 — 期间别信任何合成输入的 ok:true, 改 UIA/键盘流逐个验证, 或重启服务/重登录会话\"";
                else if (inputProbeVerdict == "alive_or_menu_unverified")
                    hint = ",\"hint\":\"输入有屏幕反应但开始菜单弹出判定未命中 — 输入链路大概率是活的; 要坐实可人工看一眼开始菜单\"";
                return "{\"ok\":true,\"verdict\":\"" + inputProbeVerdict + "\",\"method\":\"" + method + "\",\"menu\":" + (menuOpen ? "true" : "false") + clickEfx +
                       ",\"elapsedMs\":" + (int)sw.ElapsedMilliseconds + ",\"detail\":\"" + JsonEscape(inputProbeDetail) + "\"" + hint + "}";
            }
            finally { try { before.Dispose(); } catch { } }
        }
        catch (Exception ex)
        {
            inputProbeVerdict = "unknown"; inputProbeAt = DateTime.Now; inputProbeDetail = "probe error: " + ex.Message;
            return "{\"ok\":false,\"error\":\"" + JsonEscape(ex.GetType().Name + ": " + ex.Message) + "\"}";
        }
    }

    // ---- 滚轮 + 失败降级 (2026-10-22 P1-3): 滚了没反应自动补 PgUp/PgDn, 返回真实滚动结论 ----
    // 调用前提: 光标已就位。返回带前导逗号的 JSON 片段。
    static string MouseScrollChecked(int d)
    {
        Rectangle region = InputCheckRegion();
        Bitmap before = CaptureRect(region);
        try
        {
            MouseScroll(d);
            using (Bitmap after = CaptureRect(region))
            {
                double dr = DiffRatio(before, after);
                if (dr >= 0.003)
                {
                    inputEffectWarnStreak = 0;
                    return ",\"method\":\"wheel\",\"scrolled\":true,\"effect\":{\"changed\":" + dr.ToString("F4") + "}";
                }
                // 降级: PgDn/PgUp (d<0=向下)
                ushort vk = d < 0 ? (ushort)0x22 : (ushort)0x21;
                int n = Math.Min(5, Math.Max(1, Math.Abs(d) / 120));
                for (int i = 0; i < n; i++)
                {
                    KeyEvent(vk, 0, 0); KeyEvent(vk, 0, KEYEVENTF_KEYUP);
                    Thread.Sleep(130);
                }
                Thread.Sleep(350);
                using (Bitmap after2 = CaptureRect(region))
                {
                    double dr2 = DiffRatio(before, after2);
                    if (dr2 >= 0.003)
                    {
                        inputEffectWarnStreak = 0;
                        Log("[scroll] wheel dead, keys fallback ok pg=" + vk);
                        return ",\"method\":\"keys_fallback\",\"scrolled\":true,\"effect\":{\"changed\":" + dr2.ToString("F4") + "},\"hint\":\"滚轮在该元素上被吞, 已用 PageUp/PageDn 完成\"";
                    }
                    inputEffectWarnStreak++;
                    inputEffectLastWarnAt = DateTime.Now;
                    Log("[scroll] NO EFFECT wheel+keys ratio=" + dr2.ToString("F4"));
                    return ",\"method\":\"wheel+keys_fallback\",\"scrolled\":false,\"effect\":{\"changed\":" + dr2.ToString("F4") + ",\"warning\":\"scroll_no_effect\",\"hint\":\"滚轮和翻页键都没让页面动: 先确认目标窗口是前台且光标落在可滚动区; 也可能是输入链路静默失效(跑 input_probe)\"}";
                }
            }
        }
        finally { try { before.Dispose(); } catch { } }
    }
}
