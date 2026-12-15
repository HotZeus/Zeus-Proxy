using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace Zeus.Desktop;

/// <summary>Where the license server is and the key its answers are signed with.</summary>
internal static class LicenseConfig
{
    /// <summary>The deployed Cloudflare Worker. ZEUS_LICENSE_URL overrides it (local tests only:
    /// answers must still carry a valid signature).</summary>
    public const string ServerUrl = "https://zeus-lisans.zeusproxy.workers.dev";
    /// <summary>Public half of the server's signing key (SPKI, base64).</summary>
    public const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEdkQToCrEG6tzeU67K2aPv2NZYEyzWwCnQHf6NVluOV7jlncqgvcLgXyjvwVeQcS9I67/kIGnBj4Rrlz3O/1yzg==";
    public static string Url => Environment.GetEnvironmentVariable("ZEUS_LICENSE_URL") is { Length: > 0 } url ? url.TrimEnd('/') : ServerUrl;
}

internal sealed record LicenseResult(bool Ok, string Message, string Username = "");

/// <summary>
/// Activation (code + chosen user name, bound to this PC) and later sign-ins (user name, checked
/// against this PC). The server decides; its answer counts only with a valid signature over this
/// request's nonce and this PC's id, so it cannot be replayed or faked.
/// </summary>
internal static class LicenseClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly string SavedPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZeusProxy", "license.json");

    /// <summary>This PC's id: a hash of the Windows installation id (the raw id never leaves the PC).</summary>
    public static string MachineId()
    {
        string raw = "";
        try
        {
            using var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64).OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            raw = key?.GetValue("MachineGuid") as string ?? "";
        }
        catch (Exception) { }
        if (raw.Length == 0) raw = Environment.MachineName + "|" + Environment.ProcessorCount;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("zeus-machine-v1|" + raw.Trim().ToLowerInvariant()))).ToLowerInvariant();
    }

    /// <summary>The user name used last time on this PC (only a convenience; the server decides).</summary>
    public static string? SavedUsername()
    {
        try { return JsonDocument.Parse(File.ReadAllText(SavedPath)).RootElement.GetProperty("username").GetString(); }
        catch (Exception) { return null; }
    }

    private static void Save(string username)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SavedPath)!);
            File.WriteAllText(SavedPath, JsonSerializer.Serialize(new { username }));
        }
        catch (Exception) { }
    }

    public static Task<LicenseResult> ActivateAsync(string code, string username) =>
        CallAsync("/api/activate", new Dictionary<string, string> { ["code"] = code.Trim().ToUpperInvariant(), ["username"] = username.Trim() });

    public static Task<LicenseResult> LoginAsync(string username) =>
        CallAsync("/api/login", new Dictionary<string, string> { ["username"] = username.Trim() });

    private static async Task<LicenseResult> CallAsync(string path, Dictionary<string, string> body)
    {
        string machine = MachineId();
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        body["machine"] = machine; body["nonce"] = nonce;
        JsonElement answer;
        try
        {
            using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var response = await Http.PostAsync(LicenseConfig.Url + path, content);
            answer = await response.Content.ReadFromJsonAsync<JsonElement>();
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException or NotSupportedException)
        {
            return new(false, "Lisans sunucusuna ulaşılamadı. İnternet bağlantınızı kontrol edip yeniden deneyin.");
        }
        string Text(string name) => answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        if (answer.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("ok", out var ok) || ok.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return new(false, "Lisans sunucusundan geçersiz yanıt alındı.");
        if (!ok.GetBoolean()) return new(false, Explain(Text("error")));
        string username = Text("username");
        long time = answer.TryGetProperty("time", out var t) && t.TryGetInt64(out long value) ? value : 0;
        if (!Verify(username, Text("machine"), Text("nonce"), time, Text("sig"), machine, nonce))
            return new(false, "Lisans sunucusunun yanıtı doğrulanamadı. Bilgisayarınızın saatinin doğru olduğundan emin olun.");
        Save(username);
        return new(true, "", username);
    }

    private static bool Verify(string username, string machine, string nonce, long time, string signature, string expectedMachine, string expectedNonce)
    {
        if (machine != expectedMachine || nonce != expectedNonce || username.Length == 0) return false;
        if (Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - time) > 600) return false;
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(LicenseConfig.PublicKey), out _);
            byte[] message = Encoding.UTF8.GetBytes(string.Join('|', "ok", username, machine, nonce, time));
            return key.VerifyData(message, Convert.FromBase64String(signature), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (Exception error) when (error is FormatException or CryptographicException) { return false; }
    }

    private static string Explain(string error) => error switch
    {
        "invalid_code" => "Aktivasyon kodu geçersiz. Kodu kontrol edip yeniden girin.",
        "code_used" => "Bu aktivasyon kodu daha önce kullanılmış.",
        "machine_mismatch" => "Aktivasyon hatası: Bu hesap başka bir bilgisayara kayıtlı. Giriş yalnızca kayıtlı bilgisayardan yapılabilir.",
        "username_taken" => "Bu kullanıcı adı kullanılıyor. Lütfen başka bir kullanıcı adı seçin.",
        "invalid_username" => "Kullanıcı adı 3-16 karakter olmalı; yalnızca harf, rakam ve alt çizgi içerebilir.",
        "unknown_user" => "Bu kullanıcı adıyla kayıtlı bir hesap bulunamadı.",
        "revoked" => "Bu hesabın erişimi iptal edilmiştir.",
        _ => "Lisans doğrulaması başarısız oldu. Lütfen daha sonra yeniden deneyin.",
    };
}
