using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Zeus.Core;

namespace Zeus.Desktop;

/// <summary>
/// Connects the official game through Zeus without any outside script (what the
/// "Zeus Resmi Baglanti" shortcut did with PowerShell and Node.js):
/// 1. the current game server is read from www.growtopia1.com (resolved over DNS, so a left-over
///    hosts entry cannot loop back to Zeus) and saved as the profile;
/// 2. the local certificate is created and trusted for this Windows user (the user confirms);
/// 3. after Zeus starts, the local TLS layer answers on 127.0.0.2 and an elevated copy of this exe
///    adds the hosts block, then removes it as soon as Zeus closes.
/// </summary>
internal static class OfficialSession
{
    private const string Domain = "www.growtopia1.com";
    private const string RedirectAddress = "127.0.0.2";
    private static TlsFront? front;

    /// <summary>Steps 1-2. Returns an error text for the user, or null.</summary>
    public static async Task<string?> PrepareAsync(ProfileStore store, Action<string> log)
    {
        IPAddress[] addresses;
        try { addresses = await DirectDns.ResolveAsync(Domain); }
        catch (Exception error) when (error is SocketException or IOException or TimeoutException) { addresses = []; log("DNS: " + error.Message); }
        if (addresses.Length == 0) return "Growtopia sunucusunun adresi bulunamadı. İnternet bağlantınızı kontrol edin.";
        var prev = TryLoad(store);
        Profile? profile = null;
        foreach (var address in addresses)
        {
            try
            {
                profile = await Discovery.FetchAsync(new Profile
                {
                    Name = "Resmi Growtopia", LocalPort = 17191, UbisoftEnvelope = true, EnableBootstrap = true, BootstrapTls = true,
                    BootstrapPort = 443, BootstrapHttpPort = 80, DiscoveryUrl = $"https://{Domain}/growtopia/server_data.php",
                    DiscoveryIp = address.ToString(), EnableCommands = true, Bookmarks = prev?.Bookmarks ?? [],
                    UseSocks5 = prev?.UseSocks5 ?? false, Socks5Host = prev?.Socks5Host ?? "",
                    Socks5Port = prev?.Socks5Port is > 0 and <= 65535 ? prev.Socks5Port : 1080,
                    Socks5User = prev?.Socks5User ?? "", Socks5Pass = prev?.Socks5Pass ?? "",
                });
                break;
            }
            catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or ArgumentException)
            { log($"Sunucu bilgisi {address} üzerinden alınamadı: {error.GetType().Name}"); }
        }
        if (profile == null) return "Growtopia sunucu bilgisi alınamadı. İnternet bağlantınızı kontrol edip Zeus'u yeniden açın.";
        store.Save(profile);
        log($"Resmi sunucu: {profile.ServerHost}:{profile.ServerPort}");
        try
        {
            using var certificate = LocalCertificate.EnsureFiles();
            if (!LocalCertificate.Trust(certificate))
                return "Yerel sertifika onaylanmadı. Oyunun Zeus üzerinden bağlanabilmesi için Windows'un sertifika uyarısında \"Evet\" seçilmelidir.";
        }
        catch (Exception error) when (error is System.Security.Cryptography.CryptographicException or IOException or UnauthorizedAccessException)
        { return "Yerel sertifika hazırlanamadı: " + error.Message; }
        return null;
    }

    private static Profile? TryLoad(ProfileStore store) { try { return store.Load(); } catch (Exception) { return null; } }

    /// <summary>Step 3, once Zeus's own server listens on 127.0.0.1.</summary>
    public static async Task StartRedirectAsync(Action<string> log)
    {
        if (front == null)
        {
            front = new TlsFront(File.ReadAllText(LocalCertificate.CertificatePath), File.ReadAllText(LocalCertificate.KeyPath),
                IPAddress.Parse(RedirectAddress), new IPEndPoint(IPAddress.Loopback, 80));
            front.Diagnostic += message => log(message);
            try { front.Start(); }
            catch (SocketException error)
            {
                front.Dispose(); front = null;
                throw new InvalidOperationException($"{RedirectAddress} adresindeki 80/443 portları kullanımda. Eski bir Zeus oturumu açıksa kapatıp yeniden deneyin. ({error.SocketErrorCode})");
            }
        }
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("Zeus'un konumu bulunamadı.");
        string result = Path.Combine(ProfileStore.DefaultDirectory, "official-session-status.json");
        File.WriteAllText(result, "{\"status\":\"awaiting-uac\"}");
        try
        {
            Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
                ArgumentList = { "--hosts-helper", Environment.ProcessId.ToString(), result },
            });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            File.WriteAllText(result, "{\"status\":\"uac-cancelled\"}");
            throw new InvalidOperationException("Yönetici onayı verilmedi. Oyunun Zeus üzerinden bağlanabilmesi için Windows onayı gereklidir; Zeus'u yeniden açıp onaylayın.");
        }
        // Wait until the block is in place, so the game is not started too early.
        for (int i = 0; i < 40; i++)
        {
            await Task.Delay(250);
            string status = File.ReadAllText(result);
            if (status.Contains("\"installed\"")) { log("Hosts yönlendirmesi etkin."); return; }
            if (status.Contains("\"error\"")) throw new InvalidOperationException("Hosts yönlendirmesi eklenemedi: " + status);
        }
        log("Hosts yönlendirmesinin onayı bekleniyor.");
    }

    public static void Stop() { front?.Dispose(); front = null; }

    /// <summary>
    /// The elevated helper (zeusproxy.exe --hosts-helper &lt;pid&gt; &lt;status file&gt;): adds the hosts block
    /// and removes it when that Zeus process exits or stops answering.
    /// </summary>
    public static int RunHostsHelper(string[] args)
    {
        string result = args[2];
        void Status(string text) { try { File.WriteAllText(result, text); } catch (IOException) { } }
        if (!int.TryParse(args[1], out int pid)) return 2;
        bool installed = false;
        try
        {
            using var zeus = Process.GetProcessById(pid);
            if (!string.Equals(zeus.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Beklenen Zeus uygulaması bulunamadı.");
            HostsFile.Install(RedirectAddress);
            installed = true;
            Status("{\"status\":\"installed\"}");
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            int failures = 0;
            while (!zeus.WaitForExit(2000))
            {
                try { using var reply = http.GetAsync("http://127.0.0.1/health").GetAwaiter().GetResult(); failures = reply.IsSuccessStatusCode ? 0 : failures + 1; }
                catch (Exception) { failures++; }
                if (failures >= 3) break;
            }
        }
        catch (Exception error) { Status("{\"status\":\"error\",\"message\":" + System.Text.Json.JsonSerializer.Serialize(error.Message) + "}"); }
        finally
        {
            if (installed)
            {
                try { HostsFile.Remove(); Status("{\"status\":\"restored\"}"); }
                catch (Exception error) { Status("{\"status\":\"restore-error\",\"message\":" + System.Text.Json.JsonSerializer.Serialize(error.Message) + "}"); }
            }
        }
        return 0;
    }
}

/// <summary>The Zeus block in the Windows hosts file (same format as Hosts.ps1; other lines untouched, backup kept).</summary>
internal static class HostsFile
{
    private const string Begin = "# BEGIN ZEUS PROXY", End = "# END ZEUS PROXY";
    private static readonly Regex Block = new(@"(?m)^# BEGIN ZEUS PROXY\r?\n(?:[^\r\n]*(?:\r?\n|$))*?^# END ZEUS PROXY(?:\r?\n|$)");
    private static readonly Regex Foreign = new(@"(?im)^(?!\s*#)[^\r\n]*\s(?:www\.)?growtopia[12]\.com(?:\s|$)");
    public static string Path => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts");

    public static void Install(string address, string? file = null) => Write(file, text =>
    {
        string updated = Block.Replace(text, "");
        if (Foreign.IsMatch(updated)) throw new InvalidOperationException("Hosts dosyasında başka bir Growtopia yönlendirmesi var; önce o satırı kaldırın.");
        string newline = text.Contains("\r\n") ? "\r\n" : "\n";
        if (updated.Length > 0 && !updated.EndsWith('\n')) updated += newline;
        return updated + Begin + newline + address + " growtopia1.com growtopia2.com www.growtopia1.com www.growtopia2.com" + newline + End + newline;
    });

    public static void Remove(string? file = null) => Write(file, text => Block.Replace(text, ""));

    private static void Write(string? file, Func<string, string> change)
    {
        string path = file ?? Path;
        byte[] before = File.ReadAllBytes(path);
        string text = Encoding.UTF8.GetString(before);
        if (Block.Matches(text).Count > 1 || ((text.Contains(Begin) || text.Contains(End)) && !Block.IsMatch(text)))
            throw new InvalidOperationException("Hosts dosyasındaki Zeus bloğu bozuk; dosya değiştirilmedi.");
        string updated = change(text);
        if (updated == text) return;
        string temp = path + ".zeus-" + Guid.NewGuid().ToString("N") + ".tmp";
        string backup = path + ".zeus-backup";
        try
        {
            File.WriteAllText(temp, updated, new UTF8Encoding(false));
            File.Replace(temp, path, backup);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}

/// <summary>Resolves the official Growtopia server IP, bypassing hosts manipulation and immune to ISP DNS hijacking.</summary>
internal static class DirectDns
{
    private static readonly IPAddress[] KnownAkamaiFallbacks = [
        IPAddress.Parse("104.110.191.174"),
        IPAddress.Parse("104.110.191.179"),
        IPAddress.Parse("2.20.134.193"),
        IPAddress.Parse("2.20.134.209")
    ];

    public static async Task<IPAddress[]> ResolveAsync(string name)
    {
        var result = new List<IPAddress>();

        // 1. DNS-over-HTTPS (DoH) via Cloudflare - immune to ISP UDP port 53 interception
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            client.DefaultRequestHeaders.Add("Accept", "application/dns-json");
            string json = await client.GetStringAsync($"https://cloudflare-dns.com/dns-query?name={name}&type=A");
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("Answer", out var answer) && answer.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in answer.EnumerateArray())
                {
                    if (item.TryGetProperty("type", out var type) && type.GetInt32() == 1 &&
                        item.TryGetProperty("data", out var data) && IPAddress.TryParse(data.GetString(), out var ip))
                    {
                        if (!IPAddress.IsLoopback(ip) && !IsBlockedIspIp(ip) && !result.Contains(ip)) result.Add(ip);
                    }
                }
            }
        }
        catch { }

        // 2. Windows System DNS (immune to UDP hijacking if user has DoH configured, skip loopback if hosts is redirected)
        try
        {
            var sys = await Dns.GetHostAddressesAsync(name);
            foreach (var ip in sys)
                if (ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip) && !IsBlockedIspIp(ip) && !result.Contains(ip))
                    result.Add(ip);
        }
        catch { }

        // 3. UDP DNS queries to PC's and public DNS servers, filtering poisoned ISP proxy IPs
        var servers = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().DnsAddresses)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
            .Distinct().ToList();
        servers.AddRange([IPAddress.Parse("1.1.1.1"), IPAddress.Parse("8.8.8.8"), IPAddress.Parse("9.9.9.9")]);
        foreach (var server in servers.Distinct())
        {
            try
            {
                var found = await QueryAsync(server, name);
                foreach (var ip in found)
                    if (!result.Contains(ip) && !IsBlockedIspIp(ip)) result.Add(ip);
            }
            catch (Exception error) when (error is SocketException or TimeoutException or OperationCanceledException or IOException) { }
        }

        // 4. Fallback known official Growtopia CDN addresses if all DNS methods failed
        foreach (var ip in KnownAkamaiFallbacks)
            if (!result.Contains(ip)) result.Add(ip);

        return result.ToArray();
    }

    private static bool IsBlockedIspIp(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        // 195.175.x.x is Türk Telekom's transparent DNS proxy which returns 403 Forbidden for server_data.php
        return b[0] == 195 && b[1] == 175;
    }

    private static async Task<IPAddress[]> QueryAsync(IPAddress server, string name)
    {
        ushort id = (ushort)Random.Shared.Next(1, 65535);
        var query = new List<byte> { (byte)(id >> 8), (byte)id, 0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (string label in name.Split('.')) { query.Add((byte)label.Length); query.AddRange(Encoding.ASCII.GetBytes(label)); }
        query.AddRange([0, 0, 1, 0, 1]);
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await udp.SendAsync(query.ToArray(), new IPEndPoint(server, 53), timeout.Token);
        var reply = (await udp.ReceiveAsync(timeout.Token)).Buffer;
        if (reply.Length < 12 || (reply[0] << 8 | reply[1]) != id || (reply[3] & 0x0F) != 0) return [];
        int answers = reply[6] << 8 | reply[7], position = 12;
        position = SkipName(reply, position) + 4; // the question
        var result = new List<IPAddress>();
        for (int i = 0; i < answers && position + 10 <= reply.Length; i++)
        {
            position = SkipName(reply, position);
            if (position + 10 > reply.Length) break;
            int type = reply[position] << 8 | reply[position + 1], length = reply[position + 8] << 8 | reply[position + 9];
            position += 10;
            if (position + length > reply.Length) break;
            if (type == 1 && length == 4) result.Add(new IPAddress(reply.AsSpan(position, 4)));
            position += length;
        }
        return result.Where(a => !IPAddress.IsLoopback(a)).ToArray();
    }

    private static int SkipName(byte[] data, int position)
    {
        while (position < data.Length)
        {
            int length = data[position];
            if (length == 0) return position + 1;
            if ((length & 0xC0) == 0xC0) return position + 2;
            position += length + 1;
        }
        return position;
    }
}
