using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using Xunit;

namespace WavType.Tests;

public sealed class PlatformPillTests
{
    [Fact]
    public void ProcessingEdit_ColorsOnlyEditTimeBlue()
    {
        using var bitmap = new Bitmap(FloatingPill.CanvasWidth, FloatingPill.CanvasHeight);
        using (var g = Graphics.FromImage(bitmap))
            FloatingPill.RenderPill(g, PillVisualState.ProcessingEdit, 0, 1.2, 0.4, PillHitRegion.None, PillHitRegion.None);

        var pixels = (from x in Enumerable.Range(54, 152)
                      from y in Enumerable.Range(34, 14)
                      let c = bitmap.GetPixel(x, y)
                      where c.B > 100
                      select (x, c)).ToArray();
        var white = pixels.Where(p => p.c.R == p.c.B).ToArray();
        var blue = pixels.Where(p => p.c.B > p.c.G && p.c.G > p.c.R).ToArray();
        Assert.NotEmpty(white);
        Assert.NotEmpty(blue);
        Assert.True(white.Max(p => p.x) < blue.Min(p => p.x));
    }

    [Fact]
    public void PillFont_LoadsPrivateAlloFace()
    {
        var face = FloatingPill.PillFont.Family;
        Assert.Equal("WavType Allo", face.Name);
        Assert.True(face.IsStyleAvailable(FontStyle.Regular));
    }

