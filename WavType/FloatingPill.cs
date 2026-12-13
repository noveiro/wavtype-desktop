using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace WavType;

/// <summary>
/// Interactive regions on the 218x60 floating pill logical canvas.
/// </summary>
public enum PillHitRegion
{
    None,
    CancelButton,
    ConfirmButton,
    MiddleBody
}

/// <summary>
/// 100% native Win32 layered floating status pill (<c>WS_EX_LAYERED | WS_EX_TOPMOST | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW</c>)
/// pre-created once at startup (hidden) so <see cref="Show"/> takes &lt;2ms and NEVER steals keyboard focus.
/// Faithfully reproduces <c>floating-indicator.html</c> with anti-aliased GDI+ rendering and <c>UpdateLayeredWindow</c>.
/// </summary>
public sealed class FloatingPill : IDisposable
{
    public const int CanvasWidth = 218;
    public const int CanvasHeight = 60;
    public const int PillWidth = 210;
    public const int PillHeight = 52;
    public const int PillOffsetX = (CanvasWidth - PillWidth) / 2;   // 4
    public const int PillOffsetY = (CanvasHeight - PillHeight) / 2; // 4

    // Logical button centers & radii inside 218x60 canvas
    private const float CancelCenterX = 30f;
    private const float CancelCenterY = 30f;
    private const float ConfirmCenterX = 188f;
    private const float ConfirmCenterY = 30f;
    private const float ButtonRadius = 20f;

    // Exact colors from floating-indicator.html
    private static readonly Color ColorBlack = Color.FromArgb(255, 0, 0, 0);
    private static readonly Color ColorWhite = Color.FromArgb(255, 255, 255, 255);
    private static readonly Color ColorRed = Color.FromArgb(255, 0xFF, 0x00, 0x00);
    private static readonly Color ColorSubRed = Color.FromArgb(255, 0xFF, 0x6B, 0x6B);
    private static readonly Color ColorGreen = Color.FromArgb(255, 0x59, 0xFF, 0x00);
    private static readonly Color ColorBlue = Color.FromArgb(255, 0x4A, 0x9E, 0xFF);
    private static readonly Color ColorRetryHover = Color.FromArgb(255, 0x2B, 0x2C, 0x30);

    // Wave bar spec from floating-indicator.html lines 172-175
    private static readonly float[] WaveBaseRatios = { 0.90f, 0.75f, 1.00f, 0.50f };
    private static readonly double[] WaveDelayMs = { -80.0, -210.0, -130.0, -300.0 };
    private const double WavePeriodMs = 620.0;

    // Custom Win32 messages & timer IDs
    private const int WM_PILL_INVOKE = 0x8000 + 201;
    private const int WM_TIMER = 0x0113;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_MOUSELEAVE = 0x02A3;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int WM_SETCURSOR = 0x0020;
    private const int WM_NCHITTEST = 0x0084;
    private const int WM_CAPTURECHANGED = 0x0215;
    private const int WM_DPICHANGED = 0x02E0;

    private const int MA_NOACTIVATE = 3;
    private const int HTCLIENT = 1;
    private const int HTTRANSPARENT = -1;

    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private const int GWL_EXSTYLE = -20;
    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4;

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    private const uint ULW_ALPHA = 0x00000002;
    private const byte AC_SRC_OVER = 0x00;
    private const byte AC_SRC_ALPHA = 0x01;

    private const uint TME_LEAVE = 0x00000002;
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_RETURNCMD = 0x0100;

    private const uint MENU_CMD_SETTINGS = 1001;
    private const uint MENU_CMD_CANCEL = 1002;
    private const uint MENU_CMD_QUIT = 1003;

    private const int IDC_ARROW = 32512;
    private const int IDC_HAND = 32649;
    private const int IDC_SIZEALL = 32646;

    private static readonly UIntPtr AnimTimerId = new(1);

    private readonly PillNativeWindow _window;
    private readonly int _ownerThreadId;
    private readonly ConcurrentQueue<Action> _pendingActions = new();
    private readonly Stopwatch _animClock = Stopwatch.StartNew();

    private PillVisualState _state = PillVisualState.Hidden;
    private bool _visible;
    private bool _mouseIgnored;
    private bool _disposed;

    private float _dpiScale = 1.0f;
    private int _windowX;
    private int _windowY;

    // Transcribing / ProcessingEdit elapsed tracking
    private double _transcribeStartMs;
    private double _frozenTranscribeSecs;
    private double _editStartMs;
    private bool _inEditPhase;

    // Interactive hover / press / drag state
    private PillHitRegion _hoverRegion = PillHitRegion.None;
    private PillHitRegion _pressedRegion = PillHitRegion.None;
    private bool _trackingLeave;
    private bool _isDragging;
    private bool _dragMoved;
    private int _dragStartCursorX;
    private int _dragStartCursorY;
    private int _dragStartWindowX;
    private int _dragStartWindowY;

    public event Action<PillEvent>? EventReceived;

