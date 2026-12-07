using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace Android14Win.Controls;

/// <summary>
/// Win32 HwndHost container that embeds cfvmm.exe's native RTX 4070 Ti SUPER
/// gfxstream GPU window (CROSVM_1) directly inside WPF with ZERO frame streaming.
/// Ensures gfxstream's child subWin is disabled for hit-testing so 100% of mouse,
/// touch, wheel, and click-to-focus keyboard events reach CROSVM_1 directly.
/// </summary>
public sealed class CfDisplayHost : HwndHost
{
    private const int WS_CHILD = 0x40000000;
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_CLIPCHILDREN = 0x02000000;
    private const int WS_CLIPSIBLINGS = 0x04000000;
    private const int WM_ERASEBKGND = 0x0014;
    private const int WM_USER_FOCUS_GUEST_INTERNAL = 0x0400 + 10;
    private const int WM_USER_SET_ROTATION_INTERNAL = 0x0400 + 11;
    private const int BLACK_BRUSH = 4;

    private delegate bool EnumChildProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        int dwExStyle,
        string lpClassName,
        string lpWindowName,
        int dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool MoveWindow(IntPtr hWnd, int x, int y, int nWidth, int nHeight, bool bRepaint);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumChildProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnableWindow(IntPtr hWnd, bool bEnable);

    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr hWnd);

    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int fnObject);

    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr hDC, ref RECT lprc, IntPtr hbr);

    private IntPtr _hostHwnd;
    private IntPtr _embeddedChildHwnd;
    private int _desiredRotation;

    public IntPtr HostHwnd => _hostHwnd;
    public IntPtr EmbeddedChildHwnd => _embeddedChildHwnd;
    public bool HasEmbeddedChild => _embeddedChildHwnd != IntPtr.Zero;

    public event Action<IntPtr>? HostHandleCreated;

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        _hostHwnd = CreateWindowExW(
            0,
            "static",
            string.Empty,
            WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS,
            0, 0,
            Math.Max(1, (int)ActualWidth),
            Math.Max(1, (int)ActualHeight),
            hwndParent.Handle,
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero);

        HostHandleCreated?.Invoke(_hostHwnd);
        return new HandleRef(this, _hostHwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        if (hwnd.Handle != IntPtr.Zero)
        {
            DestroyWindow(hwnd.Handle);
        }
        _hostHwnd = IntPtr.Zero;
        _embeddedChildHwnd = IntPtr.Zero;
    }

    protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_ERASEBKGND && hwnd == _hostHwnd)
        {
            if (GetClientRect(hwnd, out RECT rc))
            {
                FillRect(wParam, ref rc, GetStockObject(BLACK_BRUSH));
                handled = true;
                return new IntPtr(1);
            }
        }
        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    protected override void OnWindowPositionChanged(Rect rcBoundingBox)
    {
        base.OnWindowPositionChanged(rcBoundingBox);
        ResizeChildToFit();
    }

    protected override bool TabIntoCore(TraversalRequest request)
    {
        FocusGuestWindow();
        return true;
    }

    /// <summary>
    /// Locates cfvmm.exe's direct child GPU window (CROSVM_1) inside our host HWND,
    /// resizes it to fill the viewport, and disables hit-testing on gfxstream's child subWin
    /// so touch/mouse/keyboard messages always reach CROSVM_1 cleanly.
    /// </summary>
    public bool ResizeChildToFit()
    {
        if (_hostHwnd == IntPtr.Zero) return false;
        if (!GetClientRect(_hostHwnd, out RECT rc)) return false;

        int w = rc.Right - rc.Left;
        int h = rc.Bottom - rc.Top;
        if (w <= 0 || h <= 0) return false;

        IntPtr found = IntPtr.Zero;
        EnumChildWindows(_hostHwnd, (child, _) =>
        {
            IntPtr parent = GetParent(child);
            if (parent == _hostHwnd)
            {
                found = child;
                MoveWindow(child, 0, 0, w, h, true);
            }
            else if (parent != IntPtr.Zero && IsWindowEnabled(child))
            {
                // Disable hit-testing on gfxstream's subWin so mouse/touch pass through to CROSVM_1
                EnableWindow(child, false);
            }
            return true;
        }, IntPtr.Zero);

        if (found != IntPtr.Zero)
        {
            bool newlyAttached = _embeddedChildHwnd != found;
            _embeddedChildHwnd = found;
            if (newlyAttached && _desiredRotation != 0)
            {
                PostMessageW(_embeddedChildHwnd, WM_USER_SET_ROTATION_INTERNAL, new IntPtr(_desiredRotation), IntPtr.Zero);
            }
            return true;
        }
        return false;
    }

    public bool SetGuestRotation(int rotation)
    {
        _desiredRotation = ((rotation % 4) + 4) % 4;
        if (_embeddedChildHwnd == IntPtr.Zero) return false;
        return PostMessageW(_embeddedChildHwnd, WM_USER_SET_ROTATION_INTERNAL, new IntPtr(_desiredRotation), IntPtr.Zero);
    }

    public void FocusGuestWindow()
    {
        if (_embeddedChildHwnd != IntPtr.Zero)
        {
            SetFocus(_embeddedChildHwnd);
            // Also post a thread-local focus request so CROSVM_1's own WndProc thread calls SetFocus.
            PostMessageW(_embeddedChildHwnd, WM_USER_FOCUS_GUEST_INTERNAL, IntPtr.Zero, IntPtr.Zero);
        }
        else if (_hostHwnd != IntPtr.Zero)
        {
            SetFocus(_hostHwnd);
        }
    }

    public bool ForwardKeyMessage(int msg, IntPtr wParam, IntPtr lParam)
    {
        if (_embeddedChildHwnd == IntPtr.Zero) return false;
        return PostMessageW(_embeddedChildHwnd, msg, wParam, lParam);
    }
}
