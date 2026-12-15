using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Zeus.Core;

/// <summary>
/// RFC 1928 / RFC 1929 SOCKS5 UDP Associate bridge.
/// Exposes a local 127.0.0.1 UDP port for ENet (NativeHost) and forwards every datagram
/// wrapped with a SOCKS5 UDP header to the remote SOCKS5 relay endpoint, and unwraps replies.
/// </summary>
public sealed class Socks5UdpBridge : IDisposable
{
    private readonly string proxyHost;
    private readonly ushort proxyPort;
    private readonly string username;
    private readonly string password;

    private TcpClient? controlTcp;
    private UdpClient? localUdp;
    private UdpClient? relayUdp;
    private IPEndPoint? relayEndPoint;
    private IPEndPoint? localPeerEndPoint;

    private volatile byte[] targetIpBytes = new byte[4];
    private volatile int targetPort;
    private CancellationTokenSource? cts;
    private Task? pumpLocalTask, pumpRelayTask;
    private bool disposed;

    public int LocalPort { get; private set; }
    public bool Active => !disposed && controlTcp?.Connected == true && localUdp != null && relayUdp != null;

    public Socks5UdpBridge(string proxyHost, ushort proxyPort, string username = "", string password = "")
    {
        this.proxyHost = proxyHost.Trim();
        this.proxyPort = proxyPort;
        this.username = username;
        this.password = password;
    }