    #region P/Invoke

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACKMOUSEEVENT
    {
        public uint cbSize;
        public uint dwFlags;
        public IntPtr hwndTrack;
        public uint dwHoverTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateLayeredWindow(
        IntPtr hwnd,
        IntPtr hdcDst,
        ref PlatformWin32.POINT pptDst,
        ref SIZE psize,
        IntPtr hdcSrc,
        ref PlatformWin32.POINT pptSrc,
        uint crKey,
        ref BLENDFUNCTION pblend,
        uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int X,
        int Y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern UIntPtr SetTimer(IntPtr hWnd, UIntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool KillTimer(IntPtr hWnd, UIntPtr uIDEvent);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT lpEventTrack);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr hWnd, ref PlatformWin32.POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(PlatformWin32.POINT pt, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    private const int MDT_EFFECTIVE_DPI = 0;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("kernel32.dll")]
    private static extern int GetCurrentThreadId();

    private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : new IntPtr(GetWindowLong32(hWnd, nIndex));

    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr value) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, value) : new IntPtr(SetWindowLong32(hWnd, nIndex, value.ToInt32()));

    #endregion

    public FloatingPill()
    {
        _ownerThreadId = GetCurrentThreadId();
        _window = new PillNativeWindow(this);
        CreatePrewarmedWindow();
    }

    private void CreatePrewarmedWindow()
    {
        var cp = new CreateParams
        {
            Caption = "WavType Floating Pill",
            Style = WS_POPUP,
            ExStyle = WS_EX_LAYERED | WS_EX_TOPMOST | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW,
            X = 0,
            Y = 0,
            Width = CanvasWidth,
            Height = CanvasHeight
        };

        _window.CreateHandle(cp);
        RefreshDpiScale();
        // Pre-render once off-screen (hidden) so GDI+ fonts/paths are JIT-warmed before first Show().
        PushFrameToLayeredWindow();
    }

    public void Show(PillVisualState state)
    {
        InvokeOnOwnerThread(() => ShowCore(state, centerOnPrimary: false));
    }

    private void ShowAtPrimaryCenter(PillVisualState state)
    {
        InvokeOnOwnerThread(() => ShowCore(state, centerOnPrimary: true));
    }

    public void SetState(PillVisualState state)
    {
        InvokeOnOwnerThread(() =>
        {
            if (_disposed) return;
            if (state.Mode == PillMode.Hidden)
            {
                HideCore();
                return;
            }
            ApplyStateTransition(state);
            if (_visible)
            {
                UpdateAnimationTimer();
                PushFrameToLayeredWindow();
            }
        });
    }

    public void Hide()
    {
        InvokeOnOwnerThread(HideCore);
    }

