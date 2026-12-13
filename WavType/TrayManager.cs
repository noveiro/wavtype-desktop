using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace WavType;

/// <summary>
/// Native Windows system tray icon and context menu backed by WinForms <see cref="NotifyIcon"/>
/// with cached idle (<c>wavtypelogo.png</c>) and glowing red (<c>#ef4444</c>) recording icons.
/// </summary>
public sealed class TrayManager : IDisposable
{
    private const int TrayIconSize = 32;

    private readonly SynchronizationContext? _uiContext;
    private readonly Icon _idleIcon;
    private readonly Icon _recordingIcon;
    private readonly ContextMenuStrip _contextMenu;
    private readonly Font _menuFont;
    private readonly ToolStripMenuItem _enableShortcutItem;
    private readonly NotifyIcon _notifyIcon;

    private bool _isRecording;
    private bool _disposed;

    public event Action<TrayEvent>? EventReceived;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public TrayManager(bool shortcutsEnabled)
    {
        _uiContext = SynchronizationContext.Current;
        _idleIcon = CreateIdleIcon();
        _recordingIcon = CreateRecordingIcon();

        _menuFont = new Font(FloatingPill.PillFont.Family, 10f, FontStyle.Regular, GraphicsUnit.Point);
        _contextMenu = new ContextMenuStrip { Font = _menuFont };

        var openSettingsItem = new ToolStripMenuItem("Settings");
        openSettingsItem.Click += (_, _) => RaiseEvent(TrayEvent.OpenSettings);

        _enableShortcutItem = new ToolStripMenuItem("Voice typing")
        {
            Checked = shortcutsEnabled,
            CheckOnClick = false
        };
        _enableShortcutItem.Click += (_, _) =>
        {
            _enableShortcutItem.Checked = !_enableShortcutItem.Checked;
            RaiseEvent(TrayEvent.ToggleEnabled);
        };

        var quitItem = new ToolStripMenuItem($"Quit {AppConstants.AppName}");
        quitItem.Click += (_, _) => RaiseEvent(TrayEvent.Quit);

        _contextMenu.Items.Add(openSettingsItem);
        _contextMenu.Items.Add(_enableShortcutItem);
        _contextMenu.Items.Add(new ToolStripSeparator());
        _contextMenu.Items.Add(quitItem);

        _notifyIcon = new NotifyIcon
        {
            Icon = _idleIcon,
            Text = AppConstants.AppName,
            ContextMenuStrip = _contextMenu,
            Visible = true
        };

        _notifyIcon.DoubleClick += (_, _) => RaiseEvent(TrayEvent.OpenSettings);
    }

    public void SetRecordingState(bool isRecording)
    {
        RunOnUiThread(() =>
        {
            if (_disposed || _isRecording == isRecording) return;
            _isRecording = isRecording;
            _notifyIcon.Icon = isRecording ? _recordingIcon : _idleIcon;
            _notifyIcon.Text = isRecording ? $"{AppConstants.AppName} — Listening" : AppConstants.AppName;
        });
    }

    public void SetShortcutsEnabled(bool enabled)
    {
        RunOnUiThread(() =>
        {
            if (_disposed) return;
            _enableShortcutItem.Checked = enabled;
        });
    }

    public void ShowNotification(string title, string body)
    {
        RunOnUiThread(() =>
        {
            if (_disposed) return;
            var safeTitle = Truncate(string.IsNullOrWhiteSpace(title) ? AppConstants.AppName : title.Trim(), 63);
            var safeBody = Truncate(string.IsNullOrWhiteSpace(body) ? " " : body.Trim(), 255);
            try
            {
                _notifyIcon.ShowBalloonTip(3000, safeTitle, safeBody, ToolTipIcon.None);
            }
            catch (Exception ex)
            {
                LogService.Log($"[TRAY] Balloon notification failed: {ex.Message}");
            }
        });
    }

    private void RaiseEvent(TrayEvent evt)
    {
        try
        {
            EventReceived?.Invoke(evt);
        }
        catch (Exception ex)
        {
            LogService.Log($"[TRAY] Event handler error ({evt}): {ex.Message}");
        }
    }

    private void RunOnUiThread(Action action)
    {
        if (_uiContext is not null && SynchronizationContext.Current != _uiContext)
        {
            _uiContext.Post(_ => action(), null);
        }
        else
        {
            action();
        }
    }

    private static string Truncate(string s, int maxLen) =>
        s.Length <= maxLen ? s : string.Concat(s.AsSpan(0, maxLen - 3), "...");

    /// <summary>
    /// Decode embedded <c>wavtypelogo.png</c> once and resize cleanly to 32x32 for the idle tray icon.
    /// </summary>
    public static Icon CreateIdleIcon()
    {
        try
        {
            using var stream = AppConstants.OpenEmbeddedAsset(AppConstants.LogoResourceName);
            if (stream is not null)
            {
                using var source = new Bitmap(stream);
                using var resized = new Bitmap(TrayIconSize, TrayIconSize, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(resized))
                {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    g.DrawImage(source, new Rectangle(0, 0, TrayIconSize, TrayIconSize));
                }
                return BitmapToOwnedIcon(resized);
            }
        }
        catch (Exception ex)
        {
            LogService.Log($"[TRAY] Failed to load embedded wavtypelogo.png: {ex.Message}");
        }

        // Fallback vector icon matching Electron's green idle indicator.
        using var fallback = DrawRingIconBitmap(Color.FromArgb(0x10, 0xB9, 0x81));
        return BitmapToOwnedIcon(fallback);
    }

    /// <summary>
    /// Dynamically render the glowing red ring (<c>#EF4444</c>) recording tray icon matching
    /// <c>audio-recorder.html</c>'s <c>drawTrayIcon('#ef4444')</c>.
    /// </summary>
    public static Icon CreateRecordingIcon()
    {
        using var bmp = DrawRingIconBitmap(Color.FromArgb(0xEF, 0x44, 0x44));
        return BitmapToOwnedIcon(bmp);
    }

    public static Bitmap DrawRingIconBitmap(Color coreColor)
    {
        var bmp = new Bitmap(TrayIconSize, TrayIconSize, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        // Soft outer glow halo
        using (var glowPen = new Pen(Color.FromArgb(72, coreColor.R, coreColor.G, coreColor.B), 5.5f))
        {
            g.DrawEllipse(glowPen, 4.0f, 4.0f, 24.0f, 24.0f);
        }

        // Crisp outer ring (center 16,16 radius 12, stroke 3px)
        using (var ringPen = new Pen(coreColor, 3.0f))
        {
            g.DrawEllipse(ringPen, 4.0f, 4.0f, 24.0f, 24.0f);
        }

        // Solid inner core (center 16,16 radius 6)
        using (var coreBrush = new SolidBrush(coreColor))
        {
            g.FillEllipse(coreBrush, 10.0f, 10.0f, 12.0f, 12.0f);
        }

        return bmp;
    }

    private static Icon BitmapToOwnedIcon(Bitmap bitmap)
    {
        IntPtr hIcon = bitmap.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        EventReceived = null;

        try
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
        }
        catch { }

        try { _contextMenu.Dispose(); } catch { }
        _menuFont.Dispose();
        try { _idleIcon.Dispose(); } catch { }
        try { _recordingIcon.Dispose(); } catch { }
    }
}