    [Theory]
    [InlineData("CmdOrCtrl+Shift+V", PlatformWin32.MOD_CONTROL | PlatformWin32.MOD_SHIFT, (uint)'V')]
    [InlineData("CmdOrCtrl+Shift+X", PlatformWin32.MOD_CONTROL | PlatformWin32.MOD_SHIFT, (uint)'X')]
    [InlineData("CommandOrControl+Shift+D", PlatformWin32.MOD_CONTROL | PlatformWin32.MOD_SHIFT, (uint)'D')]
    [InlineData("Ctrl+Alt+K", PlatformWin32.MOD_CONTROL | PlatformWin32.MOD_ALT, (uint)'K')]
    [InlineData("Up", 0u, PlatformWin32.VK_UP)]
    [InlineData("Down", 0u, PlatformWin32.VK_DOWN)]
    [InlineData("Left", 0u, PlatformWin32.VK_LEFT)]
    [InlineData("Right", 0u, PlatformWin32.VK_RIGHT)]
    [InlineData("ArrowUp", 0u, PlatformWin32.VK_UP)]
    [InlineData("ArrowDown", 0u, PlatformWin32.VK_DOWN)]
    [InlineData("Shift", 0u, PlatformWin32.VK_SHIFT)]
    [InlineData("Ctrl", 0u, PlatformWin32.VK_CONTROL)]
    [InlineData("Alt", 0u, PlatformWin32.VK_MENU)]
    [InlineData("Meta", 0u, PlatformWin32.VK_LWIN)]
    [InlineData("Space", 0u, PlatformWin32.VK_SPACE)]
    [InlineData("Tab", 0u, PlatformWin32.VK_TAB)]
    [InlineData("Esc", 0u, PlatformWin32.VK_ESCAPE)]
    [InlineData("Enter", 0u, PlatformWin32.VK_RETURN)]
    [InlineData("Backspace", 0u, PlatformWin32.VK_BACK)]
    [InlineData("Delete", 0u, PlatformWin32.VK_DELETE)]
    [InlineData("Insert", 0u, PlatformWin32.VK_INSERT)]
    [InlineData("Home", 0u, PlatformWin32.VK_HOME)]
    [InlineData("End", 0u, PlatformWin32.VK_END)]
    [InlineData("PageUp", 0u, PlatformWin32.VK_PRIOR)]
    [InlineData("PageDown", 0u, PlatformWin32.VK_NEXT)]
    [InlineData("CapsLock", 0u, PlatformWin32.VK_CAPITAL)]
    [InlineData("F1", 0u, PlatformWin32.VK_F1)]
    [InlineData("F12", 0u, PlatformWin32.VK_F1 + 11)]
    [InlineData("F24", 0u, PlatformWin32.VK_F1 + 23)]
    [InlineData("Alt+F8", PlatformWin32.MOD_ALT, PlatformWin32.VK_F1 + 7)]
    [InlineData("Win+5", PlatformWin32.MOD_WIN, (uint)'5')]
    [InlineData("Ctrl+0", PlatformWin32.MOD_CONTROL, (uint)'0')]
    [InlineData("Ctrl+num5", PlatformWin32.MOD_CONTROL, PlatformWin32.VK_NUMPAD0 + 5)]
    [InlineData("Ctrl++", PlatformWin32.MOD_CONTROL, PlatformWin32.VK_OEM_PLUS)]
    [InlineData("Ctrl+,", PlatformWin32.MOD_CONTROL, PlatformWin32.VK_OEM_COMMA)]
    [InlineData("Ctrl+/", PlatformWin32.MOD_CONTROL, PlatformWin32.VK_OEM_2)]
    [InlineData("Ctrl+`", PlatformWin32.MOD_CONTROL, PlatformWin32.VK_OEM_3)]
    [InlineData("a", 0u, (uint)'A')]
    public void TryParseAccelerator_ParsesValidElectronAccelerators(string input, uint expectedMods, uint expectedVk)
    {
        bool ok = PlatformWin32.TryParseAccelerator(input, out var spec);
        Assert.True(ok, $"Expected '{input}' to parse");
        Assert.Equal(expectedMods, spec.Modifiers);
        Assert.Equal(expectedVk, spec.VirtualKey);
        Assert.Equal(input.Trim(), spec.Raw);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Ctrl+")]
    [InlineData("Ctrl+Shift")]
    [InlineData("Ctrl+Shift+...")]
    [InlineData("A+B")]
    [InlineData("F0")]
    [InlineData("F25")]
    [InlineData("UnknownKeyName")]
    public void TryParseAccelerator_RejectsInvalidAccelerators(string? input)
    {
        bool ok = PlatformWin32.TryParseAccelerator(input, out _);
        Assert.False(ok, $"Expected '{input}' to fail parsing");
    }

    [Fact]
    public void ResolveEditVirtualKeys_MapsModifiersAndKeysWithShiftFallback()
    {
        var shiftVks = PlatformWin32.ResolveEditVirtualKeys("Shift");
        Assert.Contains(PlatformWin32.VK_LSHIFT, shiftVks);
        Assert.Contains(PlatformWin32.VK_RSHIFT, shiftVks);

        var ctrlVks = PlatformWin32.ResolveEditVirtualKeys("Ctrl");
        Assert.Contains(PlatformWin32.VK_LCONTROL, ctrlVks);
        Assert.Contains(PlatformWin32.VK_RCONTROL, ctrlVks);

        var altVks = PlatformWin32.ResolveEditVirtualKeys("Alt");
        Assert.Contains(PlatformWin32.VK_LMENU, altVks);
        Assert.Contains(PlatformWin32.VK_RMENU, altVks);

        var capsVks = PlatformWin32.ResolveEditVirtualKeys("CapsLock");
        Assert.Equal(new[] { PlatformWin32.VK_CAPITAL }, capsVks);

        var f9Vks = PlatformWin32.ResolveEditVirtualKeys("F9");
        Assert.Equal(new[] { PlatformWin32.VK_F1 + 8 }, f9Vks);

        // Invalid falls back to Shift
        var fallback = PlatformWin32.ResolveEditVirtualKeys("NotAValidKey");
        Assert.Contains(PlatformWin32.VK_LSHIFT, fallback);
    }

    [Fact]
    public void SendInputStructSize_MatchesWin32Abi()
    {
        int expected = IntPtr.Size == 8 ? 40 : 28;
        Assert.Equal(expected, PlatformWin32.InputStructSize);
    }

    [Theory]
    [InlineData(true, 100, 100, 100, 100, false, true)]   // 0px
    [InlineData(true, 100, 100, 103, 100, false, true)]   // exactly 3.0px
    [InlineData(true, 100, 100, 100, 97, false, true)]    // exactly 3.0px negative Y
    [InlineData(true, 100, 100, 102, 102, false, true)]   // sqrt(8) = 2.83px <= 3.0
    [InlineData(true, 100, 100, 103, 101, false, false)]  // sqrt(10) = 3.16px > 3.0
    [InlineData(true, 100, 100, 104, 100, false, false)]  // 4.0px > 3.0
    [InlineData(false, 100, 100, 100, 100, false, false)] // auto-paste disabled
    [InlineData(true, 100, 100, 100, 100, true, false)]   // settings focused
    public void ShouldAutoPaste_Enforces3PxDistanceAndFlags(
        bool enabled, int sx, int sy, int ex, int ey, bool settingsFocused, bool expected)
    {
        bool actual = PlatformWin32.ShouldAutoPaste(enabled, (sx, sy), (ex, ey), settingsFocused);
        Assert.Equal(expected, actual);
        Assert.False(PlatformWin32.ShouldAutoPaste(true, null, (ex, ey), false));
    }

    [Fact]
    public void GetDeviceFingerprint_ReturnsFastDeterministicSha256Hex()
    {
        var sw = Stopwatch.StartNew();
        string fp1 = PlatformWin32.GetDeviceFingerprint();
        sw.Stop();
        string fp2 = PlatformWin32.GetDeviceFingerprint();

        Assert.Equal(64, fp1.Length);
        Assert.Equal(fp1, fp2);
        Assert.All(fp1, c => Assert.True((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')));
        Assert.True(sw.ElapsedMilliseconds < 250, $"Fingerprint took {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void GetActiveWindowProcessAndTitle_IsInstantAndSafe()
    {
        var sw = Stopwatch.StartNew();
        string active = PlatformWin32.GetActiveWindowProcessAndTitle();
        sw.Stop();

        Assert.NotNull(active);
        Assert.True(sw.ElapsedMilliseconds < 100, $"Active window lookup took {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void TryAcquireSingleInstanceMutex_EnforcesExclusivity()
    {
        string uniqueName = $"Local\\WavTypeTestMutex_{Guid.NewGuid():N}";
        using var first = PlatformWin32.TryAcquireSingleInstanceMutex(uniqueName);
        Assert.NotNull(first);

        var second = PlatformWin32.TryAcquireSingleInstanceMutex(uniqueName);
        Assert.Null(second);

        first!.Dispose();

        using var third = PlatformWin32.TryAcquireSingleInstanceMutex(uniqueName);
        Assert.NotNull(third);
    }

    [Fact]
    public void StartEditKeyHook_InstallsAndDisposesCleanly()
    {
        using var hook = PlatformWin32.StartEditKeyHook("Shift", _ => { });
        Assert.NotNull(hook);
    }

    [Fact]
    public void TrayManagerIcons_BuildClean32x32IdleAndRedRecordingIcons()
    {
        using var idle = TrayManager.CreateIdleIcon();
        using var rec = TrayManager.CreateRecordingIcon();
        Assert.Equal(32, idle.Width);
        Assert.Equal(32, idle.Height);
        Assert.Equal(32, rec.Width);
        Assert.Equal(32, rec.Height);

        using var recBmp = TrayManager.DrawRingIconBitmap(Color.FromArgb(0xEF, 0x44, 0x44));
        // Transparent corners
        Assert.Equal(0, recBmp.GetPixel(0, 0).A);
        Assert.Equal(0, recBmp.GetPixel(31, 31).A);
        // Solid red center core
        var center = recBmp.GetPixel(16, 16);
        Assert.Equal(255, center.A);
        Assert.Equal(0xEF, center.R);
        Assert.Equal(0x44, center.G);
        Assert.Equal(0x44, center.B);
    }

    [Fact]
    public void FloatingPill_HitTestMatchesGeometryAndModes()
    {
        // Transparent outer corners outside rounded capsule
        Assert.Equal(PillHitRegion.None, FloatingPill.HitTestLogical(0, 0, PillMode.Listening));
        Assert.Equal(PillHitRegion.None, FloatingPill.HitTestLogical(6, 6, PillMode.Listening));
        Assert.Equal(PillHitRegion.None, FloatingPill.HitTestLogical(212, 6, PillMode.Listening));
        Assert.Equal(PillHitRegion.None, FloatingPill.HitTestLogical(6, 54, PillMode.Listening));
        Assert.Equal(PillHitRegion.None, FloatingPill.HitTestLogical(212, 54, PillMode.Listening));

        // Left cancel button
        Assert.Equal(PillHitRegion.CancelButton, FloatingPill.HitTestLogical(30, 30, PillMode.Listening));
        Assert.Equal(PillHitRegion.CancelButton, FloatingPill.HitTestLogical(30, 30, PillMode.Transcribing));
        Assert.Equal(PillHitRegion.CancelButton, FloatingPill.HitTestLogical(30, 30, PillMode.Failed));

        // Center draggable text area
        Assert.Equal(PillHitRegion.MiddleBody, FloatingPill.HitTestLogical(109, 30, PillMode.Listening));
        Assert.Equal(PillHitRegion.MiddleBody, FloatingPill.HitTestLogical(109, 30, PillMode.Editing));

        // Right confirm/retry button visible in Listening, Editing, Failed; hidden in Transcribing/ProcessingEdit
        Assert.Equal(PillHitRegion.ConfirmButton, FloatingPill.HitTestLogical(188, 30, PillMode.Listening));
        Assert.Equal(PillHitRegion.ConfirmButton, FloatingPill.HitTestLogical(188, 30, PillMode.Editing));
        Assert.Equal(PillHitRegion.ConfirmButton, FloatingPill.HitTestLogical(188, 30, PillMode.Failed));
        Assert.Equal(PillHitRegion.MiddleBody, FloatingPill.HitTestLogical(188, 30, PillMode.Transcribing));
        Assert.Equal(PillHitRegion.MiddleBody, FloatingPill.HitTestLogical(188, 30, PillMode.ProcessingEdit));
    }

    [Theory]
    [InlineData(500, 300, 0, 0, 1920, 1080, 516, 316)]              // standard offset +16
    [InlineData(1910, 1070, 0, 0, 1920, 1080, 1702, 1020)]          // clamped to bottom-right
    [InlineData(-1920, 50, -1920, 0, 1920, 1080, -1904, 66)]        // left negative monitor
    [InlineData(-10, 1070, -1920, 0, 1920, 1080, -218, 1020)]       // left monitor right edge clamped
    [InlineData(400, -1080, 0, -1080, 1920, 1080, 416, -1064)]      // top negative monitor
    [InlineData(400, -10, 0, -1080, 1920, 1080, 416, -60)]          // top monitor bottom edge clamped
    public void FloatingPill_ClampsPositionAcrossMultiMonitorLayouts(
        int cx, int cy, int ml, int mt, int mw, int mh, int expectedX, int expectedY)
    {
        var (x, y) = FloatingPill.ComputeClampedPosition(cx, cy, ml, mt, mw, mh);
        Assert.Equal(expectedX, x);
        Assert.Equal(expectedY, y);
    }

    [Fact]
    public void FloatingPill_RenderStateToPng_ProducesTransparentRoundedPillForAllStates()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"wavtype_pill_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var states = new (string Name, PillVisualState State)[]
            {
                ("listening", PillVisualState.Listening),
                ("editing", PillVisualState.Editing),
                ("transcribing", PillVisualState.Transcribing),
                ("processing-edit", PillVisualState.ProcessingEdit),
                ("failed", PillVisualState.FromFailure(Failures.FromCode(FailureCode.NoKey)))
            };

            foreach (var (name, state) in states)
            {
                var outPath = Path.Combine(tempDir, $"{name}.png");
                FloatingPill.RenderStateToPng(state, outPath);

                Assert.True(File.Exists(outPath), $"Missing PNG for {name}");
                using var bmp = new Bitmap(outPath);
                Assert.Equal(FloatingPill.CanvasWidth, bmp.Width);
                Assert.Equal(FloatingPill.CanvasHeight, bmp.Height);

                // Outer corners MUST be 100% transparent (no black rectangular box!)
                Assert.Equal(0, bmp.GetPixel(0, 0).A);
                Assert.Equal(0, bmp.GetPixel(217, 0).A);
                Assert.Equal(0, bmp.GetPixel(0, 59).A);
                Assert.Equal(0, bmp.GetPixel(217, 59).A);
                Assert.Equal(0, bmp.GetPixel(6, 6).A);
                Assert.Equal(0, bmp.GetPixel(211, 53).A);

                // Solid black capsule interior near top edge
                var bgPixel = bmp.GetPixel(109, 8);
                Assert.Equal(255, bgPixel.A);
                Assert.Equal(0, bgPixel.R);
                Assert.Equal(0, bgPixel.G);
                Assert.Equal(0, bgPixel.B);

                // Left cancel X has bright red pixels around (30, 30)
                Assert.True(HasMatchingPixel(bmp, 18, 18, 24, 24, c => c.A > 200 && c.R > 220 && c.G < 40 && c.B < 40),
                    $"Expected red cancel X pixels in {name}");

                if (state.Mode == PillMode.Listening)
                {
                    // Right wave bars have bright green (#59FF00) pixels
                    Assert.True(HasMatchingPixel(bmp, 170, 14, 36, 32, c => c.A > 200 && c.G > 220 && c.B < 40),
                        "Expected green #59FF00 wave bars in listening state");
                }
                else if (state.Mode == PillMode.Editing)
                {
                    // Right wave bars & label have blue (#4A9EFF) pixels
                    Assert.True(HasMatchingPixel(bmp, 170, 14, 36, 32, c => c.A > 200 && c.B > 220 && c.G > 120 && c.R < 110),
                        "Expected blue #4A9EFF wave bars in editing state");
                }
                else if (state.Mode == PillMode.Failed)
                {
                    // Center has red FAILED text and right has white retry arrow
                    Assert.True(HasMatchingPixel(bmp, 60, 10, 96, 26, c => c.A > 150 && c.R > 200 && c.G < 60),
                        "Expected red FAILED label pixels");
                    Assert.True(HasMatchingPixel(bmp, 174, 16, 28, 28, c => c.A > 200 && c.R > 220 && c.G > 220 && c.B > 220),
                        "Expected white retry icon pixels");
                }
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void FloatingPill_RenderStateToPng_HoverStatesShowExpectedHighlights()
    {
        var dumpDir = Environment.GetEnvironmentVariable("WAVTYPE_DUMP_PILL_DIR");
        var tempDir = string.IsNullOrWhiteSpace(dumpDir)
            ? Path.Combine(Path.GetTempPath(), $"wavtype_pill_hover_{Guid.NewGuid():N}")
            : dumpDir;
        Directory.CreateDirectory(tempDir);

        try
        {
            var cancelHoverPath = Path.Combine(tempDir, "hover_cancel.png");
            FloatingPill.RenderStateToPng(PillVisualState.Listening, cancelHoverPath, PillHitRegion.CancelButton);
            using (var bmp = new Bitmap(cancelHoverPath))
            {
                // Center of cancel button (30,30) is white X on red circle; nearby circle edge (18,30) is red
                var center = bmp.GetPixel(30, 30);
                Assert.True(center.R > 220 && center.G > 220 && center.B > 220, "Expected white X on cancel hover");
                var halo = bmp.GetPixel(15, 30);
                Assert.True(halo.R > 220 && halo.G < 40 && halo.B < 40, "Expected red circle on cancel hover");
            }

            var confirmHoverPath = Path.Combine(tempDir, "hover_confirm.png");
            FloatingPill.RenderStateToPng(PillVisualState.Listening, confirmHoverPath, PillHitRegion.ConfirmButton);
            using (var bmp = new Bitmap(confirmHoverPath))
            {
                // Green #59FF00 hover circle + white checkmark
                Assert.True(HasMatchingPixel(bmp, 170, 12, 36, 36, c => c.A > 200 && c.G > 220 && c.R > 60 && c.R < 120 && c.B < 40),
                    "Expected #59FF00 circle on confirm hover");
                Assert.True(HasMatchingPixel(bmp, 176, 18, 24, 24, c => c.A > 200 && c.R > 220 && c.G > 220 && c.B > 220),
                    "Expected white checkmark on confirm hover");
            }

            if (!string.IsNullOrWhiteSpace(dumpDir))
            {
                // Write a visual inspection sheet when explicitly requested via env var.
                var states = new (string Name, PillVisualState State, PillHitRegion Hover)[]
                {
                    ("listening", PillVisualState.Listening, PillHitRegion.None),
                    ("listening_cancel_hover", PillVisualState.Listening, PillHitRegion.CancelButton),
                    ("listening_confirm_hover", PillVisualState.Listening, PillHitRegion.ConfirmButton),
                    ("editing", PillVisualState.Editing, PillHitRegion.None),
                    ("transcribing", PillVisualState.Transcribing, PillHitRegion.None),
                    ("processing_edit", PillVisualState.ProcessingEdit, PillHitRegion.None),
                    ("failed_nokey", PillVisualState.FromFailure(Failures.FromCode(FailureCode.NoKey)), PillHitRegion.None),
                    ("failed_offline", PillVisualState.FromFailure(Failures.FromCode(FailureCode.Offline)), PillHitRegion.ConfirmButton)
                };

                using var sheet = new Bitmap(520, states.Length * 74 + 24);
                using (var g = Graphics.FromImage(sheet))
                {
                    g.Clear(Color.FromArgb(236, 238, 242));
                    using var dark = new SolidBrush(Color.FromArgb(30, 31, 34));
                    g.FillRectangle(dark, 260, 0, 260, sheet.Height);

                    for (int i = 0; i < states.Length; i++)
                    {
                        var p = Path.Combine(tempDir, states[i].Name + ".png");
                        FloatingPill.RenderStateToPng(states[i].State, p, states[i].Hover);
                        using var img = new Bitmap(p);
                        int y = 12 + i * 74;
                        g.DrawImage(img, 21, y, 218, 60);
                        g.DrawImage(img, 281, y, 218, 60);
                    }
                }
                sheet.Save(Path.Combine(tempDir, "sheet.png"), System.Drawing.Imaging.ImageFormat.Png);
            }
        }
        finally
        {
            if (string.IsNullOrWhiteSpace(dumpDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void FloatingPill_PremultipliedLayeredSurface_HasValidAlphaAndOpaqueText()
    {
        using var bmp = new Bitmap(FloatingPill.CanvasWidth, FloatingPill.CanvasHeight, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            FloatingPill.RenderPill(g, PillVisualState.Listening, 140.0, 0.0, 0.0, PillHitRegion.None, PillHitRegion.None);
        }

        // Verify valid premultiplied alpha invariants across the whole canvas (R,G,B <= A)
        // and verify text pixels over the capsule stay fully opaque (A == 255).
        int whiteOpaqueTextPixels = 0;
        for (int y = 0; y < bmp.Height; y++)
        {
            for (int x = 0; x < bmp.Width; x++)
            {
                var p = bmp.GetPixel(x, y);
                Assert.True(p.R <= p.A && p.G <= p.A && p.B <= p.A,
                    $"Invalid premultiplied pixel at ({x},{y}): ARGB=({p.A},{p.R},{p.G},{p.B})");
                if (x >= 55 && x <= 160 && y >= 15 && y <= 45 && p.R > 200 && p.G > 200 && p.B > 200)
                {
                    Assert.Equal(255, p.A);
                    whiteOpaqueTextPixels++;
                }
            }
        }
        Assert.True(whiteOpaqueTextPixels > 50, $"Expected opaque white LISTENING text pixels, found {whiteOpaqueTextPixels}");
    }

    private static bool HasMatchingPixel(Bitmap bmp, int x, int y, int width, int height, Func<Color, bool> predicate)
    {
        for (int py = y; py < y + height && py < bmp.Height; py++)
        {
            for (int px = x; px < x + width && px < bmp.Width; px++)
            {
                if (predicate(bmp.GetPixel(px, py)))
                {
                    return true;
                }
            }
        }
        return false;
    }
}