    public void SetMouseIgnored(bool ignore)
    {
        InvokeOnOwnerThread(() =>
        {
            if (_disposed || _window.Handle == IntPtr.Zero || _mouseIgnored == ignore) return;
            _mouseIgnored = ignore;
            var exStyle = GetWindowLongPtr(_window.Handle, GWL_EXSTYLE).ToInt64();
            if (ignore)
                exStyle |= WS_EX_TRANSPARENT;
            else
                exStyle &= ~WS_EX_TRANSPARENT;
            SetWindowLongPtr(_window.Handle, GWL_EXSTYLE, new IntPtr(exStyle));
            SetWindowPos(_window.Handle, HWND_TOPMOST, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        });
    }

    private void ShowCore(PillVisualState state, bool centerOnPrimary)
    {
        if (_disposed || _window.Handle == IntPtr.Zero) return;
        if (state.Mode == PillMode.Hidden)
        {
            HideCore();
            return;
        }

        ApplyStateTransition(state);
        _hoverRegion = PillHitRegion.None;
        _pressedRegion = PillHitRegion.None;
        _isDragging = false;

        if (_mouseIgnored)
        {
            _mouseIgnored = false;
            var exStyle = GetWindowLongPtr(_window.Handle, GWL_EXSTYLE).ToInt64() & ~WS_EX_TRANSPARENT;
            SetWindowLongPtr(_window.Handle, GWL_EXSTYLE, new IntPtr(exStyle));
        }

        if (centerOnPrimary)
        {
            var primary = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
            RefreshDpiScaleAtPoint(primary.Left + primary.Width / 2, primary.Top + primary.Height / 2);
            int scaledW = ScaledWidth;
            int scaledH = ScaledHeight;
            _windowX = primary.Left + (primary.Width - scaledW) / 2;
            _windowY = primary.Top + (primary.Height - scaledH) / 2;
        }
        else
        {
            var cursor = PlatformWin32.GetCursorPos();
            RefreshDpiScaleAtPoint(cursor.X, cursor.Y);
            int scaledW = ScaledWidth;
            int scaledH = ScaledHeight;
            var monRect = GetMonitorWorkAreaAtPoint(cursor.X, cursor.Y);
            (_windowX, _windowY) = ComputeClampedPosition(
                cursor.X, cursor.Y,
                monRect.Left, monRect.Top,
                monRect.Right - monRect.Left, monRect.Bottom - monRect.Top,
                scaledW, scaledH);
        }

        _visible = true;
        PushFrameToLayeredWindow();

        SetWindowPos(_window.Handle, HWND_TOPMOST, _windowX, _windowY, ScaledWidth, ScaledHeight,
            SWP_NOACTIVATE | SWP_SHOWWINDOW);
        ShowWindow(_window.Handle, SW_SHOWNOACTIVATE);

        UpdateAnimationTimer();
    }

    private void HideCore()
    {
        if (_disposed || _window.Handle == IntPtr.Zero) return;
        _visible = false;
        _state = PillVisualState.Hidden;
        _hoverRegion = PillHitRegion.None;
        _pressedRegion = PillHitRegion.None;
        _isDragging = false;
        _trackingLeave = false;

        KillTimer(_window.Handle, AnimTimerId);
        ShowWindow(_window.Handle, SW_HIDE);
    }

    private void ApplyStateTransition(PillVisualState next)
    {
        double nowMs = _animClock.Elapsed.TotalMilliseconds;

        if (next.Mode == PillMode.Transcribing)
        {
            if (_state.Mode != PillMode.Transcribing)
            {
                _transcribeStartMs = nowMs;
                _frozenTranscribeSecs = 0.0;
                _inEditPhase = false;
            }
        }
        else if (next.Mode == PillMode.ProcessingEdit)
        {
            if (!_inEditPhase)
            {
                _frozenTranscribeSecs = _transcribeStartMs > 0
                    ? Math.Max(0.0, (nowMs - _transcribeStartMs) / 1000.0)
                    : 0.0;
                _editStartMs = nowMs;
                _inEditPhase = true;
            }
        }
        else
        {
            _inEditPhase = false;
        }

        _state = next;
    }

    private void UpdateAnimationTimer()
    {
        if (_window.Handle == IntPtr.Zero) return;
        KillTimer(_window.Handle, AnimTimerId);

        if (!_visible) return;

        uint intervalMs = _state.Mode switch
        {
            PillMode.Listening or PillMode.Editing => 16,      // ~60fps smooth wave animation
            PillMode.Failed => 33,                              // ~30fps smooth pulse
            PillMode.Transcribing or PillMode.ProcessingEdit => 100, // 10fps tenth-of-second timer
            _ => 0
        };

        if (intervalMs > 0)
        {
            SetTimer(_window.Handle, AnimTimerId, intervalMs, IntPtr.Zero);
        }
    }

    private int ScaledWidth => Math.Max(1, (int)Math.Round(CanvasWidth * _dpiScale));
    private int ScaledHeight => Math.Max(1, (int)Math.Round(CanvasHeight * _dpiScale));

    private void RefreshDpiScale()
    {
        if (_window.Handle == IntPtr.Zero) return;
        try
        {
            uint dpi = GetDpiForWindow(_window.Handle);
            if (dpi >= 72 && dpi <= 480)
            {
                _dpiScale = dpi / 96f;
            }
        }
        catch
        {
            _dpiScale = 1.0f;
        }
    }

    private void RefreshDpiScaleAtPoint(int x, int y)
    {
        try
        {
            var hMon = MonitorFromPoint(new PlatformWin32.POINT { X = x, Y = y }, MONITOR_DEFAULTTONEAREST);
            if (hMon != IntPtr.Zero && GetDpiForMonitor(hMon, MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 &&
                dpiX >= 72 && dpiX <= 480)
            {
                _dpiScale = dpiX / 96f;
                return;
            }
        }
        catch
        {
            // Fall back to GetDpiForWindow below.
        }
        RefreshDpiScale();
    }

    private static RECT GetMonitorWorkAreaAtPoint(int x, int y)
    {
        var pt = new PlatformWin32.POINT { X = x, Y = y };
        var hMon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
        if (hMon != IntPtr.Zero)
        {
            var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfoW(hMon, ref mi))
            {
                var r = mi.rcWork;
                if (r.Right > r.Left && r.Bottom > r.Top)
                {
                    return r;
                }
                return mi.rcMonitor;
            }
        }

        var bounds = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        return new RECT { Left = bounds.Left, Top = bounds.Top, Right = bounds.Right, Bottom = bounds.Bottom };
    }

    /// <summary>
    /// Clamp the pill's near-cursor position (<c>cursor + 16px</c>) inside the active monitor's bounds.
    /// </summary>
    public static (int X, int Y) ComputeClampedPosition(
        int cursorX,
        int cursorY,
        int monitorLeft,
        int monitorTop,
        int monitorWidth,
        int monitorHeight,
        int pillWidth = CanvasWidth,
        int pillHeight = CanvasHeight)
    {
        int maxX = monitorLeft + Math.Max(0, monitorWidth - pillWidth);
        int maxY = monitorTop + Math.Max(0, monitorHeight - pillHeight);

        int posX = Math.Clamp(cursorX + 16, monitorLeft, maxX);
        int posY = Math.Clamp(cursorY + 16, monitorTop, maxY);
        return (posX, posY);
    }

    /// <summary>
    /// Hit-test a logical point inside the 218x60 canvas for the given visual mode.
    /// </summary>
    public static PillHitRegion HitTestLogical(float x, float y, PillMode mode)
    {
        if (!IsInsideCapsule(x, y))
        {
            return PillHitRegion.None;
        }

        // Left cancel button (40x40 circle at 30,30)
        float dxCancel = x - CancelCenterX;
        float dyCancel = y - CancelCenterY;
        if (dxCancel * dxCancel + dyCancel * dyCancel <= ButtonRadius * ButtonRadius)
        {
            return PillHitRegion.CancelButton;
        }

        // Right confirm / retry button (40x40 circle at 188,30) â€” hidden during Transcribing/ProcessingEdit
        bool rightButtonVisible = mode is PillMode.Listening or PillMode.Editing or PillMode.Failed;
        if (rightButtonVisible)
        {
            float dxConfirm = x - ConfirmCenterX;
            float dyConfirm = y - ConfirmCenterY;
            if (dxConfirm * dxConfirm + dyConfirm * dyConfirm <= ButtonRadius * ButtonRadius)
            {
                return PillHitRegion.ConfirmButton;
            }
        }

        return PillHitRegion.MiddleBody;
    }

    /// <summary>
    /// True if logical point <c>(x, y)</c> lies inside the centered 210x52 stadium capsule.
    /// </summary>
    public static bool IsInsideCapsule(float x, float y)
    {
        float left = PillOffsetX;
        float top = PillOffsetY;
        float right = PillOffsetX + PillWidth;
        float bottom = PillOffsetY + PillHeight;
        if (x < left || x > right || y < top || y > bottom)
        {
            return false;
        }

        float radius = PillHeight * 0.5f; // 26
        float cy = top + radius;          // 30

        if (x < left + radius)
        {
            float dx = x - (left + radius);
            float dy = y - cy;
            return dx * dx + dy * dy <= radius * radius;
        }

        if (x > right - radius)
        {
            float dx = x - (right - radius);
            float dy = y - cy;
            return dx * dx + dy * dy <= radius * radius;
        }

        return true;
    }

    private void PushFrameToLayeredWindow()
    {
        if (_disposed || _window.Handle == IntPtr.Zero) return;

        int width = ScaledWidth;
        int height = ScaledHeight;
        double nowMs = _animClock.Elapsed.TotalMilliseconds;

        double elapsedSecs = _state.Mode switch
        {
            PillMode.Transcribing => Math.Max(0.0, (nowMs - _transcribeStartMs) / 1000.0),
            PillMode.ProcessingEdit => _frozenTranscribeSecs,
            _ => 0.0
        };
        double editElapsedSecs = _state.Mode == PillMode.ProcessingEdit
            ? Math.Max(0.0, (nowMs - _editStartMs) / 1000.0)
            : 0.0;

        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.Clear(Color.Transparent);
            g.ScaleTransform(_dpiScale, _dpiScale);
            RenderPill(g, _state, nowMs, elapsedSecs, editElapsedSecs, _hoverRegion, _pressedRegion);
        }

        IntPtr screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return;

        IntPtr memDc = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;

        try
        {
            memDc = CreateCompatibleDC(screenDc);
            hBitmap = bitmap.GetHbitmap(Color.FromArgb(0));
            oldBitmap = SelectObject(memDc, hBitmap);

            var dstPt = new PlatformWin32.POINT { X = _windowX, Y = _windowY };
            var srcPt = new PlatformWin32.POINT { X = 0, Y = 0 };
            var size = new SIZE { cx = width, cy = height };
            var blend = new BLENDFUNCTION
            {
                BlendOp = AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = AC_SRC_ALPHA
            };

            UpdateLayeredWindow(_window.Handle, screenDc, ref dstPt, ref size, memDc, ref srcPt, 0, ref blend, ULW_ALPHA);
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero && memDc != IntPtr.Zero)
            {
                SelectObject(memDc, oldBitmap);
            }
            if (hBitmap != IntPtr.Zero)
            {
                DeleteObject(hBitmap);
            }
            if (memDc != IntPtr.Zero)
            {
                DeleteDC(memDc);
            }
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    /// <summary>
    /// Render any <see cref="PillVisualState"/> to a transparent 218x60 PNG file for automated
    /// visual inspection and tests.
    /// </summary>
    public static void RenderStateToPng(PillVisualState state, string outputPath) =>
        RenderStateToPng(state, outputPath, PillHitRegion.None);

    public static void RenderStateToPng(PillVisualState state, string outputPath, PillHitRegion hoverRegion)
    {
        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        // Pick representative deterministic timestamps for static snapshots.
        double sampleElapsed = state.Mode switch
        {
            PillMode.Transcribing => 1.4,
            PillMode.ProcessingEdit => 1.2,
            _ => 0.0
        };
        double sampleEditElapsed = state.Mode == PillMode.ProcessingEdit ? 0.4 : 0.0;

        using var bitmap = new Bitmap(CanvasWidth, CanvasHeight, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.Clear(Color.Transparent);
            RenderPill(g, state, animTimeMs: 140.0, sampleElapsed, sampleEditElapsed, hoverRegion, PillHitRegion.None);
        }

        bitmap.Save(outputPath, ImageFormat.Png);
    }

    /// <summary>
    /// Launch a standalone live floating pill window for <c>--demo-pill &lt;state&gt;</c> visual testing.
    /// </summary>
    public static int RunDemoMode(PillVisualState state)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        using var pill = new FloatingPill();
        pill.EventReceived += evt =>
        {
            if (evt is PillEvent.Cancel or PillEvent.Quit or PillEvent.Finish)
            {
                Application.ExitThread();
            }
        };
        pill.ShowAtPrimaryCenter(state);
        Application.Run();
        return 0;
    }

