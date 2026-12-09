using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

namespace Remote.Module;

/// <summary>
/// Win32 desktop control for the remote module (R3): mouse, keyboard, screenshots, window
/// management. Ported from the harness's DesktopService (src/QwenPlayground.App/Desktop),
/// with the harness-specific parts removed:
///   - no DesktopOverlay (that is a WPF topmost window on the LOCAL machine; the remote has none),
///   - no QwenCursor asset / SelfBuildPaths (we do not draw a cursor marker by default).
///
/// All operations are synchronous Win32 P/Invoke; heavy ones (screenshot) are offloaded to the
/// thread pool by the caller. Desktop control is Windows-only — the tool handlers gate on
/// <see cref="IsSupported"/>.
///
/// Coordinate space: screenshots capture the VIRTUAL screen (all monitors) in physical pixels,
/// and mouse/keyboard input use the same coordinates, so the agent can read a position off a
/// screenshot and feed it straight back (pixel-perfect loop). DPI scaling is intentionally NOT
/// special-cased for now — verify empirically on the target machine.
/// </summary>
public static class DesktopControl
{
    /// <summary>Desktop control is Windows-only (Win32 user32 + System.Drawing).</summary>
    public static bool IsSupported => OperatingSystem.IsWindows();

    /// <summary>Human-readable reason desktop tools are unavailable on this OS.</summary>
    public const string NotSupportedMessage =
        "Desktop control is only available on Windows (the remote module is running on a non-Windows OS).";

