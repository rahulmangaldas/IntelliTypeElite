using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;

namespace IntelliTypeElite;

// Decides whether the keyboard is currently being routed to the Mac by ShareMouse.
//
// ShareMouse gives this PC no direct signal for that, but when the mouse crosses onto
// the Mac the Windows cursor stops dead at the edge of the PC screen it left through
// (observed: pinned at x = width-1 with a frozen y while raw mouse movement keeps
// arriving). So "Mac is active" = the cursor is parked on a PC-screen edge stretch that
// borders a macOS monitor in the user's absolute layout (config "layout"), and
// ShareMouse is running. Checked on demand at button-press time -- no polling.
internal sealed class MacModeDetector
{
    private enum Side { Left, Right, Top, Bottom }

    // A stretch of one PC-screen edge, as 0..1 fractions along that edge, that borders
    // a macOS monitor. Fractions (not pixels) keep this independent of whether the
    // layout's declared resolution matches the real one or of DPI scaling.
    private readonly record struct ExitSegment(Side Side, double Start, double End);

    private readonly record struct Rect(double X, double Y, double W, double H)
    {
        public double Right => X + W;
        public double Bottom => Y + H;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    // Layout units: two edges closer than this count as touching.
    private const double TouchTolerance = 0.5;

    // Slack on the along-the-edge test so a cursor pinned exactly at a segment boundary
    // still matches despite rounding.
    private const double SegmentSlack = 0.002;

    private readonly List<ExitSegment> _segments = new();

    public MacModeDetector(LayoutConfig? layout)
    {
        if (layout is null) return;

        try
        {
            Build(layout);
        }
        catch (Exception ex)
        {
            // Bad layout = Mac mode stays off; never throw from here (it's built lazily on
            // a HID reader thread, where an exception would kill the reader).
            _segments.Clear();
            Logger.Write($"Ignoring invalid layout (Mac mode disabled): {ex.Message}");
        }
    }

    public bool IsMacActive()
    {
        try
        {
            return CheckMacActive();
        }
        catch (Exception ex)
        {
            // Called from HID reader threads, where a throw would end the thread for the
            // rest of the session. Failing closed (PC mode) is the safe direction.
            Logger.Write($"Mac mode check failed (treating as PC): {ex.Message}");
            return false;
        }
    }

    private bool CheckMacActive()
    {
        if (_segments.Count == 0) return false;
        if (!GetCursorPos(out var cursor)) return false;
        if (Screen.PrimaryScreen is not { } screen) return false;

        var bounds = screen.Bounds;
        bool onExit = false;

        foreach (var segment in _segments)
        {
            bool atEdge;
            double along; // 0..1 position of the cursor along the edge
            switch (segment.Side)
            {
                case Side.Right:
                    atEdge = cursor.X >= bounds.Right - 2;
                    along = (cursor.Y - bounds.Top + 0.5) / bounds.Height;
                    break;
                case Side.Left:
                    atEdge = cursor.X <= bounds.Left + 1;
                    along = (cursor.Y - bounds.Top + 0.5) / bounds.Height;
                    break;
                case Side.Top:
                    atEdge = cursor.Y <= bounds.Top + 1;
                    along = (cursor.X - bounds.Left + 0.5) / bounds.Width;
                    break;
                default: // Bottom
                    atEdge = cursor.Y >= bounds.Bottom - 2;
                    along = (cursor.X - bounds.Left + 0.5) / bounds.Width;
                    break;
            }

            if (atEdge && along >= segment.Start - SegmentSlack && along <= segment.End + SegmentSlack)
            {
                onExit = true;
                break;
            }
        }

        // Checked last: it's the (relatively) expensive part, and the cursor test above
        // rules out nearly every press.
        return onExit && IsShareMouseConnected();
    }

    // How long a "is ShareMouse connected" answer is reused. Enumerating processes and
    // TCP connections is slow enough (tens of ms) to matter on a press that runs under
    // the HID listener's lock.
    private const long ConnectedCacheMs = 2000;

    private static readonly object CacheLock = new();
    private static long _connectedCheckedAt;
    private static bool _connectedHasValue;
    private static bool _connectedValue;

    // Only an edge-parked cursor isn't proof the Mac has the keyboard: with the Mac
    // asleep or offline the cursor can rest on the same edge while the keyboard is still
    // the PC's. Requiring a live ShareMouse connection rules that out. (It can't tell
    // "connected" from "control has crossed over", so the cursor test is still needed.)
    private static bool IsShareMouseConnected()
    {
        lock (CacheLock)
        {
            long now = Environment.TickCount64;
            if (_connectedHasValue && now - _connectedCheckedAt < ConnectedCacheMs)
                return _connectedValue;

            var pids = GetShareMousePids();
            bool connected = pids.Count > 0 && HasShareMouseConnection(pids);
            _connectedValue = connected;
            _connectedCheckedAt = now;
            _connectedHasValue = true;
            return connected;
        }
    }

    private static HashSet<uint> GetShareMousePids()
    {
        var pids = new HashSet<uint>();
        var processes = Process.GetProcessesByName("ShareMouse");
        foreach (var process in processes)
        {
            pids.Add((uint)process.Id);
            process.Dispose();
        }

        return pids;
    }

    // The port is not hard-coded: any established TCP connection owned by a ShareMouse
    // process whose remote end is a LAN address counts as the link to the Mac. (Observed:
    // ShareMouse listens on 6555 and the peer connects to it, but the port can differ per
    // install, and the same process may also talk to the internet, which is excluded here
    // by the LAN-address test.)
    private static bool HasShareMouseConnection(HashSet<uint> pids)
    {
        foreach (var (remote, state, pid) in ReadTcpTable(AfInet))
            if (state == MibTcpStateEstab && pids.Contains(pid) && IsLanAddress(remote))
                return true;

        foreach (var (remote, state, pid) in ReadTcpTable(AfInet6))
            if (state == MibTcpStateEstab && pids.Contains(pid) && IsLanAddress(remote))
                return true;

        return false;
    }

    private static bool IsLanAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return false;

        byte[] b = address.GetAddressBytes();
        if (b.Length == 4)
        {
            return b[0] == 10
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254);
        }