    /// <summary>
    /// Pure GDI+ renderer for the 218x60 canvas containing the centered 210x52 rounded black pill.
    /// </summary>
    public static void RenderPill(
        Graphics g,
        PillVisualState state,
        double animTimeMs,
        double elapsedSecs,
        double editElapsedSecs,
        PillHitRegion hoverRegion,
        PillHitRegion pressedRegion)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.CompositingQuality = CompositingQuality.HighQuality;

        var mode = state.Mode == PillMode.Hidden ? PillMode.Listening : state.Mode;

        // 1. Centered 210x52 black capsule (#000000, border-radius: 999px)
        using (var capsulePath = CreateCapsulePath(PillOffsetX, PillOffsetY, PillWidth, PillHeight))
        using (var bgBrush = new SolidBrush(ColorBlack))
        {
            g.FillPath(bgBrush, capsulePath);
        }

        // 2. Left cancel button (40x40 at center 30, 30)
        DrawCancelButton(g, mode, hoverRegion == PillHitRegion.CancelButton, pressedRegion == PillHitRegion.CancelButton);

        // 3. Right action button (40x40 at center 188, 30) â€” hidden during Transcribing/ProcessingEdit
        bool rightButtonVisible = mode is PillMode.Listening or PillMode.Editing or PillMode.Failed;
        if (rightButtonVisible)
        {
            DrawConfirmButton(g, mode, animTimeMs, hoverRegion == PillHitRegion.ConfirmButton, pressedRegion == PillHitRegion.ConfirmButton);
        }