    // ─── Win32 P/Invoke ───────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int X, int Y);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    // mouse_event flags
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);

    // SendInput for keyboard
    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_UNICODE = 0x0004;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    [DllImport("user32.dll")]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    // Virtual key codes
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_SHIFT = 0x10;
    private const ushort VK_MENU = 0x12; // Alt
    private const ushort VK_LWIN = 0x5B;

    // System metrics (virtual screen = all monitors)
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;
    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;

    // ─── Screenshot ───────────────────────────────────────────

    /// <summary>Virtual screen bounds (all monitors): origin + size in physical pixels.</summary>
    public static (int X, int Y, int Width, int Height) GetVirtualScreenBounds()
    {
        return (
            GetSystemMetrics(SM_XVIRTUALSCREEN),
            GetSystemMetrics(SM_YVIRTUALSCREEN),
            GetSystemMetrics(SM_CXVIRTUALSCREEN),
            GetSystemMetrics(SM_CYVIRTUALSCREEN));
    }

    /// <summary>Primary screen size in physical pixels.</summary>
    public static (int Width, int Height) GetPrimaryScreenSize() =>
        (GetSystemMetrics(SM_CXSCREEN), GetSystemMetrics(SM_CYSCREEN));

    /// <summary>
    /// Capture the virtual screen (all monitors) to a PNG byte array. The caller sends it as a
    /// BIN frame (mime 1). Synchronous — wrap in Task.Run for heavy use.
    ///
    /// Draws the Qwen cursor at the current cursor position (same image/hotspot as the Desktop
    /// shelf's overlay) so the agent can see where it clicked/moved. The screen→bitmap mapping is
    /// offset by the virtual-screen origin, so the marker lands on the right pixel even on
    /// multi-monitor setups with a non-zero origin. If the cursor asset cannot be loaded, falls
    /// back to a simple crosshair — there is always a visible marker.
    /// </summary>
    public static byte[] ScreenshotPng()
    {
        var (x, y, w, h) = GetVirtualScreenBounds();
        // Pixel cap BEFORE allocation (bughunt iter-3 L5): the Bitmap is w×h×4 bytes; an
        // abnormal virtual desktop (e.g. 32K×32K = 4 GB raw) would OOM the module before the
        // caller's PNG-size check can refuse gracefully.
        if ((long)w * h > Limits.MaxScreenshotPixels)
            throw new InvalidOperationException(
                $"virtual screen too large for a screenshot: {w}x{h} ({(long)w * h} pixels > {Limits.MaxScreenshotPixels} cap)");
        using var bitmap = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.CopyFromScreen(new Point(x, y), Point.Empty, new Size(w, h));
            DrawCursorMarker(graphics, x, y);
        }
        using var ms = new MemoryStream();
        bitmap.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    // ─── Cursor overlay (drawn onto screenshots) ─────────────

    /// <summary>Hotspot (tip) of the Qwen cursor within the 96×72 image (same as the Desktop shelf).</summary>
    private const int CursorTipX = 34;
    private const int CursorTipY = 15;
    private const int CursorWidth = 96;
    private const int CursorHeight = 72;

    private static Bitmap? _cursorBitmap;
    private static readonly object _cursorLock = new();

    /// <summary>Loads the embedded Qwen cursor PNG once (cached). Returns null if unavailable.</summary>
    private static Bitmap? GetCursorBitmap()
    {
        lock (_cursorLock)
        {
            if (_cursorBitmap is not null) return _cursorBitmap;
            try
            {
                var asm = System.Reflection.Assembly.GetExecutingAssembly();
                using var stream = asm.GetManifestResourceStream("QwenCursor_96.png");
                if (stream is null) return null;
                _cursorBitmap = new Bitmap(stream);
                return _cursorBitmap;
            }
            catch
            {
                return null; // cursor is a nice-to-have — never fail the screenshot over it
            }
        }
    }

    /// <summary>
    /// Draws the cursor marker at the current cursor position. <paramref name="originX"/> /
    /// <paramref name="originY"/> are the virtual-screen origin (the bitmap's (0,0) maps to that
    /// screen point), so the marker is placed at the correct bitmap pixel.
    /// </summary>
    private static void DrawCursorMarker(Graphics g, int originX, int originY)
    {
        var (cx, cy) = GetCursorPosition();
        // Screen point (cx, cy) → bitmap point (cx - originX, cy - originY); hotspot-aligned.
        int bx = cx - originX - CursorTipX;
        int by = cy - originY - CursorTipY;

        var cursor = GetCursorBitmap();
        if (cursor is not null)
        {
            // GDI+ objects are not thread-safe: two concurrent screenshots (the tool + the
            // WebUI live preview) would DrawImage from the SAME cached bitmap at once
            // (bughunt iter-3 L4). Serialize the draw.
            lock (_cursorLock)
            {
                g.DrawImage(cursor, bx, by, CursorWidth, CursorHeight);
            }
            return;
        }

        // Fallback: a high-contrast crosshair centered on the cursor position.
        int px = cx - originX;
        int py = cy - originY;
        using var pen = new Pen(Color.FromArgb(220, 255, 60, 60), 2);
        g.DrawLine(pen, px - 12, py, px + 12, py);
        g.DrawLine(pen, px, py - 12, px, py + 12);
        g.DrawEllipse(pen, px - 6, py - 6, 12, 12);
    }

    // ─── Mouse ────────────────────────────────────────────────

    /// <summary>Move the cursor to screen coordinates (x, y).</summary>
    public static void MoveCursor(int x, int y) => SetCursorPos(x, y);

    /// <summary>Get the current cursor position.</summary>
    public static (int X, int Y) GetCursorPosition()
    {
        GetCursorPos(out var pt);
        return (pt.X, pt.Y);
    }

    /// <summary>
    /// Click at screen coordinates. Moves the cursor first, then clicks.
    /// button: "left" (default), "right", "middle". clicks: 1–3.
    /// </summary>
    public static void Click(int x, int y, string button = "left", int clicks = 1)
    {
        clicks = Math.Clamp(clicks, 1, 3);
        uint down, up;
        switch (button.ToLowerInvariant())
        {
            case "right": down = MOUSEEVENTF_RIGHTDOWN; up = MOUSEEVENTF_RIGHTUP; break;
            case "middle": down = MOUSEEVENTF_MIDDLEDOWN; up = MOUSEEVENTF_MIDDLEUP; break;
            default: down = MOUSEEVENTF_LEFTDOWN; up = MOUSEEVENTF_LEFTUP; break;
        }

        SetCursorPos(x, y);
        Thread.Sleep(50); // let the cursor settle
        for (int i = 0; i < clicks; i++)
        {
            mouse_event(down, 0, 0, 0, UIntPtr.Zero);
            Thread.Sleep(30);
            mouse_event(up, 0, 0, 0, UIntPtr.Zero);
            if (i < clicks - 1) Thread.Sleep(80);
        }
    }

    /// <summary>Scroll at screen coordinates. deltaY: positive = down, negative = up.</summary>
    public static void Scroll(int x, int y, int deltaY)
    {
        SetCursorPos(x, y);
        Thread.Sleep(50);
        // WHEEL: dwData is a signed amount (positive = up/away). Split into chunks so a large
        // delta neither wraps the uint dwData nor gets clamped by the target app (the old
        // (ushort) cast wrapped at |delta|>546 and inverted the direction — bug B1).
        foreach (int chunk in ComputeWheelChunks(deltaY))
        {
            mouse_event(MOUSEEVENTF_WHEEL, 0, 0, (uint)chunk, UIntPtr.Zero);
        }
    }

    /// <summary>
    /// Wheel-event plan for a logical scroll amount (positive = down): the signed dwData values
    /// (positive = up, Win32 convention), split into per-event chunks. Pure function — unit tested.
    /// </summary>
    internal static int[] ComputeWheelChunks(int deltaY)
    {
        // Guard the notch→wheel-units conversion against int overflow (|delta| > ~17.8M would
        // wrap and invert the sign — bughunt iter-2 L7). A scroll beyond 100k notches is
        // meaningless anyway; clamp to a sane range first.
        int clamped = Math.Clamp(deltaY, -100_000, 100_000);
        int total = -clamped * Limits.WheelNotchUnits; // logical notches → wheel units, sign flipped
        var chunks = new List<int>();
        while (total != 0)
        {
            int chunk = Math.Clamp(total, -Limits.WheelMaxPerEvent, Limits.WheelMaxPerEvent);
            chunks.Add(chunk);
            total -= chunk;
        }
        return [.. chunks];
    }

    /// <summary>Drag from (x1, y1) to (x2, y2) with the given button, in smooth steps.</summary>
    public static void Drag(int x1, int y1, int x2, int y2, string button = "left")
    {
        uint down, up;
        switch (button.ToLowerInvariant())
        {
            case "right": down = MOUSEEVENTF_RIGHTDOWN; up = MOUSEEVENTF_RIGHTUP; break;
            case "middle": down = MOUSEEVENTF_MIDDLEDOWN; up = MOUSEEVENTF_MIDDLEUP; break;
            default: down = MOUSEEVENTF_LEFTDOWN; up = MOUSEEVENTF_LEFTUP; break;
        }

        SetCursorPos(x1, y1);
        Thread.Sleep(50);
        mouse_event(down, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(100);

        const int steps = 10;
        for (int i = 1; i <= steps; i++)
        {
            var ix = x1 + (x2 - x1) * i / steps;
            var iy = y1 + (y2 - y1) * i / steps;
            SetCursorPos(ix, iy);
            Thread.Sleep(20);
        }

        Thread.Sleep(50);
        mouse_event(up, 0, 0, 0, UIntPtr.Zero);
    }

    // ─── Keyboard ─────────────────────────────────────────────

    /// <summary>
    /// Type text using Unicode input (layout-independent): each char is a keydown+keyup pair
    /// with KEYEVENTF_UNICODE. Newlines are sent as real Enter presses (KEYEVENTF_UNICODE does
    /// not trigger Enter in most apps). Sent in chunks — one giant SendInput array can fail.
    /// Returns false when nothing was inserted (empty text is fine — true).
    ///
    /// NOTE (bughunt iter-2 M4): iterating UTF-16 code units means astral characters (emoji)
    /// go out as two KEYEVENTF_UNICODE events — a surrogate pair sent back-to-back, which is
    /// the established approach (the harness's own DesktopService.TypeTextAsync does exactly
    /// this) and apps stitch it into one character. Lone \r is dropped (\r\n collapses to one
    /// Enter); a stray \r with no \n is silently ignored, same as the harness.
    /// </summary>
    public static bool TypeText(string text)
    {
        if (text.Length == 0) return true;
        var inputs = new List<INPUT>();
        foreach (var ch in text)
        {
            if (ch == '\n')
            {
                inputs.Add(MakeVkInput(0x0D, keyUp: false)); // Enter (VK_RETURN)
                inputs.Add(MakeVkInput(0x0D, keyUp: true));
                continue;
            }
            if (ch == '\r') continue; // \r\n collapses to a single Enter above
            inputs.Add(MakeUnicodeInput(ch, keyUp: false));
            inputs.Add(MakeUnicodeInput(ch, keyUp: true));
        }

        const int chunkSize = 128; // events per SendInput call
        int sent = 0;
        for (int i = 0; i < inputs.Count; i += chunkSize)
        {
            var chunk = inputs.GetRange(i, Math.Min(chunkSize, inputs.Count - i));
            sent += (int)SendInput((uint)chunk.Count, chunk.ToArray(), Marshal.SizeOf<INPUT>());
        }
        return sent > 0;
    }

    /// <summary>
    /// Press a key or key combination. key: "enter", "tab", "escape", "backspace", "delete",
    /// "space", "arrowup", a function key, or a single char. modifiers: "ctrl", "shift", "alt",
    /// "win", or combos like "ctrl+shift". Returns an error string for an unknown key (the old
    /// silent vk=0 no-op made the agent believe the key was pressed — bug C6); null on success.
    /// </summary>
    public static string? PressKey(string key, string modifiers = "")
    {
        var inputs = new List<INPUT>();

        foreach (var mod in ParseModifiers(modifiers))
            inputs.Add(MakeVkInput(mod, keyUp: false));

        var vk = KeyToVk(key);
        // ANY single character goes through KEYEVENTF_UNICODE (layout-independent) — not just
        // letters/digits. The old IsLetterOrDigit gate rejected '.', '-', '+' etc. with
        // "unknown key" even though the tool description promises "a single character"
        // (bughunt iter-3 L7). Named keys (enter, f1, …) are multi-char and unaffected.
        if (key.Length == 1)
        {
            inputs.Add(MakeUnicodeInput(key[0], keyUp: false));
            inputs.Add(MakeUnicodeInput(key[0], keyUp: true));
        }
        else if (vk != 0)
        {
            inputs.Add(MakeVkInput(vk, keyUp: false));
            inputs.Add(MakeVkInput(vk, keyUp: true));
        }
        else
        {
            return $"Error: unknown key '{key}' (supported: enter, tab, escape, backspace, delete, " +
                   "space, arrowup/down/left/right, home, end, pageup/pagedown, f1-f12, insert, win, " +
                   "or a single letter/digit).";
        }

        var modList = ParseModifiers(modifiers).ToList();
        modList.Reverse();
        foreach (var mod in modList)
            inputs.Add(MakeVkInput(mod, keyUp: true));

        // Check the injection result (bughunt iter-2 L6): SendInput can insert NOTHING (UIPI —
        // the target window is elevated, input blocked) while still returning normally. The old
        // code reported success regardless (the C6 fix covered unknown keys, not this).
        uint sent = SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
        if (sent == 0)
            return $"Error: SendInput inserted nothing for '{key}' (input blocked — the target window may be elevated/UIPI).";
        return null;
    }

    private static INPUT MakeUnicodeInput(char ch, bool keyUp) => new()
    {
        type = INPUT_KEYBOARD,
        U = new InputUnion
        {
            ki = new KEYBDINPUT
            {
                wVk = 0,
                wScan = ch,
                dwFlags = KEYEVENTF_UNICODE | (keyUp ? KEYEVENTF_KEYUP : 0),
                time = 0,
                dwExtraInfo = UIntPtr.Zero
            }
        }
    };

    private static INPUT MakeVkInput(ushort vk, bool keyUp) => new()
    {
        type = INPUT_KEYBOARD,
        U = new InputUnion
        {
            ki = new KEYBDINPUT
            {
                wVk = vk,
                wScan = 0,
                dwFlags = keyUp ? KEYEVENTF_KEYUP : 0,
                time = 0,
                dwExtraInfo = UIntPtr.Zero
            }
        }
    };

    private static ushort KeyToVk(string key) => key.ToLowerInvariant() switch
    {
        "enter" => 0x0D,
        "tab" => 0x09,
        "escape" or "esc" => 0x1B,
        "backspace" => 0x08,
        "delete" or "del" => 0x2E,
        "space" => 0x20,
        "arrowup" or "up" => 0x26,
        "arrowdown" or "down" => 0x28,
        "arrowleft" or "left" => 0x25,
        "arrowright" or "right" => 0x27,
        "home" => 0x24,
        "end" => 0x23,
        "pageup" => 0x21,
        "pagedown" => 0x22,
        "f1" => 0x70, "f2" => 0x71, "f3" => 0x72, "f4" => 0x73,
        "f5" => 0x74, "f6" => 0x75, "f7" => 0x76, "f8" => 0x77,
        "f9" => 0x78, "f10" => 0x79, "f11" => 0x7A, "f12" => 0x7B,
        "insert" or "ins" => 0x2D,
        "win" or "windows" or "super" => VK_LWIN,
        _ => 0
    };

    private static IEnumerable<ushort> ParseModifiers(string modifiers)
    {
        foreach (var p in modifiers.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            yield return p.ToLowerInvariant() switch
            {
                "ctrl" or "control" => VK_CONTROL,
                "shift" => VK_SHIFT,
                "alt" => VK_MENU,
                "win" or "windows" or "super" or "meta" => VK_LWIN,
                _ => 0
            };
        }
    }

    // ─── Windows ──────────────────────────────────────────────

    /// <summary>List all visible top-level windows with title, class, and bounds.</summary>
    public static string ListWindows()
    {
        var windows = new List<string>();
        var sb = new StringBuilder(256);

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;

            sb.Clear();
            GetWindowText(hWnd, sb, sb.Capacity);
            var title = sb.ToString().Trim();
            if (string.IsNullOrEmpty(title)) return true;

            sb.Clear();
            GetClassName(hWnd, sb, sb.Capacity);
            var className = sb.ToString();

            GetWindowRect(hWnd, out var rect);
            var x = rect.Left;
            var y = rect.Top;
            var w = rect.Right - rect.Left;
            var h = rect.Bottom - rect.Top;

            var isForeground = hWnd == GetForegroundWindow();
            windows.Add($"  {(isForeground ? "▶ " : "  ")}\"{Truncate(title, 60)}\" [{className}] ({x},{y} {w}×{h}) hwnd=0x{hWnd:X}");
            return true;
        }, IntPtr.Zero);

        if (windows.Count == 0) return "No visible windows found.";
        return $"{windows.Count} visible window(s):\n{string.Join("\n", windows)}";
    }

    /// <summary>Focus a window by title (partial match, case-insensitive); brings it to the front.</summary>
    public static string FocusWindow(string title)
    {
        IntPtr found = IntPtr.Zero;
        var sb = new StringBuilder(256);

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            sb.Clear();
            GetWindowText(hWnd, sb, sb.Capacity);
            if (sb.ToString().Contains(title, StringComparison.OrdinalIgnoreCase))
            {
                found = hWnd;
                return false; // stop enumeration
            }
            return true;
        }, IntPtr.Zero);

        if (found == IntPtr.Zero)
            return $"Error: no visible window with title containing \"{title}\".";

        // SetForegroundWindow often FAILS silently when the caller is not in the foreground
        // (bughunt iter-2 M5): the old code reported success regardless, and the agent clicked
        // blind at the wrong window. Check the BOOL; on failure try the AttachThreadInput
        // trick (borrow the foreground thread's input queue — the classic workaround); if it
        // still fails, say so honestly.
        bool ok = SetForegroundWindow(found);
        if (!ok)
        {
            IntPtr fg = GetForegroundWindow();
            if (fg != IntPtr.Zero && fg != found)
            {
                GetWindowThreadProcessId(fg, out uint fgThread);
                uint curThread = GetCurrentThreadId();
                if (AttachThreadInput(curThread, fgThread, true))
                {
                    ok = SetForegroundWindow(found);
                    AttachThreadInput(curThread, fgThread, false);
                }
            }
        }
        Thread.Sleep(200); // let the window come to front

        GetWindowRect(found, out var rect);
        var bounds = $"({rect.Left},{rect.Top} {rect.Right - rect.Left}×{rect.Bottom - rect.Top})";
        if (!ok)
            return $"Warning: SetForegroundWindow was REFUSED by Windows for \"{Truncate(GetWindowTitle(found), 60)}\" at {bounds} — " +
                   "the window may NOT be in front (foreground lock). Try again, or click the window first.";
        return $"Focused window: \"{Truncate(GetWindowTitle(found), 60)}\" at {bounds}";
    }

    private static string GetWindowTitle(IntPtr hWnd)
    {
        var sb = new StringBuilder(256);
        GetWindowText(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }

    /// <summary>Info about what window/control is at screen point (x, y): title, class, bounds.</summary>
    public static string GetInfoAtPoint(int x, int y)
    {
        var pt = new POINT { X = x, Y = y };
        var hWnd = WindowFromPoint(pt);
        if (hWnd == IntPtr.Zero)
            return $"Point ({x}, {y}) — no window found.";

        var title = GetWindowTitle(hWnd);
        var sb = new StringBuilder(256);
        GetClassName(hWnd, sb, sb.Capacity);
        var className = sb.ToString();

        GetWindowRect(hWnd, out var rect);
        var w = rect.Right - rect.Left;
        var h = rect.Bottom - rect.Top;

        return $"Point ({x}, {y}) — \"{Truncate(title, 60)}\" [{className}] window at ({rect.Left},{rect.Top} {w}×{h})";
    }

    // ─── Helpers ──────────────────────────────────────────────

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";
}