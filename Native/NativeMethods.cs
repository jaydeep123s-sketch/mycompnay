using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace OverlayApp.Native;

internal static class NativeMethods
{
    // ── Extended window styles (click-through) ─────────────────────────
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_LAYERED = 0x00080000;

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    /// <summary>Toggle click-through: when true, mouse events pass through the window to whatever is beneath it.</summary>
    public static void SetClickThrough(Window window, bool enabled)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        int extendedStyle = GetWindowLong32(hwnd, GWL_EXSTYLE);
        if (enabled)
            SetWindowLong32(hwnd, GWL_EXSTYLE, extendedStyle | WS_EX_TRANSPARENT | WS_EX_LAYERED);
        else
            SetWindowLong32(hwnd, GWL_EXSTYLE, extendedStyle & ~WS_EX_TRANSPARENT);
    }

    // ── Hardware-composited transparency (replaces AllowsTransparency=True) ──
    // AllowsTransparency="True" makes WPF fall back to CPU/software rendering for the
    // *entire* window (it draws to a bitmap and calls UpdateLayeredWindow on every frame).
    // That's the actual cause of stutter during dragging / text streaming / blur.
    // WS_EX_NOREDIRECTIONBITMAP + DwmExtendFrameIntoClientArea hands transparency off to the
    // GPU compositor (DWM) instead — same mechanism native acrylic apps use. Must be paired
    // with AllowsTransparency="False" in XAML (Background can stay Transparent).
    private const int WS_EX_NOREDIRECTIONBITMAP = 0x00200000;

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS
    {
        public int cxLeftWidth, cxRightWidth, cyTopHeight, cyBottomHeight;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);

    public static void EnableHardwareTransparency(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        int exStyle = GetWindowLong32(hwnd, GWL_EXSTYLE);
        SetWindowLong32(hwnd, GWL_EXSTYLE, exStyle | WS_EX_NOREDIRECTIONBITMAP);

        // Negative margins = "sheet of glass": extend the transparent/composited area
        // across the whole client rect instead of just window edges.
        var margins = new MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
        DwmExtendFrameIntoClientArea(hwnd, ref margins);
    }

    // ── Acrylic / blur-behind (Windows 10/11) ───────────────────────────
    private enum AccentState
    {
        ACCENT_DISABLED = 0,
        ACCENT_ENABLE_GRADIENT = 1,
        ACCENT_ENABLE_TRANSPARENTGRADIENT = 2,
        ACCENT_ENABLE_BLURBEHIND = 3,
        ACCENT_ENABLE_ACRYLICBLURBEHIND = 4
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public AccentState AccentState;
        public int AccentFlags;
        public int GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    /// <summary>Applies Windows 10/11 acrylic blur-behind so the WPF window gets a real translucent glass look.</summary>
    public static void EnableAcrylic(Window window, byte a, byte r, byte g, byte b)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        int color = (a << 24) | (b << 16) | (g << 8) | r; // ABGR expected by the API
        var accent = new AccentPolicy
        {
            AccentState = AccentState.ACCENT_ENABLE_ACRYLICBLURBEHIND,
            GradientColor = color
        };

        int accentSize = Marshal.SizeOf(accent);
        IntPtr accentPtr = Marshal.AllocHGlobal(accentSize);
        try
        {
            Marshal.StructureToPtr(accent, accentPtr, false);
            var data = new WindowCompositionAttributeData
            {
                Attribute = 19, // WCA_ACCENT_POLICY
                SizeOfData = accentSize,
                Data = accentPtr
            };
            SetWindowCompositionAttribute(hwnd, ref data);
        }
        catch
        {
            // Older Windows builds may not support this — window falls back to the semi-transparent XAML background.
        }
        finally
        {
            Marshal.FreeHGlobal(accentPtr);
        }
    }

    // ── Global hotkey ────────────────────────────────────────────────────
    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public const int WM_HOTKEY = 0x0312;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_SHIFT = 0x0004;

    public static bool Register(Window window, int id, uint modifiers, uint virtualKey)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        return RegisterHotKey(hwnd, id, modifiers, virtualKey);
    }

    public static void Unregister(Window window, int id)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        UnregisterHotKey(hwnd, id);
    }
}