        // 4. Center status text (expands right when right button is hidden in Transcribing/ProcessingEdit)
        RectangleF textRect = rightButtonVisible
            ? new RectangleF(52f, PillOffsetY, 114f, PillHeight)
            : new RectangleF(54f, PillOffsetY, 152f, PillHeight);

        DrawCenterText(g, state, mode, textRect, animTimeMs, elapsedSecs, editElapsedSecs);
    }

    private static void DrawCancelButton(Graphics g, PillMode mode, bool hovered, bool pressed)
    {
        bool showHoverHighlight = hovered && mode is not (PillMode.Transcribing or PillMode.ProcessingEdit);
        float scale = pressed ? 0.94f : (showHoverHighlight ? 1.03f : 1.0f);

        var saved = g.Save();
        g.TranslateTransform(CancelCenterX, CancelCenterY);
        g.ScaleTransform(scale, scale);

        if (showHoverHighlight)
        {
            Color circleColor = mode == PillMode.Editing ? ColorBlue : ColorRed;
            using var circleBrush = new SolidBrush(circleColor);
            g.FillEllipse(circleBrush, -ButtonRadius, -ButtonRadius, ButtonRadius * 2f, ButtonRadius * 2f);
        }

        // Crisp rounded X matching floating-indicator.html SVG (M54 30 L30 54, M30 30 L54 54, stroke-width 7 in 84x84 @ 54px)
        Color xColor = showHoverHighlight ? ColorWhite : ColorRed;
        const float arm = 7.6f;
        using (var pen = new Pen(xColor, 4.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
        {
            g.DrawLine(pen, -arm, -arm, arm, arm);
            g.DrawLine(pen, arm, -arm, -arm, arm);
        }

        g.Restore(saved);
    }

    private static void DrawConfirmButton(Graphics g, PillMode mode, double animTimeMs, bool hovered, bool pressed)
    {
        float scale = pressed ? 0.94f : (hovered ? 1.03f : 1.0f);
        var saved = g.Save();
        g.TranslateTransform(ConfirmCenterX, ConfirmCenterY);
        g.ScaleTransform(scale, scale);

        if (mode == PillMode.Failed)
        {
            if (hovered)
            {
                using var hoverBrush = new SolidBrush(ColorRetryHover);
                g.FillEllipse(hoverBrush, -ButtonRadius, -ButtonRadius, ButtonRadius * 2f, ButtonRadius * 2f);
            }
            DrawRetryIcon(g);
        }
        else
        {
            Color accent = mode == PillMode.Editing ? ColorBlue : ColorGreen;
            if (hovered)
            {
                using var circleBrush = new SolidBrush(accent);
                g.FillEllipse(circleBrush, -ButtonRadius, -ButtonRadius, ButtonRadius * 2f, ButtonRadius * 2f);
                DrawCheckIcon(g);
            }
            else
            {
                DrawWaveBars(g, accent, animTimeMs);
            }
        }

        g.Restore(saved);
    }

    private static void DrawWaveBars(Graphics g, Color barColor, double animTimeMs)
    {
        // 4 bars: width 4px, gap 3px => total width 25px, max height 26px centered at (0,0).
        const float barWidth = 4.0f;
        const float gap = 3.0f;
        const float maxContainerH = 26.0f;
        const float startX = -12.5f;

        using var brush = new SolidBrush(barColor);

        for (int i = 0; i < 4; i++)
        {
            // CSS animation: 0%/100% -> scaleY(0.48), 50% -> scaleY(1.0), 620ms ease-in-out infinite with negative delay.
            double phase = ((animTimeMs - WaveDelayMs[i]) % WavePeriodMs) / WavePeriodMs;
            if (phase < 0) phase += 1.0;
            // Smooth ease-in-out triangle-like sine wave: 0.48 at 0/1, 1.0 at 0.5
            float scaleY = (float)(0.74 - 0.26 * Math.Cos(2.0 * Math.PI * phase));
            float barH = Math.Max(barWidth, maxContainerH * WaveBaseRatios[i] * scaleY);
            float x = startX + i * (barWidth + gap);
            float y = -barH * 0.5f;

            using var path = CreateCapsulePath(x, y, barWidth, barH);
            g.FillPath(brush, path);
        }
    }

    private static void DrawCheckIcon(Graphics g)
    {
        // White checkmark matching SVG M307 30 L285 52 L275 42 scaled cleanly into 40x40 circle.
        using var pen = new Pen(ColorWhite, 4.3f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        var pts = new[]
        {
            new PointF(-8.5f, 0.5f),
            new PointF(-2.2f, 6.8f),
            new PointF(9.5f, -5.8f)
        };
        g.DrawLines(pen, pts);
    }

    private static void DrawRetryIcon(Graphics g)
    {
        // Crisp 20x20 white circular retry arrow matching floating-indicator.html SVG.
        const float r = 6.5f;
        using (var pen = new Pen(ColorWhite, 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            // Arc from top (270 deg) sweeping clockwise 270 deg to 9 o'clock (180 deg)
            g.DrawArc(pen, -r, -r, r * 2f, r * 2f, -90f, 270f);
        }

        // Triangular arrowhead at top pointing left (counter-clockwise into the gap)
        using var arrowBrush = new SolidBrush(ColorWhite);
        var arrow = new[]
        {
            new PointF(0.6f, -r - 3.6f),
            new PointF(-4.8f, -r + 0.1f),
            new PointF(0.6f, -r + 3.8f)
        };
        g.FillPolygon(arrowBrush, arrow);
    }

    private static void DrawCenterText(
        Graphics g,
        PillVisualState state,
        PillMode mode,
        RectangleF rect,
        double animTimeMs,
        double elapsedSecs,
        double editElapsedSecs)
    {
        switch (mode)
        {
            case PillMode.Listening:
                DrawFittedText(g, "LISTENING", ColorWhite, rect, 16.0f, 12.0f);
                break;

            case PillMode.Editing:
                DrawFittedText(g, "EDITING", ColorBlue, rect, 16.5f, 12.0f);
                break;

            case PillMode.Transcribing:
            case PillMode.ProcessingEdit:
            {
                var topRect = new RectangleF(rect.X, rect.Y + 8f, rect.Width, 21f);
                var subRect = new RectangleF(rect.X, rect.Y + 30f, rect.Width, 14f);
                DrawFittedText(g, "TRANSCRIBING", ColorWhite, topRect, 15.5f, 11.5f);

                string? editTimer = mode == PillMode.ProcessingEdit ? $"+ {editElapsedSecs:0.0}" : null;
                var subColor = Color.FromArgb(210, 255, 255, 255); // opacity 0.82
                DrawFittedText(g, $"{elapsedSecs:0.0}", subColor, subRect, 10.5f, 8.5f, editTimer);
                break;
            }

            case PillMode.Failed:
            {
                // Subtle pulse 1.0..0.75 over 1200ms matching CSS @keyframes pulse (starts bright #FF0000)
                double phase = (animTimeMs % 1200.0) / 1200.0;
                double opacity = 0.875 + 0.125 * Math.Cos(2.0 * Math.PI * phase);
                int alpha = Math.Clamp((int)Math.Round(opacity * 255.0), 191, 255);
                var pulseRed = Color.FromArgb(alpha, ColorRed.R, ColorRed.G, ColorRed.B);

                bool hasReason = !string.IsNullOrWhiteSpace(state.FailureLabel);
                if (hasReason)
                {
                    var topRect = new RectangleF(rect.X, rect.Y + 8f, rect.Width, 21f);
                    var subRect = new RectangleF(rect.X, rect.Y + 30f, rect.Width, 14f);
                    DrawFittedText(g, "FAILED", pulseRed, topRect, 16.0f, 12.0f);
                    DrawFittedText(g, state.FailureLabel!.Trim(), ColorSubRed, subRect, 10.0f, 7.5f);
                }
                else
                {
                    DrawFittedText(g, "FAILED", pulseRed, rect, 16.5f, 12.0f);
                }
                break;
            }
        }
    }

    // GDI+ needs the original font memory for the lifetime of the private collection.
    // This embedded face is Allo at wght 540, ROND 100, opsz 14. No system installation.
    internal static class PillFont
    {
        private static readonly PrivateFontCollection Collection = new();
        private static readonly byte[] Data;
        internal static readonly FontFamily Family;

        // WinForms menus use GDI. Register this font privately for this process.
        [DllImport("gdi32.dll")]
        private static extern IntPtr AddFontMemResourceEx(IntPtr data, uint size, IntPtr reserved, out uint count);

        static unsafe PillFont()
        {
            using var stream = typeof(FloatingPill).Assembly
                .GetManifestResourceStream("WavType.Assets.WavTypeAllo.ttf")
                ?? throw new InvalidDataException("Missing embedded pill font.");
            Data = GC.AllocateArray<byte>(checked((int)stream.Length), pinned: true);
            stream.ReadExactly(Data);
            fixed (byte* address = Data)
            {
                AddFontMemResourceEx((IntPtr)address, (uint)Data.Length, IntPtr.Zero, out _);
                Collection.AddMemoryFont((IntPtr)address, Data.Length);
            }
            Family = Collection.Families[0];
        }
    }

    private static void DrawFittedText(
        Graphics g, string text, Color color, RectangleF rect, float maxPx, float minPx, string? editTimer = null)
    {
        // Center the visible glyphs so uppercase labels and numbers share the same optical center.
        using var path = new GraphicsPath();
        using var format = StringFormat.GenericTypographic;
        path.AddString(text, PillFont.Family, (int)FontStyle.Regular, maxPx, PointF.Empty, format);
        var ink = path.GetBounds();
        if (ink.Width <= 0) return;

        // Share the baseline and center both times as one line, even as digit counts change.
        using var editPath = editTimer is null ? null : new GraphicsPath();
        if (editPath != null)
        {
            editPath.AddString(editTimer!, PillFont.Family, (int)FontStyle.Regular, maxPx,
                new PointF(ink.Right + 3f, 0), format);
            ink = RectangleF.Union(ink, editPath.GetBounds());
        }
        float scale = Math.Clamp((rect.Width - 2f) / ink.Width, minPx / maxPx, 1f);
        using var transform = new Matrix(scale, 0, 0, scale,
            rect.X + rect.Width / 2 - scale * (ink.X + ink.Width / 2),
            rect.Y + rect.Height / 2 - scale * (ink.Y + ink.Height / 2));
        path.Transform(transform);
        using var brush = new SolidBrush(color);
        g.FillPath(brush, path);
        if (editPath != null)
        {
            editPath.Transform(transform);
            using var editBrush = new SolidBrush(ColorBlue);
            g.FillPath(editBrush, editPath);
        }
    }

    private static GraphicsPath CreateCapsulePath(float x, float y, float width, float height)
    {
        var path = new GraphicsPath();
        float d = Math.Min(width, height);
        if (d <= 0.1f)
        {
            path.AddRectangle(new RectangleF(x, y, width, height));
            return path;
        }

        if (width >= height)
        {
            path.AddArc(x, y, d, d, 90, 180);
            path.AddArc(x + width - d, y, d, d, 270, 180);
        }
        else
        {
            path.AddArc(x, y, d, d, 180, 180);
            path.AddArc(x, y + height - d, d, d, 0, 180);
        }
        path.CloseFigure();
        return path;
    }

    #region Window Message Handling

    private void HandleWndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case WM_PILL_INVOKE:
                DrainPendingActions();
                return;

            case WM_MOUSEACTIVATE:
                m.Result = new IntPtr(MA_NOACTIVATE);
                return;

            case WM_NCHITTEST:
            {
                var pt = UnpackPoint(m.LParam);
                ScreenToClient(_window.Handle, ref pt);
                float lx = pt.X / _dpiScale;
                float ly = pt.Y / _dpiScale;
                m.Result = new IntPtr(IsInsideCapsule(lx, ly) ? HTCLIENT : HTTRANSPARENT);
                return;
            }

            case WM_SETCURSOR:
            {
                int cursorId = _hoverRegion switch
                {
                    PillHitRegion.CancelButton => IDC_HAND,
                    PillHitRegion.ConfirmButton => IDC_HAND,
                    PillHitRegion.MiddleBody when _state.Mode == PillMode.Failed && _state.Actionable => IDC_HAND,
                    PillHitRegion.MiddleBody => IDC_SIZEALL,
                    _ => IDC_ARROW
                };
                SetCursor(LoadCursorW(IntPtr.Zero, new IntPtr(cursorId)));
                m.Result = new IntPtr(1);
                return;
            }

            case WM_TIMER:
                if (_visible)
                {
                    PushFrameToLayeredWindow();
                }
                return;

            case WM_MOUSEMOVE:
                OnMouseMove(m.LParam);
                return;

            case WM_MOUSELEAVE:
                _trackingLeave = false;
                if (_hoverRegion != PillHitRegion.None)
                {
                    _hoverRegion = PillHitRegion.None;
                    PushFrameToLayeredWindow();
                }
                return;

            case WM_LBUTTONDOWN:
                OnLeftButtonDown(m.LParam);
                return;

            case WM_LBUTTONUP:
                OnLeftButtonUp(m.LParam);
                return;

            case WM_RBUTTONUP:
                ShowContextMenu();
                return;

            case WM_CAPTURECHANGED:
                _isDragging = false;
                if (_pressedRegion != PillHitRegion.None)
                {
                    _pressedRegion = PillHitRegion.None;
                    PushFrameToLayeredWindow();
                }
                return;

            case WM_DPICHANGED:
                RefreshDpiScale();
                if (_visible)
                {
                    PushFrameToLayeredWindow();
                }
                return;
        }
    }

    private void OnMouseMove(IntPtr lParam)
    {
        if (!_trackingLeave && _window.Handle != IntPtr.Zero)
        {
            var tme = new TRACKMOUSEEVENT
            {
                cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(),
                dwFlags = TME_LEAVE,
                hwndTrack = _window.Handle,
                dwHoverTime = 0
            };
            _trackingLeave = TrackMouseEvent(ref tme);
        }

        if (_isDragging)
        {
            var cursor = PlatformWin32.GetCursorPos();
            int dx = cursor.X - _dragStartCursorX;
            int dy = cursor.Y - _dragStartCursorY;
            if (Math.Abs(dx) > 3 || Math.Abs(dy) > 3)
            {
                _dragMoved = true;
            }
            int newX = _dragStartWindowX + dx;
            int newY = _dragStartWindowY + dy;
            if (newX != _windowX || newY != _windowY)
            {
                _windowX = newX;
                _windowY = newY;
                SetWindowPos(_window.Handle, HWND_TOPMOST, _windowX, _windowY, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
            }
            return;
        }

        var pt = UnpackPoint(lParam);
        var region = HitTestLogical(pt.X / _dpiScale, pt.Y / _dpiScale, _state.Mode);
        if (region != _hoverRegion)
        {
            _hoverRegion = region;
            PushFrameToLayeredWindow();
        }
    }

    private void OnLeftButtonDown(IntPtr lParam)
    {
        var pt = UnpackPoint(lParam);
        var region = HitTestLogical(pt.X / _dpiScale, pt.Y / _dpiScale, _state.Mode);
        if (region == PillHitRegion.None) return;

        SetCapture(_window.Handle);
        _pressedRegion = region;

        if (region == PillHitRegion.MiddleBody)
        {
            var cursor = PlatformWin32.GetCursorPos();
            _isDragging = true;
            _dragMoved = false;
            _dragStartCursorX = cursor.X;
            _dragStartCursorY = cursor.Y;
            _dragStartWindowX = _windowX;
            _dragStartWindowY = _windowY;
        }

        PushFrameToLayeredWindow();
    }

    private void OnLeftButtonUp(IntPtr lParam)
    {
        var pressed = _pressedRegion;
        bool wasDragging = _isDragging;
        bool moved = _dragMoved;

        _pressedRegion = PillHitRegion.None;
        _isDragging = false;
        _dragMoved = false;
        ReleaseCapture();

        var pt = UnpackPoint(lParam);
        var releaseRegion = HitTestLogical(pt.X / _dpiScale, pt.Y / _dpiScale, _state.Mode);
        _hoverRegion = releaseRegion;
        PushFrameToLayeredWindow();

        if (pressed == PillHitRegion.CancelButton && releaseRegion == PillHitRegion.CancelButton)
        {
            RaiseEvent(PillEvent.Cancel);
        }
        else if (pressed == PillHitRegion.ConfirmButton && releaseRegion == PillHitRegion.ConfirmButton)
        {
            if (_state.Mode == PillMode.Failed)
            {
                RaiseEvent(PillEvent.Retry);
            }
            else if (_state.Mode is PillMode.Listening or PillMode.Editing)
            {
                RaiseEvent(PillEvent.Finish);
            }
        }
        else if (pressed == PillHitRegion.MiddleBody && wasDragging && !moved &&
                 _state.Mode == PillMode.Failed && _state.Actionable)
        {
            RaiseEvent(PillEvent.FailureAction);
        }
    }

    private void ShowContextMenu()
    {
        if (_window.Handle == IntPtr.Zero) return;
        IntPtr hMenu = CreatePopupMenu();
        if (hMenu == IntPtr.Zero) return;

        try
        {
            AppendMenuW(hMenu, MF_STRING, new UIntPtr(MENU_CMD_SETTINGS), $"Open {AppConstants.AppName} Settings");
            AppendMenuW(hMenu, MF_STRING, new UIntPtr(MENU_CMD_CANCEL), "Cancel Recording");
            AppendMenuW(hMenu, MF_SEPARATOR, UIntPtr.Zero, null);
            AppendMenuW(hMenu, MF_STRING, new UIntPtr(MENU_CMD_QUIT), $"Quit {AppConstants.AppName}");

            var cursor = PlatformWin32.GetCursorPos();
            SetForegroundWindow(_window.Handle);
            uint cmd = TrackPopupMenuEx(hMenu, TPM_RIGHTBUTTON | TPM_RETURNCMD, cursor.X, cursor.Y, _window.Handle, IntPtr.Zero);
            PostMessageW(_window.Handle, 0, IntPtr.Zero, IntPtr.Zero);

            switch (cmd)
            {
                case MENU_CMD_SETTINGS:
                    RaiseEvent(PillEvent.OpenSettings);
                    break;
                case MENU_CMD_CANCEL:
                    RaiseEvent(PillEvent.Cancel);
                    break;
                case MENU_CMD_QUIT:
                    RaiseEvent(PillEvent.Quit);
                    break;
            }
        }
        finally
        {
            DestroyMenu(hMenu);
        }
    }

    private static PlatformWin32.POINT UnpackPoint(IntPtr lParam)
    {
        long v = lParam.ToInt64();
        int x = (short)(v & 0xFFFF);
        int y = (short)((v >> 16) & 0xFFFF);
        return new PlatformWin32.POINT { X = x, Y = y };
    }

    private void InvokeOnOwnerThread(Action action)
    {
        if (_disposed) return;
        if (GetCurrentThreadId() == _ownerThreadId)
        {
            action();
            return;
        }
        _pendingActions.Enqueue(action);
        if (_window.Handle != IntPtr.Zero)
        {
            PostMessageW(_window.Handle, WM_PILL_INVOKE, IntPtr.Zero, IntPtr.Zero);
        }
    }

    private void DrainPendingActions()
    {
        while (_pendingActions.TryDequeue(out var action))
        {
            if (_disposed) break;
            try
            {
                action();
            }
            catch (Exception ex)
            {
                LogService.Log($"[PILL] Queued action failed: {ex.Message}");
            }
        }
    }

    private void RaiseEvent(PillEvent evt)
    {
        try
        {
            EventReceived?.Invoke(evt);
        }
        catch (Exception ex)
        {
            LogService.Log($"[PILL] Event handler error ({evt}): {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        EventReceived = null;

        try
        {
            if (_window.Handle != IntPtr.Zero)
            {
                KillTimer(_window.Handle, AnimTimerId);
                ShowWindow(_window.Handle, SW_HIDE);
                _window.DestroyHandle();
            }
        }
        catch { }
    }

    private sealed class PillNativeWindow : NativeWindow
    {
        private readonly FloatingPill _owner;

        public PillNativeWindow(FloatingPill owner)
        {
            _owner = owner;
        }

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case WM_PILL_INVOKE:
                case WM_MOUSEACTIVATE:
                case WM_NCHITTEST:
                case WM_SETCURSOR:
                case WM_TIMER:
                case WM_MOUSEMOVE:
                case WM_MOUSELEAVE:
                case WM_LBUTTONDOWN:
                case WM_LBUTTONUP:
                case WM_RBUTTONUP:
                case WM_CAPTURECHANGED:
                case WM_DPICHANGED:
                    _owner.HandleWndProc(ref m);
                    return;
            }
            base.WndProc(ref m);
        }
    }

    #endregion
}
