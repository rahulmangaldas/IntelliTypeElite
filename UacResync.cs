using System.Diagnostics;
using System.Runtime.InteropServices;

namespace IntelliTypeElite;

// Recovers ShareMouse after a UAC prompt. If the prompt appears while the Mac has the
// mouse, ShareMouse loses track on the way back: it still thinks the Mac is active and
// leaves the PC's arrow cursor blank (the cursor itself keeps moving and hovering).
// ShareMouse's return shortcut (config "keys", double Esc by default) fixes that.
//
// A desktop-switch event marks the prompt closing. One check shortly afterwards: only if
// the system arrow paints nothing, take focus with an invisible window (so the Escs don't
// reach the app in front), send the shortcut and hand focus back. No polling.
//
// Must be created on the UI thread: the event hook is delivered through its message loop.
internal sealed class UacResync : IDisposable
{
    // Time for the desktop (and ShareMouse) to settle after switching back.
    private const int SettleMs = 1000;

    private readonly System.Windows.Forms.Timer _settle = new() { Interval = SettleMs };
    private readonly System.Windows.Forms.Timer _verify = new() { Interval = SettleMs };
    private readonly WinEventProc _callback; // field, so the GC can't collect it while hooked
    private readonly IntPtr _hook;
    private volatile CursorRecoveryConfig _config;
    private bool _busy;

    public UacResync(CursorRecoveryConfig config)
    {
        _config = config ?? new();
        _settle.Tick += (_, _) => Guard(OnSettled);
        _verify.Tick += (_, _) => Guard(OnVerify);
        _callback = (_, _, _, _, _, _, _) => Guard(OnDesktopSwitch);
        _hook = SetWinEventHook(EVENT_SYSTEM_DESKTOPSWITCH, EVENT_SYSTEM_DESKTOPSWITCH,
            IntPtr.Zero, _callback, 0, 0, WINEVENT_OUTOFCONTEXT);
        if (_hook == IntPtr.Zero)
            Logger.Write("Cursor recovery unavailable: could not hook desktop switches");
    }

    // Called from the config watcher's thread.
    public void UpdateConfig(CursorRecoveryConfig config) => _config = config ?? new();

    private void OnDesktopSwitch()
    {
        _settle.Stop();
        if (_config.Enabled && IsDefaultDesktop()) _settle.Start();
    }

    private void OnSettled()
    {
        _settle.Stop();
        var config = _config;
        if (!config.Enabled || _busy || !IsDefaultDesktop() || !IsArrowBlank() || !IsShareMouseRunning()) return;

        // Parsed before taking focus: with a bad or empty shortcut, do nothing at all.
        var presses = ParseKeys(config.Keys);
        if (presses is null)
        {
            Logger.Write("Cursor recovery: 'keys' is empty or invalid, nothing sent");
            return;
        }

        Logger.Write($"Cursor recovery: arrow is blank after a desktop switch, sending {string.Join(", ", config.Keys)}");
        _busy = true;
        var sink = new KeySink(presses);
        sink.FormClosed += (_, _) =>
        {
            if (sink.Sent) _verify.Start();
            else _busy = false;
        };
        sink.Show();
    }

    private void OnVerify()
    {
        _verify.Stop();
        _busy = false;
        if (!IsDefaultDesktop() || !IsArrowBlank()) return;

        bool reloaded = SystemParametersInfo(SPI_SETCURSORS, 0, IntPtr.Zero, 0);
        Logger.Write($"Cursor recovery: arrow still blank, reloaded the cursor scheme (ok={reloaded})");
    }

