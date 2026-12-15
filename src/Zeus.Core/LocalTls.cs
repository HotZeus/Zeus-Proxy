using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;
using TlsHash = Org.BouncyCastle.Tls.HashAlgorithm;
using CertificateRequest = System.Security.Cryptography.X509Certificates.CertificateRequest;

namespace Zeus.Core;

/// <summary>
/// The local certificate the game sees for its server-data request: a self-signed authority for
/// the Growtopia names, trusted only in this Windows user's store (the user confirms it once).
/// Stored as PEM in %LOCALAPPDATA%\ZeusProxy\tls.
/// </summary>
public static class LocalCertificate
{
    public static readonly string Directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZeusProxy", "tls");
    public static string CertificatePath => Path.Combine(Directory, "cert.pem");
    public static string KeyPath => Path.Combine(Directory, "key.pem");

    /// <summary>Creates the certificate files unless valid ones exist; returns the certificate.</summary>
    public static X509Certificate2 EnsureFiles()
    {
        try
        {
            if (File.Exists(CertificatePath) && File.Exists(KeyPath))
            {
                var existing = X509Certificate2.CreateFromPemFile(CertificatePath, KeyPath);
                if (existing.NotAfter > DateTime.Now.AddDays(30)) return existing;
                existing.Dispose();
            }
        }
        catch (Exception error) when (error is CryptographicException or IOException) { }
        System.IO.Directory.CreateDirectory(Directory);
        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest("CN=www.growtopia1.com", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        foreach (string host in new[] { "www.growtopia1.com", "growtopia1.com", "www.growtopia2.com", "growtopia2.com", "localhost" }) names.AddDnsName(host);
        names.AddIpAddress(IPAddress.Parse("127.0.0.2"));
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.KeyCertSign, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));
        File.WriteAllText(CertificatePath, certificate.ExportCertificatePem());
        File.WriteAllText(KeyPath, key.ExportPkcs8PrivateKeyPem());
        return certificate;
    }

    /// <summary>True when the certificate is in the current user's trusted root store.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static bool IsTrusted(X509Certificate2 certificate)
    {
        using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly);
        return store.Certificates.Find(X509FindType.FindByThumbprint, certificate.Thumbprint, false).Count > 0;
    }

    /// <summary>Adds the certificate (public part only) to the current user's trusted roots.
    /// Windows asks the user to confirm; false when they decline.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static bool Trust(X509Certificate2 certificate)
    {
        if (IsTrusted(certificate)) return true;
        using var publicOnly = X509CertificateLoader.LoadCertificate(certificate.Export(X509ContentType.Cert));
        using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        try { store.Open(OpenFlags.ReadWrite); store.Add(publicOnly); }
        catch (CryptographicException) { return false; }
        return IsTrusted(certificate);
    }
}

/// <summary>
/// The game's view of www.growtopia1.com while Zeus runs: 127.0.0.2:443 (TLS) and :80. TLS is
/// terminated here with BouncyCastle (an OpenSSL-like TLS 1.2/1.3 server, which the game accepts
/// where the Windows TLS stack failed) and the plain HTTP is passed to Zeus's own server on
/// 127.0.0.1:80. Only the server-data request is answered there.
/// </summary>
public sealed class TlsFront : IDisposable
{
    private readonly TcpListener secure, plain;
    private readonly IPEndPoint backend;
    private readonly Org.BouncyCastle.X509.X509Certificate certificate;
    private readonly AsymmetricKeyParameter key;
    private readonly CancellationTokenSource stop = new();
    public event Action<string>? Diagnostic;

    public TlsFront(string certificatePem, string keyPem, IPAddress listen, IPEndPoint backend, int securePort = 443, int plainPort = 80)
    {
        this.backend = backend;
        certificate = new Org.BouncyCastle.X509.X509CertificateParser().ReadCertificate(System.Text.Encoding.ASCII.GetBytes(certificatePem));
        using (var reader = new StringReader(keyPem))
        {
            object pem = new Org.BouncyCastle.OpenSsl.PemReader(reader).ReadObject();
            key = pem is AsymmetricCipherKeyPair pair ? pair.Private : (AsymmetricKeyParameter)pem;
        }
        secure = new TcpListener(listen, securePort);
        plain = new TcpListener(listen, plainPort);
    }

    public void Start()
    {
        secure.Start(); plain.Start();
        _ = AcceptAsync(secure, tls: true);
        _ = AcceptAsync(plain, tls: false);
    }

