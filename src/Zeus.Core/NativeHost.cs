using System.Runtime.InteropServices;

namespace Zeus.Core;

public sealed class NativeHost : IDisposable
{
    private IntPtr handle;
    private readonly byte[] buffer = new byte[4 * 1024 * 1024];
    private static readonly Lazy<bool> Initialized = new(() => Native.zeus_init() == 0);
    public NativeHost(ushort port = 0, bool outgoingPrefix = false, bool incomingPrefix = false, string bindAddress = "127.0.0.1", bool detectIncomingPrefix = false, bool checksum = true)
    {
        if (!Initialized.Value) throw new IOException("ENet başlatılamadı.");
        handle = Native.zeus_open(bindAddress, port, outgoingPrefix ? 1 : 0, incomingPrefix ? 1 : detectIncomingPrefix ? 2 : 0);
        if (handle == IntPtr.Zero) throw new IOException($"UDP {port} açılamadı. Port kullanımda olabilir.");
        if (!checksum) Native.zeus_checksum(handle, 0);
    }
    public ushort Port => Native.zeus_port(handle);
    public bool Connected => Native.zeus_connected(handle) != 0;
    public uint Rtt => Native.zeus_rtt(handle);
    /// <summary>Starts this link's round-trip estimate at a known value (instead of ENet's 500 ms guess).</summary>
    public void SeedRtt(uint rtt) => Native.zeus_seed_rtt(handle, rtt);
    /// <summary>Sleeps until a packet arrives on either host, or the timeout passes.</summary>
    public static void WaitForPackets(NativeHost a, NativeHost? b, uint timeoutMs) =>
        Native.zeus_wait(a.handle, b?.handle ?? IntPtr.Zero, timeoutMs);
    /// <summary>The packet throttle settings the other side asked for, if any.</summary>
    public (uint Interval, uint Acceleration, uint Deceleration)? RequestedThrottle =>
        Native.zeus_requested_throttle(handle, out uint i, out uint a, out uint d) != 0 ? (i, a, d) : null;
    /// <summary>Passes throttle settings on to the other side.</summary>
    public void ConfigureThrottle(uint interval, uint acceleration, uint deceleration) => Native.zeus_configure_throttle(handle, interval, acceleration, deceleration);
    /// <summary>Round trip, its variance and the lowest throttle ENet wanted since the last call.</summary>
    public (uint Rtt, uint Variance, uint LowestThrottle) LinkStats()
    {
        Native.zeus_link_stats(handle, out uint rtt, out uint variance, out uint lowest);
        return (rtt, variance, lowest);
    }
    public uint ReceivedDatagrams => Native.zeus_received_datagrams(handle);
    public int ReceiveFormat => Native.zeus_receive_format(handle);
    public void Connect(string ip, ushort port)
    {
        if (Native.zeus_connect(handle, ip, port) != 0) throw new IOException("Uzak bağlantı başlatılamadı.");
    }
    public NativeEvent? Poll()
    {
        int result = Native.zeus_poll(handle, buffer, buffer.Length, out int type, out int length, out int channel, out int flags);
        if (result < 0) throw new IOException($"ENet olay hatası ({result}).");
        return result == 0 ? null : new NativeEvent(type, buffer.AsSpan(0, length).ToArray(), channel, flags);
    }
    public void Send(byte[] data, int channel = 0, int flags = 1)
    {
        if (Native.zeus_send(handle, data, data.Length, channel, flags) != 0) throw new IOException("Paket gönderilemedi; bağlantıyı kontrol et.");
    }
    public void Flush() => Native.zeus_flush(handle);
    public void Reset() => Native.zeus_reset(handle);
    public void Dispose()
    {
        if (handle != IntPtr.Zero) { Native.zeus_close(handle); handle = IntPtr.Zero; }
    }
    private static class Native
    {
        private const string Lib = "zeus_native";
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] internal static extern int zeus_init();
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)] internal static extern IntPtr zeus_open(string ip, ushort port, int outgoing, int incoming);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)] internal static extern int zeus_connect(IntPtr host, string ip, ushort port);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] internal static extern int zeus_poll(IntPtr host, byte[] buffer, int capacity, out int type, out int length, out int channel, out int flags);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] internal static extern int zeus_send(IntPtr host, byte[] data, int length, int channel, int flags);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] internal static extern void zeus_flush(IntPtr host);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] internal static extern void zeus_reset(IntPtr host);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] internal static extern uint zeus_rtt(IntPtr host);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] internal static extern void zeus_seed_rtt(IntPtr host, uint rtt);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] internal static extern int zeus_wait(IntPtr a, IntPtr b, uint timeoutMs);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] internal static extern int zeus_requested_throttle(IntPtr host, out uint interval, out uint acceleration, out uint deceleration);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] internal static extern void zeus_configure_throttle(IntPtr host, uint interval, uint acceleration, uint deceleration);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] internal static extern void zeus_link_stats(IntPtr host, out uint rtt, out uint variance, out uint lowest);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] internal static extern int zeus_connected(IntPtr host);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] internal static extern ushort zeus_port(IntPtr host);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] internal static extern uint zeus_received_datagrams(IntPtr host);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] internal static extern void zeus_checksum(IntPtr host, int enabled);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] internal static extern int zeus_receive_format(IntPtr host);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] internal static extern void zeus_close(IntPtr host);
    }
}
public sealed record NativeEvent(int Type, byte[] Data, int Channel, int Flags);