    // Nothing here may throw into the message loop.
    private void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            _busy = false;
            Logger.Write($"Cursor recovery failed: {ex.Message}");
        }
    }

    private static List<List<ushort>>? ParseKeys(List<string>? keys)
    {
        if (keys is not { Count: > 0 }) return null;

        var presses = new List<List<ushort>>();
        foreach (var combo in keys)
        {
            if (combo is null || ActionRunner.ParseCombo(combo) is not { } vks) return null;
            presses.Add(vks);
        }

        return presses;
    }

    // False while the secure desktop (UAC, lock screen) is up: opening it is denied.
    private static bool IsDefaultDesktop()
    {
        IntPtr desktop = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
        if (desktop == IntPtr.Zero) return false;

        try
        {
            var name = new char[128];
            if (!GetUserObjectInformation(desktop, UOI_NAME, name, name.Length * sizeof(char), out _))
                return false;
            return new string(name).Split('\0')[0].Equals("Default", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CloseDesktop(desktop);
        }
    }

    // True if the system arrow changes no pixel on either a black or a white background.
    // ShareMouse blanks the image itself; the handle and "cursor showing" flag don't change.
    private static bool IsArrowBlank()
    {
        IntPtr arrow = LoadCursor(IntPtr.Zero, IDC_ARROW);
        if (arrow == IntPtr.Zero) return false;

        foreach (var background in new[] { Color.Black, Color.White })
        {
            using var bitmap = new Bitmap(128, 128);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(background);
                IntPtr hdc = graphics.GetHdc();
                bool drawn = DrawIconEx(hdc, 0, 0, arrow, 0, 0, 0, IntPtr.Zero, DI_NORMAL);
                graphics.ReleaseHdc(hdc);
                if (!drawn) return false;
            }

            int blank = background.ToArgb() & 0xFFFFFF;
            for (int y = 0; y < bitmap.Height; y++)
                for (int x = 0; x < bitmap.Width; x++)
                    if ((bitmap.GetPixel(x, y).ToArgb() & 0xFFFFFF) != blank)
                        return false;
        }

        return true;
    }

    private static bool IsShareMouseRunning()
    {
        var processes = Process.GetProcessesByName("ShareMouse");
        foreach (var process in processes)
            process.Dispose();
        return processes.Length > 0;
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) UnhookWinEvent(_hook);
        _settle.Dispose();
        _verify.Dispose();
    }

    // An invisible window that takes focus, receives the injected shortcut, restores the
    // previously focused window and closes. Sends nothing unless it really has focus.
    private sealed class KeySink : Form
    {
        private readonly List<List<ushort>> _presses;

        // True once every press has been sent.
        public bool Sent { get; private set; }

        public KeySink(List<List<ushort>> presses)
        {
            _presses = presses;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            Opacity = 0;
            StartPosition = FormStartPosition.CenterScreen;
        }

        protected override async void OnShown(EventArgs e)
        {
            base.OnShown(e);
            IntPtr previous = GetForegroundWindow();
            try
            {
                // Windows clamps the size set before the handle exists; shrink it now.
                SetWindowPos(Handle, IntPtr.Zero, 0, 0, 1, 1, SWP_NOMOVE | SWP_NOZORDER);
                TakeFocus(previous);
                await Task.Delay(200);

                for (int i = 0; i < _presses.Count; i++)
                {
                    if (GetForegroundWindow() != Handle)
                    {
                        Logger.Write("Cursor recovery: don't have focus, shortcut not (fully) sent");
                        break;
                    }

                    var vks = _presses[i];
                    foreach (var vk in vks)
                        SendKey(vk, keyUp: false);
                    await Task.Delay(40);
                    foreach (var vk in Enumerable.Reverse(vks))
                        SendKey(vk, keyUp: true);
                    Sent = i == _presses.Count - 1;
                    await Task.Delay(150);
                }

                // Let the last key arrive here before focus moves back.
                await Task.Delay(300);
            }
            catch (Exception ex)
            {
                Logger.Write($"Cursor recovery: sending the shortcut failed: {ex.Message}");
            }
            finally
            {
                if (previous != IntPtr.Zero) SetForegroundWindow(previous);
                Close();
            }
        }

        // Windows only lets a background app take the foreground reliably while its input
        // queue is attached to the current foreground window's.
        private void TakeFocus(IntPtr foreground)
        {
            uint theirs = GetWindowThreadProcessId(foreground, IntPtr.Zero);
            uint mine = GetCurrentThreadId();
            bool attached = theirs != 0 && theirs != mine && AttachThreadInput(mine, theirs, true);
            try
            {
                SetForegroundWindow(Handle);
                Activate();
            }
            finally
            {
                if (attached) AttachThreadInput(mine, theirs, false);
            }
        }

        // Sent with a scan code, like a physical key.
        private static void SendKey(ushort vk, bool keyUp)
        {
            uint flags = (keyUp ? KEYEVENTF_KEYUP : 0) | (ActionRunner.IsExtendedKey(vk) ? KEYEVENTF_EXTENDEDKEY : 0);
            var input = new INPUT
            {
                type = INPUT_KEYBOARD,
                ki = new KEYBDINPUT { wVk = vk, wScan = (ushort)MapVirtualKey(vk, MAPVK_VK_TO_VSC), dwFlags = flags },
            };
            SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
        }
    }

    private const uint EVENT_SYSTEM_DESKTOPSWITCH = 0x0020;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint DESKTOP_READOBJECTS = 0x0001;
    private const int UOI_NAME = 2;
    private const uint SPI_SETCURSORS = 0x0057;
    private const uint DI_NORMAL = 0x0003;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint MAPVK_VK_TO_VSC = 0;
    private static readonly IntPtr IDC_ARROW = new(32512);

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    // The 64-bit INPUT layout (the app is published win-x64): 40 bytes, union at offset 8.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct INPUT
    {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public KEYBDINPUT ki;
    }

    private delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventProc callback, uint processId, uint threadId, uint flags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);

    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(IntPtr desktop);

    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, [Out] char[] info, int length, out int needed);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr instance, IntPtr cursorName);

    [DllImport("user32.dll")]
    private static extern bool DrawIconEx(IntPtr hdc, int x, int y, IntPtr icon, int width, int height, uint step, IntPtr brush, uint flags);

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    private static extern bool SystemParametersInfo(uint action, uint param, IntPtr data, uint winIni);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, IntPtr processId);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint from, uint to, bool attach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
    private static extern uint MapVirtualKey(uint code, uint mapType);

    [DllImport("user32.dll")]
    private static extern uint SendInput(uint count, INPUT[] inputs, int size);
}