    public void UpdateTarget(string ip, ushort port)
    {
        if (!IPAddress.TryParse(ip, out var addr) || addr.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("SOCKS5 UDP hedefi geçerli bir IPv4 adresi olmalı: " + ip);
        targetIpBytes = addr.GetAddressBytes();
        targetPort = port;
    }

    public async Task StartAsync(string initialTargetIp, ushort initialTargetPort, CancellationToken cancellationToken = default)
    {
        UpdateTarget(initialTargetIp, initialTargetPort);

        var addresses = await Dns.GetHostAddressesAsync(proxyHost, cancellationToken);
        var proxyIp = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
            ?? throw new IOException("SOCKS5 sunucusunun IPv4 adresi çözümlenemedi.");

        controlTcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        await controlTcp.ConnectAsync(proxyIp, proxyPort, timeout.Token);
        var stream = controlTcp.GetStream();

        // 1. Greeting (RFC 1928)
        bool hasAuth = !string.IsNullOrEmpty(username) || !string.IsNullOrEmpty(password);
        byte[] greeting = hasAuth ? [0x05, 0x02, 0x00, 0x02] : [0x05, 0x01, 0x00];
        await stream.WriteAsync(greeting, timeout.Token);
        byte[] methodReply = new byte[2];
        await ReadExactAsync(stream, methodReply, timeout.Token);
        if (methodReply[0] != 0x05) throw new IOException("SOCKS5 sunucusu geçersiz protokol yanıtı döndü.");

        if (methodReply[1] == 0x02)
        {
            // 2. Username/Password Auth (RFC 1929)
            byte[] uBytes = Encoding.UTF8.GetBytes(username);
            byte[] pBytes = Encoding.UTF8.GetBytes(password);
            if (uBytes.Length > 255 || pBytes.Length > 255) throw new ArgumentException("SOCKS5 kullanıcı adı/şifre çok uzun.");
            var authReq = new byte[3 + uBytes.Length + pBytes.Length];
            authReq[0] = 0x01;
            authReq[1] = (byte)uBytes.Length;
            uBytes.CopyTo(authReq, 2);
            authReq[2 + uBytes.Length] = (byte)pBytes.Length;
            pBytes.CopyTo(authReq, 3 + uBytes.Length);
            await stream.WriteAsync(authReq, timeout.Token);
            byte[] authReply = new byte[2];
            await ReadExactAsync(stream, authReply, timeout.Token);
            if (authReply[1] != 0x00) throw new IOException("SOCKS5 kimlik doğrulaması başarısız (kullanıcı adı veya şifre yanlış).");
        }
        else if (methodReply[1] != 0x00)
        {
            throw new IOException($"SOCKS5 sunucusu desteklenmeyen doğrulama yöntemi istedi ({methodReply[1]}).");
        }

        // 3. UDP ASSOCIATE (0x03)
        byte[] assocReq = [0x05, 0x03, 0x00, 0x01, 0, 0, 0, 0, 0, 0];
        await stream.WriteAsync(assocReq, timeout.Token);
        byte[] assocHead = new byte[4];
        await ReadExactAsync(stream, assocHead, timeout.Token);
        if (assocHead[0] != 0x05 || assocHead[1] != 0x00)
            throw new IOException($"SOCKS5 UDP ASSOCIATE reddedildi (kod: {assocHead[1]}). Sunucu UDP desteklemiyor olabilir.");

        IPAddress relayIp;
        if (assocHead[3] == 0x01)
        {
            byte[] ipBuf = new byte[4];
            await ReadExactAsync(stream, ipBuf, timeout.Token);
            relayIp = new IPAddress(ipBuf);
            if (relayIp.Equals(IPAddress.Any)) relayIp = proxyIp;
        }
        else if (assocHead[3] == 0x03)
        {
            byte[] lenBuf = new byte[1];
            await ReadExactAsync(stream, lenBuf, timeout.Token);
            byte[] hostBuf = new byte[lenBuf[0]];
            await ReadExactAsync(stream, hostBuf, timeout.Token);
            string host = Encoding.ASCII.GetString(hostBuf);
            var resolved = await Dns.GetHostAddressesAsync(host, timeout.Token);
            relayIp = resolved.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? proxyIp;
        }
        else if (assocHead[3] == 0x04)
        {
            byte[] ip6Buf = new byte[16];
            await ReadExactAsync(stream, ip6Buf, timeout.Token);
            relayIp = proxyIp; // fallback to IPv4 proxy endpoint
        }
        else throw new IOException("SOCKS5 geçersiz adres tipi döndü.");

        byte[] portBuf = new byte[2];
        await ReadExactAsync(stream, portBuf, timeout.Token);
        int relayPort = BinaryPrimitives.ReadUInt16BigEndian(portBuf);
        if (relayPort <= 0) throw new IOException("SOCKS5 geçersiz UDP relay portu döndü.");
        relayEndPoint = new IPEndPoint(relayIp, relayPort);

        localUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        LocalPort = ((IPEndPoint)localUdp.Client.LocalEndPoint!).Port;

        relayUdp = new UdpClient(AddressFamily.InterNetwork);
        relayUdp.Connect(relayEndPoint);

        cts = new CancellationTokenSource();
        pumpLocalTask = Task.Run(() => PumpLocalToRelayAsync(cts.Token));
        pumpRelayTask = Task.Run(() => PumpRelayToLocalAsync(cts.Token));
    }

    private async Task PumpLocalToRelayAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && localUdp != null && relayUdp != null)
            {
                var result = await localUdp.ReceiveAsync(token);
                localPeerEndPoint = result.RemoteEndPoint;

                byte[] payload = result.Buffer;
                byte[] ip = targetIpBytes;
                ushort port = (ushort)targetPort;

                // SOCKS5 UDP header: RSV(2)=0, FRAG(1)=0, ATYP(1)=1(IPv4), DST.ADDR(4), DST.PORT(2)
                var wrapped = new byte[10 + payload.Length];
                wrapped[3] = 0x01;
                Buffer.BlockCopy(ip, 0, wrapped, 4, 4);
                BinaryPrimitives.WriteUInt16BigEndian(wrapped.AsSpan(8, 2), port);
                Buffer.BlockCopy(payload, 0, wrapped, 10, payload.Length);

                await relayUdp.SendAsync(wrapped, token);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    private async Task PumpRelayToLocalAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && relayUdp != null && localUdp != null)
            {
                var result = await relayUdp.ReceiveAsync(token);
                var data = result.Buffer;
                if (data.Length < 10 || data[2] != 0x00) continue; // drop fragmented/invalid

                int headerLen = data[3] switch
                {
                    0x01 => 10,
                    0x04 => 22,
                    0x03 => data.Length > 4 ? 7 + data[4] : int.MaxValue,
                    _ => int.MaxValue
                };
                if (data.Length <= headerLen) continue;

                var peer = localPeerEndPoint;
                if (peer == null) continue;

                int payloadLen = data.Length - headerLen;
                var unwrapped = new byte[payloadLen];
                Buffer.BlockCopy(data, headerLen, unwrapped, 0, payloadLen);
                await localUdp.SendAsync(unwrapped, peer, token);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken token)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), token);
            if (n <= 0) throw new IOException("SOCKS5 kontrol bağlantısı kapandı.");
            offset += n;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { cts?.Cancel(); } catch { }
        try { localUdp?.Dispose(); } catch { }
        try { relayUdp?.Dispose(); } catch { }
        try { controlTcp?.Dispose(); } catch { }
        cts?.Dispose();
    }
}
