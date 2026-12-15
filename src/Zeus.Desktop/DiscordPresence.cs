using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Zeus.Desktop;

/// <summary>
/// Discord "Playing" card (Rich Presence) over Discord's local IPC pipe. Nothing leaves the PC except
/// to the Discord app running on it; if Discord is closed, Zeus simply retries every 15 s.
/// The card's title and picture come from the Discord application below (Developer Portal):
/// its name is the title, its Rich Presence art asset "zeus" is the picture.
/// </summary>
internal sealed class DiscordPresence : IDisposable
{
    /// <summary>Application ID from discord.com/developers (public, not a secret). Empty: presence off.</summary>
    internal const string ApplicationId = "1579311336997920778";

    private readonly object gate = new();
    private readonly CancellationTokenSource stop = new();
    private readonly long startedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private readonly string version = typeof(DiscordPresence).Assembly.GetName().Version?.ToString(3) ?? "";
    private string details = "Proxy açık", state = "Oyun bekleniyor";
    private bool changed = true;

    public DiscordPresence()
    {
        if (ApplicationId.Length > 0) _ = Task.Run(RunAsync);
    }

    /// <summary>Sets the two text lines of the card (sent at the next moment the pipe is free).</summary>
    public void Show(string details, string state)
    {
        lock (gate)
        {
            if (this.details == details && this.state == state) return;
            this.details = details; this.state = state; changed = true;
        }
    }

    private async Task RunAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            try { await SessionAsync(); }
            catch (Exception error) when (error is IOException or TimeoutException or JsonException or InvalidOperationException or UnauthorizedAccessException) { }
            catch (OperationCanceledException) { return; }
            try { await Task.Delay(15000, stop.Token); } catch (OperationCanceledException) { return; }
        }
    }

    private async Task SessionAsync()
    {
        using var pipe = await OpenAsync() ?? throw new IOException("Discord açık değil.");
        await WriteAsync(pipe, 0, new { v = 1, client_id = ApplicationId });
        await ReadAsync(pipe); // READY (or an error that closes the pipe)
        lock (gate) changed = true;
        while (!stop.IsCancellationRequested && pipe.IsConnected)
        {
            string? d = null, s = null;
            lock (gate) if (changed) { d = details; s = state; changed = false; }
            if (d != null)
            {
                await WriteAsync(pipe, 1, new
                {
                    cmd = "SET_ACTIVITY", nonce = Guid.NewGuid().ToString(),
                    args = new
                    {
                        pid = Environment.ProcessId,
                        activity = new
                        {
                            details = d, state = s,
                            timestamps = new { start = startedAt },
                            assets = new { large_image = "zeus", large_text = $"Zeus Proxy v{version}" },
                        },
                    },
                });
                await ReadAsync(pipe);
            }
            await Task.Delay(1000, stop.Token);
        }
    }

    private static async Task<NamedPipeClientStream?> OpenAsync()
    {
        for (int i = 0; i < 10; i++)
        {
            var pipe = new NamedPipeClientStream(".", $"discord-ipc-{i}", PipeDirection.InOut, PipeOptions.Asynchronous);
            try { await pipe.ConnectAsync(300); return pipe; }
            catch (Exception error) when (error is TimeoutException or IOException or UnauthorizedAccessException) { pipe.Dispose(); }
        }
        return null;
    }

    private async Task WriteAsync(Stream pipe, int opcode, object body)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(body);
        byte[] frame = new byte[8 + json.Length];
        BitConverter.TryWriteBytes(frame.AsSpan(0, 4), opcode);
        BitConverter.TryWriteBytes(frame.AsSpan(4, 4), json.Length);
        json.CopyTo(frame, 8);
        await pipe.WriteAsync(frame, stop.Token);
        await pipe.FlushAsync(stop.Token);
    }

    private async Task<string> ReadAsync(Stream pipe)
    {
        byte[] head = new byte[8];
        await pipe.ReadExactlyAsync(head, stop.Token);
        int opcode = BitConverter.ToInt32(head, 0), length = BitConverter.ToInt32(head, 4);
        if (length < 0 || length > 1 << 20) throw new IOException("Discord yanıtı geçersiz.");
        byte[] body = new byte[length];
        await pipe.ReadExactlyAsync(body, stop.Token);
        if (opcode == 2) throw new IOException("Discord bağlantıyı kapattı."); // CLOSE
        return Encoding.UTF8.GetString(body);
    }

    public void Dispose() { stop.Cancel(); }
}