        // fe80::/10 link-local, fc00::/7 unique-local.
        return address.IsIPv6LinkLocal || (b[0] & 0xFE) == 0xFC;
    }

    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidAll = 5;
    private const uint MibTcpStateEstab = 5;
    private const uint ErrorInsufficientBuffer = 122;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool sort, int af, int tableClass, uint reserved);

    // Rows of the system TCP table with owning PID: (remote address, state, pid).
    // MIB_TCPROW_OWNER_PID is 24 bytes (state, localAddr, localPort, remoteAddr, remotePort, pid);
    // MIB_TCP6ROW_OWNER_PID is 56 bytes (localAddr[16], scope, localPort, remoteAddr[16],
    // scope, remotePort, state, pid). The table starts with a DWORD row count.
    private static List<(IPAddress Remote, uint State, uint Pid)> ReadTcpTable(int af)
    {
        var rows = new List<(IPAddress, uint, uint)>();
        int size = 0;
        IntPtr buffer = IntPtr.Zero;

        try
        {
            uint result = GetExtendedTcpTable(buffer, ref size, false, af, TcpTableOwnerPidAll, 0);
            for (int attempt = 0; attempt < 5 && result == ErrorInsufficientBuffer; attempt++)
            {
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
                buffer = Marshal.AllocHGlobal(size);
                result = GetExtendedTcpTable(buffer, ref size, false, af, TcpTableOwnerPidAll, 0);
            }

            if (result != 0 || buffer == IntPtr.Zero) return rows;

            bool v6 = af == AfInet6;
            int rowSize = v6 ? 56 : 24;
            int count = Marshal.ReadInt32(buffer);

            for (int i = 0; i < count; i++)
            {
                IntPtr row = buffer + 4 + i * rowSize;
                IPAddress remote;
                uint state, pid;

                if (v6)
                {
                    var bytes = new byte[16];
                    Marshal.Copy(row + 24, bytes, 0, 16);
                    remote = new IPAddress(bytes, (uint)Marshal.ReadInt32(row + 40));
                    state = (uint)Marshal.ReadInt32(row + 48);
                    pid = (uint)Marshal.ReadInt32(row + 52);
                }
                else
                {
                    state = (uint)Marshal.ReadInt32(row);
                    remote = new IPAddress((uint)Marshal.ReadInt32(row + 12));
                    pid = (uint)Marshal.ReadInt32(row + 20);
                }

                rows.Add((remote, state, pid));
            }
        }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
        }

        return rows;
    }

    private void Build(LayoutConfig layout)
    {
        var rows = layout.Monitors;

        // "N%" spacers are relative to the first real monitor in the first row.
        double baseWidth = 0;
        if (rows.Count > 0)
        {
            foreach (var item in rows[0])
            {
                if (TryParseSpacer(item, out _)) continue;
                baseWidth = ParseMonitor(item).Width;
                break;
            }
        }

        Rect? pc = null;
        var macs = new List<Rect>();
        double y = 0;

        foreach (var row in rows)
        {
            double x = 0;
            double rowHeight = 0;

            foreach (var item in row)
            {
                if (TryParseSpacer(item, out double percent))
                {
                    if (baseWidth <= 0)
                        throw new FormatException("'none:N%' needs a monitor in the first row to measure against");
                    x += baseWidth * percent / 100;
                    continue;
                }

                var (machine, width, height) = ParseMonitor(item);
                var rect = new Rect(x, y, width, height);

                switch (machine)
                {
                    case "windows":
                        if (pc is not null)
                            throw new FormatException("only one 'windows' monitor is supported");
                        pc = rect;
                        break;
                    case "macos":
                        macs.Add(rect);
                        break;
                    default:
                        throw new FormatException($"unknown machine '{machine}' (expected windows, macos or none)");
                }

                x += width;
                rowHeight = Math.Max(rowHeight, height);
            }

            y += rowHeight;
        }

        if (pc is not { } screen)
            throw new FormatException("layout needs a 'windows' monitor");

        foreach (var mac in macs)
        {
            if (Touching(mac.X, screen.Right))
                AddOverlap(Side.Right, mac.Y, mac.Bottom, screen.Y, screen.H);
            if (Touching(mac.Right, screen.X))
                AddOverlap(Side.Left, mac.Y, mac.Bottom, screen.Y, screen.H);
            if (Touching(mac.Y, screen.Bottom))
                AddOverlap(Side.Bottom, mac.X, mac.Right, screen.X, screen.W);
            if (Touching(mac.Bottom, screen.Y))
                AddOverlap(Side.Top, mac.X, mac.Right, screen.X, screen.W);
        }
    }

    private static bool Touching(double a, double b) => Math.Abs(a - b) <= TouchTolerance;

    // Records the part of the PC edge [pcStart, pcStart + pcLength] that the Mac monitor's
    // matching edge [macStart, macEnd] covers, if any. A corner-only touch has no
    // overlap and adds nothing.
    private void AddOverlap(Side side, double macStart, double macEnd, double pcStart, double pcLength)
    {
        double low = Math.Max(macStart, pcStart);
        double high = Math.Min(macEnd, pcStart + pcLength);
        if (high - low <= TouchTolerance) return;

        _segments.Add(new ExitSegment(side, (low - pcStart) / pcLength, (high - pcStart) / pcLength));
    }

    // "machine:WxH" -- the separator may be x, X or *.
    private static (string Machine, double Width, double Height) ParseMonitor(string item)
    {
        int colon = item.IndexOf(':');
        if (colon <= 0)
            throw new FormatException($"'{item}' is not 'machine:WxH'");

        string machine = item[..colon].Trim().ToLowerInvariant();
        string[] size = item[(colon + 1)..].Split(new[] { 'x', 'X', '*' }, StringSplitOptions.TrimEntries);

        if (size.Length != 2
            || !double.TryParse(size[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double width)
            || !double.TryParse(size[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double height)
            || width <= 0 || height <= 0)
        {
            throw new FormatException($"'{item}' is not 'machine:WxH'");
        }

        return (machine, width, height);
    }

    // "none:N%" -- an inline empty gap. Returns false for anything that isn't a "none"
    // item (so the caller treats it as a monitor), and throws if it is one but malformed.
    private static bool TryParseSpacer(string item, out double percent)
    {
        percent = 0;
        int colon = item.IndexOf(':');
        if (colon <= 0 || !item[..colon].Trim().Equals("none", StringComparison.OrdinalIgnoreCase))
            return false;

        string value = item[(colon + 1)..].Trim();
        if (!value.EndsWith('%')
            || !double.TryParse(value[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out percent)
            || percent < 0)
        {
            throw new FormatException($"'{item}' is not 'none:N%'");
        }

        return true;
    }
}