    private async Task AcceptAsync(TcpListener listener, bool tls)
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(stop.Token); }
            catch (Exception) { return; }
            _ = Task.Run(() => ServeAsync(client, tls));
        }
    }

    private async Task ServeAsync(TcpClient client, bool tls)
    {
        using (client)
        using (var upstream = new TcpClient())
        {
            try
            {
                client.ReceiveTimeout = client.SendTimeout = 10000;
                Stream incoming = client.GetStream();
                TlsServerProtocol? protocol = null;
                if (tls)
                {
                    // The handshake is blocking in BouncyCastle; it runs on this pool thread.
                    protocol = new TlsServerProtocol(incoming);
                    protocol.Accept(new Server(new BcTlsCrypto(new SecureRandom()), certificate, key));
                    incoming = protocol.Stream;
                }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                await upstream.ConnectAsync(backend, timeout.Token);
                var outgoing = upstream.GetStream();
                var up = Task.Run(() => Copy(incoming, outgoing), timeout.Token);
                var down = Task.Run(() => Copy(outgoing, incoming), timeout.Token);
                await Task.WhenAny(up, down);
                await Task.WhenAny(Task.WhenAll(up, down), Task.Delay(2000, timeout.Token));
                protocol?.Close();
            }
            catch (Exception error) when (error is IOException or TlsException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                var cause = error.InnerException;
                Diagnostic?.Invoke("Yerel TLS katmanı: " + error.GetType().Name + " " + error.Message.Split('\n')[0]
                    + (cause != null ? " / " + cause.GetType().Name + ": " + cause.Message.Split('\n')[0] + " " + cause.StackTrace?.Split('\n')[0].Trim() : ""));
            }
        }
    }

    private static void Copy(Stream from, Stream to)
    {
        byte[] buffer = new byte[8192];
        try
        {
            int count;
            while ((count = from.Read(buffer, 0, buffer.Length)) > 0) { to.Write(buffer, 0, count); to.Flush(); }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or TlsException) { }
        try { if (to is NetworkStream network) network.Socket.Shutdown(SocketShutdown.Send); } catch (Exception) { }
    }

    public void Dispose()
    {
        stop.Cancel();
        try { secure.Stop(); } catch (SocketException) { }
        try { plain.Stop(); } catch (SocketException) { }
    }

    private sealed class Server(BcTlsCrypto crypto, Org.BouncyCastle.X509.X509Certificate certificate, AsymmetricKeyParameter key) : DefaultTlsServer(crypto)
    {
        protected override ProtocolVersion[] GetSupportedVersions() => ProtocolVersion.TLSv13.DownTo(ProtocolVersion.TLSv12);

        // Forward-secret suites only (ECDHE with an RSA signature, and TLS 1.3), all of them signer credentials.
        protected override int[] GetSupportedCipherSuites() =>
        [
            CipherSuite.TLS_AES_128_GCM_SHA256, CipherSuite.TLS_AES_256_GCM_SHA384, CipherSuite.TLS_CHACHA20_POLY1305_SHA256,
            CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256, CipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384,
            CipherSuite.TLS_ECDHE_RSA_WITH_CHACHA20_POLY1305_SHA256, CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_CBC_SHA256,
            CipherSuite.TLS_ECDHE_RSA_WITH_AES_256_CBC_SHA384, CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_CBC_SHA, CipherSuite.TLS_ECDHE_RSA_WITH_AES_256_CBC_SHA,
        ];

        public override TlsCredentials GetCredentials() => Signer();

        private TlsCredentialedSigner Signer()
        {
            var tlsCertificate = new BcTlsCertificate(crypto, certificate.GetEncoded());
            bool v13 = TlsUtilities.IsTlsV13(m_context.SecurityParameters.NegotiatedVersion ?? m_context.ServerVersion);
            var chain = v13
                ? new Certificate(TlsUtilities.EmptyBytes, [new CertificateEntry(tlsCertificate, null)])
                : new Certificate([tlsCertificate]);
            // Pick what the client offered: RSA-PSS for TLS 1.3, PKCS#1 with SHA-256 for TLS 1.2.
            var offered = m_context.SecurityParameters.ClientSigAlgs;
            SignatureAndHashAlgorithm? choice = null;
            if (offered != null)
                foreach (SignatureAndHashAlgorithm algorithm in offered)
                {
                    bool pss = algorithm.Hash == TlsHash.Intrinsic && (algorithm.Signature == SignatureAlgorithm.rsa_pss_rsae_sha256 || algorithm.Signature == SignatureAlgorithm.rsa_pss_rsae_sha384);
                    bool pkcs1 = algorithm.Signature == SignatureAlgorithm.rsa && (algorithm.Hash == TlsHash.sha256 || algorithm.Hash == TlsHash.sha384);
                    if (pss || (pkcs1 && !v13)) { choice = algorithm; break; }
                }
            choice ??= v13 ? SignatureAndHashAlgorithm.rsa_pss_rsae_sha256 : new SignatureAndHashAlgorithm(TlsHash.sha256, SignatureAlgorithm.rsa);
            return new BcDefaultTlsCredentialedSigner(new TlsCryptoParameters(m_context), crypto, key, chain, choice);
        }
    }
}
