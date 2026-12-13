using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace WavType;

/// <summary>
/// Pure Win32 P/Invoke utilities: accelerator parsing, global hotkeys, recording-only
/// low-level edit-key hook, single-instance mutex, instant foreground process detection,
/// native clipboard &amp; SendInput auto-paste, Windows startup registry, device fingerprint,
/// and ShellExecuteW helpers.
/// </summary>
public static class PlatformWin32
{
    // Win32 RegisterHotKey modifiers
    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_SHIFT = 0x0004;
    public const uint MOD_WIN = 0x0008;
    public const uint MOD_NOREPEAT = 0x4000;

    // Common virtual key codes
    public const uint VK_BACK = 0x08;
    public const uint VK_TAB = 0x09;
    public const uint VK_RETURN = 0x0D;
    public const uint VK_SHIFT = 0x10;
    public const uint VK_CONTROL = 0x11;
    public const uint VK_MENU = 0x12;
    public const uint VK_PAUSE = 0x13;
    public const uint VK_CAPITAL = 0x14;
    public const uint VK_ESCAPE = 0x1B;
    public const uint VK_SPACE = 0x20;
    public const uint VK_PRIOR = 0x21;
    public const uint VK_NEXT = 0x22;
    public const uint VK_END = 0x23;
    public const uint VK_HOME = 0x24;
    public const uint VK_LEFT = 0x25;
    public const uint VK_UP = 0x26;
    public const uint VK_RIGHT = 0x27;
    public const uint VK_DOWN = 0x28;
    public const uint VK_SNAPSHOT = 0x2C;
    public const uint VK_INSERT = 0x2D;
    public const uint VK_DELETE = 0x2E;
    public const uint VK_LWIN = 0x5B;
    public const uint VK_RWIN = 0x5C;
    public const uint VK_NUMPAD0 = 0x60;
    public const uint VK_MULTIPLY = 0x6A;
    public const uint VK_ADD = 0x6B;
    public const uint VK_SUBTRACT = 0x6D;
    public const uint VK_DECIMAL = 0x6E;
    public const uint VK_DIVIDE = 0x6F;
    public const uint VK_F1 = 0x70;
    public const uint VK_NUMLOCK = 0x90;
    public const uint VK_SCROLL = 0x91;
    public const uint VK_LSHIFT = 0xA0;
    public const uint VK_RSHIFT = 0xA1;
    public const uint VK_LCONTROL = 0xA2;
    public const uint VK_RCONTROL = 0xA3;
    public const uint VK_LMENU = 0xA4;
    public const uint VK_RMENU = 0xA5;
    public const uint VK_VOLUME_MUTE = 0xAD;
    public const uint VK_VOLUME_DOWN = 0xAE;
    public const uint VK_VOLUME_UP = 0xAF;
    public const uint VK_MEDIA_NEXT_TRACK = 0xB0;
    public const uint VK_MEDIA_PREV_TRACK = 0xB1;
    public const uint VK_MEDIA_STOP = 0xB2;
    public const uint VK_MEDIA_PLAY_PAUSE = 0xB3;
    public const uint VK_OEM_1 = 0xBA;      // ;:
    public const uint VK_OEM_PLUS = 0xBB;   // =+
    public const uint VK_OEM_COMMA = 0xBC;  // ,<
    public const uint VK_OEM_MINUS = 0xBD;  // -_
    public const uint VK_OEM_PERIOD = 0xBE; // .>
    public const uint VK_OEM_2 = 0xBF;      // /?
    public const uint VK_OEM_3 = 0xC0;      // `~
    public const uint VK_OEM_4 = 0xDB;      // [{
    public const uint VK_OEM_5 = 0xDC;      // \|
    public const uint VK_OEM_6 = 0xDD;      // ]}
    public const uint VK_OEM_7 = 0xDE;      // '"

    private const int WH_KEYBOARD_LL = 13;
    private const uint WM_QUIT = 0x0012;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_KEYUP = 0x0101;
    private const uint WM_SYSKEYDOWN = 0x0104;
    private const uint WM_SYSKEYUP = 0x0105;

    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;

    private const int SW_SHOWNORMAL = 1;
    private const string StartupRunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "WavType";

