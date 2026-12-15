using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Zeus.Core;

public sealed record PathMapView(long Id, string World, int Width, int Height, int PlayerX, int PlayerY, bool[] OpenTiles);

public sealed class RelayEngine : IAsyncDisposable
{
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private readonly ConcurrentQueue<string> commands = new();
    private readonly ConcurrentQueue<(long MapId, int X, int Y)> pathTargets = new();
    /// <summary>Work finished elsewhere (network answers) that must run on the session loop.</summary>
    private readonly ConcurrentQueue<Action> onLoop = new();
    private long lastMapId;
    private volatile bool pathZoomActive;
    /// <summary>True while path controls the game's zoom: the desktop app then hands wheel turns over
    /// the game window to Zeus instead of the game.</summary>
    public bool PathZoomActive => pathZoomActive;
    public event Action<PathMapView>? PathMapRequested;
    /// <summary>What happens in game, as short Turkish lines for the desktop console (never chat or login details).</summary>
    public event Action<ActivityKind, string>? Activity;
    private CancellationTokenSource? cancellation;
    private Task? worker;
    public Telemetry Telemetry { get; } = new();
    public bool Running => worker is { IsCompleted: false };
    /// <summary>Where /keep stores in-game settings (set by the desktop app; null keeps them in memory only).</summary>
    public static string? SettingsPath { get; set; }
    private static Task<ItemDatabase?>? itemsPreload;
    /// <summary>
    /// Reads items.dat in the background when Zeus starts. Reading it on the relay loop at the first world
    /// entry stopped packet forwarding for ~130 ms (a lag and a ping spike right after login).
    /// </summary>
    public static void PreloadItems() => itemsPreload ??= Task.Run(() =>
    {
        try { return ItemDatabase.Load(ItemsPath); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or OverflowException) { return null; }
    });
    /// <summary>The game's items.dat, read for /pathfinding (collision types).</summary>
    public static string ItemsPath { get; set; } = ItemDatabase.DefaultPath;
    /// <summary>Where a world map that could not be read is saved for diagnosis (local only).</summary>
    public static string? MapDumpDirectory { get; set; }
    /// <summary>True while Shift is held (set by the desktop app); Shift + click walks with /pathfinding.</summary>
    public static Func<bool>? IsShiftDown { get; set; }
    /// <summary>The /find network (set by the desktop app once signed in): reports a world's vends, and asks
    /// where an item is sold (null answer = the server could not be reached).</summary>
    public static Func<string, IReadOnlyList<(int X, int Y, int Item, int Price)>, Task>? UploadVends { get; set; }
    public static Func<int, string, Task<IReadOnlyList<VendRecord>?>>? FindVends { get; set; }
    /// <summary>Clicks and wheel turns inside the game window, from the desktop app's mouse hook.</summary>
    public static readonly ConcurrentQueue<MouseEvent> MouseEvents = new();
    /// <summary>The Zeus banner image for the /news panel, as the game resolves it ("interface/large/..."),
    /// set by the desktop app once it has written the image into the game's cache; null = no banner.</summary>
    public static string? NewsBanner { get; set; }
    /// <summary>The marker items added to the cached items.dat (see <see cref="ItemsPatch"/>), or null.</summary>
    public static ItemsPatch.Result? ItemsMarkers { get; set; }
    /// <summary>Whether the /news panel opens by itself after the first login (tests turn it off).</summary>
    public static bool NewsOnLogin { get; set; } = true;
    /// <summary>When the left / right mouse button was last pressed in the game window (Stopwatch ticks, set by the desktop app).</summary>
    public static long LeftClickAt, RightClickAt;
    /// <summary>Key and mouse chords pressed in the game window ("Ctrl+Q", "Mouse4"), from the desktop hooks.</summary>
    public static readonly ConcurrentQueue<string> HotkeyPresses = new();
    /// <summary>True while the desktop app watches the game window's mouse (path reads the cursor itself).</summary>
    public static bool MouseHookActive { get; set; }
    /// <summary>The game's current zoom value read from its memory by the desktop app (null while not located).</summary>
    public static Func<double?>? GameZoom { get; set; }
    /// <summary>Where locating the game's zoom stands, for the diagnostic log.</summary>
    public static Func<string>? GameZoomStatus { get; set; }
    /// <summary>How long a Shift click waits for the client's own report of the clicked tile.</summary>
    private const int ShiftWaitMs = 150;
    /// <summary>Clicks this close to the player are always reported exactly by the client (no clamping).</summary>
    private const int SafeReach = 2;
    /// <summary>SET_CHARACTER_STATE carries the build / punch range as 126 + tiles (bytes 6 and 7). The
    /// widest a byte allows is 129 tiles: a whole 100-wide world, end to end.</summary>
    private const byte RangeBase = 126, WideRange = byte.MaxValue - RangeBase;
    public async Task StartAsync(Profile profile)
    {
        await lifecycle.WaitAsync();
        try
        {
            if (Running) throw new InvalidOperationException("Proxy zaten çalışıyor.");
            profile.Validate();
            while (commands.TryDequeue(out _)) { }
            pathTargets.Clear();
            MouseEvents.Clear();
            cancellation?.Dispose(); cancellation = new();
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Telemetry.Reset();
            worker = Task.Run(() => RunAsync(profile, ready, cancellation.Token));
            await ready.Task;
        }
        finally { lifecycle.Release(); }
    }
    public async Task StopAsync()
    {
        await lifecycle.WaitAsync();
        try
        {
            cancellation?.Cancel();
            if (worker != null) await worker;
        }
        finally { lifecycle.Release(); }
    }
    public bool QueueCommand(string text)
    {
        if (!Running || text.Length > 128 || commands.Count >= 32) return false;
        commands.Enqueue(text); return true;
    }
    public bool QueuePathTarget(long mapId, int x, int y)
    {
        if (!Running || pathTargets.Count >= 8) return false;
        pathTargets.Enqueue((mapId, x, y));
        return true;
    }
    public static async Task<string> ResolveAsync(string hostname, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var addresses = await Dns.GetHostAddressesAsync(hostname, timeout.Token);
        return addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)?.ToString()
            ?? throw new IOException("Sunucunun IPv4 adresi bulunamadı.");
    }
    [System.Runtime.InteropServices.DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint period);
    [System.Runtime.InteropServices.DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint period);

    private async Task RunAsync(Profile profile, TaskCompletionSource ready, CancellationToken token)
    {
        // The relay loop waits 2 ms between rounds, but Windows rounds such waits up to its 15.6 ms
        // timer tick: every packet (a roulette result too) reached the game up to 15 ms late.
        // A 1 ms timer while Zeus relays keeps the round near 2 ms.
        bool fineTimer = OperatingSystem.IsWindows() && timeBeginPeriod(1) == 0;
        try { await RelayAsync(profile, ready, token); }
        finally { if (fineTimer) timeEndPeriod(1); }
    }

    private async Task RelayAsync(Profile profile, TaskCompletionSource ready, CancellationToken token)
    {
        NativeHost? local = null, upstream = null;
        Socks5UdpBridge? socksBridge = null;
        BootstrapServer? bootstrap = null;
        var pending = new Queue<NativeEvent>();
        var discoveredEndpoints = new ConcurrentQueue<Profile>();
        int pendingBytes = 0;
        string initialIp = "", targetIp = "", world = "—", previousWorld = "", lastWorld = "", position = "—";
        ushort targetPort = (ushort)profile.ServerPort;
        bool redirecting = false;
        var players = new HashSet<int>();
        long connectingAt = 0, redirectAt = 0;
        bool notedLocalDatagrams = false;
        long lastUpstreamAt = 0; uint lastUpstreamRtt = 0;
        // Session-wide toggles survive server/world transitions inside this run.
        var kept = GameSettings.Load(SettingsPath);
        bool remeMode = kept.Reme, qqMode = kept.Qq, pingTag = kept.PingTag, antiGravity = kept.AntiGravity, pathMode = kept.Path;
        bool gateView = kept.Gates;
        // Mod detect (as in Kulo): warns when a moderator joins (hidden OnNameChanged or visible OnSpawn) and optionally bans everyone / exits world.
        bool modDetect = kept.ModDetect, modExitWorld = kept.ModExitWorld, modBanAll = kept.ModBanAll, modUnaccess = kept.ModUnaccess, modTracker = kept.ModTracker;
        long suppressUnaccessUntil = 0;
        var detectedMods = new HashSet<int>();
        var onlineMods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool onlineModsPrimed = false;
        long silentModsAskedUntil = 0, nextModPollAt = 0;
        // Wrench mode: wrenching a player does the chosen action at once (no profile window).
        bool wrenchMode = kept.Wrench;
        string wrenchLeft = WrenchChoice(kept.WrenchLeft, "pull"), wrenchRight = WrenchChoice(kept.WrenchRight, "kick");
        long suppressPopupUntil = 0;
        // /find: teleport to the vend after the warp, the last list shown, worlds reported lately.
        bool findTeleport = kept.FindTeleport;
        string findSort = kept.FindSort is "recent" or "expensive" ? kept.FindSort : "cheap";
        string findQuery = ""; List<VendRecord> shownVends = [];
        // The whole answer for the chosen item, shown 15 per page.
        (int Item, string Name, List<VendRecord> All, int Page) vendPages = (0, "", [], 0);
        const int VendsPerPage = 15;
        (string World, int X, int Y, long Until)? pendingVend = null;
        var reportedAt = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        // The settled ping (kept across server switches) and when the current server link came up.
        uint steadyRtt = 0; long upstreamSince = 0, handshakeStarted = 0;
        Thread? relayThread = null;
        (uint Interval, uint Acceleration, uint Deceleration)? forwardedThrottle = null;
        long linkReportAt = Environment.TickCount64;
        // /daw, /cd, /dd: a running lock drop. Each step asks the server's drop window for the amount
        // owned (the window itself is never shown), then answers it, breaks a lock or moves on.
        // Pending drop windows, in the order they were asked. The server answers in that order on one
        // reliable channel, so when a later window arrives every earlier one still pending was never
        // coming: the player has none of that item.
        var dropQueries = new Dictionary<int, (Action<int> Answer, long Deadline, long Order)>();
        long dropOrder = 0;
        var suppressDropWindow = new Dictionary<int, long>();
        // The game refused to open drop windows (standing in front of a block, ...): it shows its own
        // warning, so Zeus says nothing at all for that command.
        bool dropRefused = false;
        var playerNames = new Dictionary<int, string>();
        // /logs: drops, pickups and spins of every player in every world visited this session.
        var worldLog = new WorldLog();
        long spawnQuietUntil = 0;
        bool dropBusy = false;
 // /gates: toggle gates painted green (open) / red (closed), on this client only
        byte[]? lastCharacterState = null; // the server's latest SET_CHARACTER_STATE for the local player
        // While Shift is held in path mode the client is shown a wide build/punch range, so it reports
        // the exact tile under the cursor for a click anywhere on screen; the real range comes back on release.
        bool reachShown = false; (long Map, int X, int Y, double At) lastReachClick = (0, -1, -1, 0);
        // Path sets the game's zoom itself, so the camera model knows the scale of every level and maps
        // a click in the game window to a tile by arithmetic alone. Learned values persist (camera.json).
        string? cameraPath = SettingsPath == null ? null : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(SettingsPath))!, "camera.json");
        var camera = new CameraModel(CameraMemory.Load(cameraPath));
        camera.Learned += memory =>
        {
            if (cameraPath != null) memory.Save(cameraPath);
            Telemetry.Log($"Path: kamera öğrenildi (seviye 0 ölçeği {memory.Scale0:0.00}, seviye katsayısı {memory.StepFactor:0.0000}, kayma {memory.OffsetX:0.00},{memory.OffsetY:0.00}).", "TANI");
        };
        int zoomLevel = 0; double wheelRemainder = 0;
        MouseEvent? pendingClick = null; double pendingClickAt = 0, cameraSettlesAt = 0;
        double pendingPlayerX = 0, pendingPlayerY = 0;
        // Targets the client itself reported for a click (tile change, or the punch target in a
        // state packet), with the time they arrived. A Shift click waits briefly for one of these.
        var reportedTargets = new List<(double At, int X, int Y)>();
        MouseEvent? pendingShift = null; double pendingShiftAt = 0, pendingShiftPlayerX = 0, pendingShiftPlayerY = 0;
        float pendingShiftVelX = 0, pendingShiftVelY = 0;
        double? pendingShiftZoom = null, pendingClickZoom = null; // the game's zoom at the moment of the click
        double suppressTileUntil = 0;
        // Millisecond clock with sub-millisecond resolution (TickCount64 ticks only every ~15 ms).
        static double Now() => System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        float posX = 0, posY = 0, velX = 0, velY = 0; double lastMovePacketAt = 0; // local player position and velocity in pixels
        double walkLockUntil = 0; float walkLockX = 0, walkLockY = 0;
        WorldMap? map = null; uint userId = 0;
        // The player's locks from the login inventory, shown once with the user id on entering a world.
        Dictionary<int, int>? inventory = null; bool accountShown = false, newsShown = false;
        string lockOwner = ""; // owner of the current world's lock (from the entry message)

        long mapId = 0, mouseWindow = 0;
        int mouseWidth = 0, mouseHeight = 0;
        bool positionKnown = false;
        ItemDatabase? itemDb = null; string itemDbError = ""; DateTime itemDbStamp = default;
        ItemDatabase? Items()
        {
            try
            {
                var stamp = File.GetLastWriteTimeUtc(ItemsPath);
                if (itemDb != null && stamp == itemDbStamp) return itemDb;
                // The copy read in the background at start (unless the game updated the file since).
                var preloaded = itemDb == null && itemsPreload is { IsCompleted: true } done ? done.Result : null;
                itemDb = preloaded != null && File.GetLastWriteTimeUtc(ItemsPath) == stamp && preloaded.Items.Count > 0 && itemDbStamp == default
                    ? preloaded : ItemDatabase.Load(ItemsPath);
                itemDbStamp = stamp; itemDbError = "";
                Telemetry.Log($"items.dat okundu: sürüm {itemDb.Version}, {itemDb.Items.Count} eşya.", "TANI");
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or OverflowException)
            {
                if (itemDbError != error.Message) Telemetry.Log("items.dat okunamadı: " + error.Message, "TANI");
                itemDb = null; itemDbError = error.Message;
            }
            return itemDb;
        }
        var timers = new List<(long At, Action Run)>(); // delayed actions, run on the session loop
        void Later(int milliseconds, Action run) => timers.Add((Environment.TickCount64 + milliseconds, run));
        var seenFunctions = new HashSet<string>(); // names only, for the diagnostic log
        int localNetId = 0; string localName = "", shownTag = ""; long tagCheckedAt = 0;
        string LogName(int netId) => netId == localNetId && localName.Length > 0 ? GameFeatures.Plain(localName) : playerNames.GetValueOrDefault(netId, "");
        bool welcomed = false; // once per login, not per server/world transition
        // "SERVER OVERLOADED": the game's login packets of this connection (memory only, never logged) are
        // sent again on a fresh server link until the server lets the player in; the game stays connected.
        var loginReplay = new List<(byte[] Data, int Channel, int Flags)>();
        int overloadTries = 0; long overloadRetryAt = 0;
        long modsAskedUntil = 0; // /mods: the game's own answer is expected until then
        // /autoaccess: lock access offered to the player is accepted at once; the windows it opens stay hidden.
        bool autoAccess = kept.AutoAccess; long accessWindowsUntil = 0;
        // Right-click wrench on a Telephone: 100 Diamond Locks -> 1 Blue Gem Lock (Sales-Man 53785), its
        // windows answered and hidden. Stage: 0 idle, 1 phone asked, 2 dialled, 3 bought.
        // One click converts every 100 DL in the inventory: after each purchase the saved wrench packet is sent
        // again (as if clicked again) until phoneCalls are done. A click while a call runs is swallowed.
        int phoneStage = 0; long phoneUntil = 0;
        byte[]? phoneClick = null; int phoneClickChannel = 0, phoneClickFlags = 0, phoneCalls = 0, phoneDone = 0;
        const int PhoneStepTimeout = 8000; // per window: the server can be slow under load
        // Last roulette number next to each player's name (local view only); /me mode.
        bool spinMark = kept.SpinMark, meMode = kept.MeMode;
        // /host: the two players' spots (tiles, in hostWorld), the locks the host collected since the
        // last game ended (in WL), and the tax taken from the winner's payout.
        (int X, int Y)? hostPos1 = null, hostPos2 = null; string hostWorld = ""; long hostPot = 0;
        bool markersActive = false; // this login's client kept the patched items.dat (its hash was swapped)
        int hostTax = Math.Clamp(kept.HostTax, 0, 50);
        Translator.Language = kept.Language;
        // Fast Drop: a drop the player starts is answered with the whole stack; its window never shows.
        bool fastDrop = kept.FastDrop;
        var userDrops = new Dictionary<int, long>();
        // Hotkeys: any key or mouse chord runs a Zeus or game command. (0.3.51 saved F1-F8 as a list.)
        var hotkeys = new Dictionary<string, string>(kept.Bindings ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
        if (kept.Bindings == null && kept.Hotkeys != null)
            for (int i = 0; i < kept.Hotkeys.Length && i < 8; i++)
                if (kept.Hotkeys[i] is { Length: > 0 } legacy) hotkeys["F" + (i + 1)] = legacy;
        long hotkeyCaptureUntil = 0; // after "Yeni kısayol": the next chord pressed is the one being set
        var shownHotkeys = new List<string>();
        var lastSpin = new Dictionary<int, (int Number, char Color)>();
        var rawNames = new Dictionary<int, string>();
        string SpinMarkOf(int netId) => spinMark && lastSpin.TryGetValue(netId, out var s) ? $" `{s.Color}[{s.Number}]``" : "";
        const int OverloadMaxTries = 60, OverloadDelayMs = 2500;
        async Task ConnectUpstreamAsync()
        {
            upstream?.Dispose();
            upstream = new NativeHost(outgoingPrefix: profile.UbisoftEnvelope, bindAddress: "0.0.0.0");
            if (profile.UseSocks5)
            {
                if (socksBridge == null || !socksBridge.Active)
                {
                    socksBridge?.Dispose();
                    socksBridge = new Socks5UdpBridge(profile.Socks5Host, (ushort)profile.Socks5Port, profile.Socks5User, profile.Socks5Pass);
                    await socksBridge.StartAsync(targetIp, targetPort, token);
                }
                else socksBridge.UpdateTarget(targetIp, targetPort);
                upstream.Connect("127.0.0.1", (ushort)socksBridge.LocalPort);
            }
            else upstream.Connect(targetIp, targetPort);
            handshakeStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            connectingAt = Environment.TickCount64;
        }
        int notedFormat = 0;
        try
        {
            initialIp = targetIp = await ResolveAsync(profile.ServerHost, token);
            if (IPAddress.IsLoopback(IPAddress.Parse(initialIp)) && targetPort == profile.LocalPort)
                throw new IOException("Hedef sunucu yerel proxy portuna işaret ediyor.");
            local = new NativeHost((ushort)profile.LocalPort, detectIncomingPrefix: true);
            if (profile.EnableBootstrap)
            {
                bootstrap = new BootstrapServer(() => Telemetry.Log("İstemci yerel server_data bilgisini aldı."), message => Telemetry.Log(message, "TANI"), discoveredEndpoints.Enqueue);
                await bootstrap.StartAsync(profile, token);
            }
            if (profile.UseSocks5)
            {
                socksBridge = new Socks5UdpBridge(profile.Socks5Host, (ushort)profile.Socks5Port, profile.Socks5User, profile.Socks5Pass);
                await socksBridge.StartAsync(initialIp, targetPort, token);
                Telemetry.Log($"SOCKS5 UDP tüneli aktif: {profile.Socks5Host}:{profile.Socks5Port}");
            }
            Telemetry.State("İstemci bekleniyor", $"{profile.ServerHost}:{targetPort}");
            Telemetry.Log($"Zeus dinliyor · 127.0.0.1:{profile.LocalPort} · {(profile.UbisoftEnvelope ? "Ubisoft zarfı" : "Klasik ENet")}");
            ready.TrySetResult();
            while (!token.IsCancellationRequested)
            {
                while (discoveredEndpoints.TryDequeue(out var discovered))
                {
                    string discoveredIp = await ResolveAsync(discovered.ServerHost, token);
                    if (IPAddress.IsLoopback(IPAddress.Parse(discoveredIp)) && discovered.ServerPort == profile.LocalPort)
                        throw new IOException("Keşif yanıtı yerel bağlantı döngüsü oluşturuyor.");
                    profile = discovered;
                    if (redirecting)
                    {
                        upstream?.Dispose(); upstream = null;
                        local.Reset(); pending.Clear(); pendingBytes = 0;
                        Telemetry.Log("Yeni giriş isteği alındı; önceki dünya geçişi temizlendi.");
                    }
                    redirecting = false;
                    initialIp = targetIp = discoveredIp;
                    targetPort = (ushort)discovered.ServerPort;
                    Telemetry.State("İstemci bekleniyor", $"{targetIp}:{targetPort}");
                    Telemetry.Log("İstemcinin sürüm/protokol isteğiyle güncel resmî hedef alındı.");
                }
                // All native transport operations belong to this single serialized loop.
                for (int batch = 0; batch < 64; batch++)
                {
                    var e = local.Poll();
                    if (e == null) break;
                    if (e.Type == 1)
                    {
                        await ConnectUpstreamAsync();
                        loginReplay.Clear(); overloadTries = 0; overloadRetryAt = 0;
                        redirecting = false;
                        pending.Clear(); pendingBytes = 0; players.Clear(); world = position = "—";
                        localNetId = 0; shownTag = "";
                        ClearPathWorld();
                        Telemetry.State("Sunucuya bağlanıyor", $"{targetIp}:{targetPort}");
                        Telemetry.Log("Yerel istemci bağlandı.");
                    }
                    else if (e.Type == 2)
                    {
                        loginReplay.Clear(); overloadRetryAt = 0;
                        upstream?.Dispose(); upstream = null; pending.Clear(); pendingBytes = 0;
                        players.Clear(); world = position = "—";
                        modsAskedUntil = 0;
                        ClearPathWorld();
                        if (!redirecting) { targetIp = initialIp; targetPort = (ushort)profile.ServerPort; welcomed = false; }
                        else redirectAt = Environment.TickCount64;
                        Telemetry.State("İstemci bekleniyor");
                        Telemetry.Log(redirecting ? "Sunucu geçişi için yeniden bağlantı bekleniyor." : "İstemci ayrıldı.");
                    }
                    else if (e.Type == 3)
                    {
                        DrainMouse();
                        Telemetry.Packet(true, e.Data, e.Channel);
                        if (!Valid(e.Data)) { Telemetry.Drop(); continue; }
                        if (profile.EnableCommands && Protocol.Type(e.Data) is 2 or 3 && InterceptText(e.Data)) continue;
                        if (Protocol.Type(e.Data) == 4 && e.Data.Length >= 60 && ReachClick(e.Data)) continue;
                        if (Protocol.Type(e.Data) == 4 && e.Data.Length >= 60 && e.Data[4] == 0) NoteStateTarget(e.Data);
                        if (Protocol.Type(e.Data) == 4 && e.Data.Length >= 60 && e.Data[4] == 3 && map != null
                            && BinaryPrimitives.ReadInt32LittleEndian(e.Data.AsSpan(24)) == 32
                            && map.Inside(BinaryPrimitives.ReadInt32LittleEndian(e.Data.AsSpan(48)), BinaryPrimitives.ReadInt32LittleEndian(e.Data.AsSpan(52)))
                            && map.Tiles[BinaryPrimitives.ReadInt32LittleEndian(e.Data.AsSpan(52)) * map.Width + BinaryPrimitives.ReadInt32LittleEndian(e.Data.AsSpan(48))].Foreground == GameFeatures.Telephone
                            && RightClickAt > LeftClickAt && (System.Diagnostics.Stopwatch.GetTimestamp() - RightClickAt) * 1000 / System.Diagnostics.Stopwatch.Frequency < 1500)
                        {
                            // A right-click wrench on a Telephone: the game opens the phone, Zeus does the call. No check
                            // against Zeus's own lock count first: it drifted (drops, pickups, breaks) and refused calls
                            // that would have worked; when the locks really fall short, the game's own window says so.
                            if (phoneStage > 0 && Environment.TickCount64 < phoneUntil)
                            {
                                // A second click mid-call opened a second phone window that broke the steps.
                                Telemetry.Log($"Telefon: arama sürüyor (adım {phoneStage}), yeni tık yok sayıldı.", "TANI");
                                continue;
                            }
                            // A stack holds at most 200 DL, so at most two calls; unknown inventory: try both.
                            int? dl = inventory?.GetValueOrDefault(GameFeatures.DiamondLock);
                            phoneCalls = dl is { } known ? Math.Clamp(known / 100, 1, 2) : 2; phoneDone = 0;
                            phoneClick = e.Data.ToArray(); phoneClickChannel = e.Channel; phoneClickFlags = e.Flags;
                            phoneStage = 1; phoneUntil = Environment.TickCount64 + PhoneStepTimeout;
                            Telemetry.Log($"Telefon: çevirme başladı ({dl} DL, {phoneCalls} arama).", "TANI");
                        }
                        if (Protocol.Type(e.Data) == 4 && e.Data.Length >= 60 && e.Data[4] == 3)
                        {
                            NoteTarget(e.Data, tileRequest: true);
                            if (pathMode && InterceptClick()) continue;
                        }
                        Observe(e.Data, true);
                        if (!welcomed && loginReplay.Count < 8) loginReplay.Add((e.Data.ToArray(), e.Channel, e.Flags));
                        if (upstream == null && overloadRetryAt > 0)
                        { if (pending.Count < 256) { pending.Enqueue(e); pendingBytes += e.Data.Length; } continue; }
                        if (upstream?.Connected == true) upstream.Send(e.Data, e.Channel, e.Flags);
                        else if (upstream != null && pending.Count < 256 && pendingBytes + e.Data.Length <= 4 * 1024 * 1024)
                        { pending.Enqueue(e); pendingBytes += e.Data.Length; }
                        else { Telemetry.Drop(); ResetSession("Bağlantı kuyruğu doldu; istemci yeniden bağlanmalı."); }
                    }
                }
                for (int batch = 0; upstream != null && batch < 64; batch++)
                {
                    var e = upstream.Poll();
                    if (e == null) break;
                    if (e.Type == 3) lastUpstreamAt = Environment.TickCount64;
                    if (e.Type == 1)
                    {
                        Telemetry.State("Bağlı"); Telemetry.Log("Uzak sunucuyla bağlantı kuruldu.");
                        // A new link (the game switches servers several times at login): its ping starts from
                        // the handshake just measured, a real round trip, instead of ENet's 500 ms guess.
                        uint handshake = (uint)Math.Clamp(System.Diagnostics.Stopwatch.GetElapsedTime(handshakeStarted).TotalMilliseconds, 1, 2000);
                        upstream.SeedRtt(handshake);
                        if (steadyRtt == 0) steadyRtt = handshake;
                        Telemetry.Log($"Sunucu bağlantısı {handshake} ms'de kuruldu.", "TANI");
                        upstreamSince = Environment.TickCount64;
                        forwardedThrottle = null;
                        while (pending.TryDequeue(out var queued)) upstream.Send(queued.Data, queued.Channel, queued.Flags);
                        pendingBytes = 0;
                    }
                    else if (e.Type == 2)
                    {
                        // Diagnostic: a long silence before the drop means the link timed out; a short one, the server closed it.
                        Telemetry.Log($"Sunucu bağlantısı koptu: son sunucu paketi {(lastUpstreamAt == 0 ? "-" : ((Environment.TickCount64 - lastUpstreamAt) / 1000.0).ToString("0.0") + " sn")} önce, son ping {lastUpstreamRtt} ms.", "TANI");
                        if (!redirecting) ResetSession("Uzak sunucu bağlantıyı kapattı.");
                        else { upstream.Dispose(); upstream = null; }
                        break;
                    }
                    else if (e.Type == 3 && local.Connected)
                    {
                        Telemetry.Packet(false, e.Data, e.Channel);
                        if (!Valid(e.Data)) { Telemetry.Drop(); continue; }
                        byte[] forwarded = e.Data;
                        if (Protocol.TryRedirect(e.Data, (ushort)profile.LocalPort, out var rewritten, out var host, out var port))
                        {
                            string ip = await ResolveAsync(host, token);
                            if (IPAddress.IsLoopback(IPAddress.Parse(ip)) && port == profile.LocalPort)
                                throw new IOException("Sunucu yönlendirmesi bağlantı döngüsü oluşturuyor.");
                            targetIp = ip; targetPort = port; forwarded = rewritten;
                            redirecting = true; redirectAt = Environment.TickCount64;
                            ClearPathWorld();
                            Telemetry.Log("Sunucu geçişi alındı; erişim bilgileri bellekte korunuyor.");
                        }
                        if (Protocol.Type(forwarded) == 4 && forwarded.Length > 4 && forwarded[4] == 1)
                        {
                            string? function = GameFeatures.FunctionName(forwarded);
                            if (function == "OnConsoleMessage" && autoAccess && upstream?.Connected == true && localNetId != 0
                                && GameFeatures.ReadAccessOffer(Protocol.ReadVariants(forwarded)?.FirstOrDefault(v => v.Index == 1)?.Text ?? "") is { } offer)
                            {
                                // Like accepting by hand, in one burst: wrench yourself, "accept access" on your own
                                // profile, then confirm. The game handles them in order.
                                upstream.Send(Protocol.TextPacket(2, $"action|wrench\n|netid|{localNetId}"));
                                upstream.Send(Protocol.TextPacket(2, $"action|dialog_return\ndialog_name|popup\nnetID|{localNetId}|\nbuttonClicked|acceptlock\n"));
                                upstream.Send(Protocol.TextPacket(2, "action|dialog_return\ndialog_name|acceptaccess\n"));
                                accessWindowsUntil = Environment.TickCount64 + 4000;
                                Later(300, () => Reply("`2Erişim otomatik kabul edildi. `o" + T(offer)));
                                Telemetry.Log("Oto erişim: kilit erişimi kabul edildi.");
                            }
                            // Silent /mods poll for ModTracker: read the list and hide the spam from chat.
                            if (function == "OnConsoleMessage" && silentModsAskedUntil != 0 && Environment.TickCount64 <= silentModsAskedUntil
                                && GameFeatures.ReadModsOnline(Protocol.ReadVariants(forwarded)?.FirstOrDefault(v => v.Index == 1)?.Text ?? "") is { } polledMods)
                            {
                                silentModsAskedUntil = 0;
                                HandleOnlineModsSnapshot(polledMods);
                                Observe(e.Data, false);
                                continue;
                            }
                            // Global moderator/nuke/world broadcast -> show on screen when ModTracker is active.
                            if (function == "OnConsoleMessage" && modTracker
                                && GameFeatures.TryModBroadcast(Protocol.ReadVariants(forwarded)?.FirstOrDefault(v => v.Index == 1)?.Text ?? "", out string modBroadcast)
                                && local?.Connected == true)
                                local.Send(GameFeatures.TextOverlayPacket(modBroadcast));
                            // The game answered /mods itself (visible mods): its own line is shown, Zeus adds nothing.
                            if (function == "OnConsoleMessage" && modsAskedUntil != 0
                                && GameFeatures.ReadModsOnline(Protocol.ReadVariants(forwarded)?.FirstOrDefault(v => v.Index == 1)?.Text ?? "") != null)
                                modsAskedUntil = 0;
                            if (function == "OnConsoleMessage" && !welcomed && loginReplay.Count > 0
                                && GameFeatures.IsServerOverloaded(Protocol.ReadVariants(forwarded)?.FirstOrDefault(v => v.Index == 1)?.Text ?? ""))
                            {
                                if (++overloadTries <= OverloadMaxTries)
                                {
                                    // Not shown to the game: Zeus says it is trying again and keeps the game waiting.
                                    Reply($"`4Sunucu dolu. `oZeus tekrar deniyor `w({overloadTries}/{OverloadMaxTries})`o...");
                                    Telemetry.Log($"Sunucu dolu; giriş {OverloadDelayMs / 1000.0:0.#} sn sonra yeniden denenecek ({overloadTries}/{OverloadMaxTries}).");
                                    upstream?.Dispose(); upstream = null;
                                    pending.Clear(); pendingBytes = 0;
                                    overloadRetryAt = Environment.TickCount64 + OverloadDelayMs;
                                    break;
                                }
                                Reply("`4Sunucu hâlâ dolu. `oBağlantı denemeleri durduruldu; lütfen daha sonra tekrar giriş yapın.");
                                overloadRetryAt = 0;
                            }
                            if (function != null && seenFunctions.Count < 512 && seenFunctions.Add(function))
                                Telemetry.Log($"Sunucu işlevi: {function}", "TANI");
                            if (function == "OnDialogRequest")
                            {
                                // Dialog name only (e.g. a tutorial window), never its contents.
                                string dialog = Protocol.ReadVariants(forwarded)?.FirstOrDefault(v => v.Index == 1)?.Text ?? "";
                                int end = dialog.LastIndexOf("end_dialog|", StringComparison.Ordinal);
                                string dialogName = end < 0 ? "?" : dialog[(end + 11)..].Split('|', 2)[0];
                                if (seenFunctions.Count < 512 && seenFunctions.Add("dialog:" + dialogName))
                                    Telemetry.Log($"Sunucu penceresi: {(dialogName.Length > 40 ? dialogName[..40] : dialogName)}", "TANI");
                            }
                            if (function == "OnTextOverlay" && dropQueries.Count > 0
                                && Protocol.ReadVariants(forwarded)?.FirstOrDefault(v => v.Index == 1)?.Text is { } overlay
                                && (overlay.Contains("drop", StringComparison.OrdinalIgnoreCase) || overlay.Contains("open space", StringComparison.OrdinalIgnoreCase)
                                    || overlay.Contains("emptier", StringComparison.OrdinalIgnoreCase)))
                                dropRefused = true;
                            if (function == "OnDialogRequest" && suppressDropWindow.Count > 0
                                && GameFeatures.ReadDropDialog(Protocol.ReadVariants(forwarded)?.FirstOrDefault(v => v.Index == 1)?.Text ?? "") is { } answered
                                && suppressDropWindow.TryGetValue(answered.Item, out long until) && Environment.TickCount64 < until)
                            {
                                suppressDropWindow.Remove(answered.Item);
                                Observe(e.Data, false);
                                continue;
                            }
                            if (function == "OnDialogRequest" && dropQueries.Count > 0
                                && GameFeatures.ReadDropDialog(Protocol.ReadVariants(forwarded)?.FirstOrDefault(v => v.Index == 1)?.Text ?? "") is { } drop
                                && dropQueries.Remove(drop.Item, out var query))
                            {
                                Observe(e.Data, false);
                                foreach (var earlier in dropQueries.Where(q => q.Value.Order < query.Order).OrderBy(q => q.Value.Order).ToList())
                                { dropQueries.Remove(earlier.Key); earlier.Value.Answer(0); }
                                query.Answer(drop.Owned);
                                continue;
                            }
                            if (function == "OnDialogRequest" && fastDrop && userDrops.Count > 0
                                && GameFeatures.ReadDropDialog(Protocol.ReadVariants(forwarded)?.FirstOrDefault(v => v.Index == 1)?.Text ?? "") is { } quick
                                && userDrops.Remove(quick.Item, out long quickUntil) && Environment.TickCount64 < quickUntil && quick.Owned > 0)
                            {
                                Observe(e.Data, false);
                                upstream?.Send(GameFeatures.DropAnswer(quick.Item, quick.Owned));
                                Activity?.Invoke(ActivityKind.Good, $"Bırakıldı: {quick.Owned} {Items()?[quick.Item]?.Name ?? "eşya " + quick.Item}");
                                continue;
                            }
                            if (function == "OnDialogRequest" && NewsOnLogin && !newsShown
                                && (Protocol.ReadVariants(forwarded)?.FirstOrDefault(v => v.Index == 1)?.Text ?? "") is { } gazette
                                && (gazette.Contains("end_dialog|gazette", StringComparison.Ordinal) || gazette.Contains("Growtopia Gazette", StringComparison.Ordinal)))
                            {
                                // The game's own news window at login: Zeus's /news is shown in its place.
                                newsShown = true;
                                Observe(e.Data, false);
                                ShowNews();
                                continue;
                            }
                            if (function == "OnDialogRequest" && phoneStage > 0 && Environment.TickCount64 < phoneUntil
                                && Protocol.ReadVariants(forwarded)?.FirstOrDefault(v => v.Index == 1)?.Text is { } phone && PhoneStep(phone))
                            { Observe(e.Data, false); continue; }
                            if (function == "OnDialogRequest" && Environment.TickCount64 < accessWindowsUntil
                                && (Protocol.ReadVariants(forwarded)?.FirstOrDefault(v => v.Index == 1)?.Text ?? "") is { } accessWindow
                                && (accessWindow.Contains("end_dialog|popup", StringComparison.Ordinal) || accessWindow.Contains("end_dialog|acceptaccess", StringComparison.Ordinal)))
                            {
                                if (accessWindow.Contains("end_dialog|acceptaccess", StringComparison.Ordinal)) accessWindowsUntil = 0;
                                Observe(e.Data, false);
                                continue;
                            }
                            if (function == "OnDialogRequest" && Environment.TickCount64 < suppressUnaccessUntil
                                && (Protocol.ReadVariants(forwarded)?.FirstOrDefault(v => v.Index == 1)?.Text ?? "").Contains("end_dialog|unaccess", StringComparison.Ordinal))
                            {
                                suppressUnaccessUntil = 0;
                                Observe(e.Data, false);
                                continue;
                            }
                            if (function == "OnDialogRequest" && Environment.TickCount64 < suppressPopupUntil
                                && (Protocol.ReadVariants(forwarded)?.FirstOrDefault(v => v.Index == 1)?.Text ?? "").Contains("end_dialog|popup", StringComparison.Ordinal))
                            {
                                // The profile window of a player that wrench mode already acted on.
                                suppressPopupUntil = 0;
                                Observe(e.Data, false);
                                continue;
                            }
                            if (GameFeatures.IsTutorial(forwarded, function))
                            {
                                Telemetry.Log($"Tutorial paketi engellendi: {function}", "TANI");
                                Observe(e.Data, false);
                                continue;
                            }
                            if (GameFeatures.IsLevelBreakWarning(forwarded, function))
                            {
                                Observe(e.Data, false);
                                continue;
                            }
                            forwarded = RewriteIncoming(forwarded);
                            if (function == "OnConsoleMessage") forwarded = GameFeatures.TagConsoleMessage(forwarded);
                        }
                        else forwarded = GameFeatures.TagLogText(forwarded);
                        if (Protocol.Type(forwarded) == 4 && forwarded.Length >= 60 && forwarded[4] == 20 && localNetId != 0
                            && BinaryPrimitives.ReadInt32LittleEndian(forwarded.AsSpan(8)) == localNetId)
                        {
                            if (lastCharacterState == null)
                                Telemetry.Log($"Sunucunun karakter durumu alındı: inşa menzili {forwarded[6]}, vuruş menzili {forwarded[7]}.", "TANI");
                            lastCharacterState = forwarded.ToArray();
                            if (reachShown) forwarded = WideReach(forwarded);
                        }
                        Observe(e.Data, false);
                        if (gateView && map != null && Protocol.Type(forwarded) == 4 && forwarded.Length > 60 && forwarded[4] == 4 && forwarded.Length == e.Data.Length)
                            forwarded = map.PaintGatesIn(forwarded, userId, GameFeatures.PaintGreen, GameFeatures.PaintRed, GameFeatures.PaintMask);
                        if (GameFeatures.IsLogonAccepted(forwarded)) forwarded = SwapItemsHash(forwarded);
                        local.Send(forwarded, e.Channel, e.Flags);
                        if (!welcomed && GameFeatures.IsLogonAccepted(e.Data))
                        {
                            welcomed = true; accountShown = false; newsShown = false;
                            string version = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "";
                            Reply($"`2Proxy bağlantısı başarıyla kuruldu! `wZeus Proxy v{version} `oaktif ve çalışıyor.");
                            Reply("`oKomutlar ve bilgiler için `w/proxy`o, özellik ayarları için `w/options `oyazın.");
                            // Zeus's news replaces the game's gazette, which the game sends with the first world
                            // after login (seen live: 16-35 s after this welcome); if it sends none, the news opens
                            // a moment after that first world instead (see LoadMap).
                        }
                    }
                }
                if (overloadRetryAt > 0 && Environment.TickCount64 >= overloadRetryAt)
                {
                    overloadRetryAt = 0;
                    if (local.Connected && upstream == null)
                    {
                        await ConnectUpstreamAsync();
                        // Sent the moment the new link is up (the connect handler flushes the queue).
                        var later = pending.ToArray(); pending.Clear(); pendingBytes = 0;
                        foreach (var (data, channel, flags) in loginReplay) { pending.Enqueue(new NativeEvent(3, data, channel, flags)); pendingBytes += data.Length; }
                        foreach (var queued in later) { pending.Enqueue(queued); pendingBytes += queued.Data.Length; }
                        Telemetry.State("Sunucuya bağlanıyor", $"{targetIp}:{targetPort}");
                    }
                }
                if (redirecting && Environment.TickCount64 - redirectAt > 30000) ResetSession("Sunucu geçişi zaman aşımına uğradı; yerel bağlantı yeniden hazırlandı.");
                if (upstream != null && !upstream.Connected && !redirecting && Environment.TickCount64 - connectingAt > 10000)
                    ResetSession("Sunucuya 10 saniye içinde ulaşılamadı. Adresi, portu ve ENet modunu kontrol edin.");
                for (int i = 0; i < 8 && commands.TryDequeue(out string? command); i++) HandleCommand(command);
                DrainMouse();
                for (int i = 0; i < 4 && HotkeyPresses.TryDequeue(out string? key); i++) RunHotkey(key);
                ReachTick();
                foreach (var expired in dropQueries.Where(q => Environment.TickCount64 > q.Value.Deadline).OrderBy(q => q.Value.Order).ToList())
                { dropQueries.Remove(expired.Key); expired.Value.Answer(0); }
                if (pendingShift != null) ResolveShift();
                for (int i = 0; i < 16 && onLoop.TryDequeue(out var queued); i++) queued();
                while (pathTargets.TryDequeue(out var target))
                {
                    if (target.MapId != mapId || map == null) { PathResult(Failed("the world has changed")); continue; }
                    WalkTo(target.X, target.Y);
                }
                for (int i = 0; i < timers.Count;)
                {
                    if (timers[i].At > Environment.TickCount64) { i++; continue; }
                    var run = timers[i].Run; timers.RemoveAt(i); run();
                }
                // A phone call whose next window never came: report what was converted and stop waiting.
                if (phoneStage > 0 && Environment.TickCount64 >= phoneUntil) { Telemetry.Log($"Telefon: adım {phoneStage} zaman aşımı.", "TANI"); PhoneEnd(); }
                if (pingTag && Environment.TickCount64 - tagCheckedAt >= 1000) { tagCheckedAt = Environment.TickCount64; RefreshPingTag(); }
                if (modTracker && welcomed && upstream?.Connected == true && world != "\u2014" && modsAskedUntil == 0 && Environment.TickCount64 >= nextModPollAt)
                {
                    nextModPollAt = Environment.TickCount64 + 15000;
                    silentModsAskedUntil = Environment.TickCount64 + 3000;
                    upstream.Send(Protocol.TextPacket(2, "action|input\n|text|/mods"));
                }
                if (upstream?.Connected == true) { lastUpstreamRtt = upstream.Rtt; ShownRtt(); }
                // The game's own throttle request goes on to its server, as on a direct connection.
                if (upstream?.Connected == true && local.RequestedThrottle is { } wanted && wanted != forwardedThrottle)
                {
                    forwardedThrottle = wanted;
                    upstream.ConfigureThrottle(wanted.Interval, wanted.Acceleration, wanted.Deceleration);
                    Telemetry.Log($"Oyunun paket kısma ayarı sunucuya iletildi: aralık {wanted.Interval} ms, artış {wanted.Acceleration}, azalış {wanted.Deceleration}.", "TANI");
                }
                // Link quality once a minute: jitter and how often plain ENet would have dropped packets.
                if (Environment.TickCount64 - linkReportAt >= 60000)
                {
                    linkReportAt = Environment.TickCount64;
                    if (upstream?.Connected == true && local.Connected)
                    {
                        var up = upstream.LinkStats(); var down = local.LinkStats();
                        Telemetry.Log($"Bağlantı: sunucu ping {up.Rtt} ms (±{up.Variance}), oyun-Zeus {down.Rtt} ms (±{down.Variance}); "
                            + $"kısma isteği sunucu {up.LowestThrottle}/32, oyun {down.LowestThrottle}/32 (Zeus paket atmaz).", "TANI");
                    }
                }
                local.Flush(); upstream?.Flush();
                if (!notedLocalDatagrams && local.ReceivedDatagrams > 0)
                {
                    notedLocalDatagrams = true;
                    Telemetry.Log("Oyun istemcisinin yerel UDP paketleri alındı.");
                }
                if (local.ReceiveFormat != 0 && notedFormat != local.ReceiveFormat)
                {
                    notedFormat = local.ReceiveFormat;
                    Telemetry.Log($"Yerel ENet biçimi: ön ek {notedFormat / 10 - 1} bayt, CRC {(notedFormat % 10 == 1 ? "açık" : "kapalı")}.");
                }
                Telemetry.Session(world, position, players.Count, upstream?.Connected == true ? upstream.Rtt : 0);
                // The relay thread runs at high priority: while the game keeps the CPU busy, Windows would
                // otherwise let a packet wait for the next time slice (spikes of 10-70 ms were measured).
                if (Thread.CurrentThread != relayThread)
                {
                    relayThread = Thread.CurrentThread;
                    try { relayThread.Priority = ThreadPriority.Highest; } catch (Exception) { }
                }
                // Wake the moment a packet arrives on either link (at most 1 ms later for ENet's timers);
                // a fixed 2 ms tick added up to 3 ms and some jitter to every packet.
                token.ThrowIfCancellationRequested();
                NativeHost.WaitForPackets(local, upstream, 1);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { ready.TrySetCanceled(token); }
        catch (Exception error)
        {
            Telemetry.Log(error is SocketException ? "Sunucu adresi çözümlenemedi." : error.Message, "HATA");
            Telemetry.State("Hata"); ready.TrySetException(error);
        }
        finally
        {
            pathZoomActive = false;
            upstream?.Dispose(); local?.Dispose(); socksBridge?.Dispose();
            if (bootstrap != null) await bootstrap.DisposeAsync();
            if (token.IsCancellationRequested) Telemetry.State("Durduruldu");
            Telemetry.Session("—", "—", 0, 0);
            Telemetry.Log("Bağlantı kaynakları kapatıldı.");
        }

        bool Valid(byte[] data) => data.Length >= 4 && (Protocol.Type(data) != 4 || Protocol.ValidGamePacket(data));
        void ResetSession(string reason)
        {
            upstream?.Dispose(); upstream = null;
            local?.Dispose();
            local = new NativeHost((ushort)profile.LocalPort, detectIncomingPrefix: true);
            notedLocalDatagrams = false; notedFormat = 0;
            pending.Clear(); pendingBytes = 0; redirecting = false;
            targetIp = initialIp; targetPort = (ushort)profile.ServerPort;
            players.Clear(); world = position = "—"; welcomed = false; timers.Clear(); map = null; lastCharacterState = null; reachShown = false;
            modsAskedUntil = 0;
            ClearPathWorld();
            Telemetry.State("İstemci bekleniyor"); Telemetry.Log(reason, "UYARI");
        }
        void Reply(string message) => GameLog(GameFeatures.ConsoleTag + "`o" + message);
        // How a command is used, in one fixed style:
        //   [Zeus Proxy] Kullanim: /dd <miktar> - Diamond Lock birakir.
        //   [Zeus Proxy] Ornek: /dd 25 (25 DL) | /dd 250 (2 BGL + 50 DL)
        void Usage(string command, string arguments, string purpose, params (string Command, string Note)[] examples)
        {
            Reply($"`9Kullanım: `w{command}{(arguments.Length > 0 ? " `$" + arguments : "")} `o- {purpose}");
            if (examples.Length > 0)
                Reply("`9Örnek: " + string.Join(" `o| ", examples.Select(e => $"`w{e.Command}{(e.Note.Length > 0 ? " `o(" + e.Note + ")" : "")}")));
        }
        void GameLog(string message)
        {
            if (local?.Connected == true)
                local.Send(Protocol.TextPacket(3, "action|log\nmsg|" + GameFeatures.ToGameText(message)));
            Telemetry.Log(System.Text.RegularExpressions.Regex.Replace(message, "`.", ""));
        }
        bool InterceptText(byte[] data)
        {
            string text = Protocol.Text(data);
            string action = Protocol.Field(text, "action");
            if (action == "dialog_return" && Protocol.Field(text, "dialog_name").StartsWith("zeus_", StringComparison.Ordinal))
            { ApplyPanel(text); return true; }
            if (action == "wrench" && wrenchMode && Wrench(data, text)) return true;
            if (action == "drop" && fastDrop && int.TryParse(Protocol.Field(text, "itemID"), out int dropItem) && userDrops.Count < 64)
                userDrops[dropItem] = Environment.TickCount64 + 3000;
            if (action != "input")
            {
                // Diagnostic only: a slash command in an unexpected packet shape.
                if (text.Contains("|text|/", StringComparison.Ordinal))
                    Telemetry.Log($"Beklenmeyen komut paketi: tür {Protocol.Type(data)}, action '{action}'.", "TANI");
                return false;
            }
            string chat = GameFeatures.CleanCommand(Protocol.Field(text, "text"));
            if (chat.Trim().Equals("/me", StringComparison.OrdinalIgnoreCase))
            {
                meMode = !meMode; Keep(quiet: true);
                Reply(meMode ? "`w/me Modu: `2AÇIK `o- Mesajlarınız /me ile gönderilir. Kapatmak için tekrar `w/me `oyazın."
                             : "`w/me Modu: `4KAPALI");
                return true;
            }
            if (HandleCommand(chat)) return true;
            if (meMode && chat.Length > 0 && !chat.StartsWith('/') && upstream?.Connected == true)
            {
                upstream.Send(Protocol.TextPacket(2, "action|input\n|text|/me " + chat));
                return true;
            }
            string first = chat.TrimStart().Split(' ', 2)[0];
            if (first.StartsWith('/'))
                Telemetry.Log($"Oyun komutu aktarıldı: {(first.Length > 24 ? first[..24] : first)} (tür {Protocol.Type(data)}).", "TANI");
            return false;
        }
        byte[] RewriteIncoming(byte[] packet)
        {
            if (GameFeatures.TryLocalSpawn(packet, pingTag ? CurrentTag : null, out var spawn, out int netId, out string name))
            {
                // Unlimited zoom is always on: the local copy of OnSpawn carries mod state 1.
                localNetId = netId; localName = name; shownTag = pingTag ? CurrentTag(name) : "";
                string spawnText = Protocol.ReadVariants(packet)?.FirstOrDefault(v => v.Index == 1)?.Text ?? "";
                if (GameFeatures.TrySpawnPosition(spawnText, out float sx, out float sy) && float.IsFinite(sx) && float.IsFinite(sy))
                {
                    posX = sx; posY = sy; positionKnown = true;
                    cameraSettlesAt = Now() + 350;
                }
                if (uint.TryParse(Protocol.Field(spawnText, "userID"), out uint uid))
                {
                    bool learned = userId != uid;
                    userId = uid;
                    if (learned && gateView) Later(100, () => PaintGates(true));
                }
                if (!accountShown && userId != 0) { accountShown = true; Later(800, ShowAccount); }
                pathZoomActive = pathMode && map != null;
                // A new world (or a server switch) may reset the camera: set path's zoom again.
                // A new world has no generator yet: put it back once the spawn has reached the client.
                if (antiGravity) Later(500, ApplyAntiGravity);
                return spawn;
            }
            if (GameFeatures.TryNameChanged(packet, out int changedId, out string changedName))
            {
                if (localNetId != 0 && changedId == localNetId)
                {
                    localName = changedName;
                    if (!pingTag) return packet;
                    shownTag = CurrentTag(changedName);
                    return GameFeatures.NameChangedPacket(localNetId, shownTag, packet);
                }
                if (modDetect && changedId != 0 && (!players.Contains(changedId) || GameFeatures.IsModName(changedName)))
                {
                    int modId = changedId; string modName = GameFeatures.Plain(changedName);
                    Later(0, () => TriggerModDetect(modId, modName));
                }
                return packet;
            }
            if (!GameFeatures.LooksLikeSpin(packet)) return packet;
            if (!GameFeatures.TryRouletteSpin(packet, out var spin))
            {
                Telemetry.Log("Rulet mesajı ayrıştırılamadı.", "TANI");
                return packet;
            }
            bool own = spin.NetId != 0 && spin.NetId == localNetId;
            Telemetry.Log($"Rulet: {spin.Function}, netID {spin.NetId}{(own ? " (sen)" : "")}, gecikme {spin.Delay} ms, sayı {spin.Number}.", "TANI");
            // Genuine spins carry the animation delay (~1.8 s). Player-typed copies do not, except
            // that a bubble on our own netID cannot come from someone else.
            bool real = spin.Real || own;
            // The server's own line is rewritten (no extra message) with fixed colours:
            // "[REAL] [Name spun the wheel and got 4!] REME 4". Fake bubbles get a [FAKE] marker.
            if (real && spin.NetId != 0 && spinMark)
            {
                lastSpin[spin.NetId] = (spin.Number, spin.Color);
                int who = spin.NetId;
                Later(0, () => ShowSpinMark(who));
            }
            if (real)
            {
                worldLog.Spin(world, GameFeatures.Plain(spin.Name), spin.Number, spin.Color);
                Activity?.Invoke(ActivityKind.Game, $"Rulet: {GameFeatures.Plain(spin.Name)} {spin.Number} çevirdi"
                    + (remeMode || qqMode ? " (" + string.Join(", ", new[] { remeMode ? $"REME {GameFeatures.Reme(spin.Number)}" : null, qqMode ? $"QQ {GameFeatures.Qq(spin.Number)}" : null }.Where(t => t != null)) + ")" : "") + ".");
                string formatted = GameFeatures.FormatRealSpin(spin, GameFeatures.SpinSuffix(spin.Number, remeMode, qqMode));
                packet = GameFeatures.ReplaceSpinText(packet, spin.Function, _ => formatted);
            }
            else if (spin.Function == "OnTalkBubble")
                packet = GameFeatures.ReplaceSpinText(packet, spin.Function, text => "`w[`4FAKE`w]`` " + text);
            // The server sends the result as the wheel starts; show it now instead of waiting.
            return real ? GameFeatures.WithoutDelay(packet) : packet;
        }
        string CurrentTag(string name) => (ShownRtt() is uint rtt and > 0 ? GameFeatures.PingTag(rtt) : "`b[--]`` ") + name + SpinMarkOf(localNetId);
        // The name with the last spin on the right: the local player's through the ping tag code, others directly.
        void ShowSpinMark(int netId)
        {
            if (local?.Connected != true) return;
            if (netId == localNetId)
            {
                if (localName.Length == 0) return;
                string shown = pingTag ? CurrentTag(localName) : localName + SpinMarkOf(netId);
                if (shown == shownTag) return;
                shownTag = shown;
                local.Send(GameFeatures.NameChangedPacket(localNetId, shown));
            }
            else if (rawNames.TryGetValue(netId, out string? name)) local.Send(GameFeatures.NameChangedPacket(netId, name + SpinMarkOf(netId)));
        }
        void SetSpinMark(bool enabled)
        {
            if (spinMark == enabled) return;
            foreach (int netId in lastSpin.Keys.ToList()) { spinMark = true; ShowSpinMark(netId); }
            spinMark = enabled;
            foreach (int netId in lastSpin.Keys.ToList()) ShowSpinMark(netId);
        }
        // The ping to show: a link's first seconds are still settling (until then the last settled value).
        uint ShownRtt()
        {
            if (upstream?.Connected != true) return steadyRtt;
            if (Environment.TickCount64 - upstreamSince >= 3000 || steadyRtt == 0 && Environment.TickCount64 - upstreamSince >= 5000)
                steadyRtt = upstream.Rtt;
            return steadyRtt;
        }
        void RefreshPingTag()
        {
            if (localNetId == 0 || local?.Connected != true || localName.Length == 0) return;
            string tag = CurrentTag(localName);
            if (tag == shownTag) return;
            shownTag = tag;
            local.Send(GameFeatures.NameChangedPacket(localNetId, tag));
        }
        void SetPingTag(bool enabled)
        {
            if (pingTag == enabled) return;
            pingTag = enabled; tagCheckedAt = 0;
            if (!enabled && shownTag.Length > 0 && localNetId != 0 && local?.Connected == true)
                local.Send(GameFeatures.NameChangedPacket(localNetId, localName + SpinMarkOf(localNetId)));
            shownTag = "";
            if (enabled) RefreshPingTag();
        }
        string T(string text) => GameFeatures.ToGameText(text);
        string Version() => System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "";
        // /proxy: about Zeus and every command, read-only.
        void ShowPanel()
        {
            if (local?.Connected != true) return;
            var dialog = new System.Text.StringBuilder();
            void Line(string line) => dialog.Append(line).Append('\n');
            void Help(string command, string description, string warning = "") =>
                Line(GameFeatures.SmallText($"`w{command} `o- {T(description)}{(warning.Length > 0 ? "  `4" + T(warning) : "")}"));
            Line(GameFeatures.DialogTheme);
            Line($"add_label_with_icon|big|`9Zeus Proxy``|left|{GameFeatures.ZeusIcon}|");
            Line("add_spacer|small|");
            Line(GameFeatures.SmallText($"`w{T("Zeus Proxy, oyun istemcisi ile sunucu arasında çalışan bir yardımcı yazılımdır. Rulet sonuçlarını anında gösterir, sınırsız kamera uzaklaştırması sağlar ve aşağıda listelenen komutları sunar.")}"));
            Line("add_spacer|small|");
            Line($"add_label_with_icon|small|`w{T("Paneller")}``|left|32|");
            Help("/proxy", "Proxy bilgilerini ve komut listesini görüntüler");
            Help("/news", "Zeus Proxy haberlerini ve yenilikleri gösterir");
            Help("/options", "Özellik ayarları panelini açar");
            Line("add_spacer|small|");
            Line($"add_label_with_icon|small|`w{T("Özellikler")}``|left|758|");
            Help("/reme", "Reme modunu açar veya kapatır");
            Help("/qq", "QQ modunu açar veya kapatır");
            Help("/ping", "Ping göstergesini açar veya kapatır");
            Help("/antigravity", "Anti Gravity özelliğini açar veya kapatır");
            Help("/pathfinding", "Shift + Sol Tık ile seçilen karoya ışınlanmayı açar veya kapatır. /pathfinding map haritayı açar, /pathfinding X Y hedef karoyu seçer.", "(Ban riski taşır)");
            Help("/daw", "Envanterdeki tüm World Lock, Diamond Lock ve Blue Gem Lock'ları bırakır");
            Help("/cd MIKTAR", "Belirtilen sayıda World Lock bırakır; yetmezse Diamond Lock bozar");
            Help("/dd MIKTAR", "Diamond Lock cinsinden bırakır: yüzlükler Blue Gem Lock olarak gider (/dd 250 = 2 BGL + 50 DL); DL yetmezse BGL bozar");
            Help("/autoaccess", "Oto erişimi açar veya kapatır: kilit erişimi teklifleri otomatik kabul edilir");
            Help("/me", "/me modunu açar veya kapatır: mesajlarınız /me ile gönderilir");
            Help("/gates", "Kapıları renklendirir: geçebileceğiniz kapılar yeşil, geçemeyecekleriniz kırmızı görünür");
            Help("/wrench", "Wrench panelini açar: bir oyuncuya sol veya sağ tıklandığında uygulanacak işlemi (Pull, Kick, Ban) seçer");
            Help("/mod", "Moderatör algılama ayarlarını açar (/mod on/off, /testmod, /modtracker)");
            Help("/modtracker", "Moderatör hareketlerini ve duyurularını ekranın ortasında gösterir");
            Help("/unacc", "Onay penceresi açmadan dünyadaki tüm erişim yetkilerinizi kaldırır");
            Help("/keep", "Geçerli ayarları kalıcı olarak kaydeder");
            Line("add_spacer|small|");
            Line($"add_label_with_icon|small|`w{T("Bilgi ve Araçlar")}``|left|1252|");
            Help("/balance", "Anlık World Lock, Diamond Lock ve Blue Gem Lock bakiyesini ve toplamını gösterir");
            Help("/find [ESYA]", "Eşya bul paneli: eşyayı satan vendleri ucuzdan pahalıya listeler, tıklayınca o dünyaya gider (isteğe bağlı vende ışınlar)");
            Help("/players", "Dünyadaki oyuncuları netID ile listeler");
            Help("/pull  /kick  /ban ISIM", "İsmin bir kısmıyla dünyadaki oyuncuyu çeker, atar veya yasaklar");
            Help("/scan", "Dünyada yerde duran eşyaları adetleriyle listeler");
            Help("/hotkeys", "Klavyedeki herhangi bir tuşa veya fare tuşuna komut atar (ör. Ctrl+Q = /topla, Mouse4 = /win1)");
            Help("/fastdrop", "Fast Drop'u açar veya kapatır: bırakılan eşyanın tamamı adet penceresi açılmadan bırakılır");
            Help("/language", "Dil seçimi");
            Help("/host", "Host paneli: iki oyuncunun yeri (/pos1, /pos2), yerdeki bahisler, toplanan bahis ve ödeme");
            Help("/pos1  /pos2", "Bulunduğunuz karoyu 1. veya 2. oyuncunun yeri olarak kaydeder");
            Help("/topla", "İki oyuncunun yerine gidip bahisleri toplar ve başladığınız yere döner");
            Help("/win1  /win2", "Kazananın yerine gider ve toplanan bahisten vergiyi düşüp ödemeyi bırakır");
            Help("/hosttax YUZDE", "Host vergisini ayarlar (varsayılan %10; host panelinden de değişir)");
            Help("/logs", "Kayıt paneli: tüm oyuncuların drop/collect kayıtları (/droplog) ve son spinleri (/spinlog)");
            Help("/world", "Dünya bilgisi: boyut, kilit, kilit sahibi ve erişim durumu");
            Help("/game BAHIS [VERGI]", "Casino ödemesini hesaplar (varsayılan %10 vergi; /game 2dl, /game 1bgl 5)");
            Help("/calc ISLEM", "Hesap makinesi (/calc 37*95)");
            Line("add_spacer|small|");
            Line($"add_label_with_icon|small|`w{T("Dünya")}``|left|3802|");
            Help("/warp DUNYA", "Belirtilen dünyaya geçiş yapar");
            Help("/back", "Önceki dünyaya döner");
            Help("/relog", "Bulunduğunuz dünyadan çıkıp yeniden girer");
            Help("/exit", "Bulunduğunuz dünyadan çıkıp dünya seçim ekranına döner");
            Help("/status  /pos  /fav", "Bağlantı durumu, karakter konumu ve favori dünyalar");
            Line("add_spacer|small|");
            Line($"add_button|zeus_open_options|`w{T("Ayarlar Paneli")}|noflags|0|0|");
            Line($"add_button|zeus_open_news|`w{T("Haberler")}|noflags|0|0|");
            Line($"add_button|zeus_open_language|`wLanguage / {T("Dil")}: `9{GameFeatures.ToGameText(Translator.NameOf(Translator.Language))}|noflags|0|0|");
            Line("add_quick_exit|");
            Line($"end_dialog|zeus_proxy|{T("Kapat")}||");
            local.Send(GameFeatures.DialogPacket(dialog.ToString()));
        }
        // /options: one checkbox per feature, two-tone label ("`9Reme `wModu"), the explanation small and
        // grey right under it; no section headings.
        void ShowOptions()
        {
            if (local?.Connected != true) return;
            var dialog = new System.Text.StringBuilder();
            void Line(string line) => dialog.Append(line).Append('\n');
            void Option(string id, string accent, string rest, bool on, string hint, string warning = "")
            {
                // "`9Etkinleştir `wReme Modu": the action word in yellow, the feature in white.
                Line($"add_checkbox|{id}|`9{T("Etkinleştir")} `w{T(accent)}{(rest.Length > 0 ? " " + T(rest) : "")}{(warning.Length > 0 ? "  `4" + T(warning) : "")}|{(on ? "1" : "0")}|");
                // The explanation in an explicit tiny font in normal flow right under its checkbox (plain
                // add_smalltext came out larger than the label, and a pixel margin breaks on other screen sizes).
                // Pulled up close under its checkbox (measured from 0.3.69 screenshots: about 1.45 screen px
                // per unit at the user's window size), then a gap before the next option.
                Line("add_custom_margin|x:0;y:-24|");
                Line(GameFeatures.DialogHint(T(hint)));
                Line("add_spacer|small|");
            }
            Line(GameFeatures.DialogTheme);
            Line($"add_label_with_icon|big|`9{T("Zeus Ayarları")}``|left|{GameFeatures.ZeusIcon}|");
            Line("add_spacer|small|");
            Option("zeus_reme", "Reme", "Modu", remeMode, "Rulet sonuçlarında Reme değerini gösterir.");
            Option("zeus_qq", "QQ", "Modu", qqMode, "Rulet sonuçlarında QQ değerini gösterir.");
            Option("zeus_ping", "Ping", "Göstergesi", pingTag, "Gecikmeyi kullanıcı adının yanında gösterir.");
            Option("zeus_antigravity", "Anti", "Gravity", antiGravity, "Yerçekimi etkisini azaltır.");
            Option("zeus_gates", "Kapı", "Görünümü", gateView, "Geçebileceğiniz kapılar yeşil, geçemeyecekleriniz kırmızı görünür.");
            Option("zeus_path", "Pathfinding", "", pathMode, "Shift + Sol Tık ile seçilen karoya ışınlar.", "(Ban riski taşır)");
            Option("zeus_wrench", "Wrench", "Modu", wrenchMode, "Oyunculara tıklandığında seçilen işlemi uygular. Ayarlar için /wrench yazın.");
            Option("zeus_autoaccess", "Oto", "Erişim", autoAccess, "Bir kilide yetkili eklendiğinizde erişimi otomatik kabul eder.");
            Option("zeus_spinmark", "Son", "Sayı", spinMark, "Oyuncu isminin sağında çevirdiği son rulet sayısını gösterir.");
            Option("zeus_fastdrop", "Fast", "Drop", fastDrop, "Bir eşya bırakıldığında adet penceresi açılmadan tamamı bırakılır.", "(Dikkatli kullanın)");
            Option("zeus_moddetect", "Mod", "Algılama", modDetect, "Dünyaya moderatör girdiğinde uyarır ve seçilen aksiyonu uygular. Ayarlar için /mod yazın.");
            // Vazgeç closes without changes; Kaydet applies and saves the ticks at once.
            Line($"end_dialog|zeus_options|{T("Vazgeç")}|{T("Kaydet")}|");
            local.Send(GameFeatures.DialogPacket(dialog.ToString()));
        }
        // /mod: Kulo-style Auto Mod Detect settings dialog + test trigger.
        void ShowModOptions()
        {
            if (local?.Connected != true) return;
            var dialog = new System.Text.StringBuilder();
            void Line(string line) => dialog.Append(line).Append('\n');
            Line(GameFeatures.DialogTheme);
            Line($"add_label_with_icon|big|`9{T("Oto Mod Algılama Ayarları")}``|left|278|");
            Line("add_spacer|small|");
            Line(GameFeatures.SmallText($"`7{T("Dünyaya bir `#@Moderator`7 katıldığında uygulanacak işlemler:")}"));
            Line("add_spacer|small|");
            Line($"add_checkbox|zeus_mod_enable|`2{T("Oto Mod Algılamayı Aç")}|{(modDetect ? "1" : "0")}|");
            Line($"add_checkbox|zeus_mod_tracker|`9{T("Mod Ekran Bildirimi (Mod Tracker)")}|{(modTracker ? "1" : "0")}|");
            Line($"add_checkbox|zeus_mod_unacc|`9{T("Yetkiyi Kaldır (Unaccess)")}|{(modUnaccess ? "1" : "0")}|");
            Line($"add_checkbox|zeus_mod_exit|`9{T("Dünyadan Çık (Exit World)")}|{(modExitWorld ? "1" : "0")}|");
            Line($"add_checkbox|zeus_mod_ban|`4{T("Dünyadaki Herkesi Banla (Ban All)")}|{(modBanAll ? "1" : "0")}|");
            Line("add_spacer|small|");
            Line($"add_button|zeus_mod_test|`w{T("Bildirimi Test Et")}|noflags|0|0|");
            Line("add_quick_exit|");
            Line($"end_dialog|zeus_mod|{T("İptal")}|{T("Kaydet")}|");
            local.Send(GameFeatures.DialogPacket(dialog.ToString()));
        }
        void SendUnaccess()
        {
            if (upstream?.Connected != true) return;
            suppressUnaccessUntil = Environment.TickCount64 + 1500;
            upstream.Send(Protocol.TextPacket(2, "action|input\n|text|/unaccess"));
            upstream.Send(Protocol.TextPacket(2, "action|dialog_return\ndialog_name|unaccess\nbuttonClicked|Yes"));
        }
        void ExitCurrentWorld()
        {
            if (upstream?.Connected != true) return;
            upstream.Send(Protocol.TextPacket(3, "action|quit_to_exit"));
        }
        void HandleOnlineModsSnapshot(List<string> mods)
        {
            if (!onlineModsPrimed)
            {
                onlineModsPrimed = true;
                onlineMods.UnionWith(mods);
                if (mods.Count > 0 && local?.Connected == true)
                    local.Send(GameFeatures.TextOverlayPacket($"`4[MOD TAKIP] `wAktif modlar: `#{string.Join(", ", mods)}"));
                return;
            }
            foreach (string mod in mods)
            {
                if (!onlineMods.Contains(mod))
                {
                    string msg = $"`4[MOD TAKIP] `2#@{mod} `woyuna girdi!";
                    Reply(msg);
                    if (local?.Connected == true) local.Send(GameFeatures.TextOverlayPacket(msg));
                    Activity?.Invoke(ActivityKind.Warn, $"Mod oyuna girdi: @{mod}");
                }
            }
            foreach (string old in onlineMods.Where(m => !mods.Contains(m, StringComparer.OrdinalIgnoreCase)).ToList())
            {
                string msg = $"`4[MOD TAKIP] `7#@{old} `woyundan cikti.";
                Reply(msg);
                if (local?.Connected == true) local.Send(GameFeatures.TextOverlayPacket(msg));
            }
            onlineMods.Clear();
            onlineMods.UnionWith(mods);
        }
        void TriggerModDetect(int modNetId, string modName, bool testOnly = false)
        {
            if (!testOnly && modNetId != 0 && !detectedMods.Add(modNetId)) return;
            string who = modName.Length > 0 ? modName : "@Moderator";
            string worldLabel = world != "\u2014" ? world : "";
            string alert = worldLabel.Length > 0
                ? $"`4[MOD TESPİT] `2Bir `#@Moderator `2({who}) `w{worldLabel} `2dünyasına katıldı!"
                : $"`4[MOD TESPİT] `2Bir `#@Moderator `2({who}) dünyaya katıldı!";
            Reply(alert);
            if (local?.Connected == true)
            {
                local.Send(GameFeatures.NotificationPacket(alert));
                if (modTracker || testOnly)
                    local.Send(GameFeatures.TextOverlayPacket(worldLabel.Length > 0 ? $"`4{who} `w{worldLabel} `odunyasina girdi!" : $"`4{who} `odunyaya girdi!"));
            }
            Activity?.Invoke(ActivityKind.Warn, modName.Length > 0 ? $"Moderatör tespit edildi: {modName}" : "Moderatör tespit edildi!");
            Telemetry.Log($"Mod Detect{(testOnly ? " (TEST)" : "")}: {(modName.Length > 0 ? modName : "bilinmeyen")} (netID {modNetId}).", "UYARI");
            if (testOnly || upstream?.Connected != true) return;
            if (modBanAll)
            {
                var targets = playerNames.Values.ToList();
                foreach (string target in targets)
                    upstream.Send(Protocol.TextPacket(2, $"action|input\n|text|/ban {target}"));
                Reply($"`4Moderatör tespit edildi: `oDünyadaki {targets.Count} oyuncu banlanıyor...");
                if (modExitWorld)
                    Later(2000, () => { if (modUnaccess) SendUnaccess(); ExitCurrentWorld(); });
                else if (modUnaccess)
                    SendUnaccess();
            }
            else
            {
                if (modUnaccess)
                {
                    Reply("`4Moderatör tespit edildi: `oYetkiler kaldırılıyor (unaccess)...");
                    SendUnaccess();
                }
                if (modExitWorld)
                {
                    Reply("`4Moderatör tespit edildi: `oDünyadan çıkılıyor...");
                    ExitCurrentWorld();
                }
            }
        }
        // /wrench: what a left and a right click on a player does, as Growtopia icon tiles. A tap applies and
        // saves at once and the panel opens again. text_scaling_string draws every tile label at the same
        // size (without it the game blew short labels up to the tile's width).
        void ShowWrench()
        {
            if (local?.Connected != true) return;
            var dialog = new System.Text.StringBuilder();
            void Line(string line) => dialog.Append(line).Append('\n');
            void Tile(string id, string label, bool selected, int icon) =>
                Line($"add_button_with_icon|{id}|{(selected ? "`9" : "`w")}{T(label)}|{(selected ? "staticYellowFrame" : "staticBlueFrame")}|{icon}||");
            void RowEnd() => Line("add_button_with_icon||END_LIST|noflags|0||");
            // A section: a gap, then its name in yellow without an icon (the repeated wrench icons looked busy).
            void Section(string title)
            {
                Line("add_spacer|small|");
                Line($"add_label|small|`9{T(title)}``|left|");
            }
            void Choices(string side, string current)
            {
                Tile($"zeus_w{side}_pull", "Pull", current == "pull", WrenchIcons.Pull);
                Tile($"zeus_w{side}_kick", "Kick", current == "kick", WrenchIcons.Kick);
                Tile($"zeus_w{side}_worldban", "Ban", current == "worldban", WrenchIcons.Ban);
                RowEnd();
            }
            Line(GameFeatures.DialogTheme);
            Line($"add_label_with_icon|big|`9{T("Wrench Ayarları")}``|left|32|");
            Line("text_scaling_string|Wrench Modu|");
            Section("Wrench Modu");
            Tile("zeus_w_toggle", wrenchMode ? "`2Açık" : "`4Kapalı", wrenchMode, 32);
            RowEnd();
            Section("Sol Tık");
            Choices("l", wrenchLeft);
            Section("Sağ Tık");
            Choices("r", wrenchRight);
            Line("add_spacer|small|");
            // A Kapat button instead of the corner X, which sat on top of the title in this narrow panel.
            Line($"end_dialog|zeus_wrench|{T("Kapat")}||");
            local.Send(GameFeatures.DialogPacket(dialog.ToString()));
        }
        // /news: the Zeus banner, what is new and where everything is. Opens by itself after the first login.
        void ShowNews()
        {
            if (local?.Connected != true) return;
            var dialog = new System.Text.StringBuilder();
            void Line(string line) => dialog.Append(line).Append('\n');
            void Section(string title, int icon) => Line($"add_label_with_icon|small|`9{T(title)}``|left|{icon}|");
            void Item(string command, string text) => Line(GameFeatures.SmallText($"`w{command} `o- {T(text)}"));
            Line(GameFeatures.DialogTheme);
            Line($"add_label_with_icon|big|`9Zeus Proxy `w{T("Haberler")}``|left|{GameFeatures.ZeusIcon}|");
            if (NewsBanner is { } banner)
                Line($"add_image_button|zeus_banner|{banner}|bannerlayout|||");
            Line("add_spacer|small|");
            Line($"add_textbox|`w{T("Zeus Proxy'yi kullandığınız için teşekkürler!")}|left|");
            Line("add_spacer|small|");
            Section("Yenilikler", 2480);
            Line(GameFeatures.SmallText($"`o(v{Version()})"));
            foreach (var (command, text) in GameFeatures.NewsItems) Item(command, text);
            Line("add_spacer|small|");
            Section("Komutlar", 32);
            Item("/proxy", "Tüm komutlar ve açıklamaları");
            Item("/options", "Özellik ayarları");
            Item("/wrench", "Wrench ayarları");
            Item("/keep", "Ayarları kalıcı olarak kaydeder");
            Line("add_quick_exit|");
            Line("end_dialog|zeus_news|||");
            local.Send(GameFeatures.DialogPacket(dialog.ToString()));
        }
        // /balance: asks the server for the exact lock counts (one round trip, no window shows); outside a
        // world, or where the game refuses drops, the inventory Zeus keeps track of is used.
        void ShowBalance()
        {
            void Show(IReadOnlyDictionary<int, int> locks, bool live)
            {
                long total = locks.GetValueOrDefault(GameFeatures.WorldLock) + locks.GetValueOrDefault(GameFeatures.DiamondLock) * 100L
                    + locks.GetValueOrDefault(GameFeatures.BlueGemLock) * 10_000L;
                if (total == 0) { Reply("`wBakiye: `oKilit bulunmuyor."); return; }
                Reply($"`wBakiye: {GameFeatures.Balance(locks)} `o- Toplam: `9{total:N0} WL{(live ? "" : " `o(son bilinen)")}");
            }
            if (upstream?.Connected == true && localNetId != 0 && !dropBusy)
            {
                dropBusy = true;
                Owned([GameFeatures.WorldLock, GameFeatures.DiamondLock, GameFeatures.BlueGemLock], counts =>
                {
                    dropBusy = false;
                    if (inventory != null) foreach (var (item, count) in counts) { if (count > 0) inventory[item] = count; else inventory.Remove(item); }
                    Show(counts, live: true);
                }, refused: () => Show(inventory ?? [], live: false));
                return;
            }
            if (inventory == null) { Reply("`oBakiye henüz bilinmiyor. Oyuna giriş yaptıktan sonra tekrar deneyin."); return; }
            Show(inventory, live: false);
        }
        // A list panel: one item per line with its own icon.
        void ListPanel(string title, int icon, string name, IEnumerable<(int Icon, string Text)> rows, string empty, string footer = "")
        {
            if (local?.Connected != true) return;
            var dialog = new System.Text.StringBuilder();
            void Line(string line) => dialog.Append(line).Append('\n');
            Line(GameFeatures.DialogTheme);
            Line($"add_label_with_icon|big|`9{T(title)}``|left|{icon}|");
            Line("add_spacer|small|");
            int shown = 0;
            foreach (var (rowIcon, text) in rows) { Line($"add_label_with_icon|small|{T(text)}``|left|{rowIcon}|"); shown++; }
            if (shown == 0) Line($"add_textbox|`o{T(empty)}|left|");
            if (footer.Length > 0) { Line("add_spacer|small|"); Line(GameFeatures.SmallText($"`o{T(footer)}")); }
            Line("add_quick_exit|");
            Line($"end_dialog|{name}|||");
            local.Send(GameFeatures.DialogPacket(dialog.ToString()));
        }
        // /find: a search box; the item list; then where the chosen item is sold (the Zeus network), cheapest first.
        void FindPanel(Action<Action<string>> body)
        {
            if (local?.Connected != true) return;
            var dialog = new System.Text.StringBuilder();
            void Line(string line) => dialog.Append(line).Append('\n');
            void Check(string id, string first, string rest, bool on) => Line($"add_checkbox|{id}|`9{T(first)} `w{T(rest)}|{(on ? "1" : "0")}|");
            Line(GameFeatures.DialogTheme);
            Line($"add_label_with_icon|big|`9{T("Vend Bulucu")}``|left|1252|");
            Line("add_spacer|small|");
            Line($"add_textbox|`w{T("Bulmak istediğiniz eşyanın adını veya ID'sini yazın")}|left|");
            Line($"add_text_input|zeus_find_query|`w{T("Ara :")}|{T(findQuery)}|30|");
            Line("add_spacer|small|");
            Check("zeus_find_tp", "Otomatik Pathfinding", "ile vendin önüne ışınlan", findTeleport);
            Check("zeus_find_recent", "En Son", "güncellenenler üstte", findSort == "recent");
            Check("zeus_find_cheap", "Fiyat:", "artan (en ucuz üstte)", findSort == "cheap");
            Check("zeus_find_expensive", "Fiyat:", "azalan (en pahalı üstte)", findSort == "expensive");
            Line("add_spacer|small|");
            Line($"add_button|zeus_find_search|`9{T("Ara")}|noflags|0|0|");
            body(Line);
            Line("add_quick_exit|");
            Line("end_dialog|zeus_find|||");
            local.Send(GameFeatures.DialogPacket(dialog.ToString()));
        }
        void ShowFind(string query)
        {
            findQuery = query.Trim();
            var db = Items();
            if (db == null) { Reply("`4Eşya verileri okunamadı. `oGrowtopia'nın items.dat dosyası bulunamadı."); return; }
            if (findQuery.Length == 0)
            {
                FindPanel(Line => Line(GameFeatures.SmallText($"`o{T("Zeus kullanıcılarının gezdiği dünyalardaki vendler listelenir; son 14 günün kayıtları gösterilir.")}")));
                return;
            }
            if (int.TryParse(findQuery, out int byId) && db[byId] is { Name.Length: > 0 }) { RequestVends(byId); return; }
            var found = db.Search(findQuery, 12);
            if (found.Count == 1 || found.Count > 0 && found[0].Name.Equals(findQuery, StringComparison.OrdinalIgnoreCase)) { RequestVends(found[0].Id); return; }
            FindPanel(Line =>
            {
                if (found.Count == 0) { Line($"add_textbox|`4{T("Eşya bulunamadı:")} `w{T(findQuery)}|left|"); return; }
                Line($"add_label_with_icon|small|`w{T("Eşyalar")} `o({found.Count}{(found.Count == 12 ? "+" : "")})``|left|{found[0].Id}|");
                foreach (var item in found) Line($"add_button|zeus_fi_{item.Id}|`w{T(item.Name)} `o(ID {item.Id})|noflags|0|0|");
            });
        }
        void RequestVends(int item)
        {
            var db = Items();
            string name = db?[item]?.Name ?? "#" + item;
            if (FindVends is not { } find) { Reply("`4Vend ağı kullanılamıyor. `oZeus'a giriş yaptığınızdan emin olun."); return; }
            Task.Run(async () =>
            {
                IReadOnlyList<VendRecord>? vends = null;
                try { vends = await find(item, findSort); } catch (Exception) { }
                onLoop.Enqueue(() => ShowVends(item, name, vends));
            });
        }
        void ShowVends(int item, string name, IReadOnlyList<VendRecord>? vends)
        {
            if (vends == null) { Reply("`4Vend ağına ulaşılamadı. `oİnternet bağlantınızı kontrol edip tekrar deneyin."); return; }
            vendPages = (item, name, [.. vends], 0);
            ShowVendPage(0);
        }
        void ShowVendPage(int page)
        {
            var (item, name, all, _) = vendPages;
            int pages = Math.Max(1, (all.Count + VendsPerPage - 1) / VendsPerPage);
            page = Math.Clamp(page, 0, pages - 1);
            vendPages.Page = page;
            shownVends = [.. all.Skip(page * VendsPerPage).Take(VendsPerPage)];
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            FindPanel(Line =>
            {
                Line("add_spacer|small|");
                Line($"add_label_with_icon|small|`w{T(name)} `o- {(all.Count == 0 ? T("satan vend yok") : $"{all.Count} vend")}``|left|{item}|");
                if (all.Count == 0)
                    Line($"add_textbox|`o{T("Bu eşyayı satan bir vend henüz kayıtlı değil. Zeus kullanıcıları dünya gezdikçe liste büyür.")}|left|");
                for (int i = 0; i < shownVends.Count; i++)
                {
                    var v = shownVends[i];
                    Line($"add_button|zeus_fv_{i}|`w{v.World} `o- `2{T(v.PriceText)} `o({T(v.AgeText(now))})|noflags|0|0|");
                }
                if (pages > 1)
                {
                    Line("add_spacer|small|");
                    Line(GameFeatures.SmallText($"`o{T("Sayfa")} `9{page + 1} `o/ `9{pages}"));
                    if (page > 0) Line($"add_button|zeus_find_prev|`w{T("< Önceki")}|noflags|0|0|");
                    if (page < pages - 1) Line($"add_button|zeus_find_next|`w{T("Sonraki >")}|noflags|0|0|");
                }
            });
        }
        void GoToVend(VendRecord vend)
        {
            if (world.Equals(vend.World, StringComparison.OrdinalIgnoreCase) && map != null)
            {
                if (findTeleport) WalkToVend(vend.X, vend.Y, mapId, 0);
                else Reply($"`oZaten `w{vend.World} `odünyasındasınız. Vend: `w{vend.X}, {vend.Y}");
                return;
            }
            pendingVend = findTeleport ? (vend.World, vend.X, vend.Y, Environment.TickCount64 + 30000) : null;
            Warp(vend.World);
        }
        // Stands next to the vend (left, right, on it, above): the first spot with a path to it.
        void WalkToVend(int x, int y, long forMap, int attempt)
        {
            if (map == null || mapId != forMap) return;
            if (localNetId == 0 || !positionKnown)
            {
                if (attempt < 10) Later(500, () => WalkToVend(x, y, forMap, attempt + 1));
                return;
            }
            int sx = (int)MathF.Floor(posX / 32), sy = (int)MathF.Floor(posY / 32);
            foreach (var (cx, cy) in new[] { (x - 1, y), (x + 1, y), (x, y), (x, y - 1), (x - 1, y - 1), (x + 1, y - 1) })
                if (map.Inside(cx, cy) && map.Passable(cx, cy, userId) && map.FindPath(sx, sy, cx, cy, userId) != null)
                { WalkTo(cx, cy); return; }
            Reply("`4Vende ulaşılamıyor. `oVendin çevresine giden açık bir yol yok.");
        }
        // The world's vends go to the Zeus network (at most every 3 minutes per world).
        void ReportVends(WorldMap seen)
        {
            if (UploadVends is not { } upload || !Protocol.ValidWorld(seen.Name)) return;
            long now = Environment.TickCount64;
            if (reportedAt.TryGetValue(seen.Name, out long last) && now - last < 180_000) return;
            reportedAt[seen.Name] = now;
            var vends = seen.Vends();
            Task.Run(async () => { try { await upload(seen.Name.ToUpperInvariant(), vends); } catch (Exception) { } });
            if (vends.Count > 0) Telemetry.Log($"Vend ağı: {seen.Name} dünyasındaki {vends.Count} vend paylaşıldı.", "TANI");
        }
        void ShowPlayers()
        {
            if (world == "—") { Reply("`oOyuncu listesi için bir dünyaya girin."); return; }
            var rows = new List<(int, string)> { (18, $"`w{(localName.Length > 0 ? GameFeatures.Plain(localName) : "Sen")} `o(sen) `7netID {localNetId}") };
            rows.AddRange(playerNames.OrderBy(p => p.Value, StringComparer.OrdinalIgnoreCase).Select(p => (18, $"`w{p.Value} `7netID {p.Key}")));
            ListPanel($"{world} - {rows.Count} oyuncu", 3802, "zeus_players", rows, "Dünyada başka oyuncu yok.");
        }
        // /pull, /kick, /ban NAME: the player whose name matches (exact, then start, then anywhere);
        // the same two packets as a wrench click. No match: the command goes to the game unchanged.
        bool ByName(string act, string query)
        {
            if (upstream?.Connected != true) return false;
            string q = GameFeatures.Plain(query).Trim().ToLowerInvariant();
            var named = playerNames.Select(p => (Id: p.Key, Name: p.Value, Low: p.Value.ToLowerInvariant())).ToList();
            var found = named.Where(p => p.Low == q).ToList();
            if (found.Count == 0) found = named.Where(p => p.Low.StartsWith(q, StringComparison.Ordinal)).ToList();
            if (found.Count == 0) found = named.Where(p => p.Low.Contains(q, StringComparison.Ordinal)).ToList();
            if (found.Count == 0) return false;
            if (found.Count > 1) { Reply($"`4Birden fazla oyuncu eşleşti: `w{string.Join("`o, `w", found.Select(f => f.Name).Take(8))}`o. Oyuncu adını daha ayrıntılı yazın."); return true; }
            var (id, playerName, _) = found[0];
            upstream.Send(Protocol.TextPacket(2, $"action|wrench\n|netid|{id}\n"));
            upstream.Send(Protocol.TextPacket(2, $"action|dialog_return\ndialog_name|popup\nnetID|{id}|\nnetID|{id}|\nbuttonClicked|{act}\n"));
            suppressPopupUntil = Environment.TickCount64 + 1500;
            Reply($"`w{WrenchName(act)}: `9{playerName}");
            Activity?.Invoke(ActivityKind.Info, $"{WrenchName(act)}: {playerName}");
            return true;
        }
        // /scan: what lies on the ground in this world, per item.
        void ShowScan()
        {
            if (world == "\u2014" || map == null) { Reply("`oYerdeki eşyalar için bir dünyaya girin."); return; }
            var floating = worldLog.Floating();
            long locks = floating.Sum(f => (LockWorth(f.Item) ?? 0) * f.Count);
            var rows = floating.Take(LogRows).Select(f => (f.Item, $"`w{f.Count} `o{Items()?[f.Item]?.Name ?? "eşya " + f.Item}"));
            ListPanel($"{world} - Yerdeki Eşyalar", 6016, "zeus_scan", rows, "Bu dünyada yerde eşya yok.",
                $"{floating.Count} çeşit, toplam {floating.Sum(f => f.Count)} adet" + (locks > 0 ? $" - yerdeki kilitler: {GameFeatures.LocksText(locks)}" : "") + ".");
        }
        // /hotkeys: every binding with a remove button; "Yeni kısayol" waits for the chord to be pressed.
        void ShowHotkeys()
        {
            if (local?.Connected != true) return;
            var dialog = new System.Text.StringBuilder();
            void Line(string line) => dialog.Append(line).Append('\n');
            Line(GameFeatures.DialogTheme);
            Line($"add_label_with_icon|big|`9{T("Kısayollar")}``|left|{LogIcons.Logs}|");
            Line(GameFeatures.SmallText($"`7{T("Oyun penceresi öndeyken klavye veya fare kısayoluna basıldığında atanan komut çalışır.")}"));
            Line("add_spacer|small|");
            shownHotkeys = hotkeys.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
            if (shownHotkeys.Count == 0) Line($"add_textbox|`o{T("Henüz kısayol yok.")}|left|");
            for (int i = 0; i < shownHotkeys.Count; i++)
            {
                string chord = shownHotkeys[i];
                Line($"add_label_with_icon|small|`9{chord} `o-> `w{T(hotkeys[chord])}{(HotkeyNames.TypesInChat(chord) ? " `4" + T("(sohbette de çalışır)") : "")}``|left|{LogIcons.Logs}|");
                Line($"add_button|zeus_hk_del_{i}|`4{T("Kaldır")}: {chord}|noflags|0|0|");
            }
            Line("add_spacer|small|");
            Line($"add_button|zeus_hk_add|`2{T("Yeni kısayol ekle")}|noflags|0|0|");
            Line(GameFeatures.SmallText($"`7{T("Tek harf, rakam veya boşluk tuşu sohbet yazarken de çalışır; Ctrl veya Alt ile birlikte ya da fare yan tuşlarıyla (Mouse4, Mouse5) kullanılması önerilir.")}"));
            Line("add_quick_exit|");
            Line($"end_dialog|zeus_hotkeys|{T("Kapat")}||");
            local.Send(GameFeatures.DialogPacket(dialog.ToString()));
        }
        // The command for a chord just pressed (or one being changed).
        void ShowHotkeyCommand(string chord)
        {
            if (local?.Connected != true) return;
            var dialog = new System.Text.StringBuilder();
            void Line(string line) => dialog.Append(line).Append('\n');
            Line(GameFeatures.DialogTheme);
            Line($"add_label_with_icon|big|`9{T("Kısayol")}: `w{chord}``|left|{LogIcons.Logs}|");
            if (HotkeyNames.TypesInChat(chord)) Line(GameFeatures.SmallText($"`4{T("Bu tuş sohbet yazarken de komutu çalıştırır.")}"));
            Line($"add_text_input|zeus_hk_command|{T("Komut")}|{hotkeys.GetValueOrDefault(chord, "")}|60|");
            Line(GameFeatures.SmallText($"`7{T("Örnek: /topla, /win1, /win2, /daw, /cd 10, /host, /scan")}"));
            Line($"embed_data|zeus_hk_key|{chord}");
            Line($"end_dialog|zeus_hotkey_set|{T("Vazgeç")}|{T("Kaydet")}|");
            local.Send(GameFeatures.DialogPacket(dialog.ToString()));
        }
        void RunHotkey(string chord)
        {
            if (local?.Connected != true) return;
            if (hotkeyCaptureUntil != 0)
            {
                if (chord == HotkeyNames.Cancel) { hotkeyCaptureUntil = 0; Reply("`oYeni kısayol ekleme iptal edildi."); return; }
                if (Environment.TickCount64 < hotkeyCaptureUntil) { hotkeyCaptureUntil = 0; ShowHotkeyCommand(chord); return; }
                hotkeyCaptureUntil = 0;
            }
            if (!hotkeys.TryGetValue(chord, out string? command)) return;
            Telemetry.Log($"Kısayol {chord}: {command}", "TANI");
            if (HandleCommand(command)) return;
            upstream?.Send(Protocol.TextPacket(2, "action|input\n|text|" + command)); // a game command (/ghost, /msg ...)
        }
        // /language: one button per language, in its own name; the title in English and the current language.
        void ShowLanguages()
        {
            if (local?.Connected != true) return;
            var dialog = new System.Text.StringBuilder();
            void Line(string line) => dialog.Append(line).Append('\n');
            Line(GameFeatures.DialogTheme);
            Line($"add_label_with_icon|big|`9Language / {T("Dil")}``|left|{LanguageIcon}|");
            Line(GameFeatures.SmallText($"`7{T("Zeus mesajları, panelleri ve konsolu seçilen dilde gösterilir.")}"));
            Line("add_spacer|small|");
            foreach (var (code, name) in Translator.Languages)
                Line($"add_button|zeus_lang_{code}|{(code == Translator.Language ? "`9> " : "`w")}{GameFeatures.ToGameText(name)}{(code == Translator.Language ? " <" : "")}|noflags|0|0|");
            Line("add_quick_exit|");
            Line($"end_dialog|zeus_language|{T("Kapat")}||");
            local.Send(GameFeatures.DialogPacket(dialog.ToString()));
        }
        void SetLanguage(string code)
        {
            Translator.Language = code;
            LanguageChanged?.Invoke(Translator.Language);
            Keep(quiet: true);
            Reply($"`wLanguage / {T("Dil")}: `9{GameFeatures.ToGameText(Translator.NameOf(Translator.Language))}");
        }
        // ---- /host: casino hosting ----
        bool HostReady(int side, out (int X, int Y) spot)
        {
            spot = default;
            var chosen = side == 1 ? hostPos1 : hostPos2;
            if (chosen == null || !hostWorld.Equals(world, StringComparison.OrdinalIgnoreCase))
            { Reply($"`4Pos {side} bu dünyada ayarlanmamış. `oOyuncunun yerinde durup `w/pos{side} `oyazın."); return false; }
            spot = chosen.Value;
            return true;
        }
        void SetHostPos(int side)
        {
            if (world == "—" || !positionKnown) { Reply("`4Konum bilinmiyor. `oBir dünyaya girip hareket ettikten sonra tekrar deneyin."); return; }
            if (!hostWorld.Equals(world, StringComparison.OrdinalIgnoreCase)) { hostWorld = world; hostPos1 = hostPos2 = null; hostPot = 0; }
            var spot = ((int)MathF.Floor(posX / 32), (int)MathF.Floor(posY / 32));
            var old = side == 1 ? hostPos1 : hostPos2;
            if (side == 1) hostPos1 = spot; else hostPos2 = spot;
            if (old is { } was && was != hostPos1 && was != hostPos2) MarkSpot(was.X, was.Y, 0);
            ShowHostMarks();
            Reply($"`wPos {side} kaydedildi: `9{spot.Item1}, {spot.Item2}");
        }
        // The login: the game checks its items.dat against the server's hash. When the server's is the
        // original file's, the game is given the patched file's, so it keeps the Zeus markers.
        byte[] SwapItemsHash(byte[] packet)
        {
            markersActive = false;
            if (ItemsMarkers is not { } im || Protocol.ReadVariants(packet) is not { } values
                || values.FirstOrDefault(v => v.Index == 1) is not { Bytes.Length: 4 } hash) return packet;
            uint server = BinaryPrimitives.ReadUInt32LittleEndian(hash.Bytes);
            markersActive = server == im.OriginalHash;
            Telemetry.Log($"items.dat: sunucu {server:X8}, yerel {im.OriginalHash:X8}" + (markersActive ? $"; Zeus işaretleri için {im.PatchedHash:X8} verildi." : "; farklı, oyun güncel dosyayı indirecek."), "TANI");
            if (!markersActive) return packet;
            var patched = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(patched, im.PatchedHash);
            return Protocol.FunctionPacket(values.Select(v => v.Index == 1 ? v with { Bytes = patched } : v), packet);
        }
        // The saved spots, on this client only: Zeus's own marker (a green corner frame with P1 / P2) when the
        // game has the marker items, otherwise a glass Display Box over a big "1" or "2" background. Spots whose
        // tile holds extra data (a sign, a lock...) are left as they are.
        void MarkSpot(int x, int y, int side)
        {
            if (map == null || local?.Connected != true) return;
            byte[]? tile = side == 0 ? map.TileBytes(x, y, map.FlagsAt(x, y))
                : markersActive && ItemsMarkers is { } im ? map.TileBytes(x, y, map.FlagsAt(x, y), (ushort)im.Markers[side - 1])
                : map.TileBytes(x, y, map.FlagsAt(x, y), HostMarks.Frame, side == 1 ? HostMarks.One : HostMarks.Two);
            if (tile != null) local.Send(GameFeatures.TileUpdatePacket(x, y, tile));
        }
        void ShowHostMarks()
        {
            if (!hostWorld.Equals(world, StringComparison.OrdinalIgnoreCase)) return;
            if (hostPos1 is { } a) MarkSpot(a.X, a.Y, 1);
            if (hostPos2 is { } b && b != hostPos1) MarkSpot(b.X, b.Y, 2);
        }
        bool IsHostSpot(int x, int y) => hostWorld.Equals(world, StringComparison.OrdinalIgnoreCase) && (hostPos1 == (x, y) || hostPos2 == (x, y));
        // Locks lying around a spot (within one tile): their WL worth and who dropped them.
        (long Worth, string Text) LocksAt((int X, int Y)? spot)
        {
            if (spot == null || !hostWorld.Equals(world, StringComparison.OrdinalIgnoreCase)) return (0, "`7ayarlanmadı");
            // A lock between the two spots belongs to the closer one.
            var other = spot == hostPos1 ? hostPos2 : hostPos1;
            int Distance(WorldObject o, (int X, int Y) s) => Math.Max(Math.Abs((int)Math.Floor(o.X / 32) - s.X), Math.Abs((int)Math.Floor(o.Y / 32) - s.Y));
            var near = worldLog.Near(spot.Value.X, spot.Value.Y, 1)
                .Where(o => LockWorth(o.Object.Item) > 0 && (other == null || Distance(o.Object, spot.Value) < Distance(o.Object, other.Value))).ToList();
            long worth = near.Sum(o => LockWorth(o.Object.Item)!.Value * o.Object.Count);
            string who = string.Join(", ", near.Select(o => o.Player).Where(n => n != null).Distinct());
            return (worth, $"`w{spot.Value.X}, {spot.Value.Y} `o- yerde: " + (worth > 0 ? $"`9{GameFeatures.LocksText(worth)}" + (who.Length > 0 ? $" `7({who})" : "") : "`7bahis yok"));
        }
        long Payout() => hostPot - hostPot * hostTax / 100;
        void ShowHost()
        {
            if (local?.Connected != true) return;
            var dialog = new System.Text.StringBuilder();
            void Line(string line) => dialog.Append(line).Append('\n');
            void Button(string id, string label) => Line($"add_button|{id}|{T(label)}|noflags|0|0|");
            var (worth1, side1) = LocksAt(hostPos1);
            var (worth2, side2) = LocksAt(hostPos2);
            Line(GameFeatures.DialogTheme);
            Line($"add_label_with_icon|big|`9{T("Host Paneli")}``|left|{LogIcons.Spins}|");
            Line("add_spacer|small|");
            Line($"add_label_with_icon|small|`9Pos 1: {T(side1)}``|left|{GameFeatures.WorldLock}|");
            Line($"add_label_with_icon|small|`9Pos 2: {T(side2)}``|left|{GameFeatures.WorldLock}|");
            if (worth1 > 0 && worth2 > 0)
                Line(GameFeatures.SmallText($"{(worth1 == worth2 ? "`2" + T("Bahisler eşit.") : "`4" + T($"Bahisler eşit değil: fark {GameFeatures.LocksText(Math.Abs(worth1 - worth2))}."))}"));
            Line("add_spacer|small|");
            Line($"add_label_with_icon|small|`9{T("Toplanan bahis")}: `w{(hostPot > 0 ? GameFeatures.LocksText(hostPot) : "0 WL")}``|left|{GameFeatures.DiamondLock}|");
            Line($"add_label_with_icon|small|`9{T("Kazanana ödeme")}: `2{(hostPot > 0 ? GameFeatures.LocksText(Payout()) : "-")} `7(%{hostTax} {T("vergi")}: {GameFeatures.LocksText(hostPot - Payout())})``|left|{GameFeatures.BlueGemLock}|");
            Line($"add_text_input|zeus_host_tax|{T("Vergi %")}|{hostTax}|2|");
            Line("add_spacer|small|");
            Button("zeus_h_pos1", "Pos 1 burası");
            Button("zeus_h_pos2", "Pos 2 burası");
            Button("zeus_h_collect", "Bahisleri topla");
            Button("zeus_h_win1", "Kazanan: Pos 1");
            Button("zeus_h_win2", "Kazanan: Pos 2");
            Button("zeus_h_reset", "Toplananı sıfırla");
            Line("add_quick_exit|");
            Line($"end_dialog|zeus_host|{T("Kapat")}||");
            local.Send(GameFeatures.DialogPacket(dialog.ToString()));
        }
        // /topla: to pos 1, to pos 2 (the game picks the bets up on arrival), then back where the host stood.
        void CollectBets()
        {
            if (!HostReady(1, out var first) || !HostReady(2, out var second)) return;
            if (map == null || !positionKnown) { Reply("`4Konum bilinmiyor."); return; }
            var start = ((int)MathF.Floor(posX / 32), (int)MathF.Floor(posY / 32));
            long id = mapId;
            WalkTo(first.X, first.Y);
            Later(700, () => { if (mapId == id) WalkTo(second.X, second.Y); });
            Later(1400, () => { if (mapId == id) WalkTo(start.Item1, start.Item2); });
            Later(2200, () => { if (mapId == id) Reply($"`wHost: `oBahisler toplandı. Toplanan: `9{GameFeatures.LocksText(hostPot)}"); });
        }
        // /win1, /win2: to the winner's spot, then the pot minus tax is dropped there; the pot starts over.
        void PayWinner(int side)
        {
            if (!HostReady(side, out var spot)) return;
            if (hostPot <= 0) { Reply("`4Toplanan bahis yok. `oÖnce `w/topla `oile bahisleri toplayın."); return; }
            long pay = Payout(), id = mapId;
            WalkTo(spot.X, spot.Y);
            Later(600, () =>
            {
                if (mapId != id) return;
                DropPayout(pay, () =>
                {
                    Activity?.Invoke(ActivityKind.Game, $"Host: Pos {side} kazandı, ödeme {GameFeatures.LocksText(pay)} (vergi %{hostTax}).");
                    hostPot = 0;
                });
            });
        }
        // Drops an amount in WL with as few locks as owned: Blue Gem Locks, Diamond Locks, then World Locks
        // (a Diamond Lock is broken when the World Locks fall short).
        void DropPayout(long amount, Action paid)
        {
            if (!StartDrop()) return;
            int wl = GameFeatures.WorldLock, dl = GameFeatures.DiamondLock, bgl = GameFeatures.BlueGemLock;
            Owned([bgl, dl, wl], have =>
            {
                int bglUse = (int)Math.Min(have[bgl], amount / 10000);
                long rest = amount - bglUse * 10000L;
                int dlUse = (int)Math.Min(have[dl], rest / 100);
                rest -= dlUse * 100L;
                if (rest > 200 || dlUse > 200) { Finish("`4Ödeme yapılamadı. `oYeterli Blue Gem Lock veya Diamond Lock yok."); return; }
                int wlUse = (int)rest;
                int breaks = wlUse > have[wl] ? (wlUse - have[wl] + 99) / 100 : 0;
                if (breaks > have[dl] - dlUse) { Finish("`4Yetersiz bakiye."); return; }
                if (have[wl] + breaks * 100 > 200) { Finish("`4Ödeme yapılamadı. `oKilit bozulursa World Lock sayısı 200'ü aşar; önce bir kısmını bırakın."); return; }
                var parts = new List<string>();
                bool first = true;
                void Drop(int item, int count)
                {
                    if (count <= 0) return;
                    if (first) DropNow(item, count); else DropFresh(item, count);
                    first = false; parts.Add(Amount(count, item));
                }
                Drop(bgl, bglUse);
                Drop(dl, dlUse);
                if (breaks == 0) Drop(wl, wlUse);
                else if (wlUse > 0) { BreakThenDrop(dl, breaks, (wl, wlUse)); parts.Add(Amount(wlUse, wl)); }
                Finish(parts.Count == 0 ? "`oÖdenecek bir miktar yok." : "`2Bırakıldı: " + Joined(parts).TrimEnd('.') + (breaks > 0 ? $" `o({breaks} Diamond Lock bozuldu)." : "`o."));
                if (parts.Count > 0) paid();
            });
        }
        long? LockValue(string name) => Items()?.IdOf(name) is int id ? LockWorth(id) : null;
        static long? LockWorth(int item) => item switch { GameFeatures.WorldLock => 1, GameFeatures.DiamondLock => 100, GameFeatures.BlueGemLock => 10000, _ => null };
        // /logs: a choice of the two logs, as icon tiles like /wrench.
        void ShowLogs()
        {
            if (local?.Connected != true) return;
            var dialog = new System.Text.StringBuilder();
            void Line(string line) => dialog.Append(line).Append('\n');
            Line(GameFeatures.DialogTheme);
            Line($"add_label_with_icon|big|`9{T("Kayıtlar")}``|left|{LogIcons.Logs}|");
            Line(GameFeatures.SmallText($"`7{T("Bu oturumda girilen tüm dünyalardaki oyuncuların kayıtları, en yenisi üstte.")}"));
            Line("add_spacer|small|");
            Line("text_scaling_string|Drop / Collect|");
            Line($"add_button_with_icon|zeus_log_drops|`w{T("Drop / Collect")} `7({worldLog.Drops.Count})|staticBlueFrame|{LogIcons.Drops}||");
            Line($"add_button_with_icon|zeus_log_spins|`w{T("Son Spinler")} `7({worldLog.Spins.Count})|staticBlueFrame|{LogIcons.Spins}||");
            Line("add_button_with_icon||END_LIST|noflags|0||");
            Line("add_quick_exit|");
            Line("end_dialog|zeus_logs|||");
            local.Send(GameFeatures.DialogPacket(dialog.ToString()));
        }
        void ShowDropLog()
        {
            var rows = worldLog.Drops.Take(LogRows).Select(e => (e.Item, DescribeDrop(e, plain: false) + $" `7- {e.World}, {WorldLog.Ago(e.At)}"));
            ListPanel("Drop / Collect Kayıtları", LogIcons.Drops, "zeus_droplog", rows, "Henüz bir drop veya collect kaydı yok.",
                "Oyun, eşyayı kimin bıraktığını bildirmez; \"tahmini\" yazan kayıtlarda eşyanın düştüğü yere en yakın oyuncu gösterilir.");
        }
        void ShowSpinLog()
        {
            var rows = worldLog.Spins.Take(LogRows).Select(e =>
            {
                string modes = string.Join("  ", new[] { remeMode ? $"REME {GameFeatures.Reme(e.Number)}" : null, qqMode ? $"QQ {GameFeatures.Qq(e.Number)}" : null }.Where(m => m != null));
                return (LogIcons.Spins, $"`{e.Color}{e.Number}`` `w{e.Player}{(modes.Length > 0 ? " `9" + modes : "")} `7- {e.World}, {WorldLog.Ago(e.At)}");
            });
            ListPanel("Son Spinler", LogIcons.Spins, "zeus_spinlog", rows, "Henüz bir spin kaydı yok.");
        }
        string DescribeDrop(DropLogEntry e, bool plain)
        {
            string item = Items()?[e.Item]?.Name ?? $"eşya {e.Item}";
            string who = e.Player is { Length: > 0 } p ? p : "Bilinmeyen oyuncu";
            if (plain) return $"{who} {(e.Collected ? "aldı" : "bıraktı")}: {e.Count} {item} ({e.World})";
            return $"`w{who}{(!e.Collected && e.Player != null ? " `7(tahmini)" : "")} {(e.Collected ? "`2aldı" : "`4bıraktı")} `o{e.Count} {item}";
        }
        void ShowWorld()
        {
            if (map == null || world == "—") { Reply("`oDünya bilgisi için bir dünyaya girin."); return; }
            string lockText = map.MainLock() is { } main
                ? $"`w{main.Item} `o- Sahibi: `w{(lockOwner.Length > 0 ? lockOwner : "UID " + main.Info.Owner)}`o - Erişiminiz: {(main.Info.Owner == userId || main.Info.Access.Contains(userId) ? "`2var" : "`4yok")}"
                : "`oKilitsiz dünya";
            Reply($"`wDünya: `9{world} `o({map.Width}x{map.Height}) `o- Oyuncu: `w{playerNames.Count + 1} `o- Kilit: {lockText}");
        }
        // /game: casino payout. Both players bet the amount; the winner gets both bets minus the tax.
        void Game(string argument)
        {
            var parts = argument.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            long? bet = parts.Length > 0 ? GameFeatures.ParseLocks(parts[0]) : null;
            decimal tax = 10;
            bool taxOk = parts.Length < 2 || decimal.TryParse(parts[1].TrimEnd('%').Replace(',', '.'), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out tax) && tax is >= 0 and <= 50;
            if (bet == null || !taxOk)
            {
                Usage("/game", "<bahis> [vergi %]", "Casino ödemesi: iki bahsin toplamından vergi düşülür (varsayılan %10).", ("/game 50", "50 WL"), ("/game 2dl", ""), ("/game 1bgl 5", "%5 vergi"));
                return;
            }
            long pot = bet.Value * 2, cut = (long)Math.Round(pot * tax / 100m, MidpointRounding.AwayFromZero), win = pot - cut;
            Reply($"`wBahis: `9{GameFeatures.LocksText(bet.Value)} `o- Toplam: `w{GameFeatures.LocksText(pot)} `o- Vergi (%{tax:0.#}): `4{GameFeatures.LocksText(cut)} `o- Kazanana: `2{GameFeatures.LocksText(win)}");
        }
        // One window of the Telephone call (Sales-Man 53785, "100 Diamond Locks -> Blue Gem Lock"); true = handled
        // (the window is not shown). Same steps as by hand, in the game's own dialog answers.
        bool PhoneStep(string markup)
        {
            if (upstream?.Connected != true) { PhoneEnd(); return false; }
            int? x = GameFeatures.DialogNumber(markup, "tilex"), y = GameFeatures.DialogNumber(markup, "tiley");
            string At(int? tx, int? ty) => $"tilex|{tx}|\ntiley|{ty}|\n";
            void Next(int stage) { phoneStage = stage; phoneUntil = Environment.TickCount64 + PhoneStepTimeout; }
            if (phoneStage == 1 && markup.Contains("|left|3898|", StringComparison.Ordinal) && x != null)
            {
                upstream.Send(Protocol.TextPacket(2, "action|dialog_return\ndialog_name|phonecall\n" + At(x, y) + "num|-2|\ndial|53785\n"));
                Next(2); return true;
            }
            if (phoneStage == 2 && markup.Contains("|left|4358|", StringComparison.Ordinal))
            {
                upstream.Send(Protocol.TextPacket(2, "action|dialog_return\ndialog_name|phonecall\n" + At(x, y) + "num|53785|\nbuttonClicked|chc5\n"));
                Next(3); return true;
            }
            if (phoneStage is 3 or 4 && markup.Contains("|left|7188|", StringComparison.Ordinal))
            {
                if (markup.Contains("fast delivery", StringComparison.OrdinalIgnoreCase))
                {
                    phoneDone++;
                    if (inventory != null)
                    {
                        inventory[GameFeatures.DiamondLock] = Math.Max(0, inventory.GetValueOrDefault(GameFeatures.DiamondLock) - 100);
                        inventory[GameFeatures.BlueGemLock] = inventory.GetValueOrDefault(GameFeatures.BlueGemLock) + 1;
                    }
                    if (phoneDone < phoneCalls && phoneClick != null)
                    {
                        // The next 100: the same wrench on the same phone again, after a short pause.
                        Next(1);
                        byte[] again = phoneClick; int channel = phoneClickChannel, flags = phoneClickFlags;
                        Later(350, () => { if (phoneStage == 1 && upstream?.Connected == true) upstream.Send(again, channel, flags); });
                        return true;
                    }
                    PhoneEnd();
                    return true;
                }
                if (phoneStage == 4) { PhoneEnd(); return false; } // confirmed once already: show what the game says
                upstream.Send(Protocol.TextPacket(2, "action|dialog_return\ndialog_name|phonecall\n" + At(x, y) + "num|-34|\nbuttonClicked|chc0\n"));
                Next(4);
                return true;
            }
            // Anything else: the game's window is shown as usual (e.g. not enough Diamond Locks).
            Telemetry.Log($"Telefon: beklenmeyen pencere (adım {phoneStage}), arama durdu.", "TANI");
            PhoneEnd();
            return false;
        }
        // The call is over: say how many were converted (only once, for the whole click).
        void PhoneEnd()
        {
            phoneStage = 0; phoneClick = null;
            if (phoneDone > 0) Reply($"`2{phoneDone * 100} Diamond Lock, {phoneDone} Blue Gem Lock'a çevrildi.");
            Telemetry.Log($"Telefon: {phoneDone}/{phoneCalls} çevirme tamamlandı.", "TANI");
            phoneDone = 0; phoneCalls = 0;
        }
        void SetWrenchMode(bool enabled, bool announce = true)
        {
            wrenchMode = enabled;
            if (announce) Reply(enabled
                ? $"`wWrench Modu: `2AÇIK `o- Sol tık: `w{WrenchName(wrenchLeft)}`o, sağ tık: `w{WrenchName(wrenchRight)}`o. Ayarlar için `w/wrench`o."
                : "`wWrench Modu: `4KAPALI `o- Oyunculara tıklandığında profil penceresi açılır.");
        }
        static string WrenchName(string action) => action switch { "kick" => "Kick", "worldban" => "Ban", _ => "Pull" };
        // Wrench mode: the client wrenched a player. True = handled (the action went to the server).
        bool Wrench(byte[] data, string text)
        {
            if (upstream?.Connected != true) return false;
            var match = System.Text.RegularExpressions.Regex.Match(text, @"netid\|(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!match.Success || !int.TryParse(match.Groups[1].Value, out int target) || target == localNetId) return false;
            // The button pressed last in the game decides (left when the mouse is not watched).
            long now = System.Diagnostics.Stopwatch.GetTimestamp(), left = LeftClickAt, right = RightClickAt;
            bool rightClick = right > left && (now - right) * 1000 / System.Diagnostics.Stopwatch.Frequency < 2000;
            string chosen = rightClick ? wrenchRight : wrenchLeft;
            upstream.Send(data);
            upstream.Send(Protocol.TextPacket(2, $"action|dialog_return\ndialog_name|popup\nnetID|{target}|\nnetID|{target}|\nbuttonClicked|{chosen}\n"));
            suppressPopupUntil = Environment.TickCount64 + 1500;
            Telemetry.Log($"Wrench: {(rightClick ? "sağ" : "sol")} tık, netID {target}, işlem {chosen}.", "TANI");
            return true;
        }
        string SettingsSummary() => $"Reme: {OnOff(remeMode)} - QQ: {OnOff(qqMode)} - Ping: {OnOff(pingTag)} - Anti Gravity: {OnOff(antiGravity)} - Pathfinding: {OnOff(pathMode)} - Kapı Görünümü: {OnOff(gateView)} - Wrench: {OnOff(wrenchMode)} - Oto Erişim: {OnOff(autoAccess)} - Fast Drop: {OnOff(fastDrop)} - Mod Algılama: {OnOff(modDetect)}";
        void ApplyAntiGravity()
        {
            if (!antiGravity || local?.Connected != true || localNetId == 0) return;
            local.Send(GameFeatures.AntiGravityPlace());
            Later(1000, () =>
            {
                if (!antiGravity || local?.Connected != true || localNetId == 0) return;
                foreach (var packet in GameFeatures.AntiGravityActivate(localNetId, posX, posY)) local.Send(packet);
            });
        }
        void SetAntiGravity(bool enabled, bool announce = true)
        {
            if (antiGravity == enabled)
            {
                if (announce) Reply($"`wAnti Gravity zaten {OnOff(enabled)}`o.");
                return;
            }
            antiGravity = enabled;
            bool inWorld = localNetId != 0 && Protocol.ValidWorld(world);
            if (enabled) ApplyAntiGravity();
            else if (inWorld && local?.Connected == true)
            {
                // The generator exists only in the client's copy of the world: take it away and put
                // back what really stands there. No relog needed.
                int original = map?.Inside(GameFeatures.AntiGravityX, GameFeatures.AntiGravityY) == true
                    ? map.Tiles[GameFeatures.AntiGravityY * map.Width + GameFeatures.AntiGravityX].Foreground : 0;
                foreach (var packet in GameFeatures.AntiGravityRemove(original)) local.Send(packet);
            }
            if (announce)
                Reply(enabled
                    ? "`wAnti Gravity: `2AÇIK `o- Yerçekimi azaltıldı; her dünyada kendiliğinden açılır." + (inWorld ? "" : " Bir dünyaya girdiğinizde devreye girecek.")
                    : "`wAnti Gravity: `4KAPALI `o- Yerçekimi normale döndü.");
        }
        // Shift clicks can choose a route once the cursor resolves to a tile.
        void SetPathMode(bool enabled, bool announce = true)
        {
            if (pathMode == enabled)
            {
                if (announce) Reply($"`wPathfinding zaten {OnOff(enabled)}`o.");
                return;
            }
            pathMode = enabled;
            pendingShift = null; suppressTileUntil = 0;
            ReachTick();
            pathZoomActive = enabled && map != null && localNetId != 0;
            if (enabled) camera.SetLevel(zoomLevel);
            if (enabled) Telemetry.Log(MouseHookActive ? "Path: oyun penceresindeki imleç konumu kullanılıyor." : "Path: fare izleme yok; harita ve koordinat seçimi kullanılabilir.", "TANI");
            if (announce)
                Reply(enabled
                    ? "`wPathfinding: `2AÇIK `o- `wShift + Sol Tık `oile seçilen karoya ışınlanılır. `4(Ban riski taşır)"
                    : "`wPathfinding: `4KAPALI `o- Tıklamalar normal çalışıyor.");
        }
        bool ReachAvailable() => lastCharacterState != null && map != null && localNetId != 0;
        byte[] WideReach(byte[] state)
        {
            var wide = state.ToArray();
            wide[6] = wide[7] = RangeBase + WideRange;
            return wide;
        }
        // Shows the wide range while Shift is held in path mode, the server's own range otherwise.
        void ReachTick()
        {
            bool want = pathMode && ReachAvailable() && IsShiftDown?.Invoke() == true;
            if (want == reachShown || lastCharacterState == null || local?.Connected != true) return;
            reachShown = want;
            local.Send(want ? WideReach(lastCharacterState) : lastCharacterState);
        }
        // A click while the wide range is shown: the client names the exact tile (tile change request,
        // or a state packet with the punch/place flag). It never reaches the server; Zeus walks there.
        bool ReachClick(byte[] data)
        {
            if (!reachShown) return false;
            int flags = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(16));
            bool click = data[4] == 3 || (data[4] == 0 && (flags & 0x600) != 0);
            if (!click) return false;
            // Shift was let go after the range was widened: drop the click, restore the range.
            if (IsShiftDown?.Invoke() != true) { ReachTick(); return true; }
            int x = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(48)), y = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(52));
            if (map == null || !map.Inside(x, y)) return true;
            // One click arrives as two packets (state + tile change) within a few ms.
            if (lastReachClick.Map == mapId && lastReachClick.X == x && lastReachClick.Y == y && Now() - lastReachClick.At < 300) return true;
            lastReachClick = (mapId, x, y, Now());
            pendingShift = null; suppressTileUntil = 0;
            Telemetry.Log($"Path tıklaması: oyunun bildirdiği karo {x},{y}, konum {(int)MathF.Floor(posX / 32)},{(int)MathF.Floor(posY / 32)} (geniş menzil).", "TANI");
            WalkTo(x, y);
            return true;
        }
        /// <summary>A click (tile change request) from the client while path mode is on. True = consumed.</summary>
        bool InterceptClick()
        {
            if (MouseHookActive) return Now() <= suppressTileUntil;
            if (IsShiftDown?.Invoke() != true) return false;
            ReportUnknownTarget();
            return true;
        }
        double PlayerTileX() => (posX + 16) / 32.0;
        double PlayerTileY() => (posY + 16) / 32.0;
        void DrainMouse()
        {
            for (int i = 0; i < 64 && MouseEvents.TryDequeue(out var mouse); i++) HandleMouse(mouse);
        }
        void ClearPathWorld()
        {
            map = null; mapId = 0; positionKnown = false;
            pathZoomActive = false;
            suppressTileUntil = 0;
            pendingClick = pendingShift = null; reportedTargets.Clear();
            camera.Reset(); walkLockUntil = cameraSettlesAt = 0;
        }
        void HandleMouse(MouseEvent mouse)
        {
            double clickedAt = mouse.Timestamp == 0 ? Now() : mouse.Timestamp * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (Now() - clickedAt > 250 || mouse.Width <= 0 || mouse.Height <= 0) return;
            suppressTileUntil = 0;
            if (mouse.WindowId != mouseWindow || mouse.Width != mouseWidth || mouse.Height != mouseHeight)
            {
                mouseWindow = mouse.WindowId; mouseWidth = mouse.Width; mouseHeight = mouse.Height; camera.Reset();
                pendingClick = pendingShift = null; reportedTargets.Clear();
            }
            if (mouse.Kind == MouseEventKind.Wheel)
            {
                // The wheel zooms the game as usual; the model counts the notches (relative level).
                wheelRemainder += mouse.Delta;
                int notches = (int)Math.Truncate(wheelRemainder);
                if (notches == 0) return;
                wheelRemainder -= notches;
                zoomLevel = Math.Clamp(zoomLevel + notches, -6, 4);
                camera.SetLevel(zoomLevel);
                pendingClick = pendingShift = null;
                cameraSettlesAt = Math.Max(cameraSettlesAt, clickedAt + 250);
                return;
            }
            if (map == null || localNetId == 0 || !positionKnown) return;
            pendingClick = pendingShift = null;
            reportedTargets.Clear();
            if (!mouse.Shift)
            {
                // An ordinary click: when the game answers with a tile change, it teaches the camera model.
                pendingClick = mouse; pendingClickAt = clickedAt;
                pendingPlayerX = PlayerTileX(); pendingPlayerY = PlayerTileY();
                pendingClickZoom = pathMode ? GameZoom?.Invoke() : null;
                return;
            }
            if (!pathMode || ReachAvailable()) return; // the game reports the tile itself (wide range)
            pendingShift = mouse; pendingShiftAt = clickedAt;
            suppressTileUntil = clickedAt + ShiftWaitMs;
            pendingShiftPlayerX = PlayerTileX(); pendingShiftPlayerY = PlayerTileY();
            pendingShiftVelX = (Now() - lastMovePacketAt < 300) ? velX : 0;
            pendingShiftVelY = (Now() - lastMovePacketAt < 300) ? velY : 0;
            pendingShiftZoom = GameZoom?.Invoke();
        }
        // A Shift click: a tile the game itself reports close to the player is exact and teaches the
        // scale of the current level; anything else is computed from the cursor and the known scale.
        void ResolveShift()
        {
            var mouse = pendingShift!; double at = pendingShiftAt;
            if (map == null || !positionKnown) { pendingShift = null; return; }
            if (Now() - at < ShiftWaitMs) return;
            pendingShift = null;
            double px = pendingShiftPlayerX, py = pendingShiftPlayerY;
            // Compensate for camera glide lag while player is running or falling:
            // Growtopia's 2D camera interpolation trails behind the player center by ~100ms horizontally and ~75ms vertically.
            double camPx = px, camPy = py;
            if (Math.Abs(pendingShiftVelX) > 40)
                camPx = Math.Clamp(px - (pendingShiftVelX * 0.10f) / 32.0, 0, (map.Width > 0 ? map.Width : 100));
            if (Math.Abs(pendingShiftVelY) > 60)
                camPy = Math.Clamp(py - (pendingShiftVelY * 0.075f) / 32.0, 0, (map.Height > 0 ? map.Height : 60));

            camera.SetZoom(pendingShiftZoom);
            bool cursorKnown = camera.TryTile(mouse.Width, mouse.Height, mouse.X, mouse.Y, camPx, camPy, out int cx, out int cy, map.Width, map.Height);
            var report = reportedTargets.LastOrDefault(t => t.At > at && t.At - at <= ShiftWaitMs + 100);
            bool reported = report.At > 0;
            int ix = (int)Math.Floor(px), iy = (int)Math.Floor(py);
            // Beyond reach the client reports the tile 3-5 steps away in the facing direction, so a
            // report is trusted only close to the player or when it agrees with the cursor.
            bool trusted = reported && (report.X != ix || report.Y != iy) && (cursorKnown
                ? Math.Max(Math.Abs(report.X - cx), Math.Abs(report.Y - cy)) <= 1
                : Math.Max(Math.Abs(report.X - ix), Math.Abs(report.Y - iy)) <= SafeReach);
            Telemetry.Log($"Path tıklaması: imleç {(cursorKnown ? $"{cx},{cy}" : "bilinmiyor")}, oyunun bildirdiği {(reported ? $"{report.X},{report.Y}" : "-")}, "
                + $"konum {ix},{iy}, ekran {mouse.X},{mouse.Y}/{mouse.Width}x{mouse.Height}, seviye {zoomLevel}, ölçek {(camera.CurrentScale is double cs ? cs.ToString("0.0") : "-")}, "
                + $"oyun yakınlaştırması {(pendingShiftZoom is double gz ? gz.ToString("0.0000") : "-")} ({GameZoomStatus?.Invoke() ?? "okuyucu yok"}).", "TANI");
            if (trusted)
            {
                if (cursorKnown || Math.Max(Math.Abs(report.X - ix), Math.Abs(report.Y - iy)) <= SafeReach)
                    Learn(mouse, px, py, report.X, report.Y, at);
                int targetX = cursorKnown ? Math.Clamp(cx, 0, map.Width - 1) : report.X;
                int targetY = cursorKnown ? Math.Clamp(cy, 0, map.Height - 1) : report.Y;
                WalkTo(targetX, targetY);
                return;
            }
            if (!cursorKnown)
            {
                ReportUnknownTarget();
                return;
            }
            WalkTo(Math.Clamp(cx, 0, map.Width - 1), Math.Clamp(cy, 0, map.Height - 1));
        }
        // ---- lock drops ----
        // Fallback only: when no probe item is known, a missing window is given up after about two round trips.
        int QueryTimeout() => (int)Math.Clamp(lastUpstreamRtt * 2 + 150, 300, 1200);
        // An item the player surely has and can drop (from the login backpack): asked last, its window
        // closes the round at once, so a missing lock costs no waiting. Its window is never shown or answered.
        int Probe()
        {
            var db = Items();
            if (inventory == null || db == null) return 0;
            foreach (var (id, count) in inventory)
                if (count > 0 && id is not (GameFeatures.WorldLock or GameFeatures.DiamondLock or GameFeatures.BlueGemLock)
                    && db[id] is { Droppable: true }) return id;
            return 0;
        }
        // Asks every window at once (plus the probe); `then` gets all answers in one round trip.
        void Owned(int[] items, Action<Dictionary<int, int>> then, Action? refused = null)
        {
            var counts = new Dictionary<int, int>();
            if (upstream?.Connected != true) { foreach (int id in items) counts[id] = 0; then(counts); return; }
            long deadline = Environment.TickCount64 + QueryTimeout();
            dropRefused = false;
            foreach (int id in items)
            {
                int item = id;
                dropQueries[item] = (owned =>
                {
                    counts[item] = owned;
                    if (counts.Count != items.Length) return;
                    if (dropRefused) { dropBusy = false; refused?.Invoke(); return; } // the game's own warning is enough
                    then(counts);
                }, deadline, ++dropOrder);
                upstream.Send(GameFeatures.DropRequest(item));
            }
            int probe = Probe();
            if (probe != 0 && !dropQueries.ContainsKey(probe))
            {
                dropQueries[probe] = (_ => { }, deadline, ++dropOrder);
                upstream.Send(GameFeatures.DropRequest(probe));
            }
        }
        void CdUsage() => Usage("/cd", "<miktar>", "World Lock bırakır (1-200); yetmezse Diamond Lock bozar.");
        void DdUsage() => Usage("/dd", "<miktar>", "Diamond Lock bırakır; yüzlükler Blue Gem Lock olarak gider.");
        void Finish(string message)
        {
            dropBusy = false; Reply(message);
            if (message.Contains("Bırakıldı:", StringComparison.Ordinal))
                Activity?.Invoke(ActivityKind.Good, GameFeatures.Plain(message).TrimEnd('.'));
        }
        const string NotEnough = "`4Yetersiz bakiye.";
        bool StartDrop()
        {
            if (upstream?.Connected != true || localNetId == 0) { Reply("`4Bırakma yapılamadı. `oÖnce bir dünyaya girin."); return false; }
            if (dropBusy) { Reply("`oÖnceki bırakma işlemi henüz tamamlanmadı."); return false; }
            dropBusy = true;
            return true;
        }
        // Answers the drop window of `item` with `count`.
        void DropNow(int item, int count) => upstream?.Send(GameFeatures.DropAnswer(item, count));
        // A further drop in the same command: the game closes every other drop window once one drop is done
        // (seen live: /dd 250 dropped the 2 BGL, and the 50 DL window came back to the player), so each next
        // kind asks for a fresh window and answers it in the same burst.
        void DropFresh(int item, int count) => BreakThenDrop(item, 0, (item, count));
        // Breaks locks and drops in one burst: the server applies them in order (break, break, open the
        // window, answer it), so nothing waits for a reply in between.
        void BreakThenDrop(int bigger, int breaks, params (int Item, int Count)[] drops)
        {
            for (int i = 0; i < breaks; i++) upstream?.Send(GameFeatures.ActivateItem(bigger));
            foreach (var (item, count) in drops)
            {
                upstream?.Send(GameFeatures.DropRequest(item));
                upstream?.Send(GameFeatures.DropAnswer(item, count));
                suppressDropWindow[item] = Environment.TickCount64 + 3000;
            }
        }
        static string Amount(int count, int item) => $"`w{count} {GameFeatures.LockName(item)}";
        static string Joined(IEnumerable<string> parts) => string.Join("`o, ", parts) + "`o.";

        // /daw: every World, Diamond and Blue Gem Lock in the backpack, all asked and dropped at once.
        void DropAllLocks()
        {
            if (!StartDrop()) return;
            int[] order = [GameFeatures.BlueGemLock, GameFeatures.DiamondLock, GameFeatures.WorldLock];
            var dropped = new List<string>();
            Owned(order, have =>
            {
                foreach (int item in order)
                    if (have[item] > 0)
                    {
                        if (dropped.Count == 0) DropNow(item, have[item]); else DropFresh(item, have[item]);
                        dropped.Add(Amount(have[item], item));
                    }
                Finish(dropped.Count == 0 ? "`oBırakılacak kilit bulunmuyor." : "`2Bırakıldı: " + Joined(dropped));
            });
        }

        // /cd N (1-200): N World Locks; Diamond Locks (and, if needed, a Blue Gem Lock) are broken to make them up.
        void DropWorldLocks(int count)
        {
            if (count is < 1 or > 200) { CdUsage(); return; }
            if (!StartDrop()) return;
            int wl = GameFeatures.WorldLock, dl = GameFeatures.DiamondLock, bgl = GameFeatures.BlueGemLock;
            Owned([wl, dl, bgl], have =>
            {
                if (have[wl] >= count) { DropNow(wl, count); Finish($"`2Bırakıldı: {Amount(count, wl)}`o."); return; }
                if (have[wl] + have[dl] * 100 + have[bgl] * 10000 < count) { Finish(NotEnough); return; }
                int breaks = (count - have[wl] + 99) / 100;
                if (have[wl] + breaks * 100 > 200)
                { Finish("`4Bırakma yapılamadı. `oKilit bozulursa World Lock sayısı 200'ü aşar; önce bir kısmını bırakın."); return; }
                int bglBreaks = have[dl] >= breaks ? 0 : (breaks - have[dl] + 99) / 100;
                if (bglBreaks > 0 && have[dl] + bglBreaks * 100 > 200)
                { Finish("`4Bırakma yapılamadı. `oBlue Gem Lock bozulursa Diamond Lock sayısı 200'ü aşar; önce bir kısmını bırakın."); return; }
                for (int i = 0; i < bglBreaks; i++) upstream?.Send(GameFeatures.ActivateItem(bgl));
                BreakThenDrop(dl, breaks, (wl, count));
                Finish($"`2Bırakıldı: {Amount(count, wl)} `o({(bglBreaks > 0 ? $"{bglBreaks} Blue Gem Lock ve " : "")}{breaks} Diamond Lock bozuldu).");
            });
        }

        // /dd N: N Diamond Locks' worth (1 Blue Gem Lock = 100 DL). The hundreds go as Blue Gem Locks,
        // the rest as Diamond Locks; a Blue Gem Lock is broken when the Diamond Locks fall short.
        // 200 BGL = /dd 20000.
        void DropDiamondLocks(int count)
        {
            if (count < 1) { DdUsage(); return; }
            if (!StartDrop()) return;
            int dl = GameFeatures.DiamondLock, bgl = GameFeatures.BlueGemLock;
            Owned([dl, bgl], have =>
            {
                if (have[dl] + (long)have[bgl] * 100 < count) { Finish(NotEnough); return; }
                int bglDrop = Math.Min(count / 100, have[bgl]);
                int dlDrop = count - bglDrop * 100;  // under 100, unless there are not enough BGL (then the DL cover it)
                int breaks = dlDrop > have[dl] ? (dlDrop - have[dl] + 99) / 100 : 0;
                if (have[dl] + breaks * 100 > 200)
                { Finish("`4Bırakma yapılamadı. `oBlue Gem Lock bozulursa Diamond Lock sayısı 200'ü aşar; önce bir kısmını bırakın."); return; }
                var parts = new List<string>();
                if (bglDrop > 0) parts.Add(Amount(bglDrop, bgl));
                if (dlDrop > 0) parts.Add(Amount(dlDrop, dl));
                // The windows asked a moment ago are still open: they are answered straight away.
                if (breaks == 0)
                {
                    if (bglDrop > 0) DropNow(bgl, bglDrop);
                    if (dlDrop > 0) { if (bglDrop > 0) DropFresh(dl, dlDrop); else DropNow(dl, dlDrop); }
                }
                else
                {
                    if (bglDrop > 0) DropNow(bgl, bglDrop);
                    BreakThenDrop(bgl, breaks, (dl, dlDrop));
                }
                Finish("`2Bırakıldı: " + Joined(parts).TrimEnd('.') + (breaks > 0 ? $" `o({breaks} Blue Gem Lock bozuldu)." : "`o."));
            });
        }

        // Sends the client one gate painted by its state (green open, red closed), or as it really is.
        bool PaintGate(int x, int y, bool painted)
        {
            if (map == null || local?.Connected != true) return false;
            ushort real = map.FlagsAt(x, y);
            bool open = map.Passable(x, y, userId);
            ushort flags = painted ? (ushort)((real & ~GameFeatures.PaintMask) | (open ? GameFeatures.PaintGreen : GameFeatures.PaintRed)) : real;
            if (map.TileBytes(x, y, flags) is not { } tile) return false;
            local.Send(GameFeatures.TileUpdatePacket(x, y, tile));
            return true;
        }
        (int Open, int Closed) PaintGates(bool painted)
        {
            int open = 0, closed = 0;
            if (map == null) return (0, 0);
            foreach (var (x, y, isOpen) in map.Gates(userId).ToList())
                if (PaintGate(x, y, painted)) { if (isOpen) open++; else closed++; }
            return (open, closed);
        }
        void SetGateView(bool enabled, bool announce = true)
        {
            if (!announce) { if (map != null && local?.Connected == true) PaintGates(enabled); gateView = enabled; return; }
            if (map == null || local?.Connected != true) { gateView = enabled; Reply(enabled ? "`wKapı Görünümü: `2AÇIK `o- Bir dünyaya girildiğinde kapılar renklendirilir." : "`wKapı Görünümü: `4KAPALI"); return; }
            var (open, closed) = PaintGates(enabled);
            gateView = enabled;
            if (!enabled) { Reply("`wKapı Görünümü: `4KAPALI `o- Kapıların gerçek görünümü geri yüklendi."); return; }
            Reply(open + closed == 0
                ? "`wKapı Görünümü: `2AÇIK `o- Bu dünyada kapı bulunmuyor."
                : $"`wKapı Görünümü: `2AÇIK `o- `2{open} geçilebilir `o(yeşil), `4{closed} geçilemez `o(kırmızı) kapı gösteriliyor.");
        }
        // On entering the first world after logging in: the user id and the locks in the backpack.
        void ShowAccount()
        {
            if (local?.Connected != true) return;
            string balance = inventory == null ? "" : GameFeatures.Balance(inventory);
            Reply($"`wHesap UID: `^{userId}" + (balance.Length > 0 ? $" `o- `wBakiye: {balance}" : " `o- `wBakiye: `oKilit bulunmuyor"));
        }
        void ReportUnknownTarget() => PathResult(Failed("hedef karo belirlenemedi"));
        static string Seconds(double seconds) => "`9(" + seconds.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + " sn)";
        static string Failed(string reason, double? seconds = null) => $"`4Pathfinding başarısız: {reason}." + (seconds is double t ? " " + Seconds(t) : "");
        void NoteTarget(byte[] data, bool tileRequest)
        {
            int x = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(48)), y = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(52));
            if (map != null ? !map.Inside(x, y) : x < 0 || y < 0) return;
            reportedTargets.Add((Now(), x, y));
            if (reportedTargets.Count > 16) reportedTargets.RemoveAt(0);
            // The first report after an ordinary click belongs to that click.
            if (pendingClick != null)
            {
                var click = pendingClick; pendingClick = null;
                int px = (int)Math.Floor(pendingPlayerX), py = (int)Math.Floor(pendingPlayerY);
                bool close = Math.Max(Math.Abs(x - px), Math.Abs(y - py)) <= SafeReach;
                if (tileRequest && Now() - pendingClickAt <= ShiftWaitMs && (x != px || y != py) && close
                    && Math.Abs(PlayerTileX() - pendingPlayerX) <= 0.15 && Math.Abs(PlayerTileY() - pendingPlayerY) <= 0.15)
                {
                    camera.SetZoom(pendingClickZoom);
                    Learn(click, pendingPlayerX, pendingPlayerY, x, y, pendingClickAt);
                }
            }
        }
        // State packets carry a tile only while the player is punching: the punch target.
        void NoteStateTarget(byte[] data)
        {
            if (pendingShift == null || (BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(16)) & 0x800) == 0) return;
            int x = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(48)), y = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(52));
            if ((x == 0 && y == 0) || x < 0 || y < 0) return;
            NoteTarget(data, tileRequest: false);
        }
        // A click the game resolved to a tile teaches the camera: screen point + exact tile at the current level.
        void Learn(MouseEvent click, double playerX, double playerY, int tileX, int tileY, double clickedAt)
        {
            if (clickedAt < cameraSettlesAt || !pathMode) return; // the camera was still moving, or the zoom is not Zeus's
            int before = camera.SampleCount;
            camera.AddSample(click.Width, click.Height, click.X, click.Y, playerX, playerY, tileX, tileY, map?.Width ?? 0, map?.Height ?? 0);
            if (camera.SampleCount != before && camera.SampleCount <= 8)
                Telemetry.Log($"Path: kamera örneği {camera.SampleCount} (seviye {zoomLevel}, ölçek {(camera.CurrentScale is double cs ? cs.ToString("0.0") : "-")}).", "TANI");
        }
        void PathResult(string text)
        {
            if (local?.Connected == true) local.Send(GameFeatures.TextOverlayPacket(text));
            Telemetry.Log("Path: " + System.Text.RegularExpressions.Regex.Replace(text, "`.", ""), "TANI");
        }
        void FinalizeWalk(int ex, int ey, int pathCount, int tx, int ty, double seconds)
        {
            posX = ex * 32; posY = ey * 32; position = $"{ex}, {ey}";
            velX = velY = 0;
            walkLockUntil = Now() + 600; walkLockX = posX; walkLockY = posY;
            local?.Send(GameFeatures.SetPositionPacket(localNetId, posX, posY));
            cameraSettlesAt = Now() + 900; // the camera glides to the new spot
            PathResult($"`2Pathfinding: {pathCount} karo. {Seconds(seconds)}");
        }
        // nearest: a Shift click on a block goes to the free tile beside it; coordinates and the map picker are exact.
        void WalkTo(int tx, int ty, bool nearest = false)
        {
            pendingShift = null;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            int sx = (int)MathF.Floor(posX / 32), sy = (int)MathF.Floor(posY / 32);
            Telemetry.Log($"Path hedefi: {tx}, {ty} - konum {sx}, {sy}.", "TANI");
            if (upstream?.Connected != true || local?.Connected != true || localNetId == 0 || !positionKnown)
            { PathResult(Failed("önce bir dünyaya girin")); return; }
            if (map == null)
            {
                PathResult(Failed(Items() == null ? "eşya verileri okunamadı" : "dünya haritası okunamadı"));
                return;
            }
            // A click on a block means "go there": the nearest reachable free tile by it.
            var found = nearest ? map.FindPathToClick(sx, sy, tx, ty, userId)
                : map.FindPath(sx, sy, tx, ty, userId) is { } exact ? (exact, tx, ty) : ((List<(int X, int Y)>, int, int)?)null;
            double seconds = clock.Elapsed.TotalSeconds;
            if (found == null)
            {
                Telemetry.Log($"Path engeli: hedef {map.Describe(tx, ty)}; çevresi {string.Join(" | ", new[] { (-1, 0), (1, 0), (0, -1), (0, 1) }.Select(d => map.Describe(tx + d.Item1, ty + d.Item2)))}.", "TANI");
                PathResult(Failed("hedefe ulaşılamıyor", seconds));
                return;
            }
            var (path, ex, ey) = found.Value;
            if (path.Count == 0)
            {
                PathResult($"`2Pathfinding: 0 karo. {Seconds(seconds)}");
                return;
            }
            const int BatchSize = 25;
            if (path.Count <= BatchSize)
            {
                foreach (var (x, y) in path) upstream.Send(GameFeatures.PathStep(x, y));
                FinalizeWalk(ex, ey, path.Count, tx, ty, seconds);
            }
            else
            {
                // Paced transmission: send steps in batches of 25 with 20ms micro-intervals
                // to prevent server-side packet flood / speed violation kicks on long teleports.
                int total = path.Count;
                for (int offset = 0; offset < total; offset += BatchSize)
                {
                    int start = offset;
                    int count = Math.Min(BatchSize, total - start);
                    var slice = path.GetRange(start, count);
                    bool isLast = (start + count >= total);
                    int delay = (start / BatchSize) * 20;
                    if (delay == 0)
                    {
                        foreach (var (x, y) in slice) upstream.Send(GameFeatures.PathStep(x, y));
                        if (isLast) FinalizeWalk(ex, ey, total, tx, ty, seconds);
                    }
                    else
                    {
                        Later(delay, () =>
                        {
                            if (upstream?.Connected != true) return;
                            foreach (var (x, y) in slice) upstream.Send(GameFeatures.PathStep(x, y));
                            if (isLast) FinalizeWalk(ex, ey, total, tx, ty, seconds);
                        });
                    }
                }
            }
        }
        void LoadMap(byte[] data)
        {
            ClearPathWorld();
            var db = Items();
            if (db == null) return;
            try
            {
                map = WorldMap.Parse(data, db);
                mapId = ++lastMapId;
                worldLog.Enter(map);
                if (hostWorld.Equals(map.Name, StringComparison.OrdinalIgnoreCase)) Later(800, ShowHostMarks);
                pathZoomActive = pathMode && localNetId != 0;
                Telemetry.Log($"Harita okundu: {map.Name} {map.Width}x{map.Height}.", "TANI");
                ReportVends(map);
                if (pendingVend is { } target && target.World.Equals(map.Name, StringComparison.OrdinalIgnoreCase))
                {
                    pendingVend = null;
                    if (Environment.TickCount64 < target.Until) { long id = mapId; Later(1200, () => WalkToVend(target.X, target.Y, id, 0)); }
                }
                // The first world after login: the gazette comes right with it; without one, Zeus's news opens itself.
                if (NewsOnLogin && !newsShown) Later(3000, () => { if (!newsShown) { newsShown = true; ShowNews(); } });
                // Everyone already in the world spawns right after the map: counted once, not announced one by one.
                spawnQuietUntil = Environment.TickCount64 + 1500;
                Later(1500, () => { int others = Math.Max(0, players.Count - 1); if (others > 0) Activity?.Invoke(ActivityKind.Info, $"Dünyada {others} oyuncu daha var."); });
            }
            catch (InvalidDataException error)
            {
                Telemetry.Log("Harita okunamadı: " + error.Message, "TANI");
                if (MapDumpDirectory == null) return;
                try
                {
                    Directory.CreateDirectory(MapDumpDirectory);
                    File.WriteAllBytes(Path.Combine(MapDumpDirectory, "okunamayan-harita.bin"), data);
                    Telemetry.Log($"Okunamayan harita tanı için kaydedildi: {Path.Combine(MapDumpDirectory, "okunamayan-harita.bin")}", "TANI");
                }
                catch (Exception saveError) when (saveError is IOException or UnauthorizedAccessException) { }
            }
        }
        void Relog(bool quiet = false)
        {
            if (upstream?.Connected != true || !Protocol.ValidWorld(world))
            { Reply("`4Relog yapılamadı. `oÖnce bir dünyaya girin."); return; }
            string target = world;
            upstream.Send(Protocol.TextPacket(3, "action|quit_to_exit"));
            int attempts = 0;
            void Join()
            {
                // A server switch may be in progress; wait for the new connection (up to ~10 s).
                if (upstream?.Connected == true)
                    upstream.Send(Protocol.TextPacket(3, $"action|join_request\nname|{target}\ninvitedWorld|0"));
                else if (++attempts < 20) Later(500, Join);
            }
            Later(500, Join);
            if (!quiet) Reply($"`oRelog: `w{target} `odünyasından çıkılıp tekrar giriliyor...");
        }
        // Saves the settings for the next start; quiet = no message on success (the panels save on their own).
        bool Keep(bool quiet = false)
        {
            kept = new GameSettings(remeMode, qqMode, pingTag, antiGravity, pathMode, gateView, wrenchMode, wrenchLeft, wrenchRight, findTeleport, findSort, autoAccess, spinMark, meMode, hostTax, fastDrop, null, hotkeys.Count > 0 ? new Dictionary<string, string>(hotkeys) : null, Translator.Language, modDetect, modExitWorld, modBanAll, modUnaccess, modTracker);
            if (SettingsPath == null) { if (!quiet) Reply("`4Ayarlar kaydedilemedi: `okayıt konumu tanımlı değil."); return false; }
            try
            {
                kept.Save(SettingsPath);
                if (!quiet) Reply($"`2Ayarlarınız kalıcı olarak kaydedildi. `oZeus her açılışta bu ayarlarla başlayacak: {SettingsSummary()}");
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { Reply("`4Ayarlar kaydedilemedi: `o" + error.Message); return false; }
        }
        void ApplyPanel(string text)
        {
            string dialogName = Protocol.Field(text, "dialog_name"), button = Protocol.Field(text, "buttonClicked");
            if (dialogName == "zeus_find")
            {
                string tp = Protocol.Field(text, "zeus_find_tp");
                bool changed = tp.Length > 0 && (tp == "1") != findTeleport;
                if (changed) findTeleport = tp == "1";
                // The three order boxes work as one choice: a newly ticked one wins.
                var ticked = new[] { "recent", "cheap", "expensive" }.Where(o => Protocol.Field(text, "zeus_find_" + o) == "1").ToList();
                string sort = ticked.FirstOrDefault(o => o != findSort) ?? (ticked.Count > 0 ? ticked[0] : findSort);
                if (sort != findSort) { findSort = sort; changed = true; }
                if (changed) Keep(quiet: true);
                string query = Protocol.Field(text, "zeus_find_query");
                if (button == "zeus_find_search") ShowFind(query);
                else if (button == "zeus_find_back") ShowFind(findQuery);
                else if (button == "zeus_find_prev") ShowVendPage(vendPages.Page - 1);
                else if (button == "zeus_find_next") ShowVendPage(vendPages.Page + 1);
                else if (button.StartsWith("zeus_fi_", StringComparison.Ordinal) && int.TryParse(button[8..], out int item)) RequestVends(item);
                else if (button.StartsWith("zeus_fv_", StringComparison.Ordinal) && int.TryParse(button[8..], out int index) && index >= 0 && index < shownVends.Count) GoToVend(shownVends[index]);
                return;
            }
            if (dialogName == "zeus_language")
            {
                if (button.StartsWith("zeus_lang_", StringComparison.Ordinal)) SetLanguage(button[10..]);
                return;
            }
            if (dialogName == "zeus_hotkeys")
            {
                if (button == "zeus_hk_add")
                {
                    hotkeyCaptureUntil = Environment.TickCount64 + 15000;
                    Reply("`wYeni kısayol: `oOyun penceresinde kullanmak istediğiniz tuşa veya fare tuşuna basın (ör. `wCtrl+Q`o, `wMouse4`o). İptal etmek için `wEsc`o.");
                }
                else if (button.StartsWith("zeus_hk_del_", StringComparison.Ordinal) && int.TryParse(button[12..], out int index) && index >= 0 && index < shownHotkeys.Count)
                {
                    hotkeys.Remove(shownHotkeys[index]); Keep(quiet: true);
                    Reply($"`wKısayol kaldırıldı: `9{shownHotkeys[index]}");
                    ShowHotkeys();
                }
                return;
            }
            if (dialogName == "zeus_hotkey_set")
            {
                string chord = Protocol.Field(text, "zeus_hk_key").Trim(), command = Protocol.Field(text, "zeus_hk_command").Trim();
                if (chord.Length is 0 or > 24 || chord == HotkeyNames.Cancel) return;
                if (command.Length > 60) command = command[..60];
                if (command.Length > 0 && !command.StartsWith('/')) command = "/" + command;
                if (command.Length == 0) { if (hotkeys.Remove(chord)) { Keep(quiet: true); Reply($"`wKısayol kaldırıldı: `9{chord}"); } }
                else if (hotkeys.Count >= 64 && !hotkeys.ContainsKey(chord)) Reply("`4En fazla 64 kısayol eklenebilir.");
                else { hotkeys[chord] = command; Keep(quiet: true); Reply($"`2Kısayol kaydedildi: `9{chord} `o-> `w{command}"); }
                ShowHotkeys();
                return;
            }
            if (dialogName == "zeus_host")
            {
                if (int.TryParse(Protocol.Field(text, "zeus_host_tax").Trim().TrimStart('%'), out int tax) && tax is >= 0 and <= 50 && tax != hostTax)
                { hostTax = tax; Keep(quiet: true); }
                switch (button)
                {
                    case "zeus_h_pos1": SetHostPos(1); break;
                    case "zeus_h_pos2": SetHostPos(2); break;
                    case "zeus_h_collect": CollectBets(); break;
                    case "zeus_h_win1": PayWinner(1); break;
                    case "zeus_h_win2": PayWinner(2); break;
                    case "zeus_h_reset": hostPot = 0; Reply("`wHost: `oToplanan bahis sıfırlandı."); ShowHost(); break;
                }
                return;
            }
            if (dialogName == "zeus_logs")
            {
                if (button == "zeus_log_drops") ShowDropLog();
                else if (button == "zeus_log_spins") ShowSpinLog();
                return;
            }
            if (dialogName is "zeus_proxy" or "zeus_news")
            {
                if (button == "zeus_open_options") ShowOptions();
                else if (button == "zeus_open_wrench") ShowWrench();
                else if (button == "zeus_open_proxy") ShowPanel();
                else if (button == "zeus_open_language") ShowLanguages();
                return;
            }
            if (dialogName == "zeus_wrench")
            {
                switch (button)
                {
                    case "zeus_w_toggle": SetWrenchMode(!wrenchMode, announce: false); break;
                    case { } b when b.StartsWith("zeus_wl_", StringComparison.Ordinal): wrenchLeft = WrenchChoice(b[8..], wrenchLeft); break;
                    case { } b when b.StartsWith("zeus_wr_", StringComparison.Ordinal): wrenchRight = WrenchChoice(b[8..], wrenchRight); break;
                    default: return; // closed
                }
                Keep(quiet: true);
                ShowWrench();
                return;
            }
            if (dialogName == "zeus_mod")
            {
                string en = Protocol.Field(text, "zeus_mod_enable"), trk = Protocol.Field(text, "zeus_mod_tracker"), un = Protocol.Field(text, "zeus_mod_unacc"), ex = Protocol.Field(text, "zeus_mod_exit"), bn = Protocol.Field(text, "zeus_mod_ban");
                if (en.Length > 0) modDetect = en == "1";
                if (trk.Length > 0) { modTracker = trk == "1"; if (modTracker) nextModPollAt = 0; else { onlineModsPrimed = false; onlineMods.Clear(); } }
                if (un.Length > 0) modUnaccess = un == "1";
                if (ex.Length > 0) modExitWorld = ex == "1";
                if (bn.Length > 0) modBanAll = bn == "1";
                Keep(quiet: true);
                if (button == "zeus_mod_test") { TriggerModDetect(0, "@TestMod", testOnly: true); return; }
                Reply($"`wMod Algılama: {OnOff(modDetect)} `o(Ekran Bildirimi: {OnOff(modTracker)}, Unaccess: {OnOff(modUnaccess)}, Dünyadan Çık: {OnOff(modExitWorld)}, Herkesi Banla: {OnOff(modBanAll)})");
                return;
            }
            if (dialogName != "zeus_options") return;

            string reme = Protocol.Field(text, "zeus_reme"), qq = Protocol.Field(text, "zeus_qq"), ping = Protocol.Field(text, "zeus_ping");
            string gravity = Protocol.Field(text, "zeus_antigravity"), path = Protocol.Field(text, "zeus_path"), gates = Protocol.Field(text, "zeus_gates");
            string wrench = Protocol.Field(text, "zeus_wrench"), access = Protocol.Field(text, "zeus_autoaccess"), mark = Protocol.Field(text, "zeus_spinmark");
            string fast = Protocol.Field(text, "zeus_fastdrop"), mod = Protocol.Field(text, "zeus_moddetect");
            if (reme.Length == 0 && qq.Length == 0 && ping.Length == 0 && gravity.Length == 0 && path.Length == 0 && gates.Length == 0 && wrench.Length == 0 && mod.Length == 0) return;
            remeMode = reme == "1"; qqMode = qq == "1"; SetPingTag(ping == "1");
            if (gravity.Length > 0) SetAntiGravity(gravity == "1", announce: false);
            if (path.Length > 0) SetPathMode(path == "1", announce: false);
            if (gates.Length > 0 && (gates == "1") != gateView) SetGateView(gates == "1", announce: false);
            if (wrench.Length > 0) SetWrenchMode(wrench == "1", announce: false);
            if (access.Length > 0) autoAccess = access == "1";
            if (mark.Length > 0) SetSpinMark(mark == "1");
            if (fast.Length > 0) fastDrop = fast == "1";
            if (mod.Length > 0) modDetect = mod == "1";
            Reply((Keep(quiet: true) ? "`2Ayarlar kaydedildi. `o" : "`2Ayarlar uygulandı. `o") + SettingsSummary());
        }
        // "/x" switches; "/x on|ac" and "/x off|kapat" set the state explicitly.
        static bool Toggle(string argument, bool current) => argument.ToLowerInvariant() switch
        {
            "on" or "ac" or "1" => true,
            "off" or "kapat" or "kapa" or "0" => false,
            _ => !current,
        };
        static string OnOff(bool on) => on ? "`2AÇIK`o" : "`4KAPALI`o";
        bool HandleCommand(string input)
        {
            string trimmed = GameFeatures.CleanCommand(input);
            if (!trimmed.StartsWith('/')) return false;
            // Commands are typed directly (/warp, /ping). The old "/zeus warp" form stays as an alias.
            bool prefixed = trimmed.Equals("/zeus", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("/zeus ", StringComparison.OrdinalIgnoreCase);
            string body = prefixed ? trimmed[5..].Trim() : trimmed[1..];
            var parts = body.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            // A Turkish keyboard with Caps Lock on types "/WİRENCH": İ and ı count as i.
            string name = parts.Length > 0 ? parts[0].Replace('İ', 'i').Replace('ı', 'i').ToLowerInvariant() : "proxy";
            string argument = parts.Length > 1 ? parts[1] : "";
            switch (name)
            {
                case "proxy":
                case "help" when prefixed:
                    ShowPanel(); break;
                case "status":
                {
                    uint rtt = ShownRtt();
                    Reply($"`wBağlantı: `2{Telemetry.Snapshot().State} `o- Dünya: `w{world} `o- Oyuncu: `w{players.Count} `o- Ping: `{GameFeatures.PingColor(rtt)}{rtt} ms");
                    break;
                }
                case "ping":
                    SetPingTag(!pingTag);
                    Reply(pingTag
                        ? "`wPing Göstergesi: `2AÇIK `o- Gecikmeniz adınızın solunda gösterilir (Growtopia ölçeği): `2yeşil `o200 ms altı, `9sarı `o200-299 ms, `8turuncu `o300-399 ms, `4kırmızı `o400 ms ve üzeri."
                        : "`wPing Göstergesi: `4KAPALI `o- Adınız eski haline döndü.");
                    break;
                case "pos":
                    Reply(position == "—" ? "`oKonum henüz bilinmiyor. Bir dünyaya girip hareket ettiğinizde gösterilir."
                        : $"`wKarakter konumu (karo): `o{position}");
                    break;
                case "fav":
                    Reply(profile.Bookmarks.Length == 0
                        ? "`oFavori dünya listeniz henüz boş. Masaüstü panelindeki `wAyarlar `obölümünden ekleyebilirsiniz."
                        : $"`wFavori dünyalar ({profile.Bookmarks.Length}): `o" + string.Join(", ", profile.Bookmarks));
                    break;
                case "keep": Keep(); break;
                case "daw":
                    DropAllLocks(); break;
                case "cd":
                    if (!int.TryParse(argument, out int wlCount)) { CdUsage(); break; }
                    DropWorldLocks(wlCount); break;
                case "dd":
                    if (!int.TryParse(argument, out int dlCount)) { DdUsage(); break; }
                    DropDiamondLocks(dlCount); break;
                case "back":
                    if (previousWorld.Length == 0 || previousWorld == "—")
                        Reply("`4Geri dönülecek dünya yok. `oBir dünyadan diğerine geçtikten sonra `w/back `okullanılabilir.");
                    else Warp(previousWorld);
                    break;
                case "options":
                case "option":
                case "settings":
                    ShowOptions(); break;
                case "pathfinding":
                    if (argument.Equals("map", StringComparison.OrdinalIgnoreCase) || argument.Equals("harita", StringComparison.OrdinalIgnoreCase))
                        OpenPathMap();
                    else if (argument.Length == 0 || argument.ToLowerInvariant() is "on" or "ac" or "off" or "kapa" or "kapat" or "1" or "0")
                        SetPathMode(Toggle(argument, pathMode));
                    else
                    {
                        var xy = argument.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        if (xy.Length == 2 && int.TryParse(xy[0], out int x) && int.TryParse(xy[1], out int y)) WalkTo(x, y);
                        else Usage("/pathfinding", "[map | X Y]", "Işınlanmayı açar/kapatır, haritayı açar veya hedef karoyu seçer.", ("/pathfinding", "aç/kapat"), ("/pathfinding map", ""), ("/pathfinding 40 22", ""));
                    }
                    break;
                case "gates":
                case "kapilar":
                case "kapılar":
                    SetGateView(Toggle(argument, gateView)); break;
                case "balance":
                case "bal":
                case "bakiye":
                    ShowBalance(); break;
                case "find":
                case "bul":
                    ShowFind(argument); break;
                case "players":
                case "oyuncular":
                    ShowPlayers(); break;
                case "host":
                    ShowHost(); break;
                case "language":
                case "lang":
                case "dil":
                case "bahasa":
                case "idioma":
                case "sprache":
                case "kieli":
                case "wika":
                    if (argument.Length > 0 && Translator.Languages.Any(l => l.Code == argument.Trim().ToLowerInvariant())) SetLanguage(argument.Trim().ToLowerInvariant());
                    else ShowLanguages();
                    break;
                case "pull":
                case "kick":
                case "ban":
                    if (argument.Length == 0) return false; // the game's own command
                    return ByName(name == "ban" ? "worldban" : name, argument);
                case "scan":
                case "gs":
                case "growscan":
                    ShowScan(); break;
                case "hotkeys":
                case "hotkey":
                case "kisayol":
                    ShowHotkeys(); break;
                case "fastdrop":
                    fastDrop = Toggle(argument, fastDrop); Keep(quiet: true);
                    Reply(fastDrop ? "`wFast Drop: `2AÇIK `o- Bir eşya bırakıldığında adet penceresi açılmadan tamamı bırakılır." : "`wFast Drop: `4KAPALI");
                    break;
                case "pos1":
                    SetHostPos(1); break;
                case "pos2":
                    SetHostPos(2); break;
                case "topla":
                case "collect":
                    CollectBets(); break;
                case "win1":
                    PayWinner(1); break;
                case "win2":
                    PayWinner(2); break;
                case "hosttax":
                    if (int.TryParse(argument.TrimStart('%'), out int newTax) && newTax is >= 0 and <= 50) { hostTax = newTax; Keep(quiet: true); Reply($"`wHost vergisi: `9%{hostTax}"); }
                    else Usage("/hosttax", "<0-50>", "Kazananın ödemesinden düşülen host vergisi yüzdesi.", ("/hosttax 10", ""), ("/hosttax 5", ""));
                    break;
                case "logs":
                case "log":
                case "kayitlar":
                    ShowLogs(); break;
                case "droplog":
                case "drops":
                    ShowDropLog(); break;
                case "spinlog":
                case "spins":
                    ShowSpinLog(); break;
                case "world":
                case "dunya":
                case "dünya":
                    ShowWorld(); break;
                case "game":
                case "tax":
                case "vergi":
                    Game(argument); break;
                case "calc":
                case "hesap":
                    if (GameFeatures.Calculate(argument) is double result)
                        Reply($"`w{argument.Trim()} `o= `9{result.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)}");
                    else Usage("/calc", "<işlem>", "Hesap makinesi: + - * / % ve parantez.", ("/calc 37*95", ""), ("/calc (150+250)/2", ""));
                    break;
                case "exit":
                case "cik":
                case "çık":
                    if (upstream?.Connected != true || localNetId == 0) { Reply("`4Çıkış yapılamadı. `oBir dünyada değilsiniz."); break; }
                    upstream.Send(Protocol.TextPacket(3, "action|quit_to_exit"));
                    Reply($"`o{(world == "—" ? "Dünyadan" : $"`w{world} `odünyasından")} çıkılıyor...");
                    break;
                case "dialogtest":
                    // Diagnostic (not listed): opens the dialog text in dialogtest.txt next to zeus.log, to try
                    // layouts in game without a new build.
                    if (MapDumpDirectory is { } dir && File.Exists(Path.Combine(dir, "dialogtest.txt")) && local?.Connected == true)
                        local.Send(GameFeatures.DialogPacket(File.ReadAllText(Path.Combine(dir, "dialogtest.txt")).Replace("\r", "")));
                    else Reply("`4dialogtest.txt bulunamadi.");
                    break;
                case "autoaccess":
                case "otoerisim":
                    autoAccess = Toggle(argument, autoAccess);
                    Keep(quiet: true);
                    Reply(autoAccess
                        ? "`wOto Erişim: `2AÇIK `o- Bir kilide yetkili eklendiğinizde erişim otomatik kabul edilir."
                        : "`wOto Erişim: `4KAPALI `o- Erişim teklifleri elle kabul edilir.");
                    break;
                case "mods":
                case "modlar":
                    if (upstream?.Connected != true) { Reply("`4Sunucu bağlantısı yok. `oÖnce oyuna giriş yapın."); break; }
                    if (modsAskedUntil != 0) break;
                    upstream.Send(Protocol.TextPacket(2, "action|input\n|text|/mods"));
                    const int modsTimeoutMs = 2500;
                    long deadline = Environment.TickCount64 + modsTimeoutMs;
                    modsAskedUntil = deadline;
                    Later(modsTimeoutMs, () =>
                    {
                        if (modsAskedUntil != deadline) return;
                        modsAskedUntil = 0;
                        Reply("`oSunucu /mods isteğine yanıt vermedi.");
                    });
                    break;
                case "news":
                case "haberler":
                    ShowNews(); break;
                case "wrench":
                    if (argument.Length > 0) { SetWrenchMode(Toggle(argument, wrenchMode)); break; }
                    ShowWrench(); break;
                case "mod":
                case "moddetect":
                    if (argument.Length > 0)
                    {
                        modDetect = Toggle(argument, modDetect);
                        Keep(quiet: true);
                        Reply($"`wMod Algılama: {OnOff(modDetect)} `o(Ekran Bildirimi: {OnOff(modTracker)}, Unaccess: {OnOff(modUnaccess)}, Dünyadan Çık: {OnOff(modExitWorld)}, Herkesi Banla: {OnOff(modBanAll)})");
                        break;
                    }
                    ShowModOptions(); break;
                case "modtracker":
                case "modlog":
                    modTracker = Toggle(argument, modTracker);
                    if (modTracker) nextModPollAt = 0; else { onlineModsPrimed = false; onlineMods.Clear(); }
                    Keep(quiet: true);
                    Reply(modTracker
                        ? "`wMod Ekran Bildirimi: `2AÇIK `o- Moderatör hareketleri ve sistem duyuruları ekranın ortasında gösterilecek."
                        : "`wMod Ekran Bildirimi: `4KAPALI `o- Moderatör ekran bildirimleri kapatıldı.");
                    break;
                case "testmod":
                    TriggerModDetect(0, "@TestMod", testOnly: true); break;
                case "unacc":
                    if (upstream?.Connected != true) { Reply("`4Sunucu bağlantısı yok. `oÖnce oyuna giriş yapın."); break; }
                    SendUnaccess();
                    Reply("`wUnaccess: `oDünyadaki tüm erişim yetkileriniz kaldırılıyor...");
                    break;
                case "relog":
                case "rejoin":
                    Relog(); break;
                case "antigravity":
                case "antigrav":
                case "ag":
                    SetAntiGravity(Toggle(argument, antiGravity)); break;
                case "reme":
                    remeMode = !remeMode;
                    Reply(remeMode
                        ? "`wReme Modu: `2AÇIK `o- Rulet sonuçlarının yanına Reme değeri eklenecek (örnek: 23 -> Reme 5)."
                        : "`wReme Modu: `4KAPALI `o- Rulet sonuçlarına Reme değeri eklenmeyecek.");
                    break;
                case "qq":
                case "qeme":
                    qqMode = !qqMode;
                    Reply(qqMode
                        ? "`wQQ Modu: `2AÇIK `o- Rulet sonuçlarının yanına QQ değeri eklenecek (örnek: 23 -> QQ 3)."
                        : "`wQQ Modu: `4KAPALI `o- Rulet sonuçlarına QQ değeri eklenmeyecek.");
                    break;
                case "warp":
                    if (argument.Length == 0) Usage("/warp", "<dunya>", "Belirtilen dünyaya geçer.", ("/warp START", ""));
                    else Warp(argument);
                    break;
                default:
                    // Anything that is not a proxy command (/help, /msg, ...) goes to the game unchanged.
                    if (!prefixed) return false;
                    Reply("`4Bilinmeyen Zeus komutu. `oTüm komutları görmek için `w/proxy `oyazın.");
                    break;
            }
            return true;
        }
        void Warp(string name)
        {
            if (!Protocol.ValidWorld(name)) { Reply("`4Geçersiz dünya adı. `oDünya adı 1-24 harf veya rakamdan oluşmalı."); return; }
            if (upstream?.Connected != true) { Reply("`4Sunucu bağlantısı yok. `oÖnce oyuna giriş yapıp bir dünyaya girin."); return; }
            upstream.Send(Protocol.TextPacket(3, $"action|join_request\nname|{name.ToUpperInvariant()}\ninvitedWorld|0"));
            Reply($"`oDünya geçişi istendi: `w{name.ToUpperInvariant()}`o. Sunucunun yanıtı bekleniyor...");
        }
        void OpenPathMap()
        {
            if (map == null || !positionKnown || localNetId == 0) { Reply("`oHaritayı açmak için bir dünyaya girin."); return; }
            var requested = PathMapRequested;
            if (requested == null) { Reply("`oBu oturumda hedefi `w/pathfinding X Y `oile seçin."); return; }
            bool[] open = new bool[map.Tiles.Length];
            for (int y = 0; y < map.Height; y++)
                for (int x = 0; x < map.Width; x++) open[y * map.Width + x] = map.Passable(x, y, userId);
            requested(new(mapId, map.Name, map.Width, map.Height,
                (int)Math.Floor(posX / 32), (int)Math.Floor(posY / 32), open));
        }
        void Observe(byte[] data, bool outgoing)
        {
            if (Protocol.Type(data) != 4 || !Protocol.ValidGamePacket(data)) return;
            if (outgoing && data[4] == 0)
            {
                float x = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(28));
                float y = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(32));
                // Right after a walk the client still reports where it was until it applies OnSetPos.
                bool stale = Now() < walkLockUntil && (Math.Abs(x - walkLockX) > 48 || Math.Abs(y - walkLockY) > 48);
                if (!stale && float.IsFinite(x) && float.IsFinite(y) && Math.Abs(x) < 1e6 && Math.Abs(y) < 1e6)
                {
                    position = $"{Math.Floor(x / 32):0}, {Math.Floor(y / 32):0}";
                    posX = x; posY = y;
                    worldLog.Moved(localNetId, x, y);
                    if (data.Length >= 44)
                    {
                        float vx = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(36));
                        float vy = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(40));
                        velX = float.IsFinite(vx) && Math.Abs(vx) < 5000 ? vx : 0;
                        velY = float.IsFinite(vy) && Math.Abs(vy) < 5000 ? vy : 0;
                    }
                    lastMovePacketAt = Now();
                    if (localNetId != 0) positionKnown = true;
                }
            }
            if (!outgoing && data[4] == 0 && data.Length >= 36)
                worldLog.Moved(BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(8)), BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(28)), BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(32)));
            if (!outgoing && data[4] == 14 && world != "—" && worldLog.ObjectChanged(data, world, LogName) is { } moved)
                Activity?.Invoke(moved.Collected ? ActivityKind.Good : ActivityKind.Info, DescribeDrop(moved, plain: true));
            if (!outgoing && data[4] == 4 && data.Length >= 68)
            {
                uint ext = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(56));
                int length = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(66));
                if (length is > 0 and <= 24 && ext >= 8 + length && data.Length >= 68 + length)
                {
                    string name = System.Text.Encoding.UTF8.GetString(data, 68, length);
                    // The world name is reset to "—" while the game switches servers, so the last world
                    // entered is kept on its own: that is what /back returns to.
                    if (Protocol.ValidWorld(name) && !name.Equals(lastWorld, StringComparison.OrdinalIgnoreCase))
                    { if (lastWorld.Length > 0) previousWorld = lastWorld; lastWorld = name; }
                    if (Protocol.ValidWorld(name) && world != name) { world = name; players.Clear(); detectedMods.Clear(); lockOwner = ""; lastSpin.Clear(); rawNames.Clear(); }
                }
                LoadMap(data);
            }
            // Diagnostic: every packet that touches a gate (Fissure, Dragon Gate, entrances...), in both
            // directions, with the tile before and after. Shows how the game reports a gate opening.
            int gateX = data.Length >= 60 ? BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(48)) : -1;
            int gateY = data.Length >= 60 ? BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(52)) : -1;
            bool gate = map != null && data[4] != 0 && data[4] != 1 && map.IsGate(gateX, gateY);
            string gateBefore = gate ? map!.Describe(gateX, gateY) : "";
            if (!outgoing && map != null && data[4] == 3)
            {
                map.ApplyTileChange(BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(48)), BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(52)),
                    BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(24)));
                // A door just placed: coloured right after the client draws it.
                if (gateView && map.Inside(gateX, gateY) && map.IsDoor(gateY * map.Width + gateX))
                { int gx = gateX, gy = gateY; Later(0, () => PaintGate(gx, gy, true)); }
                if (IsHostSpot(gateX, gateY)) Later(0, ShowHostMarks);
            }
            if (!outgoing && map != null && data[4] == 8 && map.ApplyDamage(gateX, gateY) && gateView)
            { int gx = gateX, gy = gateY; Later(0, () => PaintGate(gx, gy, true)); }
            if (!outgoing && data[4] == 9) inventory = GameFeatures.ReadInventory(data) ?? inventory;
            // MODIFY_ITEM_INVENTORY: item id at 24, gained count at 7, removed count at 6.
            if (!outgoing && data[4] == 13 && inventory != null)
            {
                int item = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(24));
                int now = inventory.GetValueOrDefault(item) + data[7] - (data[7] == 0 ? data[6] : 0);
                if (item >= 0 && item < 100_000) { if (now > 0) inventory[item] = now; else inventory.Remove(item); }
            }
            if (!outgoing && map != null && data[4] == 5 && IsHostSpot(gateX, gateY)) Later(0, ShowHostMarks);
            if (!outgoing && map != null && data[4] == 5 && !map.ApplyTileUpdate(data))
                Telemetry.Log("Karo güncellemesi okunamadı; harita bir sonraki girişte yenilenecek.", "TANI");
            else if (!outgoing && map != null && data[4] == 5 && gateView && map.Inside(gateX, gateY) && map.IsDoor(gateY * map.Width + gateX))
            { int gx = gateX, gy = gateY; Later(0, () => PaintGate(gx, gy, true)); }
            if (gate)
                Telemetry.Log($"Kapı paketi ({(outgoing ? "istemci" : "sunucu")}): tür {data[4]}, değer {BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(24))}, "
                    + $"bayrak {BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(16)):X}, ek {BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(56))} bayt, karo {gateX},{gateY}: {gateBefore} -> {map!.Describe(gateX, gateY)}.", "TANI");
            if (outgoing) return;
            var values = Protocol.ReadVariants(data);
            string? function = values?.FirstOrDefault(v => v.Index == 0)?.Text;
            string content = values?.FirstOrDefault(v => v.Index == 1)?.Text ?? "";
            if (function == "OnSpawn" && players.Count < 1024 && int.TryParse(Protocol.Field(content, "netID"), out int id))
            {
                players.Add(id);
                string name = GameFeatures.Plain(Protocol.Field(content, "name") ?? "");
                bool self = content.Contains("type|local", StringComparison.Ordinal);
                if (name.Length > 0 && !self && playerNames.Count < 1024) playerNames[id] = name;
                if (!self && Protocol.Field(content, "name") is { Length: > 0 } raw && rawNames.Count < 1024) rawNames[id] = raw;
                var spawnAt = (Protocol.Field(content, "posXY") ?? "").Split('|');
                if (spawnAt.Length == 2 && float.TryParse(spawnAt[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float sx)
                    && float.TryParse(spawnAt[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float sy))
                    worldLog.Moved(id, sx, sy);
                if (name.Length > 0 && !self && Environment.TickCount64 > spawnQuietUntil) Activity?.Invoke(ActivityKind.Info, "Oyuncu geldi: " + name);
                if (modDetect && !self && GameFeatures.IsModSpawn(content))
                {
                    int modId = id; string modName = name;
                    Later(0, () => TriggerModDetect(modId, modName));
                }
            }
            if (function == "OnRemove" && int.TryParse(Protocol.Field(content, "netID"), out id))
            {
                players.Remove(id);
                worldLog.Left(id);
                if (playerNames.Remove(id, out string? gone)) Activity?.Invoke(ActivityKind.Info, "Oyuncu ayrıldı: " + gone);
            }
            if (function == "OnConsoleMessage" && GameFeatures.ReadCollected(content) is { } picked && inventory != null && Items() is { } names
                && names.IdOf(picked.Item) is int pickedId and >= 0)
                inventory[pickedId] = inventory.GetValueOrDefault(pickedId) + picked.Count;
            if (function == "OnConsoleMessage" && GameFeatures.ReadCollected(content) is { } pot && LockValue(pot.Item) is long potValue and > 0)
                hostPot += potValue * pot.Count;
            if (function == "OnConsoleMessage" && GameFeatures.ReadLockOwner(content) is { } owner) lockOwner = owner;
            if (function == "OnConsoleMessage" && GameFeatures.ReadChat(content) is { } chat)
                Activity?.Invoke(ActivityKind.Chat, chat);
            else if (function == "OnConsoleMessage" && GameFeatures.ReadCollected(content) is { } collected)
                Activity?.Invoke(ActivityKind.Good, $"Toplandı: {collected.Count} {collected.Item}");
            if (function == "OnRequestWorldSelectMenu") { playerNames.Clear(); Activity?.Invoke(ActivityKind.Info, "Dünya seçim ekranına dönüldü."); }
        }
    }
    private const int LanguageIcon = 2480;
    /// <summary>The language was changed in the game (the desktop console follows).</summary>
    public static event Action<string>? LanguageChanged;
    /// <summary>Items drawn on the host's saved spots: Display Box (walk-through glass box), Number 1 / Number 2 backgrounds.</summary>
    private static class HostMarks { public const ushort Frame = 1422, One = 2836, Two = 2838; }
    /// <summary>Item icons of the /logs panels (from items.dat).</summary>
    private static class LogIcons { public const int Logs = 1252, Drops = 1796, Spins = 758; }
    private const int LogRows = 60;
    /// <summary>Item icons of the /wrench panel (from items.dat).</summary>
    private static class WrenchIcons { public const int Pull = 8304 /* Magic Magnet */, Kick = 42 /* Boots */, Ban = 732 /* Ban Wand */; }
    private static string WrenchChoice(string value, string fallback) => value is "pull" or "kick" or "worldban" ? value : fallback;
    public async ValueTask DisposeAsync() { await StopAsync(); cancellation?.Dispose(); lifecycle.Dispose(); }
}

/// <summary>How a console event line is coloured.</summary>
public enum ActivityKind { Info, Good, Warn, Game, Chat }
