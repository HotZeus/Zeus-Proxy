using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Zeus.Core;

namespace Zeus.Desktop;

/// <summary>
/// The /find network: the vends of every world a Zeus user enters are shared through the license server,
/// and /find asks it where an item is sold. Sent: the world name, vend places, items and prices, with the
/// license name and PC id (the server only accepts active licenses). Nothing else leaves the PC.
/// </summary>
internal static class VendNetwork
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    public static void Install(string username)
    {
        string machine = LicenseClient.MachineId();
        RelayEngine.UploadVends = async (world, vends) =>
        {
            var body = new { username, machine, world, vends = vends.Select(v => new[] { v.X, v.Y, v.Item, v.Price }).ToArray() };
            using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var response = await Http.PostAsync(LicenseConfig.Url + "/api/vends/upload", content);
        };
        RelayEngine.FindVends = async (item, sort) =>
        {
            using var content = new StringContent(JsonSerializer.Serialize(new { username, machine, item, sort }), Encoding.UTF8, "application/json");
            using var response = await Http.PostAsync(LicenseConfig.Url + "/api/vends/find", content);
            var answer = await response.Content.ReadFromJsonAsync<JsonElement>();
            if (answer.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("ok", out var ok) || !ok.GetBoolean()
                || !answer.TryGetProperty("vends", out var list) || list.ValueKind != JsonValueKind.Array) return null;
            return [.. list.EnumerateArray().Select(v => new VendRecord(v[0].GetString() ?? "", v[1].GetInt32(), v[2].GetInt32(), item, v[3].GetInt32(), v[4].GetInt64()))];
        };
    }
}