    private static string? _cachedFingerprint;
    private static readonly object _fingerprintLock = new();

    #region P/Invoke Declarations

    [StructLayout(LayoutKind.Sequential)]
    internal struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public UIntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
        public uint lPrivate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    internal struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "RegisterHotKey", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool NativeRegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", EntryPoint = "UnregisterHotKey", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool NativeUnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessageW(uint idThread, uint msg, UIntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", EntryPoint = "GetCursorPos", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool NativeGetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, [In] INPUT[] pInputs, int cbSize);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ShellExecuteW(
        IntPtr hwnd,
        string? lpOperation,
        string lpFile,
        string? lpParameters,
        string? lpDirectory,
        int nShowCmd);

    #endregion

    /// <summary>
    /// Parse an Electron-style accelerator string (e.g. <c>"CmdOrCtrl+Shift+V"</c>, <c>"Up"</c>,
    /// <c>"Down"</c>, <c>"F1"</c>–<c>"F24"</c>, <c>"Space"</c>, <c>"Shift"</c>, single letters/digits)
    /// into Win32 <c>(Modifiers, VirtualKey)</c>.
    /// </summary>
    public static bool TryParseAccelerator(string? accelerator, out HotkeySpec spec)
    {
        var raw = accelerator?.Trim() ?? string.Empty;
        spec = new HotkeySpec(0, 0, raw);

        if (raw.Length == 0 || raw.EndsWith("...", StringComparison.Ordinal))
        {
            return false;
        }

        var tokens = TokenizeAccelerator(raw);
        if (tokens.Count == 0)
        {
            return false;
        }

        // Single standalone modifier token (e.g. "Shift", "Ctrl", "Alt", "Meta").
        if (tokens.Count == 1 && TryParseStandaloneModifierVk(tokens[0], out var standaloneVk))
        {
            spec = new HotkeySpec(0, standaloneVk, raw);
            return true;
        }

        uint modifiers = 0;
        uint? keyVk = null;

        foreach (var token in tokens)
        {
            if (TryParseModifier(token, out var modFlag))
            {
                modifiers |= modFlag;
                continue;
            }

            if (keyVk.HasValue)
            {
                // More than one non-modifier key is invalid.
                return false;
            }

            if (!TryParseKeyToken(token, out var vk))
            {
                return false;
            }

            keyVk = vk;
        }

        if (!keyVk.HasValue || keyVk.Value == 0)
        {
            return false;
        }

        spec = new HotkeySpec(modifiers, keyVk.Value, raw);
        return true;
    }

    private static List<string> TokenizeAccelerator(string raw)
    {
        var tokens = new List<string>();
        int i = 0;
        while (i < raw.Length)
        {
            // Skip leading spaces around '+'
            while (i < raw.Length && raw[i] == ' ') i++;
            if (i >= raw.Length) break;

            if (raw[i] == '+')
            {
                // Literal '+' key (e.g. "+" or "Ctrl++")
                tokens.Add("+");
                i++;
                // Skip separator '+' if another follows
                while (i < raw.Length && raw[i] == ' ') i++;
                if (i < raw.Length && raw[i] == '+') i++;
                continue;
            }

            int start = i;
            while (i < raw.Length && raw[i] != '+') i++;
            var part = raw.Substring(start, i - start).Trim();
            if (part.Length == 0)
            {
                return new List<string>();
            }
            tokens.Add(part);

            if (i < raw.Length && raw[i] == '+')
            {
                i++;
                // Trailing '+' with nothing after it is invalid unless it was "++" (handled next iteration).
                if (i >= raw.Length)
                {
                    return new List<string>();
                }
            }
        }
        return tokens;
    }

    private static bool TryParseModifier(string token, out uint modFlag)
    {
        switch (token.ToLowerInvariant())
        {
            case "cmdorctrl":
            case "commandorcontrol":
            case "ctrl":
            case "control":
                modFlag = MOD_CONTROL;
                return true;
            case "alt":
            case "option":
                modFlag = MOD_ALT;
                return true;
            case "shift":
                modFlag = MOD_SHIFT;
                return true;
            case "cmd":
            case "command":
            case "super":
            case "meta":
            case "win":
            case "windows":
                modFlag = MOD_WIN;
                return true;
            case "altgr":
                modFlag = MOD_CONTROL | MOD_ALT;
                return true;
            default:
                modFlag = 0;
                return false;
        }
    }

    private static bool TryParseStandaloneModifierVk(string token, out uint vk)
    {
        switch (token.ToLowerInvariant())
        {
            case "shift":
                vk = VK_SHIFT;
                return true;
            case "ctrl":
            case "control":
            case "cmdorctrl":
            case "commandorcontrol":
                vk = VK_CONTROL;
                return true;
            case "alt":
            case "option":
                vk = VK_MENU;
                return true;
            case "meta":
            case "win":
            case "windows":
            case "super":
            case "cmd":
            case "command":
                vk = VK_LWIN;
                return true;
            default:
                vk = 0;
                return false;
        }
    }

    private static bool TryParseKeyToken(string token, out uint vk)
    {
        vk = 0;
        if (token.Length == 0) return false;

        // Single ASCII letter A-Z
        if (token.Length == 1)
        {
            char c = char.ToUpperInvariant(token[0]);
            if (c is >= 'A' and <= 'Z')
            {
                vk = c;
                return true;
            }
            if (c is >= '0' and <= '9')
            {
                vk = c;
                return true;
            }
        }

        var lower = token.ToLowerInvariant();

        // Function keys F1-F24
        if (lower.Length is >= 2 and <= 3 && lower[0] == 'f' &&
            int.TryParse(lower.AsSpan(1), out int fNum) && fNum is >= 1 and <= 24)
        {
            vk = VK_F1 + (uint)(fNum - 1);
            return true;
        }

        // Numpad digits: num0..num9, numpad0..numpad9
        if (lower.StartsWith("numpad", StringComparison.Ordinal) && lower.Length == 7 &&
            lower[6] is >= '0' and <= '9')
        {
            vk = VK_NUMPAD0 + (uint)(lower[6] - '0');
            return true;
        }
        if (lower.StartsWith("num", StringComparison.Ordinal) && lower.Length == 4 &&
            lower[3] is >= '0' and <= '9')
        {
            vk = VK_NUMPAD0 + (uint)(lower[3] - '0');
            return true;
        }

        switch (lower)
        {
            case "space":
            case "spacebar":
                vk = VK_SPACE;
                return true;
            case "tab":
                vk = VK_TAB;
                return true;
            case "enter":
            case "return":
                vk = VK_RETURN;
                return true;
            case "esc":
            case "escape":
                vk = VK_ESCAPE;
                return true;
            case "backspace":
            case "back":
                vk = VK_BACK;
                return true;
            case "delete":
            case "del":
                vk = VK_DELETE;
                return true;
            case "insert":
            case "ins":
                vk = VK_INSERT;
                return true;
            case "home":
                vk = VK_HOME;
                return true;
            case "end":
                vk = VK_END;
                return true;
            case "pageup":
            case "pgup":
                vk = VK_PRIOR;
                return true;
            case "pagedown":
            case "pgdn":
                vk = VK_NEXT;
                return true;
            case "up":
            case "arrowup":
                vk = VK_UP;
                return true;
            case "down":
            case "arrowdown":
                vk = VK_DOWN;
                return true;
            case "left":
            case "arrowleft":
                vk = VK_LEFT;
                return true;
            case "right":
            case "arrowright":
                vk = VK_RIGHT;
                return true;
            case "capslock":
                vk = VK_CAPITAL;
                return true;
            case "numlock":
                vk = VK_NUMLOCK;
                return true;
            case "scrolllock":
                vk = VK_SCROLL;
                return true;
            case "printscreen":
            case "prtsc":
                vk = VK_SNAPSHOT;
                return true;
            case "pause":
                vk = VK_PAUSE;
                return true;

            // Numpad operators
            case "numadd":
            case "numpadadd":
                vk = VK_ADD;
                return true;
            case "numsub":
            case "numpadsubtract":
                vk = VK_SUBTRACT;
                return true;
            case "nummult":
            case "numpadmultiply":
                vk = VK_MULTIPLY;
                return true;
            case "numdiv":
            case "numpaddivide":
                vk = VK_DIVIDE;
                return true;
            case "numdec":
            case "numpaddecimal":
                vk = VK_DECIMAL;
                return true;

            // Punctuation / OEM keys
            case ",":
            case "comma":
                vk = VK_OEM_COMMA;
                return true;
            case ".":
            case "period":
                vk = VK_OEM_PERIOD;
                return true;
            case ";":
            case "semicolon":
                vk = VK_OEM_1;
                return true;
            case "'":
            case "quote":
            case "apostrophe":
                vk = VK_OEM_7;
                return true;
            case "[":
            case "bracketleft":
                vk = VK_OEM_4;
                return true;
            case "]":
            case "bracketright":
                vk = VK_OEM_6;
                return true;
            case "\\":
            case "backslash":
                vk = VK_OEM_5;
                return true;
            case "/":
            case "slash":
                vk = VK_OEM_2;
                return true;
            case "-":
            case "minus":
            case "subtract":
                vk = VK_OEM_MINUS;
                return true;
            case "=":
            case "equal":
            case "+":
            case "plus":
                vk = VK_OEM_PLUS;
                return true;
            case "`":
            case "backquote":
            case "grave":
            case "~":
            case "tilde":
                vk = VK_OEM_3;
                return true;

            // Media keys
            case "mediaplaypause":
                vk = VK_MEDIA_PLAY_PAUSE;
                return true;
            case "mediastop":
                vk = VK_MEDIA_STOP;
                return true;
            case "medianexttrack":
                vk = VK_MEDIA_NEXT_TRACK;
                return true;
            case "mediaprevioustrack":
                vk = VK_MEDIA_PREV_TRACK;
                return true;
            case "volumeup":
                vk = VK_VOLUME_UP;
                return true;
            case "volumedown":
                vk = VK_VOLUME_DOWN;
                return true;
            case "volumemute":
                vk = VK_VOLUME_MUTE;
                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// Map the configured <c>editHotkey</c> setting (e.g. <c>"Shift"</c>, <c>"Alt"</c>, <c>"Ctrl"</c>,
    /// <c>"CapsLock"</c>, <c>"F8"</c>) to the set of low-level virtual key codes monitored by
    /// <c>WH_KEYBOARD_LL</c>. Falls back to Shift if unparseable (matching <c>main.js</c>).
    /// </summary>
    public static uint[] ResolveEditVirtualKeys(string? editHotkeyName)
    {
        var key = (editHotkeyName ?? AppConstants.DefaultEditHotkey).Trim().ToLowerInvariant();
        if (key.Length == 0 || key == "shift")
        {
            return new[] { VK_LSHIFT, VK_RSHIFT, VK_SHIFT };
        }
        return key switch
        {
            "ctrl" or "control" => new[] { VK_LCONTROL, VK_RCONTROL, VK_CONTROL },
            "alt" or "option" => new[] { VK_LMENU, VK_RMENU, VK_MENU },
            "meta" or "win" or "windows" or "cmd" or "super" => new[] { VK_LWIN, VK_RWIN },
            _ => TryParseAccelerator(key, out var spec) && spec.VirtualKey != 0
                ? new[] { spec.VirtualKey }
                : new[] { VK_LSHIFT, VK_RSHIFT, VK_SHIFT }
        };
    }

    /// <summary>
    /// Register a Win32 global hotkey on <paramref name="hwnd"/> using <c>MOD_NOREPEAT</c>
    /// so holding the key down does not repeatedly re-trigger.
    /// </summary>
    public static bool RegisterHotKey(IntPtr hwnd, int id, HotkeySpec spec)
    {
        if (hwnd == IntPtr.Zero || spec.VirtualKey == 0)
        {
            return false;
        }
        return NativeRegisterHotKey(hwnd, id, spec.Modifiers | MOD_NOREPEAT, spec.VirtualKey);
    }

    /// <summary>
    /// Register a preferred accelerator string, falling back to <paramref name="fallbackAccelerator"/>
    /// if parsing or Win32 registration fails.
    /// </summary>
    public static bool RegisterHotKeyWithFallback(
        IntPtr hwnd,
        int id,
        string? preferredAccelerator,
        string fallbackAccelerator,
        out string activeAccelerator)
    {
        activeAccelerator = string.Empty;
        if (TryParseAccelerator(preferredAccelerator, out var spec) && RegisterHotKey(hwnd, id, spec))
        {
            activeAccelerator = spec.Raw;
            return true;
        }

        if (!string.Equals(preferredAccelerator?.Trim(), fallbackAccelerator, StringComparison.OrdinalIgnoreCase) &&
            TryParseAccelerator(fallbackAccelerator, out var fallbackSpec) &&
            RegisterHotKey(hwnd, id, fallbackSpec))
        {
            activeAccelerator = fallbackSpec.Raw;
            return true;
        }

        return false;
    }

    public static void UnregisterHotKey(IntPtr hwnd, int id)
    {
        if (hwnd != IntPtr.Zero)
        {
            NativeUnregisterHotKey(hwnd, id);
        }
    }

    /// <summary>
    /// Install a low-level <c>WH_KEYBOARD_LL</c> hook on a dedicated lightweight message-loop thread
    /// to detect <paramref name="editHotkeyName"/> hold/release events while recording.
    /// Disposing the returned handle immediately unhooks and exits the thread (zero overhead when idle).
    /// </summary>
    public static IDisposable StartEditKeyHook(string? editHotkeyName, Action<EditKeyEvent> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var targetVks = ResolveEditVirtualKeys(editHotkeyName);
        return new EditKeyHookSession(targetVks, callback);
    }

    public static Mutex? TryAcquireSingleInstanceMutex(string mutexName)
    {
        var mutex = new Mutex(initiallyOwned: true, name: mutexName, out var createdNew);
        if (!createdNew)
        {
            mutex.Dispose();
            return null;
        }
        return mutex;
    }

    /// <summary>
    /// Instant (&lt;0.1ms, zero PowerShell) foreground window process name and title formatted
    /// identically to Electron's <c>getActiveWindowProcessName()</c>: <c>"ProcessName (Window Title)"</c>.
    /// </summary>
    public static string GetActiveWindowProcessAndTitle()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
        {
            return string.Empty;
        }

        string procName = string.Empty;
        try
        {
            _ = GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != 0)
            {
                var hProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (hProcess != IntPtr.Zero)
                {
                    try
                    {
                        var pathBuf = new StringBuilder(512);
                        uint size = (uint)pathBuf.Capacity;
                        if (QueryFullProcessImageNameW(hProcess, 0, pathBuf, ref size) && size > 0)
                        {
                            procName = Path.GetFileNameWithoutExtension(pathBuf.ToString());
                        }
                    }
                    finally
                    {
                        CloseHandle(hProcess);
                    }
                }
            }
        }
        catch
        {
            // Ignore access denied on protected/elevated system windows.
        }

        string title = string.Empty;
        try
        {
            var titleBuf = new StringBuilder(256);
            int len = GetWindowTextW(hwnd, titleBuf, titleBuf.Capacity);
            if (len > 0)
            {
                title = titleBuf.ToString(0, len).Trim();
            }
        }
        catch
        {
            // Ignore title read failures.
        }

        if (!string.IsNullOrEmpty(procName))
        {
            return !string.IsNullOrEmpty(title) ? $"{procName} ({title})" : procName;
        }

        return title;
    }

    public static (int X, int Y) GetCursorPos()
    {
        return NativeGetCursorPos(out var pt) ? (pt.X, pt.Y) : (0, 0);
    }

    /// <summary>
    /// True if the current foreground window has the specified exact title (e.g. <see cref="IpcBridge.SettingsWindowTitle"/>).
    /// </summary>
    public static bool IsWindowWithTitleFocused(string windowTitle)
    {
        if (string.IsNullOrWhiteSpace(windowTitle)) return false;
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return false;
        var sb = new StringBuilder(256);
        int len = GetWindowTextW(hwnd, sb, sb.Capacity);
        if (len <= 0) return false;
        return string.Equals(sb.ToString(0, len).Trim(), windowTitle, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Matches Electron's &lt;=3px Euclidean distance check between recording start and stop cursor positions.
    /// </summary>
    public static bool ShouldAutoPaste(
        bool autoPasteEnabled,
        (int X, int Y)? startPos,
        (int X, int Y) endPos,
        bool isSettingsFocused)
    {
        if (!autoPasteEnabled || startPos is null || isSettingsFocused)
        {
            return false;
        }
        long dx = (long)endPos.X - startPos.Value.X;
        long dy = (long)endPos.Y - startPos.Value.Y;
        return dx * dx + dy * dy <= 9;
    }

    /// <summary>
    /// Native Win32 UTF-16 clipboard write (<c>CF_UNICODETEXT</c>) with brief retry for transient lock contention.
    /// </summary>
    public static bool SetClipboardText(string text)
    {
        text ??= string.Empty;
        var bytes = Encoding.Unicode.GetBytes(text + "\0");

        for (int attempt = 0; attempt < 8; attempt++)
        {
            if (!OpenClipboard(IntPtr.Zero))
            {
                Thread.Sleep(10);
                continue;
            }

            try
            {
                if (!EmptyClipboard())
                {
                    return false;
                }

                var hGlobal = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes.Length);
                if (hGlobal == IntPtr.Zero)
                {
                    return false;
                }

                var ptr = GlobalLock(hGlobal);
                if (ptr == IntPtr.Zero)
                {
                    GlobalFree(hGlobal);
                    return false;
                }

                try
                {
                    Marshal.Copy(bytes, 0, ptr, bytes.Length);
                }
                finally
                {
                    GlobalUnlock(hGlobal);
                }

                if (SetClipboardData(CF_UNICODETEXT, hGlobal) == IntPtr.Zero)
                {
                    GlobalFree(hGlobal);
                    return false;
                }

                // Ownership of hGlobal transferred to Windows clipboard on success.
                return true;
            }
            finally
            {
                CloseClipboard();
            }
        }

        return false;
    }

    /// <summary>
    /// Wait <paramref name="settleDelayMs"/>, release any lingering Shift/Alt/Win modifiers,
    /// and synthesize native <c>Ctrl+V</c> via Win32 <c>SendInput</c>.
    /// </summary>
    public static async Task<bool> TriggerAutoPasteAsync(int settleDelayMs = 80)
    {
        if (settleDelayMs > 0)
        {
            await Task.Delay(settleDelayMs).ConfigureAwait(false);
        }

        var inputs = new List<INPUT>(12);

        // Release any lingering modifiers that could turn Ctrl+V into Ctrl+Shift+V or Alt+Ctrl+V.
        ReadOnlySpan<ushort> modifiersToRelease = stackalloc ushort[]
        {
            (ushort)VK_LSHIFT,
            (ushort)VK_RSHIFT,
            (ushort)VK_LMENU,
            (ushort)VK_RMENU,
            (ushort)VK_LWIN,
            (ushort)VK_RWIN,
            (ushort)VK_RCONTROL
        };

        foreach (var modVk in modifiersToRelease)
        {
            if ((GetAsyncKeyState(modVk) & 0x8000) != 0)
            {
                uint flags = KEYEVENTF_KEYUP;
                if (modVk is (ushort)VK_RCONTROL or (ushort)VK_RMENU or (ushort)VK_LWIN or (ushort)VK_RWIN)
                {
                    flags |= KEYEVENTF_EXTENDEDKEY;
                }
                inputs.Add(MakeKeyInput(modVk, flags));
            }
        }

        inputs.Add(MakeKeyInput((ushort)VK_LCONTROL, 0));
        inputs.Add(MakeKeyInput((ushort)'V', 0));
        inputs.Add(MakeKeyInput((ushort)'V', KEYEVENTF_KEYUP));
        inputs.Add(MakeKeyInput((ushort)VK_LCONTROL, KEYEVENTF_KEYUP));

        var arr = inputs.ToArray();
        int cbSize = Marshal.SizeOf<INPUT>();
        uint sent = SendInput((uint)arr.Length, arr, cbSize);
        return sent == arr.Length;
    }

    private static INPUT MakeKeyInput(ushort vk, uint flags) => new()
    {
        type = INPUT_KEYBOARD,
        U = new InputUnion
        {
            ki = new KEYBDINPUT
            {
                wVk = vk,
                wScan = 0,
                dwFlags = flags,
                time = 0,
                dwExtraInfo = UIntPtr.Zero
            }
        }
    };

    public static int InputStructSize => Marshal.SizeOf<INPUT>();

    /// <summary>
    /// Enable or disable launch-at-Windows-login via <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>.
    /// </summary>
    public static void SetOpenAtLogin(bool openAtLogin, string? exePath = null)
    {
        try
        {
            using var runKey = Registry.CurrentUser.OpenSubKey(StartupRunSubKey, writable: true)
                               ?? Registry.CurrentUser.CreateSubKey(StartupRunSubKey, writable: true);
            if (runKey is null)
            {
                LogService.Log("[STARTUP] Unable to open HKCU Run registry key.");
                return;
            }

            if (openAtLogin)
            {
                var target = string.IsNullOrWhiteSpace(exePath) ? Environment.ProcessPath : exePath;
                if (string.IsNullOrWhiteSpace(target))
                {
                    LogService.Log("[STARTUP] Could not determine executable path for startup entry.");
                    return;
                }

                string command;
                if (Path.GetFileName(target).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
                {
                    var entryDll = Assembly.GetEntryAssembly()?.Location;
                    if (string.IsNullOrWhiteSpace(entryDll))
                    {
                        LogService.Log("[STARTUP] Skipping startup registration for dotnet host without entry assembly.");
                        return;
                    }
                    command = $"\"{target}\" exec \"{entryDll}\" --hidden";
                }
                else
                {
                    command = $"\"{target}\" --hidden";
                }

                runKey.SetValue(StartupValueName, command, RegistryValueKind.String);
                LogService.Log($"[STARTUP] Enabled login item: {command}");
            }
            else
            {
                if (runKey.GetValue(StartupValueName) is not null)
                {
                    runKey.DeleteValue(StartupValueName, throwOnMissingValue: false);
                }
                LogService.Log("[STARTUP] Disabled login item.");
            }
        }
        catch (Exception ex)
        {
            LogService.Log($"[STARTUP] Failed to update startup registry: {ex.Message}");
        }
    }

    /// <summary>
    /// Instant SHA-256 device fingerprint read from <c>HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid</c>
    /// (zero PowerShell/WMIC overhead), cached in memory.
    /// </summary>
    public static string GetDeviceFingerprint()
    {
        if (_cachedFingerprint is not null)
        {
            return _cachedFingerprint;
        }

        lock (_fingerprintLock)
        {
            if (_cachedFingerprint is not null)
            {
                return _cachedFingerprint;
            }

            string hardwareId = string.Empty;
            try
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var cryptoKey = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
                hardwareId = cryptoKey?.GetValue("MachineGuid")?.ToString()?.Trim() ?? string.Empty;
            }
            catch (Exception ex)
            {
                LogService.Log($"[FINGERPRINT] Failed to read MachineGuid from registry: {ex.Message}");
            }

            if (string.IsNullOrWhiteSpace(hardwareId) ||
                hardwareId.Contains("FFFFFFFF", StringComparison.OrdinalIgnoreCase) ||
                hardwareId.Contains("00000000", StringComparison.OrdinalIgnoreCase))
            {
                var totalMem = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
                hardwareId = $"{Environment.MachineName}-{RuntimeInformation.OSArchitecture}-win32-{totalMem}";
            }

            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(hardwareId));
            _cachedFingerprint = Convert.ToHexString(hash).ToLowerInvariant();
            return _cachedFingerprint;
        }
    }

    public static string GetDeviceName() =>
        string.IsNullOrWhiteSpace(Environment.MachineName) ? "windows-pc" : Environment.MachineName;

    public static void OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        var trimmed = url.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            LogService.Log($"[SHELL] Refused to open non-HTTP(S) URL: {trimmed}");
            return;
        }
        ShellExecuteW(IntPtr.Zero, "open", trimmed, null, null, SW_SHOWNORMAL);
    }

    public static void OpenFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var trimmed = path.Trim();
        if (!Directory.Exists(trimmed))
        {
            LogService.Log($"[SHELL] Folder does not exist: {trimmed}");
            return;
        }
        ShellExecuteW(IntPtr.Zero, "open", trimmed, null, null, SW_SHOWNORMAL);
    }

    /// <summary>
    /// Isolated low-level keyboard hook running on its own message pump thread so it installs
    /// cleanly from any caller thread and consumes zero CPU/hooks when disposed.
    /// </summary>
    private sealed class EditKeyHookSession : IDisposable
    {
        private readonly uint[] _targetVks;
        private readonly Action<EditKeyEvent> _callback;
        private readonly ConcurrentQueue<EditKeyEvent> _eventQueue = new();
        private readonly ManualResetEventSlim _ready = new(false);
        private readonly Thread _hookThread;

        private LowLevelKeyboardProc? _hookDelegate;
        private IntPtr _hookHandle;
        private uint _hookThreadId;
        private int _isDown;
        private int _draining;
        private int _disposed;

        public EditKeyHookSession(uint[] targetVks, Action<EditKeyEvent> callback)
        {
            _targetVks = targetVks;
            _callback = callback;
            _hookThread = new Thread(HookThreadMain)
            {
                IsBackground = true,
                Name = "WavType-EditKeyHook"
            };
            _hookThread.Start();
            _ready.Wait(TimeSpan.FromMilliseconds(500));
        }

        private void HookThreadMain()
        {
            _hookThreadId = GetCurrentThreadId();
            _hookDelegate = HookCallback;

            IntPtr moduleHandle = GetModuleHandleW(null);
            _hookHandle = SetWindowsHookExW(WH_KEYBOARD_LL, _hookDelegate, moduleHandle, 0);
            _ready.Set();

            if (_hookHandle == IntPtr.Zero)
            {
                LogService.Log($"[EDITING] SetWindowsHookExW failed (err={Marshal.GetLastWin32Error()}).");
                return;
            }

            try
            {
                while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessageW(ref msg);
                }
            }
            finally
            {
                if (_hookHandle != IntPtr.Zero)
                {
                    UnhookWindowsHookEx(_hookHandle);
                    _hookHandle = IntPtr.Zero;
                }
                GC.KeepAlive(_hookDelegate);
            }
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && Volatile.Read(ref _disposed) == 0)
            {
                uint msg = (uint)wParam.ToInt64();
                if (msg is WM_KEYDOWN or WM_SYSKEYDOWN or WM_KEYUP or WM_SYSKEYUP)
                {
                    var kb = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                    if (MatchesTarget(kb.vkCode))
                    {
                        if (msg is WM_KEYDOWN or WM_SYSKEYDOWN)
                        {
                            if (Interlocked.Exchange(ref _isDown, 1) == 0)
                            {
                                EnqueueEvent(EditKeyEvent.Pressed);
                            }
                        }
                        else if (Interlocked.Exchange(ref _isDown, 0) == 1)
                        {
                            EnqueueEvent(EditKeyEvent.Released);
                        }
                    }
                }
            }

            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }

        private bool MatchesTarget(uint vkCode)
        {
            for (int i = 0; i < _targetVks.Length; i++)
            {
                if (_targetVks[i] == vkCode) return true;
            }
            return false;
        }

        private void EnqueueEvent(EditKeyEvent evt)
        {
            _eventQueue.Enqueue(evt);
            if (Interlocked.CompareExchange(ref _draining, 1, 0) == 0)
            {
                ThreadPool.QueueUserWorkItem(_ => DrainEvents());
            }
        }

        private void DrainEvents()
        {
            try
            {
                while (_eventQueue.TryDequeue(out var evt))
                {
                    if (Volatile.Read(ref _disposed) != 0) break;
                    try
                    {
                        _callback(evt);
                    }
                    catch (Exception ex)
                    {
                        LogService.Log($"[EDITING] Edit key callback threw: {ex.Message}");
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _draining, 0);
                if (!_eventQueue.IsEmpty && Volatile.Read(ref _disposed) == 0 &&
                    Interlocked.CompareExchange(ref _draining, 1, 0) == 0)
                {
                    ThreadPool.QueueUserWorkItem(_ => DrainEvents());
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (_hookThreadId != 0)
            {
                PostThreadMessageW(_hookThreadId, WM_QUIT, UIntPtr.Zero, IntPtr.Zero);
            }

            if (_hookThread.IsAlive && Thread.CurrentThread != _hookThread)
            {
                _hookThread.Join(500);
            }

            _ready.Dispose();
        }
    }
}
