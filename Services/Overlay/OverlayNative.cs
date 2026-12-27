using System.Runtime.InteropServices;
using System.Text;

namespace MicLauncher.Services;

/// <summary>
/// 悬浮面板用到的原生窗口 API：查找游戏窗口、定位、置顶、全局热键、窗口子类化。
/// 只做同用户桌面窗口管理，不注入游戏进程。
/// </summary>
internal static class OverlayNative
{
    public const int GwlExStyle = -20;
    public const long WsExToolWindow = 0x00000080L;
    public const long WsExAppWindow = 0x00040000L;
    public const long WsExTopMost = 0x00000008L;

    public const int SwHide = 0;
    public const int ShowNormal = 1;

    public const uint SwpNoSize = 0x0001;
    public const uint SwpNoMove = 0x0002;
    public const uint SwpNoActivate = 0x0010;
    public const uint SwpFrameChanged = 0x0020;
    public const uint SwpShowWindow = 0x0040;
    public const uint SwpNoOwnerZOrder = 0x0200;
    public static readonly IntPtr HwndTopMost = new(-1);

    public const uint WmHotkey = 0x0312;
    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModNoRepeat = 0x4000;
    public const uint VkTab = 0x09;

    public const int DwmwaWindowCornerPreference = 33;
    public const int DwmwcpRound = 2;

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    public delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, IntPtr uIdSubclass, IntPtr dwRefData);

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Point
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc enumProc, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool GetClientRect(IntPtr hWnd, out Rect rect);

    [DllImport("user32.dll")]
    public static extern bool ClientToScreen(IntPtr hWnd, ref Point point);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int cmdShow);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr newValue);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassName(IntPtr hWnd, StringBuilder className, int maxCount);

    [DllImport("user32.dll")]
    public static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll")]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("comctl32.dll", SetLastError = true)]
    public static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc subclassProc, UIntPtr idSubclass, IntPtr refData);

    [DllImport("comctl32.dll")]
    public static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc subclassProc, UIntPtr idSubclass);

    [DllImport("comctl32.dll")]
    public static extern IntPtr DefSubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>按进程 id 找其主窗口：可见、未最小化、客户区足够大的顶层窗口。找不到返回 IntPtr.Zero。</summary>
    public static IntPtr FindGameWindow(int processId)
    {
        var found = IntPtr.Zero;
        var bestArea = 0;
        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd) || IsIconic(hWnd)) return true;
            GetWindowThreadProcessId(hWnd, out var pid);
            if (pid != (uint)processId) return true;
            if (!GetClientRect(hWnd, out var rect)) return true;
            if (rect.Width < 320 || rect.Height < 240) return true;
            var area = rect.Width * rect.Height;
            if (area <= bestArea) return true;
            bestArea = area;
            found = hWnd;
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>返回窗口客户区在屏幕上的矩形（像素）。</summary>
    public static bool TryGetClientRectOnScreen(IntPtr hWnd, out Rect rect)
    {
        rect = default;
        if (hWnd == IntPtr.Zero || !IsWindow(hWnd) || !GetClientRect(hWnd, out var client)) return false;
        var origin = new Point { X = 0, Y = 0 };
        if (!ClientToScreen(hWnd, ref origin)) return false;
        rect = new Rect
        {
            Left = origin.X,
            Top = origin.Y,
            Right = origin.X + client.Width,
            Bottom = origin.Y + client.Height
        };
        return rect.Width > 0 && rect.Height > 0;
    }

    /// <summary>把窗口设为工具窗口（不占任务栏/Alt+Tab）并保持置顶。</summary>
    public static void MakeToolWindowTopMost(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero) return;
        var ex = GetWindowLongPtr(hWnd, GwlExStyle).ToInt64();
        ex |= WsExToolWindow | WsExTopMost;
        ex &= ~WsExAppWindow;
        SetWindowLongPtr(hWnd, GwlExStyle, new IntPtr(ex));
        SetWindowPos(hWnd, HwndTopMost, 0, 0, 0, 0,
            SwpNoMove | SwpNoSize | SwpNoActivate | SwpFrameChanged | SwpNoOwnerZOrder);
    }

    /// <summary>Windows 11 圆角；旧系统失败时忽略。</summary>
    public static void TryRoundCorners(IntPtr hWnd)
    {
        try
        {
            var pref = DwmwcpRound;
            DwmSetWindowAttribute(hWnd, DwmwaWindowCornerPreference, ref pref, sizeof(int));
        }
        catch
        {
            // 旧系统没有该属性。
        }
    }
}
