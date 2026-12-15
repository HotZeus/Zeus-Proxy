using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Zeus.Core;

int passed = 0, failed = 0;
RelayEngine.NewsOnLogin = false; // the /news panel has its own test
if (args.Contains("--handoff-only"))
{
    await Run("Eski istemci ayrılmadan 12 ardışık dünya geçişi", () => HandoffRegression.RunAsync(12, false));
    Console.WriteLine($"SONUÇ: {passed} başarılı, {failed} başarısız.");
    Environment.ExitCode = failed == 0 ? 0 : 1;
    return;
}
async Task ScreenLocatorTest()
{
    var cases = new List<ScreenFixtures.Case>
    {
        // name, seed, window, tile size, player tile, camera lag (tiles)
        ScreenFixtures.Make("çok uzak, dünya ekrandan küçük", 1, 1024, 768, 6.283, 67.5, 23.5, 0, 0),
        ScreenFixtures.Make("uzak", 2, 1024, 768, 9.1, 40.5, 23.5, 1.3, -0.4),
        ScreenFixtures.Make("orta, sol kenar", 3, 1024, 768, 13.7, 3.5, 22.5, 0, 0),
        ScreenFixtures.Make("orta, gecikmeli kamera", 4, 1024, 768, 20.5, 55.5, 30.5, -2.7, 1.6),
        ScreenFixtures.Make("orta", 5, 1024, 768, 24.1, 82.5, 22.5, 0.4, 0.2),
        ScreenFixtures.Make("normal", 6, 1024, 768, 32, 50.5, 23.5, 0, 0),
        ScreenFixtures.Make("yakın", 7, 1024, 768, 45.5, 20.5, 40.5, 0.8, -0.6),
        ScreenFixtures.Make("çok yakın", 8, 1024, 768, 64, 70.5, 23.5, 0, 0),
        ScreenFixtures.Make("tam ekran, alt kenar", 9, 1920, 1009, 27.3, 91.5, 57.5, 0, 0),
        ScreenFixtures.Make("tam ekran, yakın", 10, 1920, 1009, 58.7, 12.5, 23.5, -1.1, 0.9),
    };
    var clock = Stopwatch.StartNew();
    foreach (var c in cases)
    {
        clock.Restart();
        var fit = ScreenLocator.Locate(c.Frame, c.Keys, c.MapWidth, c.MapHeight, c.PlayerX, c.PlayerY, out string note);
        long ms = clock.ElapsedMilliseconds;
        Console.WriteLine($"  {c.Name}: gerçek ölçek {c.Scale:0.000} köken {c.OriginX:0.0},{c.OriginY:0.0} -> {note} ({ms} ms)");
        Assert(fit != null, c.Name + ": eşleşme bulunamadı: " + note);
        Assert(Math.Abs(fit!.Scale - c.Scale) < 0.004 * c.Scale + 0.01, c.Name + ": ölçek yanlış");
        string? error = ScreenFixtures.Check(c, fit);
        Assert(error == null, c.Name + ": " + error);
        Assert(ms < 1500, c.Name + ": çok yavaş");
    }
    // Nothing to see (a blank, loading or menu screen): no guess.
    var blank = new ScreenFrame(1024, 768, Enumerable.Repeat((byte)90, 1024 * 768 * 4).ToArray());
    Assert(ScreenLocator.Locate(blank, cases[0].Keys, 100, 60, 50, 30, out _) == null, "boş ekranda tahmin yapıldı");
    // The wrong world: the image does not match the map.
    var other = ScreenFixtures.World(77);
    var wrong = ScreenLocator.Locate(cases[5].Frame, other, 100, 60, 50.5, 23.5, out string wrongNote);
    Console.WriteLine("  yanlış harita: " + wrongNote);
}
if (args.Contains("--screen-only"))
{
    await Run("Ekran görüntüsünden karo bulma", ScreenLocatorTest);
    Console.WriteLine($"SONUÇ: {passed} başarılı, {failed} başarısız.");
    Environment.ExitCode = failed == 0 ? 0 : 1;
    return;
}
await Run("Klasik ENet / iki yön / kanal / parçalama", async () => { Console.WriteLine(await LocalDiagnostics.RunAsync()); });
await Run("Güncel istemci zarfının yerel proxy’de otomatik algılanması", async () => { Console.WriteLine(await LocalDiagnostics.RunAsync(ubisoftClient: true)); });
await Run("CRC kullanmayan klasik yerel istemci", async () => { Console.WriteLine(await LocalDiagnostics.RunAsync(clientChecksum: false)); });
await Run("CRC kullanmayan Ubisoft yerel istemci", async () => { Console.WriteLine(await LocalDiagnostics.RunAsync(ubisoftClient: true, clientChecksum: false)); });
await Run("Ubisoft zarfı / checksum / sıkıştırma / parçalama", async () =>
{
    using var server = new NativeHost(incomingPrefix: true);
    using var client = new NativeHost(outgoingPrefix: true);
    client.Connect("127.0.0.1", server.Port);
    await Pump(() => server.Connected && client.Connected, client, server);
    byte[] data = Enumerable.Range(0, 60000).Select(i => (byte)(i % 17)).ToArray();
    byte[]? result = null;
    client.Send(data, 1); await Pump(() => result != null, client, server, e => { if(e.Type == 3) result = e.Data; });
    Assert(data.SequenceEqual(result!), "zarf içindeki payload değişti");
    result = null; server.Send(data, 1);
    await Pump(() => result != null, server, client, e => { if(e.Type == 3) result = e.Data; });
    Assert(data.SequenceEqual(result!), "klasik dönüş payload değişti");
});
await Run("Variant kodlama ve sunucu yönlendirmesi", () =>
{
    var packet = Protocol.FunctionPacket([Variant.String(0, "OnSendToServer"), Variant.UInt(1, 17000), Variant.UInt(2, 9981), Variant.UInt(3, 725), Variant.String(4, "127.0.0.1|DOOR|UUID"), Variant.UInt(5, 1)]);
    Assert(Protocol.TryRedirect(packet, 17191, out var rewritten, out var host, out var port), "yönlendirme okunamadı");
    var values = Protocol.ReadVariants(rewritten)!;
    Assert(host == "127.0.0.1" && port == 17000, "hedef kayboldu");
    Assert(values.Single(v => v.Index == 1).Number == 17191, "yerel port yazılmadı");
    Assert(values.Single(v => v.Index == 4).Text == "127.0.0.1|DOOR|UUID", "kapı / UUID değişti");
    Assert(values.Single(v => v.Index == 2).Number == 9981, "token değişti");
    for (int i = 0; i < packet.Length; i++) Assert(Protocol.ReadVariants(packet[..i]) == null, "kesik variant kabul edildi");
    var invalid = packet.ToArray(); BinaryPrimitives.WriteUInt32LittleEndian(invalid.AsSpan(56), uint.MaxValue);
    Assert(!Protocol.ValidGamePacket(invalid), "boyut taşması kabul edildi");
    Assert(!Protocol.TryRedirect(Protocol.FunctionPacket([Variant.String(0, "OnSendToServer"), Variant.UInt(1, 0), Variant.String(4, "bad\nserver")]), 17191, out _, out _, out _), "bozuk hedef kabul edildi");
    return Task.CompletedTask;
});
await Run("Ayrıştırıcı rastgele / kesik veri dayanıklılığı", () =>
{
    var random = new Random(881);
    for (int i = 0; i < 20000; i++)
    {
        byte[] data = new byte[random.Next(0, 513)]; random.NextBytes(data);
        if (data.Length >= 4 && i % 2 == 0) BinaryPrimitives.WriteUInt32LittleEndian(data, 4);
        _ = Protocol.Summary(data); _ = Protocol.ReadVariants(data);
        _ = Protocol.TryRedirect(data, 17191, out _, out _, out _);
    }
    return Task.CompletedTask;
});
await Run("Gerçek sunucu geçişi / yeniden bağlantı", async () =>
{
    using var first = new NativeHost(); using var second = new NativeHost();
    ushort port; using (var p = new NativeHost()) port = p.Port;
    await using var relay = new RelayEngine();
    await relay.StartAsync(new Profile { LocalPort = port, ServerPort = first.Port });
    using var client = new NativeHost(); client.Connect("127.0.0.1", port);
    await Pump(() => first.Connected && client.Connected, client, first);
    byte[] redirect = Protocol.FunctionPacket([Variant.String(0, "OnSendToServer"), Variant.UInt(1, second.Port), Variant.UInt(2, 981), Variant.UInt(3, 12), Variant.String(4, "127.0.0.1|DOOR")]);
    first.Send(redirect); byte[]? result = null;
    await Pump(() => result != null, first, client, e => { if (e.Type == 3) result = e.Data; });
    Assert(Protocol.ReadVariants(result!)!.Single(v => v.Index == 1).Number == port, "geçiş yerel porta dönmedi");
    client.Reset(); client.Flush();
    // Let the disconnect event reach the relay before reconnecting its single client slot.
    var until = Stopwatch.StartNew();
    while (until.ElapsedMilliseconds < 100) { client.Poll(); first.Poll(); await Task.Delay(2); }
    client.Connect("127.0.0.1", port);
    await Pump(() => second.Connected && client.Connected, client, second);
    byte[] login = Protocol.TextPacket(2, "token|981\nuser|12"); byte[]? forwarded = null;
    client.Send(login);
    await Pump(() => forwarded != null, client, second, e => { if (e.Type == 3) forwarded = e.Data; });
    Assert(login.SequenceEqual(forwarded!), "geçiş sonrası giriş verisi değişti");
});
await Run("Eski istemci ayrılmadan 12 ardışık dünya geçişi", () => HandoffRegression.RunAsync(12, false));
await Run("Farklı zarf ve CRC biçimleriyle 24 örtüşen geçiş", () => HandoffRegression.RunAsync(24, true));
await Run("Hiç ayrılmayan 16 eski bağlantıyla ardışık geçiş", () => HandoffRegression.RunAsync(16, true, keepRetiringAlive: true));
await Run("Geçiş sürerken iptal ve temiz yeniden giriş", () => RecoveryRegression.RunAsync(false));
await Run("Ulaşılamayan dünya sunucusundan sonra yeniden giriş", () => RecoveryRegression.RunAsync(true));
await Run("Giriş gizliliği / metadata kaydı", () =>
{
    var telemetry = new Telemetry();
    telemetry.Packet(true, Protocol.TextPacket(2, "tankIDPass|DO_NOT_LOG_ME\ntoken|TOP_SECRET\nnewField|UNKNOWN_SECRET"), 0);
    string output = System.Text.Json.JsonSerializer.Serialize(telemetry.Snapshot());
    Assert(!output.Contains("DO_NOT_LOG_ME") && !output.Contains("TOP_SECRET") && !output.Contains("UNKNOWN_SECRET"), "gizli içerik kayda girdi");
    telemetry.Packet(false, Protocol.FunctionPacket([Variant.String(0, "UNKNOWN_SECRET")]), 0);
    Assert(!System.Text.Json.JsonSerializer.Serialize(telemetry.Snapshot()).Contains("UNKNOWN_SECRET"), "bilinmeyen variant adı kayda girdi");
    for (int i = 0; i < 1200; i++) telemetry.Packet(false, Protocol.TextPacket(3, "chat|secret"), 0);
    Assert(telemetry.Snapshot().Traffic.Length == 1000, "halka tampon sınırı aşılmış");
    return Task.CompletedTask;
});
await Run("Öneksiz komutlar / /zeus takma adı / oyun komutu şeffaflığı", async () =>
{
    using var server = new NativeHost(); ushort port; using (var p = new NativeHost()) port = p.Port;
    await using var relay = new RelayEngine(); await relay.StartAsync(new Profile { LocalPort = port, ServerPort = server.Port });
    using var client = new NativeHost(); client.Connect("127.0.0.1", port);
    await Pump(() => server.Connected && client.Connected, client, server);
    foreach (string command in new[] { "/status", "/zeus status", "/STATUS" })
    {
        client.Send(Protocol.TextPacket(2, "action|input\n|text|" + command));
        NativeEvent? reply = null; bool leaked = false;
        var clock = Stopwatch.StartNew();
        while (reply == null && clock.ElapsedMilliseconds < 3000)
        {
            var ce = client.Poll(); if(ce?.Type == 3) reply = ce;
            var se = server.Poll(); if(se?.Type == 3) leaked = true;
            client.Flush(); server.Flush(); await Task.Delay(2);
        }
        Assert(reply != null && Protocol.Text(reply.Data).Contains("Dunya:"), command + " yanıtı yok");
        Assert(!leaked, command + " sunucuya gitti");
    }
    string? join = null;
    client.Send(Protocol.TextPacket(2, "action|input\n|text|/warp start2"));
    await Pump(() => join != null, client, server, e => { if (e.Type == 3) join = Protocol.Text(e.Data); });
    Assert(join!.Contains("action|join_request") && join.Contains("name|START2"), "/warp dünya isteği göndermedi");
    Assert(!join.Contains("/warp"), "/warp ham komut olarak sunucuya gitti");
    foreach (string gameCommand in new[] { "/help", "/msg arkadas selam", "/warpx", "selam /ping" })
    {
        byte[] normal = Protocol.TextPacket(2, "action|input\n|text|" + gameCommand); byte[]? got = null;
        client.Send(normal); await Pump(() => got != null, client, server, e => { if(e.Type == 3) got = e.Data; });
        Assert(normal.SequenceEqual(got!), gameCommand + " oyun komutu değişti");
    }
});
await Run("Rulet / reme / qq / zoom / isim etiketi / oyun metni", () =>
{
    int[] reme = [0,1,2,3,4,5,6,7,8,9, 1,2,3,4,5,6,7,8,9,0, 2,3,4,5,6,7,8,9,0,1, 3,4,5,6,7,8,9];
    for (int n = 0; n <= 36; n++)
    {
        Assert(GameFeatures.Reme(n) == reme[n], $"reme {n}");
        Assert(GameFeatures.Qq(n) == n % 10, $"qq {n}");
    }
    byte[] real = SpinPacket("OnTalkBubble", 7, "`7[```wAyse`` spun the wheel and got `423`7!`7]``", 1800);
    Assert(GameFeatures.TryRouletteSpin(real, out var spin), "gerçek rulet okunamadı");
    Assert(spin.Real && spin.Number == 23 && spin.Name == "Ayse" && spin.Color == '4' && spin.NetId == 7 && spin.Delay == 1800, "rulet alanları yanlış: " + spin);
    byte[] zero = GameFeatures.WithoutDelay(real);
    Assert(GameFeatures.Delay(zero) == 0 && GameFeatures.Delay(real) == 1800 && zero.AsSpan(28).SequenceEqual(real.AsSpan(28)), "gecikme kaldırma hatalı");
    Assert(GameFeatures.TryRouletteSpin(SpinPacket("OnConsoleMessage", 0, "`7[``Mert spun the wheel and got `20`7!]``", 1800), out spin)
        && spin.Number == 0 && spin.Name == "Mert", "konsol rulet mesajı okunamadı");
    Assert(GameFeatures.TryRouletteSpin(SpinPacket("OnTalkBubble", 9, "`wHile spun the wheel and got `436`7!", 0), out spin) && !spin.Real, "sahte mesaj gerçek sayıldı");
    Assert(!GameFeatures.TryRouletteSpin(SpinPacket("OnTalkBubble", 9, "x spun the wheel and got 37!", 1800), out _), "37 kabul edildi");
    Assert(!GameFeatures.TryRouletteSpin(SpinPacket("OnTalkBubble", 9, "merhaba", 1800), out _), "normal sohbet rulet sayıldı");
    string Bubble(byte[] packet) => Protocol.ReadVariants(packet)!.Single(v => v.Index == 2).Text;
    Assert(GameFeatures.SpinSuffix(23, false, false) == "" && GameFeatures.SpinSuffix(23, true, false) == " `^REME `95"
        && GameFeatures.SpinSuffix(23, false, true) == " `^QQ `83" && GameFeatures.SpinSuffix(23, true, true) == " `^REME `95 `^QQ `83", "reme/qq eki yanlış");
    Assert(string.Concat(Enumerable.Range(0, 10).Select(GameFeatures.RemeColor)) == "2448899$$2"
        && string.Concat(Enumerable.Range(0, 10).Select(GameFeatures.QqColor)) == "2448899$$2", "reme/qq renkleri yanlış");
    Assert(GameFeatures.SpinSuffix(19, true, false) == " `^REME `20" && GameFeatures.SpinSuffix(17, true, true) == " `^REME `$8 `^QQ `$7"
        && GameFeatures.SpinSuffix(28, true, true) == " `^REME `20 `^QQ `$8" && GameFeatures.SpinSuffix(29, true, true) == " `^REME `41 `^QQ `29", "renkli değer yanlış");
    Assert(GameFeatures.TryRouletteSpin(real, out var ayse) && GameFeatures.FormatRealSpin(ayse, " `^REME `85")
        == "`w[`2REAL`w] [Ayse spun the wheel and got `423`w!] `^REME `85``", "REAL biçimi yanlış");
    Assert(Bubble(GameFeatures.ReplaceSpinText(real, "OnTalkBubble", t => "x" + t)) == "x" + Bubble(real), "balon metni değiştirilemedi");
    byte[] console = GameFeatures.TagConsoleMessage(Protocol.FunctionPacket([Variant.String(0, "OnConsoleMessage"), Variant.String(1, "selam")]));
    Assert(Protocol.ReadVariants(GameFeatures.TagConsoleMessage(console))!.Single(v => v.Index == 1).Text == GameFeatures.ConsoleTag + "selam", "konsol etiketi yanlış / iki kez eklendi");
    Assert(Protocol.Text(GameFeatures.TagLogText(Protocol.TextPacket(3, "action|log\nmsg|merhaba"))) == "action|log\nmsg|" + GameFeatures.ConsoleTag + "merhaba", "log etiketi yanlış");

    string spawn = "spawn|avatar\nnetID|5\nuserID|99\nname|`wBen``\ninvis|0\nmstate|0\nsmstate|0\ntype|local\n";
    byte[] spawnPacket = Protocol.FunctionPacket([Variant.String(0, "OnSpawn"), Variant.String(1, spawn)]);
    Assert(GameFeatures.TryLocalSpawn(spawnPacket, null, out var unlocked, out int localId, out string localName), "zoom açılmadı");
    string unlockedText = Protocol.ReadVariants(unlocked)!.Single(v => v.Index == 1).Text;
    Assert(localId == 5 && localName == "`wBen``" && unlockedText == spawn.Replace("\nmstate|0", "\nmstate|1"), "OnSpawn diğer alanları değişti");
    Assert(GameFeatures.TryLocalSpawn(spawnPacket, n => "`2[45]`` " + n, out unlocked, out _, out _)
        && Protocol.Field(Protocol.ReadVariants(unlocked)!.Single(v => v.Index == 1).Text, "name") == "`2[45]`` `wBen``", "spawn isim etiketi yok");
    Assert(!GameFeatures.TryLocalSpawn(Protocol.FunctionPacket([Variant.String(0, "OnSpawn"), Variant.String(1, spawn.Replace("type|local\n", ""))]), null, out _, out _, out _), "başka oyuncunun spawn paketi değişti");
    Assert(GameFeatures.TryLocalSpawn(Protocol.FunctionPacket([Variant.String(0, "OnSpawn"), Variant.String(1, "netID|3\ntype|local\n")]), null, out unlocked, out _, out _)
        && Protocol.Field(Protocol.ReadVariants(unlocked)!.Single(v => v.Index == 1).Text, "mstate") == "1", "mstate yoksa eklenmedi");

    byte[] rename = GameFeatures.NameChangedPacket(5, "`2[45]`` `wBen``");
    Assert(GameFeatures.TryNameChanged(rename, out int renamedId, out string renamed) && renamedId == 5 && renamed == "`2[45]`` `wBen``", "OnNameChanged hedefi yanlış");
    // /find network: vending machines are read from the map; prices as text and cheapest first.
    var vendMap = WorldMap.Parse(PathFixtures.MapPacket("BUYWL", 5, 3, (x, y) => (x, y) switch
    {
        (1, 2) => new PathFixtures.Tile(8, VendItem: 242, VendPrice: 3),
        (3, 2) => new PathFixtures.Tile(8, VendItem: 2, VendPrice: -200),
        (4, 2) => new PathFixtures.Tile(8, VendItem: 0, VendPrice: 0),
        _ => null,
    }), ItemDatabase.Parse(PathFixtures.ItemsDat()));
    Assert(vendMap.Vends().SequenceEqual([(1, 2, 242, 3), (3, 2, 2, -200)]), "vendler okunamadı: " + string.Join(" ", vendMap.Vends()));
    var cheap = new VendRecord("A", 0, 0, 2, -200, 0); var dear = new VendRecord("B", 0, 0, 2, 1, 0);
    Assert(cheap.PriceText == "1 WL = 200 adet" && dear.PriceText == "1 WL / adet" && cheap.CostPerItem < dear.CostPerItem
        && new VendRecord("C", 0, 0, 2, 1, 1000).AgeText(1000 + 7200) == "2 sa önce", "vend fiyat metni yanlış");
    // /mods: the game's answer read into names.
    Assert(GameFeatures.ReadModsOnline("`oMods online: `#@Seth``, `#@Hamumu``.")!.SequenceEqual(["Seth", "Hamumu"])
        && GameFeatures.ReadModsOnline("`oMods online: (All are hidden)``")!.Count == 0
        && GameFeatures.ReadModsOnline("Collected `w3 Dirt``.") == null, "mod listesi okunamadı");
    // Stage 1 helpers: calculator, lock amounts, lock owner, item search.
    Assert(GameFeatures.Calculate("37*95") == 3515 && GameFeatures.Calculate("(150+250)/2") == 200 && GameFeatures.Calculate("10 x 3 - 4") == 26
        && GameFeatures.Calculate("2+") == null && GameFeatures.Calculate("abc") == null && GameFeatures.Calculate("1/0") == null, "hesap makinesi yanlış");
    Assert(GameFeatures.ParseLocks("50") == 50 && GameFeatures.ParseLocks("5dl") == 500 && GameFeatures.ParseLocks("2BGL") == 20000 && GameFeatures.ParseLocks("1.5dl") == 150
        && GameFeatures.ParseLocks("0") == null && GameFeatures.ParseLocks("x") == null && GameFeatures.ParseLocks("0.5") == null, "kilit miktarı okunamadı");
    Assert(GameFeatures.LocksText(20550) == "2 BGL 5 DL 50 WL" && GameFeatures.LocksText(100) == "1 DL", "kilit metni yanlış: " + GameFeatures.LocksText(20550));
    Assert(GameFeatures.ReadLockOwner("`5[`w ZEUSPROXY `$World Locked`` by HotZeus`5]``") == "HotZeus"
        && GameFeatures.ReadLockOwner("`5[`w CASINO `$World Locked`` by Ahmet `5(`2ACCESS GRANTED``)`5]``") == "Ahmet"
        && GameFeatures.ReadLockOwner("Collected `w3 Dirt``.") == null, "kilit sahibi okunamadı");
    var fixtureItems = ItemDatabase.Parse(PathFixtures.ItemsDat());
    Assert(fixtureItems.Search("world lock", 10).Select(i => i.Id).SequenceEqual([242]) && fixtureItems.Search("lock", 10).Select(i => i.Id).SequenceEqual([202, 242])
        && fixtureItems.IdOf("dirt") == 2 && fixtureItems.IdOf("nothing") == -1, "eşya araması yanlış");
    Assert(GameFeatures.PingColor(50) == '2' && GameFeatures.PingColor(165) == '2' && GameFeatures.PingColor(250) == '9' && GameFeatures.PingColor(350) == '8' && GameFeatures.PingColor(600) == '4', "ping renkleri yanlış");
    Assert(GameFeatures.ToGameText("Reme modu kapalı · İşğüöç ÇŞĞÜÖ|x") == "Reme modu kapali - Isguoc CSGUO/x", "oyun metni dönüştürmesi yanlış");
    return Task.CompletedTask;
});
await Run("Proxy üzerinden rulet / reme+qq / ping etiketi / panel / komut sızıntısı", async () =>
{
    using var server = new NativeHost(); ushort port; using (var p = new NativeHost()) port = p.Port;
    await using var relay = new RelayEngine(); await relay.StartAsync(new Profile { LocalPort = port, ServerPort = server.Port });
    using var client = new NativeHost(); client.Connect("127.0.0.1", port);
    await Pump(() => server.Connected && client.Connected, client, server);
    var logs = new List<string>(); var bubbles = new List<byte[]>(); var consoles = new List<byte[]>(); var names = new List<byte[]>(); var dialogs = new List<string>();
    var serverTexts = new List<string>(); string? spawnText = null; int spawnCount = 0;
    async Task Drive(Func<bool> done)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            NativeEvent? e;
            while ((e = client.Poll()) != null)
            {
                if (e.Type != 3) continue;
                if (Protocol.Type(e.Data) == 3) { logs.Add(Protocol.Text(e.Data)); continue; }
                var values = Protocol.ReadVariants(e.Data);
                string? f = values?.FirstOrDefault(v => v.Index == 0)?.Text;
                if (f == "OnSpawn") { spawnText = values!.Single(v => v.Index == 1).Text; spawnCount++; }
                if (f == "OnTalkBubble") bubbles.Add(e.Data);
                if (f == "OnConsoleMessage") consoles.Add(e.Data);
                if (f == "OnNameChanged") names.Add(e.Data);
                if (f == "OnDialogRequest") dialogs.Add(values!.Single(v => v.Index == 1).Text);
            }
            while ((e = server.Poll()) != null) if (e.Type == 3) serverTexts.Add(Protocol.Text(e.Data));
            client.Flush(); server.Flush();
            if (clock.ElapsedMilliseconds > 5000) throw new TimeoutException("test zaman aşımı; son log: " + logs.LastOrDefault());
            await Task.Delay(2);
        }
    }
    async Task Command(string text, uint type = 2)
    {
        int before = logs.Count + dialogs.Count;
        client.Send(Protocol.TextPacket(type, "action|input\n|text|" + text));
        await Drive(() => logs.Count + dialogs.Count > before);
    }
    // Login acceptance, then a second one as after a server transition: the message appears once.
    for (int i = 1; i <= 2; i++)
    {
        server.Send(Protocol.FunctionPacket([Variant.String(0, "OnSuperMainStartAcceptLogonHrdxs47254722215a"), Variant.UInt(1, 123)]));
        server.Send(Protocol.FunctionPacket([Variant.String(0, "OnSpawn"), Variant.String(1, "netID|5\nname|`wBen``\nmstate|0\ntype|local\n")]));
        await Drive(() => spawnCount == i);
    }
    Assert(logs.Count(l => l.Contains("Zeus Proxy v") && l.Contains("`2Proxy baglantisi basariyla kuruldu!")) == 1
        && logs.Count(l => l.Contains("/proxy") && l.Contains("/options")) == 1, "giriş mesajı bir kez yazılmadı: " + string.Join(" / ", logs));
    Assert(Protocol.Field(spawnText!, "mstate") == "1", "istemciye mstate|1 ulaşmadı");

    string BubbleText(byte[] packet) => Protocol.ReadVariants(packet)!.Single(v => v.Index == 2).Text;
    string ConsoleText(byte[] packet) => Protocol.ReadVariants(packet)!.Single(v => v.Index == 1).Text;
    // Modes off: the server line stays as is (no extra message), only the delay goes.
    int logsBeforeSpins = logs.Count;
    server.Send(SpinPacket("OnConsoleMessage", 0, "`7[``Ayse spun the wheel and got `431`7!]``", 1800));
    await Drive(() => consoles.Count == 1);
    Assert(ConsoleText(consoles[0]) == GameFeatures.ConsoleTag + "`w[`2REAL`w] [Ayse spun the wheel and got `431`w!]``" && GameFeatures.Delay(consoles[0]) == 0,
        "modlar kapalıyken konsol satırı yanlış: " + ConsoleText(consoles[0]));

    await Command("/reme");
    await Command("/qq", type: 3); // also intercepted when the client sends it as a game message
    Assert(logs[^2].Contains("Reme Modu: `2ACIK") && logs[^1].Contains("QQ Modu: `2ACIK"), "mod yanıtları yanlış: " + logs[^1]);
    logsBeforeSpins = logs.Count;

    server.Send(SpinPacket("OnTalkBubble", 5, "`7[```wBen`` spun the wheel and got `423`7!`7]``", 0));
    await Drive(() => bubbles.Count == 1);
    Assert(BubbleText(bubbles[0]) == "`w[`2REAL`w] [Ben spun the wheel and got `423`w!] `^REME `95 `^QQ `83``",
        "kendi balonun düzenlenmedi: " + BubbleText(bubbles[0]));
    server.Send(SpinPacket("OnConsoleMessage", 0, "`7[``Ayse spun the wheel and got `214`7!]``", 1800));
    await Drive(() => consoles.Count == 2);
    Assert(ConsoleText(consoles[1]) == GameFeatures.ConsoleTag + "`w[`2REAL`w] [Ayse spun the wheel and got `214`w!] `^REME `95 `^QQ `84``" && GameFeatures.Delay(consoles[1]) == 0,
        "diğer oyuncunun satırı düzenlenmedi: " + ConsoleText(consoles[1]));
    server.Send(SpinPacket("OnTalkBubble", 9, "`wHile spun the wheel and got `436`7!", 0));
    await Drive(() => bubbles.Count == 2);
    Assert(BubbleText(bubbles[1]) == "`w[`4FAKE`w]`` `wHile spun the wheel and got `436`7!", "sahte balon yanlış: " + BubbleText(bubbles[1]));
    Assert(logs.Count == logsBeforeSpins, "rulet için ekstra mesaj gönderildi: " + string.Join(" / ", logs.Skip(logsBeforeSpins)));

    await Command("/ping");
    await Drive(() => names.Count >= 1);
    Assert(GameFeatures.TryNameChanged(names[^1], out int tagged, out string tag) && tagged == 5
        && System.Text.RegularExpressions.Regex.IsMatch(tag, @"^`[2984b]\[(\d+|--)\]`` `wBen`` `4\[23\]``$"), "ping etiketi (ve son sayı) yanlış: " + tag);
    int namesBefore = names.Count;
    await Command("/ping");
    await Drive(() => names.Count > namesBefore);
    Assert(GameFeatures.TryNameChanged(names[^1], out _, out string restored) && restored == "`wBen`` `4[23]``", "isim geri yüklenmedi (son sayı kalmalı): " + restored);

    await Command("/proxy");
    bool Checked(string dialog, string name, int value) =>
        System.Text.RegularExpressions.Regex.IsMatch(dialog, $@"(?m)^add_checkbox\|{name}\|[^\n]*\|{value}\|$");

    // /proxy: information only (commands, no toggles), with a button that opens /options.
    Assert(dialogs.Count == 1 && dialogs[0].Contains("end_dialog|zeus_proxy|") && !dialogs[0].Contains("add_checkbox")
        && dialogs[0].Contains("/warp DUNYA") && dialogs[0].Contains("/options") && dialogs[0].Contains("/pathfinding") && dialogs[0].Contains("`4(Ban riski tasir)")
        && dialogs[0].Contains("add_button|zeus_open_options|") && dialogs[0].Contains("add_quick_exit|"), "bilgi paneli yanlış: " + dialogs[0]);
    client.Send(Protocol.TextPacket(2, "action|dialog_return\ndialog_name|zeus_proxy\nbuttonClicked|zeus_open_options\n"));
    await Drive(() => dialogs.Count == 2);
    // /options: the toggles with a short explanation each.
    Assert(dialogs[1].Contains("end_dialog|zeus_options|") && Checked(dialogs[1], "zeus_reme", 1) && Checked(dialogs[1], "zeus_qq", 1)
        && Checked(dialogs[1], "zeus_ping", 0) && Checked(dialogs[1], "zeus_antigravity", 0) && Checked(dialogs[1], "zeus_path", 0) && Checked(dialogs[1], "zeus_gates", 0)
        && Checked(dialogs[1], "zeus_wrench", 0) && dialogs[1].Contains("add_checkbox|zeus_reme|`9Etkinlestir `wReme Modu|") && dialogs[1].Contains("add_custom_textbox|`7Rulet") && dialogs[1].Contains("|size:tiny|") && !dialogs[1].Contains("Rulet Araclari") && !dialogs[1].Contains("add_button|") && !dialogs[1].Contains("add_quick_exit") && dialogs[1].Contains("end_dialog|zeus_options|Vazgec|Kaydet|")
        && !dialogs[1].Contains("Ping 0 ms") && dialogs[1].Contains("add_custom_margin|x:0;y:-24|") && !dialogs[1].Contains("zeus_daw") && !dialogs[1].Contains("zeus_drop_amount") && dialogs[0].Contains("/daw") && dialogs[0].Contains("/cd MIKTAR") && dialogs[0].Contains("/dd MIKTAR")
, "ayar paneli yanlış: " + dialogs[1]);
    await Command("/options");
    Assert(dialogs.Count == 3 && dialogs[2].Contains("end_dialog|zeus_options|"), "/options açılmadı");
    int beforeApply = logs.Count;
    client.Send(Protocol.TextPacket(2, "action|dialog_return\ndialog_name|zeus_options\nzeus_reme|0\nzeus_qq|1\nzeus_ping|0\nzeus_antigravity|0\nzeus_path|0\nzeus_wrench|0\n"));
    await Drive(() => logs.Count > beforeApply);
    Assert(logs[^1].Contains("Ayarlar uygulandi") && logs[^1].Contains("Reme: `4KAPALI") && logs[^1].Contains("QQ: `2ACIK"), "panel ayarı uygulanmadı: " + logs[^1]);

    // /wrench: the panel; a left click pulls, a right click kicks; the profile window stays closed.
    await Command("/wrench");
    // Icon tiles (yellow frame = selected), no explanations and no buttons; labels drawn at one size.
    bool Selected(string dialog, string name, int value) =>
        System.Text.RegularExpressions.Regex.IsMatch(dialog, $@"(?m)^add_button_with_icon\|{name}\|[^\n|]*\|{(value == 1 ? "staticYellowFrame" : "staticBlueFrame")}\|");
    Assert(dialogs[^1].Contains("end_dialog|zeus_wrench|") && dialogs[^1].Contains("text_scaling_string|") && Selected(dialogs[^1], "zeus_w_toggle", 0)
        && Selected(dialogs[^1], "zeus_wl_pull", 1) && Selected(dialogs[^1], "zeus_wl_kick", 0) && Selected(dialogs[^1], "zeus_wr_kick", 1)
        && !dialogs[^1].Contains("add_smalltext") && !dialogs[^1].Contains("add_button|") && !dialogs[^1].Contains("zeus_wl_off") && !dialogs[^1].Contains("Profil"),
        "wrench paneli yanlış: " + dialogs[^1]);
    int wrenchDialogs = dialogs.Count;
    client.Send(Protocol.TextPacket(2, "action|dialog_return\ndialog_name|zeus_wrench\nbuttonClicked|zeus_w_toggle\n"));
    await Drive(() => dialogs.Count > wrenchDialogs);
    Assert(Selected(dialogs[^1], "zeus_w_toggle", 1), "wrench modu açılmadı");
    wrenchDialogs = dialogs.Count;
    client.Send(Protocol.TextPacket(2, "action|dialog_return\ndialog_name|zeus_wrench\nbuttonClicked|zeus_wr_worldban\n"));
    await Drive(() => dialogs.Count > wrenchDialogs);
    Assert(Selected(dialogs[^1], "zeus_wr_worldban", 1) && Selected(dialogs[^1], "zeus_wr_kick", 0), "sağ tık seçimi değişmedi");
    async Task WrenchClick(bool right, string expected)
    {
        if (right) RelayEngine.RightClickAt = Stopwatch.GetTimestamp(); else RelayEngine.LeftClickAt = Stopwatch.GetTimestamp();
        int before = serverTexts.Count, dialogsBefore = dialogs.Count;
        client.Send(Protocol.TextPacket(2, "action|wrench\n|netid|77"));
        await Drive(() => serverTexts.Count >= before + 2);
        Assert(serverTexts[before].StartsWith("action|wrench") && serverTexts[before + 1].Contains("dialog_name|popup") && serverTexts[before + 1].Contains("netID|77|")
            && serverTexts[before + 1].Contains("buttonClicked|" + expected), $"wrench {expected} gönderilmedi: " + string.Join(" / ", serverTexts.Skip(before)));
        // The server's profile window for that player does not reach the game.
        server.Send(GameFeatures.DialogPacket("set_default_color|`o\nadd_label_with_icon|big|`wAhmet``|left|18|\nend_dialog|popup||Continue|\n"));
        server.Send(Protocol.FunctionPacket([Variant.String(0, "OnConsoleMessage"), Variant.String(1, "marker")]));
        int consolesBefore = consoles.Count;
        await Drive(() => consoles.Count > consolesBefore);
        Assert(dialogs.Count == dialogsBefore, "wrench sonrası profil penceresi gösterildi");
    }
    await WrenchClick(right: false, "pull");
    await WrenchClick(right: true, "worldban");
    RelayEngine.LeftClickAt = RelayEngine.RightClickAt = 0;
    serverTexts.Clear(); // the wrench packets above were meant for the server

    // /news: banner, what is new, the commands; its buttons open the other panels.
    RelayEngine.NewsBanner = "interface/large/zeus_banner.rttex";
    await Command("/news");
    Assert(dialogs[^1].Contains("end_dialog|zeus_news|") && dialogs[^1].Contains("add_image_button|zeus_banner|interface/large/zeus_banner.rttex|bannerlayout|||")
        && dialogs[^1].Contains($"|left|{GameFeatures.ZeusIcon}|") && dialogs[^1].Contains("/wrench") && !dialogs[^1].Contains("add_button|")
        && System.Text.RegularExpressions.Regex.IsMatch(dialogs[^1], @"Yenilikler``\|left\|\d+\|\nadd_custom_textbox\|`o\(v\d+\.\d+\.\d+\)\|size:tiny\|")
        && dialogs[^1].Contains("Komutlar``|left|32|") && !dialogs[^1].Contains("tesekkurler! `9v"), "haber paneli yanlış: " + dialogs[^1]);
    RelayEngine.NewsBanner = null;
    // Usage lines share one style.
    int usageLogs = logs.Count;
    client.Send(Protocol.TextPacket(2, "action|input\n|text|/warp"));
    await Drive(() => logs.Count >= usageLogs + 2);
    Assert(logs[usageLogs].Contains("`9Kullanim: `w/warp `$<dunya> `o- ") && logs[usageLogs + 1].Contains("`9Ornek: `w/warp START"),
        "kullanım mesajı biçimi yanlış: " + string.Join(" / ", logs.Skip(usageLogs)));

    // The client sometimes appends a stray non-UTF-8 byte; the command must still be recognised.
    // The terminator byte is not always zeroed by the client: seen live as "/remeu", "/qqR", "/reme�".
    foreach (byte garbage in new byte[] { (byte)'u', 0xB0, (byte)'R' })
    {
        byte[] stray = [.. Protocol.TextPacket(2, "action|input\n|text|/reme").SkipLast(1), garbage];
        int beforeStray = logs.Count;
        client.Send(stray);
        await Drive(() => logs.Count > beforeStray);
        Assert(logs[^1].Contains("Reme Modu:"), $"sonu '{(char)garbage}' olan /reme yakalanmadı: " + logs[^1]);
    }
    Assert(logs[^1].Contains("Reme Modu: `2ACIK"), "/reme üç kez geçiş yapmadı: " + logs[^1]);

    // Tutorial packets are dropped; normal packets around them still arrive.
    int consolesBefore = consoles.Count, dialogsBefore = dialogs.Count;
    server.Send(Protocol.FunctionPacket([Variant.String(0, "OnTutorialArrow"), Variant.UInt(1, 5)]));
    server.Send(Protocol.FunctionPacket([Variant.String(0, "OnFtueButtonDataSet"), Variant.String(1, "step|1")]));
    server.Send(GameFeatures.DialogPacket("add_label|big|Hosgeldin|left|\nend_dialog|tutorial_intro|||\n"));
    server.Send(Protocol.FunctionPacket([Variant.String(0, "OnConsoleMessage"), Variant.String(1, "sentinel")]));
    await Drive(() => consoles.Count > consolesBefore);
    Assert(dialogs.Count == dialogsBefore && ConsoleText(consoles[^1]) == GameFeatures.ConsoleTag + "sentinel", "tutorial paketi istemciye ulaştı");

    Assert(logs.Concat(dialogs).All(t => t.All(c => c < 128)), "oyuna ASCII dışı karakter gitti");
    byte[] help = Protocol.TextPacket(2, "action|input\n|text|/help");
    client.Send(help);
    await Drive(() => serverTexts.Count > 0);
    Assert(serverTexts.Count == 1 && serverTexts[0] == Protocol.Text(help), "proxy komutu sunucuya sızdı: " + string.Join(" / ", serverTexts));
});
await Run("/relog ve /antigravity", async () =>
{
    using var server = new NativeHost(); ushort port; using (var p = new NativeHost()) port = p.Port;
    await using var relay = new RelayEngine(); await relay.StartAsync(new Profile { LocalPort = port, ServerPort = server.Port });
    using var client = new NativeHost(); client.Connect("127.0.0.1", port);
    await Pump(() => server.Connected && client.Connected, client, server);
    var logs = new List<string>(); var raw = new List<byte[]>(); var serverTexts = new List<string>(); int spawns = 0;
    async Task Drive(Func<bool> done)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            NativeEvent? e;
            while ((e = client.Poll()) != null)
            {
                if (e.Type != 3) continue;
                if (Protocol.Type(e.Data) == 3) logs.Add(Protocol.Text(e.Data));
                else if (Protocol.Type(e.Data) == 4 && e.Data[4] == 1 && GameFeatures.FunctionName(e.Data) == "OnSpawn") spawns++;
                else if (Protocol.Type(e.Data) == 4 && e.Data[4] != 1 && e.Data[4] != 4) raw.Add(e.Data);
            }
            while ((e = server.Poll()) != null) if (e.Type == 3) serverTexts.Add(Protocol.Text(e.Data));
            client.Flush(); server.Flush();
            if (clock.ElapsedMilliseconds > 5000) throw new TimeoutException("test zaman aşımı; son log: " + logs.LastOrDefault());
            await Task.Delay(2);
        }
    }
    void Command(string text) => client.Send(Protocol.TextPacket(2, "action|input\n|text|" + text));

    await Command2("/relog");
    async Task Command2(string text) { int before = logs.Count; Command(text); await Drive(() => logs.Count > before); }
    Assert(logs[^1].Contains("Relog yapilamadi") && serverTexts.Count == 0, "dünya yokken relog: " + logs[^1]);

    // World map data (name at offset 68), then the local spawn.
    string worldName = "TESTWORLD";
    byte[] map = new byte[68 + worldName.Length];
    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(map, 4); map[4] = 4;
    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(map.AsSpan(56), (uint)(8 + worldName.Length));
    System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(map.AsSpan(66), (ushort)worldName.Length);
    System.Text.Encoding.ASCII.GetBytes(worldName, map.AsSpan(68));
    server.Send(map);
    server.Send(Protocol.FunctionPacket([Variant.String(0, "OnSpawn"), Variant.String(1, "netID|7\nname|`wBen``\nposXY|320|640\nmstate|0\ntype|local\n")]));
    await Drive(() => spawns == 1);

    await Command2("/antigravity");
    Assert(logs[^1].Contains("Anti Gravity: `2ACIK"), "antigravity açılmadı: " + logs[^1]);
    await Drive(() => raw.Count >= 3);
    int Int(byte[] p, int at) => System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(p.AsSpan(at));
    float Float(byte[] p, int at) => System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(p.AsSpan(at));
    Assert(raw[0][4] == 3 && Int(raw[0], 24) == 4992 && Int(raw[0], 48) == 99 && Int(raw[0], 52) == 59, "jeneratör yerleştirilmedi");
    Assert(raw[1][4] == 8 && Int(raw[1], 8) == 7 && Float(raw[1], 28) == 320 && Float(raw[1], 32) == 640 && Int(raw[1], 48) == 99, "jeneratör etkinleştirilmedi");
    Assert(raw[2][4] == 0 && Int(raw[2], 16) == 2592 && Int(raw[2], 24) == 18, "yumruk durumu gönderilmedi");
    Assert(serverTexts.Count == 0, "antigravity sunucuya paket gönderdi");

    await Command2("/relog");
    await Drive(() => serverTexts.Count >= 2);
    Assert(serverTexts[0] == "action|quit_to_exit" && serverTexts[1] == "action|join_request\nname|TESTWORLD\ninvitedWorld|0",
        "relog paketleri yanlış: " + string.Join(" / ", serverTexts));

    // Explicit on while already on: no change, no surprise.
    await Command2("/antigravity on");
    Assert(logs[^1].Contains("zaten `2ACIK") && raw.Count == 3, "açıkken '/antigravity on' durum değiştirdi: " + logs[^1]);
    // Turning it off removes the client-only generator in place: no relog.
    await Command2("/antigravity");
    Assert(logs[^1].Contains("Anti Gravity: `4KAPALI"), "antigravity kapanmadı: " + logs[^1]);
    await Drive(() => raw.Count >= 4);
    Assert(raw[3][4] == 3 && Int(raw[3], 24) == 18 && Int(raw[3], 48) == 99 && Int(raw[3], 52) == 59, "jeneratör kaldırılmadı");
    await Drive(() => true);
    Assert(serverTexts.Count == 2, "antigravity kapatınca relog yapıldı: " + string.Join(" / ", serverTexts));
});
await Run("items.dat / harita okuma / erişimli path", () =>
{
    var items = ItemDatabase.Parse(PathFixtures.ItemsDat());
    Assert(items.Version == 27 && items.Items.Count == 250 && items[PathFixtures.Entrance]!.Name == "House Entrance"
        && items[PathFixtures.Entrance]!.Collision == 3 && items[PathFixtures.Dirt]!.Collision == 1, "sentetik items.dat okunamadı");
    if (File.Exists(ItemDatabase.DefaultPath))
    {
        // The real file on this machine: every item must parse to the very last byte.
        var real = ItemDatabase.Load(ItemDatabase.DefaultPath);
        Assert(real.Items.Count > 10_000 && real[2]!.Name == "Dirt" && real[2]!.Collision == 1 && real[102]!.Collision == 2, "gerçek items.dat yanlış okundu");
    }
    const uint me = 5, other = 99;
    WorldMap Map(byte[] packet) => WorldMap.Parse(packet, items);
    var locked = Map(PathFixtures.WalledWorld(other));
    Assert(locked.Name == "PATHTEST" && locked.Width == 7 && locked.Height == 3, "harita başlığı yanlış");
    Assert(locked.FindPath(0, 1, 2, 1, me)!.Count == 2, "aynı taraftaki yol bulunamadı");
    Assert(locked.FindPath(0, 1, 5, 1, me) == null && !locked.Passable(3, 1, me), "başkasının kilitli kapısından geçildi");
    Assert(!locked.Passable(3, 0, me) && locked.Passable(3, 1, other), "duvar/kapı sahibi kuralı yanlış");
    var path = Map(PathFixtures.WalledWorld(other, publicEntrance: true)).FindPath(0, 1, 5, 1, me);
    Assert(path != null && path.Count == 5 && path[2] == (3, 1), "herkese açık kapıdan geçilemedi");
    Assert(Map(PathFixtures.WalledWorld(other, access: [me])).FindPath(0, 1, 5, 1, me) != null, "erişim listesindeki oyuncu geçemedi");
    Assert(Map(PathFixtures.WalledWorld(other, worldLockOwner: me)).FindPath(0, 1, 5, 1, me) != null, "dünya sahibi geçemedi");
    // Tile changes keep the map current: breaking the wall opens a way around the locked door.
    locked.ApplyTileChange(3, 2, 18);
    Assert(locked.FindPath(0, 1, 5, 1, me) is { Count: 7 }, "kırılan blok haritaya işlenmedi");
    locked.ApplyTileChange(3, 2, PathFixtures.Dirt);
    Assert(locked.FindPath(0, 1, 5, 1, me) == null, "konan blok haritaya işlenmedi");
    // A world that cannot be read is refused instead of guessed.
    byte[] broken = PathFixtures.WalledWorld(other);
    Array.Resize(ref broken, broken.Length - 30);
    bool refused = false;
    try { Map(broken); } catch (InvalidDataException) { refused = true; }
    Assert(refused, "bozuk harita kabul edildi");
    return Task.CompletedTask;
});
await Run("Kamera modeli: imleçten karoya", () =>
{
    var camera = new CameraModel();
    // Nothing is assumed about the zoom: no measured click, no answer (a stale guess would teleport wrongly).
    Assert(!camera.TryTile(1280, 720, 640, 360, 50.5, 30.5, out _, out _), "ölçülmemiş yakınlaştırmada tahmin yapıldı");
    // 52 px per tile, player slightly above centre (offset -20 px vertically).
    double scale = 52, oy = -20;
    (double X, double Y) Screen(int tx, int ty, double px, double py) => (640 + scale * (tx + 0.5 - px), 360 + oy + scale * (ty + 0.5 - py));
    var p = (X: 50.5, Y: 30.5);
    foreach (var (tx, ty) in new[] { (52, 30), (49, 31), (50, 28), (48, 30) })
    {
        var sp = Screen(tx, ty, p.X, p.Y);
        camera.AddSample(1280, 720, sp.X, sp.Y, p.X, p.Y, tx, ty);
    }
    // A mis-paired click is ignored.
    camera.AddSample(1280, 720, 10, 10, p.X, p.Y, 52, 30);
    foreach (var (tx, ty) in new[] { (60, 25), (41, 35), (50, 30), (55, 34) })
    {
        var sp = Screen(tx, ty, 47.5, 33.5);
        Assert(camera.TryTile(1280, 720, sp.X, sp.Y, 47.5, 33.5, out int gx, out int gy) && gx == tx && gy == ty, $"imleç karosu yanlış: {tx},{ty} yerine {gx},{gy}");
    }
    Assert(!camera.TryTile(1920, 1080, 960 + 52 * 3, 540, 50.5, 30.5, out _, out _), "pencere boyutu değişince eski ölçek kullanıldı");

    // Zoom levels set by Zeus: level 0 = 70 px per tile, each level up multiplies by 1.12.
    var zoom = new CameraModel();
    double z = 70;
    (double X, double Y) Z(int tx, int ty) => (640 + z * (tx + 0.5 - 50.5), 360 + z * (ty + 0.5 - 30.5));
    void Click(int tx, int ty) { var sp = Z(tx, ty); zoom.AddSample(1280, 720, sp.X, sp.Y, 50.5, 30.5, tx, ty); }
    bool Hits(CameraModel model, int tx, int ty) { var sp = Z(tx, ty); return model.TryTile(1280, 720, sp.X, sp.Y, 50.5, 30.5, out int gx, out int gy) && gx == tx && gy == ty; }
    Click(52, 30); Click(49, 29);
    Assert(Hits(zoom, 62, 25) && Hits(zoom, 40, 36), "seviye 0 tıklamalardan ölçülmedi");
    zoom.SetLevel(-3); z = 70 * Math.Pow(1.12, -3);
    Assert(!zoom.TryTile(1280, 720, 100, 100, 50.5, 30.5, out _, out _), "seviye katsayısı bilinmeden tahmin yapıldı");
    Click(52, 31); Click(48, 30);
    Assert(Hits(zoom, 70, 20) && Hits(zoom, 30, 44), "yeni seviye kendi tıklamalarıyla ölçülmedi");
    Assert(Math.Abs(zoom.Memory.StepFactor - 1.12) < 0.01 && Math.Abs(zoom.Memory.Scale0 - 70) < 1, $"seviye değerleri öğrenilmedi: {zoom.Memory}");
    zoom.SetLevel(-7); z = 70 * Math.Pow(1.12, -7);
    Assert(Hits(zoom, 78, 18) && Hits(zoom, 22, 47), "ölçülmemiş seviye katsayıyla hesaplanmadı");
    // Zeus sets the same zoom in every session, so a new run starts with every level known.
    var next = new CameraModel(zoom.Memory);
    next.SetLevel(2); z = 70 * Math.Pow(1.12, 2);
    Assert(Hits(next, 58, 26) && Hits(next, 44, 34), "kayıtlı seviye ölçeği yeni oturumda kullanılmadı");

    // Near the world's edges the camera stops (100x60 world, 40 px per tile = 16 x 9 tiles each side of the centre).
    var edge = new CameraModel();
    double Cam(double player, double half, int size) => Math.Clamp(player, half, size - half);
    (double X, double Y) At(int tx, int ty, double px, double py) =>
        (640 + 40 * (tx + 0.5 - Cam(px, 16, 100)), 360 + 40 * (ty + 0.5 - Cam(py, 9, 60)));
    foreach (var (tx, ty, px, py) in new[] { (5, 30, 3.5, 30.5), (1, 28, 3.5, 30.5), (8, 33, 4.5, 31.5), (50, 30, 50.5, 30.5) })
    {
        var sp = At(tx, ty, px, py);
        edge.AddSample(1280, 720, sp.X, sp.Y, px, py, tx, ty, 100, 60);
    }
    foreach (var (tx, ty, px, py) in new[] { (0, 2, 2.5, 3.5), (20, 5, 2.5, 3.5), (99, 58, 97.5, 57.5), (85, 50, 97.5, 57.5), (45, 30, 50.5, 30.5) })
    {
        var sp = At(tx, ty, px, py);
        Assert(edge.TryTile(1280, 720, sp.X, sp.Y, px, py, out int gx, out int gy, 100, 60) && gx == tx && gy == ty,
            $"dünya kenarında imleç karosu yanlış: {tx},{ty} yerine {gx},{gy}");
    }
    return Task.CompletedTask;
});
await Run("Açılıp kapanan kapılar / envanter / bakiye", () =>
{
    var items = ItemDatabase.Parse(PathFixtures.ItemsDat());
    // A 5x1 corridor with a Dragon Gate at x = 2, open (flag 0x40) or closed. A closed gate is a
    // wall even for the world owner; an open one lets anyone with the route through.
    WorldMap Corridor(ushort flags) => WorldMap.Parse(PathFixtures.MapPacket("GATE", 5, 1, (x, y) =>
        x == 2 ? new PathFixtures.Tile(PathFixtures.ToggleGate, flags) : x == 4 ? new PathFixtures.Tile(PathFixtures.WorldLock, Owner: 5) : null), items);
    Assert(Corridor(0x40).FindPath(0, 0, 3, 0, 5) is { Count: 3 }, "açık kapıdan geçilmedi");
    Assert(Corridor(0).FindPath(0, 0, 3, 0, 5) == null, "kapalı kapıdan geçildi (sahip)");
    Assert(Corridor(0).FindPath(0, 0, 3, 0, 9) == null, "kapalı kapıdan geçildi");
    // The game opens and closes a gate with a TILE_APPLY_DAMAGE for each confirmed punch, nothing else.
    var gateMap = Corridor(0);
    Assert(gateMap.ApplyDamage(2, 0) && gateMap.FindPath(0, 0, 3, 0, 5) is { Count: 3 }, "vurulan kapı açılmadı");
    Assert(gateMap.ApplyDamage(2, 0) && gateMap.FindPath(0, 0, 3, 0, 5) == null, "ikinci vuruşta kapı kapanmadı");
    Assert(!gateMap.ApplyDamage(4, 0) && !gateMap.ApplyDamage(1, 0), "kapı olmayan karo değişti");
    // /gates: the gate list, and a repainted tile the client reads back exactly as sent.
    var gates = Corridor(0x40).Gates(5).ToList();
    Assert(gates.Count == 1 && gates[0] == (2, 0, true), "kapı listesi yanlış");
    // Entrances (House Entrance, Air Vent...) count as doors too: green for whoever may pass.
    var walled = WorldMap.Parse(PathFixtures.WalledWorld(99), items);
    Assert(walled.Gates(5).Single() == (3, 1, false) && walled.Gates(99).Single() == (3, 1, true), "giriş kapısı erişime göre renklenmedi");
    Assert(WorldMap.Parse(PathFixtures.WalledWorld(99, publicEntrance: true), items).Gates(5).Single() == (3, 1, true), "herkese açık giriş kırmızı");
    byte[] walledPacket = PathFixtures.WalledWorld(99);
    ushort PaintAt(byte[] packet, uint user) => (ushort)(WorldMap.Parse(WorldMap.Parse(packet, items).PaintGatesIn(packet, user, 0x4000, 0x2000, 0xE000), items).FlagsAt(3, 1) & 0xE000);
    Assert(PaintAt(walledPacket, 5) == 0x2000 && PaintAt(walledPacket, 99) == 0x4000, "giriş kapısı dünya paketinde boyanmadı");
    var source = Corridor(0x40); var copy = Corridor(0x40);
    ushort red = (ushort)((source.FlagsAt(2, 0) & ~GameFeatures.PaintMask) | GameFeatures.PaintRed);
    Assert(copy.ApplyTileUpdate(GameFeatures.TileUpdatePacket(2, 0, source.TileBytes(2, 0, red)!)) && copy.FlagsAt(2, 0) == (0x40 | 0x2000)
        && copy.Describe(2, 0).StartsWith("Dragon Gate#100"), "boyalı karo güncellemesi okunamadı: " + copy.Describe(2, 0));
    Assert(source.TileBytes(4, 0, 0) == null, "ek verili karo (kilit) boyandı");

    // SEND_INVENTORY_STATE: 3 World Locks, 2 Diamond Locks, no Blue Gem Lock, some dirt.
    var packet = new byte[60 + 7 + 3 * 4];
    BinaryPrimitives.WriteUInt32LittleEndian(packet, 4); packet[4] = 9;
    BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(61), 36);
    BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(65), 3);
    void Slot(int i, ushort id, byte n) { BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(67 + i * 4), id); packet[67 + i * 4 + 2] = n; }
    Slot(0, 242, 3); Slot(1, 1796, 2); Slot(2, 2, 200);
    var inventory = GameFeatures.ReadInventory(packet)!;
    Assert(inventory[242] == 3 && inventory[1796] == 2 && !inventory.ContainsKey(7188), "envanter okunamadı");
    string balance = GameFeatures.Balance(inventory);
    Assert(balance == "`c2 Diamond Lock`o, `93 World Lock", "bakiye yanlış: " + balance);
    Assert(GameFeatures.Balance(new Dictionary<int, int> { [242] = 1, [1796] = 0 }) == "`91 World Lock", "sıfır kilit yazıldı");
    Assert(GameFeatures.ReadInventory(packet[..70]) == null, "kesik envanter kabul edildi");
    Assert(GameFeatures.ReadChat("CP:_PL:0_OID:_CT:[SB]_ `5** from (`wMert``) in [`2BUYDL``] ** :`` `#satilik``") == "[SB] ** from (Mert) in [BUYDL] ** : satilik", "yayın okunamadı");
    Assert(GameFeatures.ReadChat("Collected `w3 World Lock``.") == null, "toplama sohbet sayıldı");
    Assert(GameFeatures.SpinSuffix(23, true, true).Contains("`^REME") && GameFeatures.SpinSuffix(23, true, true).Contains("`^QQ"), "REME/QQ rengi değişmedi");
    return Task.CompletedTask;
});
await Run("Kilit bırakma: /daw, /cd, /dd (DL ve BGL bozma, hız)", async () =>
{
    using var server = new NativeHost(); ushort port; using (var p = new NativeHost()) port = p.Port;
    await using var relay = new RelayEngine(); await relay.StartAsync(new Profile { LocalPort = port, ServerPort = server.Port });
    using var client = new NativeHost(); client.Connect("127.0.0.1", port);
    await Pump(() => server.Connected && client.Connected, client, server);
    // The server's backpack: answers drop requests with its count window, applies drops and breaks.
    var bag = new Dictionary<int, int>();
    var dropped = new List<(int Item, int Count)>(); var logs = new List<string>(); int clientDialogs = 0; bool spawned = false;
    bool blocked = false; // standing in front of a block: the game refuses every drop with its own warning
    int serverLockPackets = 0; var serverJoins = new List<string>(); var serverSeen = new List<string>(); var openWindows = new HashSet<int>(); string lastDialog = ""; int zeusDialogs = 0;
    var tileUpdates = new List<(int X, int Y, int Fg, int Bg)>();
    void ServerEvent(NativeEvent e)
    {
        if (e.Type != 3) return;
        if ((Protocol.Type(e.Data) == 2 && Protocol.Text(e.Data).Contains("drop")) || (Protocol.Type(e.Data) == 4 && e.Data[4] == 10)) serverLockPackets++;
        if (Protocol.Type(e.Data) == 3 && Protocol.Text(e.Data).StartsWith("action|join_request")) serverJoins.Add(Protocol.Text(e.Data));
        if (Protocol.Type(e.Data) == 2) serverSeen.Add(Protocol.Text(e.Data));
        if (Protocol.Type(e.Data) == 2)
        {
            string text = Protocol.Text(e.Data);
            var drop = System.Text.RegularExpressions.Regex.Match(text, @"^action\|drop\n\|itemID\|(\d+)");
            if (drop.Success && blocked)
                server.Send(Protocol.FunctionPacket([Variant.String(0, "OnTextOverlay"), Variant.String(1, "You can't drop that here, face somewhere with open space.")]));
            else if (drop.Success && bag.GetValueOrDefault(int.Parse(drop.Groups[1].Value)) > 0)
            {
                int id = int.Parse(drop.Groups[1].Value);
                openWindows.Add(id);
                server.Send(GameFeatures.DialogPacket($"set_default_color|`o\nadd_label_with_icon|big|`wDrop {GameFeatures.LockName(id)}``|left|{id}|\nadd_textbox|How many to drop?|left|\nadd_text_input|count||{bag[id]}|5|\nembed_data|itemID|{id}\nend_dialog|drop_item|Cancel|OK|\n"));
            }
            var answer = System.Text.RegularExpressions.Regex.Match(text, @"dialog_name\|drop_item\nitemID\|(\d+)\|\ncount\|(\d+)");
            if (answer.Success)
            {
                int id = int.Parse(answer.Groups[1].Value), n = int.Parse(answer.Groups[2].Value);
                if (!openWindows.Contains(id))
                    server.Send(GameFeatures.DialogPacket($"set_default_color|`o\nadd_text_input|count||{bag.GetValueOrDefault(id)}|5|\nembed_data|itemID|{id}\nend_dialog|drop_item|Cancel|OK|\n"));
                else if (bag.GetValueOrDefault(id) >= n) { bag[id] -= n; dropped.Add((id, n)); openWindows.Clear(); }
            }
        }
        if (Protocol.Type(e.Data) == 4 && e.Data[4] == 10)
        {
            int id = BinaryPrimitives.ReadInt32LittleEndian(e.Data.AsSpan(24));
            int smaller = id == 1796 ? 242 : id == 7188 ? 1796 : 0;
            if (smaller != 0 && bag.GetValueOrDefault(id) > 0 && bag.GetValueOrDefault(smaller) + 100 <= 200) { bag[id]--; bag[smaller] = bag.GetValueOrDefault(smaller) + 100; }
        }
    }
    async Task Drive(Func<bool> done, int ms = 6000)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            NativeEvent? e;
            while ((e = server.Poll()) != null) ServerEvent(e);
            while ((e = client.Poll()) != null)
            {
                if (e.Type != 3) continue;
                if (Protocol.Type(e.Data) == 3 && !Protocol.Text(e.Data).Contains("Hesap UID")) logs.Add(Protocol.Text(e.Data));
                if (Protocol.Type(e.Data) == 4 && e.Data[4] == 1 && GameFeatures.FunctionName(e.Data) == "OnDialogRequest")
                { clientDialogs++; lastDialog = Protocol.ReadVariants(e.Data)!.Single(v => v.Index == 1).Text; }
                if (Protocol.Type(e.Data) == 4 && e.Data[4] == 1 && GameFeatures.FunctionName(e.Data) == "OnSpawn") spawned = true;
                if (Protocol.Type(e.Data) == 4 && e.Data[4] == 5 && e.Data.Length >= 64)
                    tileUpdates.Add((BinaryPrimitives.ReadInt32LittleEndian(e.Data.AsSpan(48)), BinaryPrimitives.ReadInt32LittleEndian(e.Data.AsSpan(52)),
                        BinaryPrimitives.ReadUInt16LittleEndian(e.Data.AsSpan(60)), BinaryPrimitives.ReadUInt16LittleEndian(e.Data.AsSpan(62))));
            }
            client.Flush(); server.Flush();
            if (clock.ElapsedMilliseconds > ms) throw new TimeoutException("test zaman aşımı; son log: " + logs.LastOrDefault());
            await Task.Delay(2);
        }
    }
    async Task For(int ms) { var t = Stopwatch.StartNew(); await Drive(() => t.ElapsedMilliseconds > ms); }
    async Task<string> Command(string text)
    {
        int before = logs.Count(l => l.Contains("Birak") || l.Contains("Yetersiz") || l.Contains("bulunmuyor") || l.Contains("Kullanim"));
        client.Send(Protocol.TextPacket(2, "action|input\n|text|" + text));
        await Drive(() => logs.Count(l => l.Contains("Birak") || l.Contains("Yetersiz") || l.Contains("bulunmuyor") || l.Contains("Kullanim")) > before);
        return logs.Last(l => l.Contains("Birak") || l.Contains("Yetersiz") || l.Contains("bulunmuyor") || l.Contains("Kullanim"));
    }
    bag[2] = 50; // dirt: an ordinary item the server always answers for
    var backpack = new byte[60 + 7 + 4];
    BinaryPrimitives.WriteUInt32LittleEndian(backpack, 4); backpack[4] = 9;
    BinaryPrimitives.WriteUInt16LittleEndian(backpack.AsSpan(65), 1);
    BinaryPrimitives.WriteUInt16LittleEndian(backpack.AsSpan(67), 2); backpack[69] = 50;
    server.Send(backpack);
    server.Send(PathFixtures.MapPacket("CASINO", 5, 3, (x, y) => null));
    server.Send(Protocol.FunctionPacket([Variant.String(0, "OnSpawn"), Variant.String(1, "netID|7\nuserID|5\nname|`wBen``\nposXY|0|32\nmstate|0\ntype|local\n")]));
    await Drive(() => spawned); await Task.Delay(100); await Drive(() => true);

    // /daw: everything, biggest first, asked and dropped at once.
    bag[242] = 37; bag[1796] = 4; bag[7188] = 1;
    var timer = Stopwatch.StartNew();
    string done = await Command("/daw");
    Assert(timer.ElapsedMilliseconds < 300, $"daw yavaş: {timer.ElapsedMilliseconds} ms");
    Assert(dropped.OrderBy(d => d.Item).SequenceEqual([(242, 37), (1796, 4), (7188, 1)]) && bag[242] + bag[1796] + bag[7188] == 0 && bag[2] == 50 && done.Contains("Birakildi"), "daw yanlış: " + done);
    Assert((await Command("/daw")).Contains("bulunmuyor"), "boş envanterde daw");

    // /cd: enough World Locks.
    dropped.Clear(); bag[242] = 50;
    await Command("/cd 30");
    Assert(dropped.SequenceEqual([(242, 30)]) && bag[242] == 20, "dc yanlış");
    // /cd: too few: one Diamond Lock is broken into 100 World Locks first.
    dropped.Clear(); bag[242] = 20; bag[1796] = 3;
    done = await Command("/cd 75");
    Assert(dropped.SequenceEqual([(242, 75)]) && bag[1796] == 2 && bag[242] == 45 && done.Contains("bozuldu"), "dc DL bozmadı: " + done);
    // /cd: no Diamond Lock: a Blue Gem Lock becomes 100 DL, one of those 100 WL.
    dropped.Clear(); bag[242] = 0; bag[1796] = 0; bag[7188] = 1;
    await Command("/cd 10");
    Assert(dropped.SequenceEqual([(242, 10)]) && bag[7188] == 0 && bag[1796] == 99 && bag[242] == 90, "dc BGL bozmadı");
    // /dd: 10 Diamond Locks from one Blue Gem Lock.
    dropped.Clear(); bag[242] = 0; bag[1796] = 0; bag[7188] = 1;
    timer.Restart();
    done = await Command("/dd 10");
    Assert(timer.ElapsedMilliseconds < 300, $"bozarak dd yavaş: {timer.ElapsedMilliseconds} ms");
    Assert(dropped.SequenceEqual([(1796, 10)]) && bag[7188] == 0 && bag[1796] == 90, "dd BGL bozmadı: " + done);
    // /dd counts in Diamond Locks: the hundreds go as Blue Gem Locks (250 = 2 BGL + 50 DL; one BGL
    // is broken because 5 DL are not enough for the 50).
    dropped.Clear(); bag[242] = 0; bag[1796] = 5; bag[7188] = 3;
    done = await Command("/dd 250");
    Assert(dropped.OrderBy(d => d.Item).SequenceEqual([(1796, 50), (7188, 2)]) && bag[7188] == 0 && bag[1796] == 55, "dd BGL bırakmadı: " + done);
    // /dd 250 with 60 DL and 3 BGL: 2 BGL and 50 DL, nothing broken (seen live: only the BGL went).
    dropped.Clear(); bag[242] = 0; bag[1796] = 60; bag[7188] = 3;
    done = await Command("/dd 250");
    Assert(dropped.OrderBy(d => d.Item).SequenceEqual([(1796, 50), (7188, 2)]) && bag[1796] == 10 && bag[7188] == 1, "dd 250 DL bırakmadı: " + done + " / " + string.Join(",", dropped));
    // 200 Blue Gem Locks = /dd 20000: no 200 limit in Diamond Locks.
    dropped.Clear(); bag[1796] = 0; bag[7188] = 200;
    await Command("/dd 20000");
    Assert(dropped.SequenceEqual([(7188, 200)]) && bag[7188] == 0, "dd 20000 yanlış");
    // The game refuses to drop here (in front of a block): its own warning shows, Zeus says nothing.
    dropped.Clear(); bag[1796] = 0; bag[7188] = 0; bag[242] = 50; blocked = true;
    int before = logs.Count;
    client.Send(Protocol.TextPacket(2, "action|input\n|text|/cd 5"));
    await For(800);
    Assert(logs.Count == before && dropped.Count == 0, "drop reddedilince mesaj yazıldı: " + string.Join(" / ", logs.Skip(before)));
    blocked = false;
    Assert((await Command("/cd 5")).Contains("Birakildi") && bag[242] == 45, "reddedilen dropdan sonra komut çalışmadı");
    // The desktop feed: readable Turkish lines, never chat.
    var feed = new List<string>(); relay.Activity += (_, line) => { lock (feed) feed.Add(line); };
    await Command("/cd 5");
    await For(1600);
    server.Send(Protocol.FunctionPacket([Variant.String(0, "OnSpawn"), Variant.String(1, "spawn|avatar\nnetID|77\nname|`2Ahmet``\nposXY|0|0\n")]));
    server.Send(Protocol.FunctionPacket([Variant.String(0, "OnConsoleMessage"), Variant.String(1, "Collected `w3 World Lock``.")]));
    server.Send(Protocol.FunctionPacket([Variant.String(0, "OnConsoleMessage"), Variant.String(1, "CP:_PL:0_OID:_CT:[W]_ `6<`2Ahmet``>`` `$selam``")]));
    server.Send(Protocol.FunctionPacket([Variant.String(0, "OnRemove"), Variant.String(1, "netID|77\n")]));
    await For(500);
    string[] got; lock (feed) got = feed.ToArray();
    Assert(got.Contains("Bırakıldı: 5 World Lock") && got.Contains("Oyuncu geldi: Ahmet") && got.Contains("Toplandı: 3 World Lock")
        && got.Contains("Oyuncu ayrıldı: Ahmet") && got.Contains("Ahmet: selam"), "olay akışı yanlış: " + string.Join(" / ", got));
    // Stage 1: /balance asks the server (exact, no window) and follows inventory changes; /game, /calc; /re and /inventory are gone.
    async Task<string> Say(string command, string expect)
    {
        int before = logs.Count;
        client.Send(Protocol.TextPacket(2, "action|input\n|text|" + command));
        await Drive(() => logs.Skip(before).Any(l => l.Contains(expect)));
        return logs.Skip(before).First(l => l.Contains(expect));
    }
    dropped.Clear(); bag[242] = 13; bag[1796] = 2; bag[7188] = 0; blocked = false;
    int dialogsBeforeBalance = clientDialogs;
    string balanceLine = await Say("/balance", "Bakiye");
    Assert(balanceLine.Contains("Toplam: `9213 WL") && !balanceLine.Contains("son bilinen") && dropped.Count == 0 && clientDialogs == dialogsBeforeBalance, "bakiye yanlış: " + balanceLine);
    blocked = true;
    balanceLine = await Say("/balance", "Bakiye");
    Assert(balanceLine.Contains("son bilinen"), "drop reddedilince bakiye son bilinenle gösterilmedi: " + balanceLine);
    blocked = false;
    // MODIFY_ITEM_INVENTORY: 7 dirt gained.
    var modify = new byte[60]; BinaryPrimitives.WriteUInt32LittleEndian(modify, 4); modify[4] = 13; modify[7] = 7;
    BinaryPrimitives.WriteInt32LittleEndian(modify.AsSpan(24), 2);
    server.Send(modify); await For(200);
    // Where the game refuses drops, /balance shows the tracked inventory: 7 more World Locks arrived.
    var gained = new byte[60]; BinaryPrimitives.WriteUInt32LittleEndian(gained, 4); gained[4] = 13; gained[7] = 7;
    BinaryPrimitives.WriteInt32LittleEndian(gained.AsSpan(24), 242);
    server.Send(gained); await For(200);
    blocked = true;
    balanceLine = await Say("/balance", "Bakiye");
    Assert(balanceLine.Contains("Toplam: `9220 WL") && balanceLine.Contains("son bilinen"), "envanter değişikliği izlenmedi: " + balanceLine);
    blocked = false;
    string gameLine = await Say("/game 2dl", "Kazanana");
    Assert(gameLine.Contains("Toplam: `w4 DL") && gameLine.Contains("Vergi (%10): `440 WL") && gameLine.Contains("Kazanana: `23 DL 60 WL"), "casino hesabı yanlış: " + gameLine);
    Assert((await Say("/calc 37*95", "3515")).Contains("`9" + "3515"), "hesap makinesi cevap vermedi");
    // Caps Lock on a Turkish keyboard: "/PİNG" is still /ping.
    Assert((await Say("/PİNG", "Ping Gostergesi")).Contains("`2ACIK") && (await Say("/ping", "Ping Gostergesi")).Contains("`4KAPALI"), "Türkçe büyük İ ile komut tanınmadı");
    // /autoaccess: an access offer is accepted in one burst and its windows stay hidden.
    Assert((await Say("/autoaccess", "Oto Erisim")).Contains("`2ACIK"), "/autoaccess açılmadı");
    var accessTexts = new List<string>(); int accessDialogs = clientDialogs;
    server.Send(Protocol.FunctionPacket([Variant.String(0, "OnConsoleMessage"), Variant.String(1, "`5[`#@Ahmet`` wants to add you to a `$World Lock``. Wrench yourself to accept.`5]``")]));
    await Drive(() => logs.Any(l => l.Contains("Erisim otomatik kabul edildi")));
    server.Send(GameFeatures.DialogPacket("set_default_color|`o\nadd_button|acceptlock|Accept access|\nend_dialog|popup||Continue|\n"));
    server.Send(GameFeatures.DialogPacket("set_default_color|`o\nadd_textbox|Accept access?|left|\nend_dialog|acceptaccess|No|Yes|\n"));
    await For(400);
    Assert(serverSeen.Any(t => t.StartsWith("action|wrench") && t.Contains("netid|")) && serverSeen.Any(t => t.Contains("buttonClicked|acceptlock"))
        && serverSeen.Any(t => t.Contains("dialog_name|acceptaccess")) && clientDialogs == accessDialogs, "erişim kabul edilmedi: " + string.Join(" / ", serverSeen.TakeLast(4)));
    Assert((await Say("/autoaccess", "Oto Erisim")).Contains("`4KAPALI"), "/autoaccess kapanmadı");
    // /mods reports a timeout without interpreting server silence as moderator status.
    int modsStart = serverSeen.Count(t => t.Contains("|text|/mods"));
    client.Send(Protocol.TextPacket(2, "action|input\n|text|/mods"));
    await Drive(() => serverSeen.Count(t => t.Contains("|text|/mods")) == modsStart + 1);
    Assert((await Say("/modlar", "Sunucu /mods istegine yanit vermedi")).Contains("Sunucu /mods istegine yanit vermedi")
        && serverSeen.Count(t => t.Contains("|text|/mods")) == modsStart + 1, "/mods zaman aşımı veya tekrar sorgu hatası");
    // /cd and /dd explain themselves in one line (no example line).
    int usageStart = logs.Count;
    await Say("/cd", "Kullanim");
    await For(300);
    Assert(logs.Skip(usageStart).Count(l => l.Contains("Zeus Proxy")) == 1 && !logs.Skip(usageStart).Any(l => l.Contains("Ornek")), "/cd kullanımı tek satır değil: " + string.Join(" / ", logs.Skip(usageStart)));
    // /back: the world before this one (it survives the server switch between worlds).
    server.Send(PathFixtures.MapPacket("OTHERWORLD", 5, 3, (x, y) => null));
    await For(300);
    int joinsBefore = serverJoins.Count;
    client.Send(Protocol.TextPacket(2, "action|input\n|text|/back"));
    await Drive(() => serverJoins.Count > joinsBefore);
    Assert(serverJoins[^1].Contains("name|CASINO"), "/back önceki dünyaya gitmedi: " + serverJoins[^1]);
    // Right-click wrench on a Telephone: Sales-Man 53785, 100 DL -> 1 BGL, the windows answered and hidden.
    dropped.Clear(); bag[242] = 0; bag[1796] = 150; bag[7188] = 0;
    await Say("/balance", "Bakiye"); // the tracked inventory now knows the 150 DL
    server.Send(PathFixtures.MapPacket("PHONEW", 5, 3, (x, y) => (x, y) == (2, 1) ? new PathFixtures.Tile(GameFeatures.Telephone) : null));
    await For(300);
    int phoneDialogs = clientDialogs, phoneSeen = serverSeen.Count;
    RelayEngine.LeftClickAt = 0; RelayEngine.RightClickAt = Stopwatch.GetTimestamp();
    var wrenchTile = new byte[60]; BinaryPrimitives.WriteUInt32LittleEndian(wrenchTile, 4); wrenchTile[4] = 3;
    BinaryPrimitives.WriteInt32LittleEndian(wrenchTile.AsSpan(24), 32);
    BinaryPrimitives.WriteInt32LittleEndian(wrenchTile.AsSpan(48), 2); BinaryPrimitives.WriteInt32LittleEndian(wrenchTile.AsSpan(52), 1);
    client.Send(wrenchTile); await For(200);
    string Window(int icon, string extra = "") => $"set_default_color|`o\nadd_label_with_icon|big|`wX``|left|{icon}|\n{extra}embed_data|tilex|2\nembed_data|tiley|1\nend_dialog|phonecall|Hang Up|OK|\n";
    server.Send(GameFeatures.DialogPacket(Window(3898)));
    await Drive(() => serverSeen.Skip(phoneSeen).Any(s => s.Contains("dial|53785")));
    server.Send(GameFeatures.DialogPacket(Window(4358)));
    await Drive(() => serverSeen.Skip(phoneSeen).Any(s => s.Contains("buttonClicked|chc5")));
    server.Send(GameFeatures.DialogPacket(Window(7188)));
    await Drive(() => serverSeen.Skip(phoneSeen).Any(s => s.Contains("buttonClicked|chc0")));
    server.Send(GameFeatures.DialogPacket(Window(7188, "add_textbox|Thanks for your purchase, fast delivery!|left|\n")));
    await Drive(() => logs.Any(l => l.Contains("1 Blue Gem Lock'a cevrildi")));
    var call = serverSeen.Skip(phoneSeen).Where(s => s.Contains("phonecall")).ToList();
    Assert(call.Count == 3 && call.All(s => s.Contains("tilex|2|") && s.Contains("tiley|1|")) && clientDialogs == phoneDialogs, "telefon akışı yanlış: " + string.Join(" / ", call));
    // 200 DL: one click makes both calls (Zeus clicks the phone again itself), one message for both; a click
    // in the middle of the call is swallowed.
    bag[1796] = 200; await Say("/balance", "Bakiye");
    phoneDialogs = clientDialogs; phoneSeen = serverSeen.Count; int phoneMsgs = logs.Count;
    RelayEngine.LeftClickAt = 0; RelayEngine.RightClickAt = Stopwatch.GetTimestamp();
    client.Send(wrenchTile); await For(200);
    for (int round = 1; round <= 2; round++)
    {
        server.Send(GameFeatures.DialogPacket(Window(3898)));
        await Drive(() => serverSeen.Skip(phoneSeen).Count(s => s.Contains("dial|53785")) == round);
        if (round == 1) { RelayEngine.RightClickAt = Stopwatch.GetTimestamp(); client.Send(wrenchTile); await For(150); }
        server.Send(GameFeatures.DialogPacket(Window(4358)));
        await Drive(() => serverSeen.Skip(phoneSeen).Count(s => s.Contains("buttonClicked|chc5")) == round);
        server.Send(GameFeatures.DialogPacket(Window(7188)));
        await Drive(() => serverSeen.Skip(phoneSeen).Count(s => s.Contains("buttonClicked|chc0")) == round);
        server.Send(GameFeatures.DialogPacket(Window(7188, "add_textbox|Thanks for your purchase, fast delivery!|left|\n")));
        await For(600);
    }
    await Drive(() => logs.Skip(phoneMsgs).Any(l => l.Contains("200 Diamond Lock, 2 Blue Gem Lock'a cevrildi")));
    Assert(clientDialogs == phoneDialogs && !logs.Skip(phoneMsgs).Any(l => l.Contains("100 Diamond Lock, 1 Blue"))
        && serverSeen.Skip(phoneSeen).Count(s => s.Contains("dial|53785")) == 2, "200 DL tek tıkla çevrilmedi");
    // Zeus's own count says too few DL (it drifts): the call is made anyway, and the game's own "not enough"
    // window is shown to the player.
    bag[1796] = 10; await Say("/balance", "Bakiye");
    phoneDialogs = clientDialogs; phoneSeen = serverSeen.Count;
    RelayEngine.LeftClickAt = 0; RelayEngine.RightClickAt = Stopwatch.GetTimestamp();
    client.Send(wrenchTile); await For(200);
    server.Send(GameFeatures.DialogPacket(Window(3898)));
    await Drive(() => serverSeen.Skip(phoneSeen).Any(s => s.Contains("dial|53785")));
    server.Send(GameFeatures.DialogPacket(Window(4358)));
    await Drive(() => serverSeen.Skip(phoneSeen).Any(s => s.Contains("buttonClicked|chc5")));
    server.Send(GameFeatures.DialogPacket("set_default_color|`o\nadd_textbox|You don't have enough Diamond Locks.|left|\nend_dialog|phonecall||OK|\n"));
    await Drive(() => clientDialogs > phoneDialogs);
    Assert(!logs.Skip(logs.Count - 3).Any(l => l.Contains("Yetersiz")), "Zeus kendi sayısıyla aramayı engelledi");
    RelayEngine.RightClickAt = 0;
    zeusDialogs = clientDialogs;
    // /me mode: every message goes as /me; /me alone switches it.
    Assert((await Say("/me", "/me Modu")).Contains("`2ACIK"), "/me modu açılmadı");
    int meSeen = serverSeen.Count;
    client.Send(Protocol.TextPacket(2, "action|input\n|text|selam"));
    await Drive(() => serverSeen.Skip(meSeen).Any(s => s.Contains("|text|/me selam")));
    Assert((await Say("/me", "/me Modu")).Contains("`4KAPALI"), "/me modu kapanmadı");
    // /logs: another player's drop (put on the nearest player) and pickup, and every real spin.
    server.Send(Protocol.FunctionPacket([Variant.String(0, "OnSpawn"), Variant.String(1, "spawn|avatar\nnetID|88\nname|`2Mert``\nposXY|64|32\n")]));
    await For(150);
    byte[] ObjectPacket(int netId, int value, float count, float x, float y)
    {
        var o = new byte[60]; BinaryPrimitives.WriteUInt32LittleEndian(o, 4); o[4] = 14;
        BinaryPrimitives.WriteInt32LittleEndian(o.AsSpan(8), netId); BinaryPrimitives.WriteSingleLittleEndian(o.AsSpan(20), count);
        BinaryPrimitives.WriteInt32LittleEndian(o.AsSpan(24), value);
        BinaryPrimitives.WriteSingleLittleEndian(o.AsSpan(28), x); BinaryPrimitives.WriteSingleLittleEndian(o.AsSpan(32), y);
        return o;
    }
    server.Send(ObjectPacket(-1, 242, 4, 70, 40));
    server.Send(ObjectPacket(88, 1, 0, 0, 0));
    server.Send(SpinPacket("OnConsoleMessage", 0, "`7[``Mert spun the wheel and got `431`7!]``", 1800));
    await For(250);
    client.Send(Protocol.TextPacket(2, "action|input\n|text|/droplog"));
    await Drive(() => lastDialog.Contains("zeus_droplog"));
    Assert(lastDialog.Contains("`wMert `7(tahmini) `4birakti `o4 World Lock") && lastDialog.Contains("`wMert `2aldi `o4 World Lock"), "drop kaydı yanlış: " + lastDialog);
    client.Send(Protocol.TextPacket(2, "action|input\n|text|/spinlog"));
    await Drive(() => lastDialog.Contains("zeus_spinlog"));
    Assert(lastDialog.Contains("`431`` `wMert"), "spin kaydı yanlış: " + lastDialog);
    client.Send(Protocol.TextPacket(2, "action|input\n|text|/logs"));
    await Drive(() => lastDialog.Contains("zeus_logs"));
    Assert(lastDialog.Contains("zeus_log_drops") && lastDialog.Contains("(2)") && lastDialog.Contains("zeus_log_spins"), "kayıt paneli yanlış: " + lastDialog);
    zeusDialogs = clientDialogs;
    // /host: two spots, the bets lying at each, the pot from collect messages, the winner paid minus 10% tax.
    async Task MoveTo(float x, float y)
    {
        var move = new byte[60]; BinaryPrimitives.WriteUInt32LittleEndian(move, 4); move[4] = 0;
        BinaryPrimitives.WriteSingleLittleEndian(move.AsSpan(28), x); BinaryPrimitives.WriteSingleLittleEndian(move.AsSpan(32), y);
        client.Send(move); await For(150);
    }
    await MoveTo(0, 32);
    Assert((await Say("/pos1", "Pos 1 kaydedildi")).Contains("0, 1"), "pos1 kaydedilmedi");
    await MoveTo(32, 32);
    Assert((await Say("/pos2", "Pos 2 kaydedildi")).Contains("1, 1"), "pos2 kaydedilmedi");
    // Both spots drawn on this client: a Display Box over "Number 1" / "Number 2".
    Assert(tileUpdates.Contains((0, 1, 1422, 2836)) && tileUpdates.Contains((1, 1, 1422, 2838)), "host yerleri işaretlenmedi: " + string.Join(" ", tileUpdates));
    server.Send(ObjectPacket(-1, 1796, 2, 8, 40));
    server.Send(ObjectPacket(-1, 1796, 2, 40, 40));
    await For(200);
    client.Send(Protocol.TextPacket(2, "action|input\n|text|/host"));
    await Drive(() => lastDialog.Contains("zeus_host"));
    Assert(lastDialog.Contains("Pos 1: `w0, 1 `o- yerde: `92 DL") && lastDialog.Contains("Pos 2: `w1, 1 `o- yerde: `92 DL") && lastDialog.Contains("Bahisler esit"), "host paneli yanlış: " + lastDialog);
    server.Send(Protocol.FunctionPacket([Variant.String(0, "OnConsoleMessage"), Variant.String(1, "Collected `w2 Diamond Lock``.")]));
    server.Send(Protocol.FunctionPacket([Variant.String(0, "OnConsoleMessage"), Variant.String(1, "Collected `w2 Diamond Lock``.")]));
    await For(200);
    dropped.Clear(); bag[242] = 0; bag[1796] = 10; bag[7188] = 0;
    client.Send(Protocol.TextPacket(2, "action|input\n|text|/win2"));
    await Drive(() => dropped.Count >= 2);
    await For(200);
    Assert(dropped.SequenceEqual([(1796, 3), (242, 60)]) && bag[1796] == 6 && bag[242] == 40, "host ödemesi yanlış: " + string.Join(", ", dropped));
    client.Send(Protocol.TextPacket(2, "action|input\n|text|/host"));
    await Drive(() => lastDialog.Contains("zeus_host") && lastDialog.Contains("Toplanan bahis: `w0 WL"));
    zeusDialogs = clientDialogs;
    // Fast Drop: the player's own drop is answered with the whole stack; the window never shows.
    Assert((await Say("/fastdrop", "Fast Drop")).Contains("`2ACIK"), "fast drop açılmadı");
    dropped.Clear(); bag[2] = 50;
    int fastDialogs = clientDialogs;
    client.Send(Protocol.TextPacket(2, "action|drop\n|itemID|2"));
    await Drive(() => dropped.Count == 1);
    await For(150);
    Assert(dropped.SequenceEqual([(2, 50)]) && clientDialogs == fastDialogs, "fast drop yanlış: " + string.Join(", ", dropped));
    bag[2] = 50;
    Assert((await Say("/fastdrop", "Fast Drop")).Contains("`4KAPALI"), "fast drop kapanmadı");
    // /kick NAME: part of the name is enough; unknown names go to the game.
    int kickSeen = serverSeen.Count;
    Assert((await Say("/kick mer", "Kick:")).Contains("Mert"), "isimle kick cevap vermedi");
    Assert(serverSeen.Skip(kickSeen).Any(s => s.Contains("netid|88")) && serverSeen.Skip(kickSeen).Any(s => s.Contains("buttonClicked|kick")), "isimle kick gönderilmedi");
    kickSeen = serverSeen.Count;
    client.Send(Protocol.TextPacket(2, "action|input\n|text|/ban yokboyle"));
    await Drive(() => serverSeen.Skip(kickSeen).Any(s => s.Contains("/ban yokboyle")));
    // /scan: the two Diamond Locks still lying at the host spots.
    client.Send(Protocol.TextPacket(2, "action|input\n|text|/scan"));
    await Drive(() => lastDialog.Contains("zeus_scan"));
    Assert(lastDialog.Contains("`w4 `oDiamond Lock") && lastDialog.Contains("4 DL"), "scan yanlış: " + lastDialog);
    // Hotkeys: "Yeni kisayol" waits for a chord, the command is typed, the chord runs it. Names from the hooks.
    Assert(HotkeyNames.Key(0x51, true, false, false) == "Ctrl+Q" && HotkeyNames.Key(0x70, false, false, false) == "F1" && HotkeyNames.Key(0x65, false, true, false) == "Alt+Num5"
        && HotkeyNames.Key(0x11, true, false, false) == null && HotkeyNames.Key(0x0D, false, false, false) == null && HotkeyNames.Key(0x1B, false, false, false) == "Esc"
        && HotkeyNames.Mouse(4, false, false, false) == "Mouse4" && HotkeyNames.Mouse(1, false, false, false) == null && HotkeyNames.Mouse(1, false, false, true) == null
        && HotkeyNames.Mouse(2, true, false, false) == "Ctrl+Mouse2" && HotkeyNames.TypesInChat("Q") && HotkeyNames.TypesInChat("Shift+S") && !HotkeyNames.TypesInChat("Ctrl+Q")
        && !HotkeyNames.TypesInChat("F1") && !HotkeyNames.TypesInChat("Mouse4"), "kısayol adları yanlış");
    client.Send(Protocol.TextPacket(2, "action|dialog_return\ndialog_name|zeus_hotkeys\nbuttonClicked|zeus_hk_add\n"));
    await Drive(() => logs.Any(l => l.Contains("Yeni kisayol")));
    RelayEngine.HotkeyPresses.Enqueue("Mouse5");
    await Drive(() => lastDialog.Contains("zeus_hotkey_set") && lastDialog.Contains("Mouse5"));
    client.Send(Protocol.TextPacket(2, "action|dialog_return\ndialog_name|zeus_hotkey_set\nzeus_hk_key|Mouse5\nzeus_hk_command|balance\n"));
    await Drive(() => logs.Any(l => l.Contains("Kisayol kaydedildi")) && lastDialog.Contains("zeus_hk_del_0"));
    int hotkeyLogs = logs.Count;
    RelayEngine.HotkeyPresses.Enqueue("Ctrl+Z"); // not bound: nothing
    RelayEngine.HotkeyPresses.Enqueue("mouse5");
    await Drive(() => logs.Skip(hotkeyLogs).Any(l => l.Contains("Bakiye")));
    client.Send(Protocol.TextPacket(2, "action|dialog_return\ndialog_name|zeus_hotkeys\nbuttonClicked|zeus_hk_del_0\n"));
    await Drive(() => logs.Any(l => l.Contains("Kisayol kaldirildi")));
    // /language: English replies (templates with values too), the panel lists every language; back to Turkish.
    Assert((await Say("/language en", "Language")).Contains("`9English"), "dil değişmedi");
    Assert((await Say("/hosttax 7", "Host tax")).Contains("`97%"), "ingilizce şablon çevrilmedi");
    Assert((await Say("/warp", "Usage")).Contains("Enters the specified world."), "ingilizce kullanım satırı çevrilmedi");
    client.Send(Protocol.TextPacket(2, "action|input\n|text|/language"));
    await Drive(() => lastDialog.Contains("zeus_language"));
    Assert(lastDialog.Contains("zeus_lang_id|`wBahasa Indonesia") && lastDialog.Contains("zeus_lang_en|`9> English <") && lastDialog.Contains("zeus_lang_pt|`wPortugues"), "dil paneli yanlış: " + lastDialog);
    client.Send(Protocol.TextPacket(2, "action|dialog_return\ndialog_name|zeus_language\nbuttonClicked|zeus_lang_tr\n"));
    await Drive(() => logs.Any(l => l.Contains("Dil: `9Turkce")));
    Assert((await Say("/hosttax 10", "Host vergisi")).Contains("`9%10"), "türkçeye dönülmedi");
    // Every language file loads, translates a fixed text and a template, and what reaches the game is ASCII.
    foreach (var (code, _) in Translator.Languages.Where(l => l.Code != "tr"))
    {
        Translator.Language = code;
        string fixedText = GameFeatures.ToGameText("`4Yetersiz bakiye."), template = GameFeatures.ToGameText("`wHost vergisi: `9%7");
        Assert(Translator.Available(code) && fixedText != "`4Yetersiz bakiye." && !template.Contains("vergisi") && template.Contains("7")
            && (fixedText + template).All(c => c < 128), $"{code} çevirisi yanlış: {fixedText} / {template}");
    }
    Translator.Language = "tr";
    zeusDialogs = clientDialogs;
    zeusDialogs = clientDialogs;
    // /find network: the world's vends are reported; /find shows who sells the item; a click warps there.
    var reported = new List<string>();
    RelayEngine.UploadVends = (name, vends) => { lock (reported) reported.Add($"{name}:{vends.Count}"); return Task.CompletedTask; };
    RelayEngine.FindVends = (item, sort) => Task.FromResult<IReadOnlyList<VendRecord>?>(item == 242
        ? [new VendRecord("BUYWL", 4, 7, 242, -2, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 600), new VendRecord("LOCKS", 1, 1, 242, 1, DateTimeOffset.UtcNow.ToUnixTimeSeconds())]
        : []);
    try
    {
        server.Send(PathFixtures.MapPacket("VENDWORLD", 5, 3, (x, y) => null));
        await Drive(() => { lock (reported) return reported.Contains("VENDWORLD:0"); });
        int findDialogs = clientDialogs;
        client.Send(Protocol.TextPacket(2, "action|input\n|text|/find world lock"));
        await Drive(() => clientDialogs > findDialogs && lastDialog.Contains("zeus_fv_"));
        zeusDialogs += clientDialogs - findDialogs;
        Assert(lastDialog.Contains("end_dialog|zeus_find|") && lastDialog.Contains("add_text_input|zeus_find_query|")
            && lastDialog.IndexOf("BUYWL", StringComparison.Ordinal) < lastDialog.IndexOf("LOCKS", StringComparison.Ordinal)
            && lastDialog.Contains("1 WL = 2 adet") && lastDialog.Contains("zeus_find_tp|") && lastDialog.Contains("add_checkbox|zeus_find_cheap|`9Fiyat: `wartan (en ucuz ustte)|1|")
            && lastDialog.Contains("add_checkbox|zeus_find_recent|") && lastDialog.Contains("add_checkbox|zeus_find_expensive|") && lastDialog.Contains("Vend Bulucu"), "vend listesi yanlış: " + lastDialog);
        int joins = serverJoins.Count;
        client.Send(Protocol.TextPacket(2, "action|dialog_return\ndialog_name|zeus_find\nbuttonClicked|zeus_fv_0\nzeus_find_query|world lock\nzeus_find_tp|0\n"));
        await Drive(() => serverJoins.Count > joins);
        Assert(serverJoins[^1].Contains("name|BUYWL"), "vende tıklayınca dünyaya gidilmedi: " + serverJoins[^1]);
        // 32 vends: 15 per page; "next" shows the second page and its rows lead to the right worlds.
        RelayEngine.FindVends = (item, sort) => Task.FromResult<IReadOnlyList<VendRecord>?>(
            [.. Enumerable.Range(1, 32).Select(i => new VendRecord($"W{i:00}", 1, 1, 242, i, DateTimeOffset.UtcNow.ToUnixTimeSeconds()))]);
        findDialogs = clientDialogs;
        client.Send(Protocol.TextPacket(2, "action|input\n|text|/find 242"));
        await Drive(() => clientDialogs > findDialogs && lastDialog.Contains("zeus_fv_"));
        Assert(lastDialog.Contains("W15") && !lastDialog.Contains("W16") && lastDialog.Contains("Sayfa `91 `o/ `93") && lastDialog.Contains("zeus_find_next") && !lastDialog.Contains("zeus_find_prev"),
            "ilk sayfa yanlış: " + lastDialog);
        findDialogs = clientDialogs;
        client.Send(Protocol.TextPacket(2, "action|dialog_return\ndialog_name|zeus_find\nbuttonClicked|zeus_find_next\nzeus_find_query|242\n"));
        await Drive(() => clientDialogs > findDialogs);
        Assert(lastDialog.Contains("W16") && lastDialog.Contains("W30") && !lastDialog.Contains("W31") && lastDialog.Contains("zeus_find_prev") && lastDialog.Contains("zeus_find_next"),
            "ikinci sayfa yanlış: " + lastDialog);
        joins = serverJoins.Count;
        client.Send(Protocol.TextPacket(2, "action|dialog_return\ndialog_name|zeus_find\nbuttonClicked|zeus_fv_0\nzeus_find_query|242\n"));
        await Drive(() => serverJoins.Count > joins);
        Assert(serverJoins[^1].Contains("name|W16"), "ikinci sayfadaki vend yanlış dünyaya gitti: " + serverJoins[^1]);
        zeusDialogs = clientDialogs;
    }
    finally { RelayEngine.UploadVends = null; RelayEngine.FindVends = null; }
    // Not enough: just that, no breakdown.
    dropped.Clear(); bag[1796] = 0; bag[7188] = 0;
    done = await Command("/dd 100");
    Assert(dropped.Count == 0 && done.EndsWith("`4Yetersiz bakiye."), "yetersiz bakiye mesajı uzun: " + done);
    // Nothing at all: the answer comes in well under a second (no lock, no window to wait for).
    dropped.Clear(); bag[242] = 0; bag[1796] = 0; bag[7188] = 0;
    timer.Restart();
    done = await Command("/dd 5");
    Assert(done.Contains("Yetersiz") && timer.ElapsedMilliseconds < 300, $"kilitsiz dd yavaş veya yanlış: {timer.ElapsedMilliseconds} ms, {done}");
    // Not enough: nothing is broken or dropped.
    dropped.Clear(); bag[242] = 5; bag[1796] = 0; bag[7188] = 0;
    done = await Command("/cd 50");
    Assert(dropped.Count == 0 && bag[242] == 5 && done.Contains("Yetersiz"), "yetersiz bakiyede bırakıldı: " + done);
    Assert((await Command("/dd")).Contains("Kullanim") && (await Command("/cd 500")).Contains("Kullanim"), "geçersiz miktar kabul edildi");
    Assert(clientDialogs == zeusDialogs, "bırakma penceresi oyuncuya gösterildi");

});
await Run("Proxy üzerinden /path", async () =>
{
    string fixture = Path.Combine(Path.GetTempPath(), "zeus-path-" + Guid.NewGuid().ToString("N"));
    string items = Path.Combine(fixture, "cache", "items.dat");
    Directory.CreateDirectory(Path.Combine(fixture, "cache"));
    File.WriteAllBytes(items, PathFixtures.ItemsDat());
    string previousItems = RelayEngine.ItemsPath;
    RelayEngine.ItemsPath = items;
    try
    {
        using var server = new NativeHost(); ushort port; using (var p = new NativeHost()) port = p.Port;
        await using var relay = new RelayEngine(); await relay.StartAsync(new Profile { LocalPort = port, ServerPort = server.Port });
        using var client = new NativeHost(); client.Connect("127.0.0.1", port);
        await Pump(() => server.Connected && client.Connected, client, server);
        var logs = new List<string>(); var steps = new List<byte[]>(); var setPos = new List<byte[]>(); int spawns = 0;
        var clicks = new List<byte[]>(); var states = new List<byte[]>(); var overlays = new List<string>(); bool shift = false;
        var accounts = new List<string>(); // the one-time "Hesap UID" line after entering the first world
        var tileUpdates = new List<byte[]>(); var worlds = new List<byte[]>();
        RelayEngine.IsShiftDown = () => shift;
        async Task Drive(Func<bool> done)
        {
            var clock = Stopwatch.StartNew();
            while (!done())
            {
                NativeEvent? e;
                while ((e = client.Poll()) != null)
                {
                    if (e.Type != 3) continue;
                    if (Protocol.Type(e.Data) == 3 && Protocol.Text(e.Data).Contains("Hesap UID")) accounts.Add(Protocol.Text(e.Data));
                    else if (Protocol.Type(e.Data) == 3) logs.Add(Protocol.Text(e.Data));
                    else if (Protocol.Type(e.Data) == 4 && e.Data[4] == 1)
                    {
                        string? f = GameFeatures.FunctionName(e.Data);
                        if (f == "OnSpawn") spawns++;
                        if (f == "OnSetPos") setPos.Add(e.Data);
                        if (f == "OnTextOverlay") overlays.Add(Protocol.ReadVariants(e.Data)!.Single(v => v.Index == 1).Text);
                    }
                    else if (Protocol.Type(e.Data) == 4 && e.Data[4] == 20) states.Add(e.Data);
                    else if (Protocol.Type(e.Data) == 4 && e.Data[4] == 5) tileUpdates.Add(e.Data);
                    else if (Protocol.Type(e.Data) == 4 && e.Data[4] == 4) worlds.Add(e.Data);
                }
                while ((e = server.Poll()) != null)
                {
                    if (e.Type != 3 || Protocol.Type(e.Data) != 4) continue;
                    if (e.Data[4] == 0) steps.Add(e.Data);
                    if (e.Data[4] == 3) clicks.Add(e.Data);
                }
                client.Flush(); server.Flush();
                if (clock.ElapsedMilliseconds > 5000) throw new TimeoutException($"test zaman aşımı; son log: {logs.LastOrDefault()} / son mesaj: {overlays.LastOrDefault()} / ekran {overlays.Count} durum {states.Count} adım {steps.Count} setpos {setPos.Count}");
                await Task.Delay(2);
            }
        }
        async Task Command(string text) { int before = logs.Count; client.Send(Protocol.TextPacket(2, "action|input\n|text|" + text)); await Drive(() => logs.Count > before); }
        void Enter(byte[] map)
        {
            server.Send(map);
            server.Send(Protocol.FunctionPacket([Variant.String(0, "OnSpawn"), Variant.String(1, "netID|7\nuserID|5\nname|`wBen``\nposXY|0|32\nmstate|0\ntype|local\n")]));
        }
        int I(byte[] p, int at) => BinaryPrimitives.ReadInt32LittleEndian(p.AsSpan(at));
        float F(byte[] p, int at) => BinaryPrimitives.ReadSingleLittleEndian(p.AsSpan(at));
        byte[] Click(int x, int y) => GameFeatures.GameUpdate(3, intData: 18, tileX: x, tileY: y);
        async Task<string> Route(string command)
        {
            int before = overlays.Count;
            client.Send(Protocol.TextPacket(2, "action|input\n|text|" + command));
            await Drive(() => overlays.Count > before);
            return overlays[^1];
        }
        Enter(PathFixtures.WalledWorld(99));
        await Drive(() => spawns == 1);
        // The server's character state reaches the client unchanged while path is off.
        byte[] state = GameFeatures.GameUpdate(20, netId: 7); state[6] = 128; state[7] = 128;
        server.Send(state);
        await Drive(() => states.Count == 1);
        Assert(states[0][6] == 128 && states[0][7] == 128, "path kapalıyken menzil değişti");
        shift = true; await Drive(() => true); await Task.Delay(20); await Drive(() => true);
        Assert(states.Count == 1, "path kapalıyken Shift menzili değiştirdi");
        shift = false;

        // The old name is no longer a Zeus command: it goes to the game like any unknown command.
        client.Send(Protocol.TextPacket(2, "action|input\n|text|/path"));
        await Task.Delay(100); await Drive(() => true);
        Assert(!logs.Any(l => l.Contains("Pathfinding")), "eski /path komutu çalıştı");
        await Command("/pathfinding");
        Assert(logs[^1].Contains("Pathfinding: `2ACIK") && logs[^1].Contains("Shift") && logs[^1].Contains("`4(Ban riski tasir)"), "pathfinding açılmadı: " + logs[^1]);
        await Drive(() => true);
        Assert(states.Count == 1, "Shift basılmadan menzil değişti");

        // Shift held: the client is shown a wide range, so it names the exact tile of any click.
        shift = true;
        await Drive(() => states.Count == 2);
        Assert(states[1][6] == 255 && states[1][7] == 255, "Shift basılıyken menzil genişlemedi");
        // A Shift click on a tile behind a locked door: the teleport fails (no "nearest tile"),
        // the message names no coordinates, and the click never reaches the server.
        client.Send(Click(5, 1));
        await Drive(() => overlays.Count == 1);
        await Task.Delay(100); await Drive(() => true);
        Assert(overlays[0].StartsWith("`4Pathfinding basarisiz: hedefe ulasilamiyor.") && !overlays[0].Contains("5,") && setPos.Count == 0
            && steps.Count == 0 && clicks.Count == 0, "kilitli kapının ardına ışınlanma denendi: " + overlays[0]);
        Assert((await Route("/pathfinding 5 1")).Contains("Pathfinding basarisiz") && setPos.Count == 0, "kilitli kapıdan path yapıldı");
        Assert((await Route("/pathfinding 3 0")).Contains("Pathfinding basarisiz") && setPos.Count == 0, "engelin yanına gidildi");
        steps.Clear(); setPos.Clear();

        // Shift let go: the server's own range comes back and a click is a normal punch again.
        shift = false;
        await Drive(() => states.Count == 3);
        Assert(states[2][6] == 128 && states[2][7] == 128, "Shift bırakılınca gerçek menzil geri gelmedi");
        client.Send(Click(1, 1));
        await Drive(() => clicks.Count == 1);
        Assert(I(clicks[0], 48) == 1, "normal tıklama sunucuya gitmedi");

        // An open world: the reported tile is walked to, and the click itself never reaches the server.
        Enter(PathFixtures.WalledWorld(99, publicEntrance: true));
        await Drive(() => spawns == 2);
        shift = true;
        await Drive(() => states.Count == 4);
        int overlaysBefore = overlays.Count;
        // One click = a state packet with the punch flag and a tile change request, a few ms apart.
        client.Send(GameFeatures.GameUpdate(0, flags: 0x200, x: 0, y: 32, tileX: 5, tileY: 1));
        client.Send(Click(5, 1));
        await Drive(() => steps.Count >= 5 && setPos.Count >= 1);
        await Task.Delay(400); await Drive(() => true);
        Assert(steps.Select(s => (I(s, 48), I(s, 52))).SequenceEqual([(1, 1), (2, 1), (3, 1), (4, 1), (5, 1)])
            && F(steps[^1], 28) == 160 && F(steps[^1], 32) == 32, "path adımları yanlış");
        var pos = Protocol.ReadVariants(setPos[0])!.Single(v => v.Index == 1);
        Assert(I(setPos[0], 8) == 7 && pos.Type == 3 && BinaryPrimitives.ReadSingleLittleEndian(pos.Bytes) == 160, "OnSetPos yanlış");
        Assert(clicks.Count == 1 && setPos.Count == 1 && overlays.Count == overlaysBefore + 1 && System.Text.RegularExpressions.Regex.IsMatch(overlays[^1], @"^`2Pathfinding: 5 karo\. `9\(\d+\.\d\d sn\)$"),
            "Shift + tık sunucuya gitti ya da iki kez yürüdü");

        // A far click in a long world: exact tile, no guessing.
        Enter(PathFixtures.MapPacket("LONGPATH", 100, 5, (x, y) =>
            x == 40 && y == 0 ? new PathFixtures.Tile(PathFixtures.Dirt) : null));
        await Drive(() => spawns == 3);
        steps.Clear(); setPos.Clear();
        client.Send(GameFeatures.GameUpdate(0, flags: 0x200, x: 0, y: 32, tileX: 99, tileY: 1));
        await Drive(() => setPos.Count == 1 && steps.Any(s => I(s, 48) == 99));
        Assert(steps.Where(s => I(s, 24) == 2250).Select(s => I(s, 48)).SequenceEqual(Enumerable.Range(1, 99)) && overlays[^1].StartsWith("`2Pathfinding: 99 karo.")
            && BinaryPrimitives.ReadSingleLittleEndian(Protocol.ReadVariants(setPos[0])!.Single(v => v.Index == 1).Bytes) == 99 * 32,
            $"uzak Shift tıklaması tam hedefe ulaşmadı: {steps.Count} paket, {overlays[^1]}");

        // A new state from the server while Shift is held keeps the wide range on the client.
        server.Send(state);
        await Drive(() => states.Count == 5);
        Assert(states[4][6] == 255, "sunucudan gelen yeni durum menzili daralttı");

        // The map picker and coordinates still work.
        var picker = new TaskCompletionSource<PathMapView>(TaskCreationOptions.RunContinuationsAsynchronously);
        relay.PathMapRequested += view => picker.TrySetResult(view);
        client.Send(Protocol.TextPacket(2, "action|input\n|text|/pathfinding map"));
        await Drive(() => picker.Task.IsCompleted);
        var view = await picker.Task;
        Assert(view.World == "LONGPATH" && view.Width == 100 && view.Height == 5 && !view.OpenTiles[40], "karo haritası yanlış");
        Assert((await Route("/pathfinding 40 0")).Contains("Pathfinding basarisiz"), "engelli hedefin yanına gidildi");
        Assert((await Route("/pathfinding 94 1")).StartsWith("`2Pathfinding: 5 karo.")
            && BinaryPrimitives.ReadSingleLittleEndian(Protocol.ReadVariants(setPos[^1])!.Single(v => v.Index == 1).Bytes) == 94 * 32,
            "koordinat komutu tam hedefe ulaşmadı");

        // Turning path off gives the client its real range back at once, even with Shift held.
        int statesBefore = states.Count;
        // /gates: an open gate is painted green, a closed one red (on this client only); a gate the
        // server toggles is repainted; /gates off sends the real tiles back.
        Enter(PathFixtures.MapPacket("GATES", 6, 3, (x, y) => y == 1 && x == 2 ? new PathFixtures.Tile(PathFixtures.ToggleGate, 0x40)
            : y == 1 && x == 4 ? new PathFixtures.Tile(PathFixtures.ToggleGate) : null));
        await Drive(() => spawns == 4);
        await Command("/gates");
        await Drive(() => tileUpdates.Count >= 2);
        ushort Paint(byte[] p) => (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(66)) & 0xE000);
        var painted = tileUpdates.ToDictionary(p => I(p, 48), Paint);
        Assert(logs[^1].Contains("1 gecilebilir") && logs[^1].Contains("1 gecilemez") && painted[2] == 0x4000 && painted[4] == 0x2000 && clicks.Count == 1,
            "kapılar boyanmadı: " + logs[^1]);
        tileUpdates.Clear();
        var hit = GameFeatures.GameUpdate(8, intData: 1, tileX: 4, tileY: 1);
        server.Send(hit);
        await Drive(() => tileUpdates.Count == 1);
        Assert(I(tileUpdates[0], 48) == 4 && Paint(tileUpdates[0]) == 0x4000, "açılan kapı yeşile dönmedi");
        tileUpdates.Clear();
        // A door placed while the view is on is painted right away, not after its first toggle.
        tileUpdates.Clear();
        server.Send(GameFeatures.GameUpdate(3, intData: PathFixtures.ToggleGate, tileX: 3, tileY: 1));
        await Drive(() => tileUpdates.Count == 1);
        Assert(I(tileUpdates[0], 48) == 3 && Paint(tileUpdates[0]) == 0x2000, "yeni konan kapı boyanmadı");
        // With the view on, a newly entered world arrives already coloured: the gates are painted in
        // the world packet itself, so there is no plain first frame and no later repaint.
        tileUpdates.Clear(); worlds.Clear();
        Enter(PathFixtures.MapPacket("GATES2", 6, 3, (x, y) => y == 1 && x == 1 ? new PathFixtures.Tile(PathFixtures.ToggleGate, 0x40)
            : y == 1 && x == 5 ? new PathFixtures.Tile(PathFixtures.ToggleGate) : null));
        await Drive(() => spawns == 5 && worlds.Count == 1);
        var seen = WorldMap.Parse(worlds[0], ItemDatabase.Parse(PathFixtures.ItemsDat()));
        Assert((seen.FlagsAt(1, 1) & 0xE000) == 0x4000 && (seen.FlagsAt(5, 1) & 0xE000) == 0x2000 && (seen.FlagsAt(1, 1) & 0x40) != 0,
            "dünya paketi boyanmadan geldi");
        await Task.Delay(1000); await Drive(() => true);
        Assert(tileUpdates.Count == 0, "kapılar sonradan yeniden boyandı");
        await Command("/gates off");
        await Drive(() => tileUpdates.Count >= 2);
        Assert(tileUpdates.All(p => Paint(p) == 0) && logs[^1].Contains("KAPALI"), "kapıların gerçek görünümü geri gelmedi");

        await Drive(() => accounts.Count >= 1); await Task.Delay(900); await Drive(() => true);
        Assert(accounts.Count == 1 && accounts[0].Contains("Hesap UID: `^5") && accounts[0].Contains("Kilit bulunmuyor"), "hesap satırı bir kez gösterilmedi: " + string.Join(" / ", accounts));
        await Command("/pathfinding off");
        Assert(logs[^1].Contains("Pathfinding: `4KAPALI"), "pathfinding kapanmadı: " + logs[^1]);
        await Drive(() => states.Count > statesBefore);
        Assert(states[^1][6] == 128, "path kapanınca gerçek menzil geri gelmedi");
    }
    finally { RelayEngine.ItemsPath = previousItems; RelayEngine.IsShiftDown = null; RelayEngine.MouseHookActive = false; RelayEngine.GameZoom = null; RelayEngine.MouseEvents.Clear(); Directory.Delete(fixture, recursive: true); }
});
await Run("/keep ayarları kalıcı kaydeder ve yeniden açılışta yükler", async () =>
{
    string directory = Path.Combine(Path.GetTempPath(), "zeus-keep-" + Guid.NewGuid().ToString("N"));
    RelayEngine.SettingsPath = Path.Combine(directory, "settings.json");
    try
    {
        for (int run = 0; run < 2; run++)
        {
            using var server = new NativeHost(); ushort port; using (var p = new NativeHost()) port = p.Port;
            await using var relay = new RelayEngine(); await relay.StartAsync(new Profile { LocalPort = port, ServerPort = server.Port });
            using var client = new NativeHost(); client.Connect("127.0.0.1", port);
            await Pump(() => server.Connected && client.Connected, client, server);
            var logs = new List<string>(); string? dialog = null;
            void Collect(NativeEvent e)
            {
                if (e.Type != 3) return;
                if (Protocol.Type(e.Data) == 3) logs.Add(Protocol.Text(e.Data));
                else if (GameFeatures.FunctionName(e.Data) == "OnDialogRequest") dialog = Protocol.ReadVariants(e.Data)!.Single(v => v.Index == 1).Text;
            }
            async Task Send(string text, Func<bool> done) { client.Send(Protocol.TextPacket(2, text)); await Pump(done, server, client, Collect); }
            if (run == 0)
            {
                await Send("action|input\n|text|/reme", () => logs.Count == 1);
                await Send("action|input\n|text|/ping", () => logs.Count == 2);
                await Send("action|input\n|text|/keep", () => logs.Count == 3);
                Assert(logs[^1].Contains("kalici olarak kaydedildi") && File.Exists(RelayEngine.SettingsPath), "keep kaydetmedi: " + logs[^1]);
                Assert(GameSettings.Load(RelayEngine.SettingsPath) == new GameSettings(true, false, true), "kayıtlı ayarlar yanlış");
            }
            else
            {
                server.Send(Protocol.FunctionPacket([Variant.String(0, "OnSuperMainStartAcceptLogonHrdxs47254722215a")]));
                await Pump(() => logs.Any(l => l.Contains("Proxy baglantisi basariyla kuruldu")), server, client, Collect);
                Assert(!logs.Any(l => l.Contains("Kayitli ayarlarin yuklendi")), "kayıtlı ayarlar bildirimi gösterildi");
                await Send("action|input\n|text|/options", () => dialog != null);
                Assert(System.Text.RegularExpressions.Regex.IsMatch(dialog!, @"(?m)^add_checkbox\|zeus_reme\|[^\n]*\|1\|$")
                    && System.Text.RegularExpressions.Regex.IsMatch(dialog!, @"(?m)^add_checkbox\|zeus_qq\|[^\n]*\|0\|$"), "ayarlar yüklenmedi: " + dialog);
                // The panel's keep button applies the checkboxes and saves them.
                await Send("action|dialog_return\ndialog_name|zeus_options\nzeus_reme|0\nzeus_qq|1\nzeus_ping|0\n", () => logs.Any(l => l.Contains("Ayarlar kaydedildi")));
                Assert(GameSettings.Load(RelayEngine.SettingsPath) == new GameSettings(false, true, false), "panel kaydet düğmesi çalışmadı");
            }
        }
    }
    finally { RelayEngine.SettingsPath = null; if (Directory.Exists(directory)) Directory.Delete(directory, true); }
});
await Run("Zeus aktarım gecikmesi (oyun -> Zeus -> sunucu -> Zeus -> oyun)", async () =>
{
    using var server = new NativeHost(); ushort port; using (var p = new NativeHost()) port = p.Port;
    await using var relay = new RelayEngine(); await relay.StartAsync(new Profile { LocalPort = port, ServerPort = server.Port });
    using var client = new NativeHost(); client.Connect("127.0.0.1", port);
    await Pump(() => server.Connected && client.Connected, client, server);
    // The test side polls without sleeping, so what is measured is Zeus's own delay (both ways).
    var samples = new List<double>();
    byte[] state = new byte[60]; BinaryPrimitives.WriteUInt32LittleEndian(state, 4); state[4] = 0;
    for (int i = 0; i < 300; i++)
    {
        long start = Stopwatch.GetTimestamp();
        client.Send(state, 0, 0); client.Flush();
        bool echoed = false, back = false;
        while (!back)
        {
            NativeEvent? e;
            while ((e = server.Poll()) != null) if (e.Type == 3 && !echoed) { echoed = true; server.Send(state, 0, 0); server.Flush(); }
            while ((e = client.Poll()) != null) if (e.Type == 3) back = true;
            if (Stopwatch.GetElapsedTime(start).TotalSeconds > 2) throw new TimeoutException("yankı gelmedi");
            Thread.SpinWait(50);
        }
        samples.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        if (i % 3 == 0) await Task.Delay(1);
    }
    samples.Sort();
    double average = samples.Average(), p95 = samples[(int)(samples.Count * 0.95)], max = samples[^1];
    Console.WriteLine($"   Zeus gidiş-dönüş: ortalama {average:0.00} ms, %95 {p95:0.00} ms, en kötü {max:0.00} ms");
    Assert(average < 2 && p95 < 5, $"Zeus aktarımı yavaş: ortalama {average:0.00} ms, %95 {p95:0.00} ms");
});
await Run("Oyunun paket kısma ayarı sunucuya iletilir; Zeus paket atmaz", async () =>
{
    using var server = new NativeHost(); ushort port; using (var p = new NativeHost()) port = p.Port;
    await using var relay = new RelayEngine(); await relay.StartAsync(new Profile { LocalPort = port, ServerPort = server.Port });
    using var client = new NativeHost(); client.Connect("127.0.0.1", port);
    await Pump(() => server.Connected && client.Connected, client, server);
    // A new link starts from a known ping instead of ENet's 500 ms guess.
    client.SeedRtt(160);
    Assert(client.Rtt == 160, $"ping başlangıç değeri uygulanmadı: {client.Rtt}");
    // The game asks for its own throttle settings; on a direct connection the server would get them.
    client.ConfigureThrottle(1000, 4, 3);
    await Pump(() => server.RequestedThrottle is { } t && t == (1000u, 4u, 3u), client, server);
    // Unreliable packets all arrive (nothing is thrown away by Zeus's own throttle).
    int received = 0;
    for (int i = 0; i < 200; i++) server.Send(Protocol.TextPacket(3, "action|log\nmsg|x" + i), 0, 0);
    await Pump(() => received >= 200, server, client, e => { if (e.Type == 3) received++; });
    Assert(received == 200, $"güvenilmez paketler kayboldu: {received}/200");
});
await Run("Sunucu dolu (SERVER OVERLOADED): Zeus girişi kendisi tekrar dener", async () =>
{
    using var server = new NativeHost(); ushort port; using (var p = new NativeHost()) port = p.Port;
    await using var relay = new RelayEngine(); await relay.StartAsync(new Profile { LocalPort = port, ServerPort = server.Port });
    using var client = new NativeHost(); client.Connect("127.0.0.1", port);
    var logins = new List<string>(); var clientTexts = new List<string>(); int serverConnects = 0; bool clientDropped = false;
    async Task Drive(Func<bool> done)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            NativeEvent? e;
            while ((e = server.Poll()) != null)
            {
                if (e.Type == 1) serverConnects++;
                if (e.Type == 3 && Protocol.Type(e.Data) == 2 && Protocol.Text(e.Data).Contains("requestedName")) logins.Add(Protocol.Text(e.Data));
            }
            while ((e = client.Poll()) != null)
            {
                if (e.Type == 2) clientDropped = true;
                if (e.Type != 3) continue;
                if (Protocol.Type(e.Data) == 3) clientTexts.Add(Protocol.Text(e.Data));
                else if (GameFeatures.FunctionName(e.Data) == "OnConsoleMessage") clientTexts.Add(Protocol.ReadVariants(e.Data)!.Single(v => v.Index == 1).Text);
            }
            client.Flush(); server.Flush();
            if (clock.ElapsedMilliseconds > 12000) throw new TimeoutException("test zaman aşımı");
            await Task.Delay(2);
        }
    }
    await Drive(() => client.Connected && serverConnects == 1);
    client.Send(Protocol.TextPacket(2, "requestedName|Test\nprotocol|216\n"));
    await Drive(() => logins.Count == 1);
    // The login server is full.
    server.Send(Protocol.FunctionPacket([Variant.String(0, "OnConsoleMessage"), Variant.String(1, "`4SERVER OVERLOADED`` : Sorry, our servers are currently at max capacity with 95000 online, please try later.")]));
    await Drive(() => logins.Count == 2);
    Assert(serverConnects == 2 && logins[1] == logins[0], "giriş yeniden gönderilmedi");
    Assert(!clientTexts.Any(t => t.Contains("OVERLOADED")) && clientTexts.Any(t => t.Contains("Sunucu dolu") && t.Contains("1/60")), "dolu mesajı yanlış: " + string.Join(" / ", clientTexts));
    // Now it lets the player in.
    server.Send(Protocol.FunctionPacket([Variant.String(0, "OnSuperMainStartAcceptLogonHrdxs47254722215a")]));
    await Drive(() => clientTexts.Any(t => t.Contains("Proxy baglantisi basariyla kuruldu")));
    Assert(!clientDropped && client.Connected, "oyun bağlantısı düştü");
});
await Run("Girişte oyunun Gazette penceresi yerine Zeus haber paneli", async () =>
{
    using var server = new NativeHost(); ushort port; using (var p = new NativeHost()) port = p.Port;
    await using var relay = new RelayEngine(); await relay.StartAsync(new Profile { LocalPort = port, ServerPort = server.Port });
    using var client = new NativeHost(); client.Connect("127.0.0.1", port);
    await Pump(() => server.Connected && client.Connected, client, server);
    var dialogs = new List<string>();
    void Collect(NativeEvent e)
    {
        if (e.Type == 3 && Protocol.Type(e.Data) == 4 && GameFeatures.FunctionName(e.Data) == "OnDialogRequest")
            dialogs.Add(Protocol.ReadVariants(e.Data)!.Single(v => v.Index == 1).Text);
    }
    RelayEngine.NewsOnLogin = true;
    try
    {
        server.Send(Protocol.FunctionPacket([Variant.String(0, "OnSuperMainStartAcceptLogonHrdxs47254722215a")]));
        // Seen live: the gazette comes with the first world, many seconds after the login itself. Nothing opens before it.
        var wait = Stopwatch.StartNew();
        await Pump(() => wait.ElapsedMilliseconds > 5000, server, client, Collect);
        Assert(dialogs.Count == 0, "gazette gelmeden haber paneli açıldı: " + string.Join(" / ", dialogs));
        server.Send(GameFeatures.DialogPacket("set_default_color|`o\nadd_label_with_icon|big|`wThe Growtopia Gazette``|left|5016|\nend_dialog|gazette||OK|\n"));
        await Pump(() => dialogs.Count > 0, server, client, Collect);
        var clock = Stopwatch.StartNew();
        await Pump(() => clock.ElapsedMilliseconds > 400, server, client, Collect);
        Assert(dialogs.Count == 1 && dialogs[0].Contains("end_dialog|zeus_news|") && !dialogs.Any(d => d.Contains("gazette")), "girişte gazette gösterildi: " + string.Join(" / ", dialogs));
        // Later gazettes (opened by the player) reach the game as usual.
        server.Send(GameFeatures.DialogPacket("set_default_color|`o\nend_dialog|gazette||OK|\n"));
        await Pump(() => dialogs.Count > 1, server, client, Collect);
        Assert(dialogs[1].Contains("end_dialog|gazette"), "sonraki gazette engellendi");
    }
    finally { RelayEngine.NewsOnLogin = false; }
});
await Run("Host işaretleri: items.dat'a yerel işaret eşyaları ve girişte hash değişimi", async () =>
{
    // The patch adds four records (P1, its seed, P2, its seed) that read back, on the real file when there is one.
    if (File.Exists(ItemDatabase.DefaultPath))
    {
        byte[] original = File.ReadAllBytes(ItemDatabase.DefaultPath);
        if (ItemsPatch.IsPatched(original) && File.Exists(ItemDatabase.DefaultPath + ".zeus-orig")) original = File.ReadAllBytes(ItemDatabase.DefaultPath + ".zeus-orig");
        byte[] patched = ItemsPatch.Apply(original, out int[] markers);
        var before = ItemDatabase.Parse(original); var after = ItemDatabase.Parse(patched);
        Assert(after.Items.Count == before.Items.Count + 4 && markers[0] == before.Items.Count && ItemsPatch.IsPatched(patched) && !ItemsPatch.IsPatched(original)
            && after[markers[0]]!.Name == "Zeus Marker P1" && after[markers[1]]!.Texture == ItemsPatch.Texture && after[markers[1]]!.TextureX == 1
            && after[markers[0]]!.Collision == 0 && patched.AsSpan(6, original.Length - 6).SequenceEqual(original.AsSpan(6)), "items.dat yaması yanlış");
    }
    using var server = new NativeHost(); ushort port; using (var p = new NativeHost()) port = p.Port;
    await using var relay = new RelayEngine(); await relay.StartAsync(new Profile { LocalPort = port, ServerPort = server.Port });
    using var client = new NativeHost(); client.Connect("127.0.0.1", port);
    await Pump(() => server.Connected && client.Connected, client, server);
    var hashes = new List<uint>();
    void Collect(NativeEvent e)
    {
        if (e.Type == 3 && Protocol.Type(e.Data) == 4 && GameFeatures.IsLogonAccepted(e.Data))
            hashes.Add(BinaryPrimitives.ReadUInt32LittleEndian(Protocol.ReadVariants(e.Data)!.Single(v => v.Index == 1).Bytes));
    }
    RelayEngine.ItemsMarkers = new ItemsPatch.Result([90000, 90002], 0x11111111, 0x22222222);
    try
    {
        byte[] Logon(uint hash) => Protocol.FunctionPacket([Variant.String(0, "OnSuperMainStartAcceptLogonHrdxs47254722215a"), Variant.UInt(1, hash), Variant.String(2, "ubistatic-a.akamaihd.net")]);
        server.Send(Logon(0x11111111));
        await Pump(() => hashes.Count > 0, server, client, Collect);
        server.Send(Logon(0x33333333)); // the server has a newer items.dat: left alone, the game downloads it
        await Pump(() => hashes.Count > 1, server, client, Collect);
        Assert(hashes[0] == 0x22222222 && hashes[1] == 0x33333333, "items.dat hash değişimi yanlış: " + string.Join(", ", hashes.Select(h => h.ToString("X8"))));
    }
    finally { RelayEngine.ItemsMarkers = null; }
});
const string Crlf = "\r\n";
await Run("Yerel TLS katmanı (BouncyCastle) / doğrulanan sertifika / HTTP aktarımı", async () =>
{
    using var key = System.Security.Cryptography.RSA.Create(2048);
    var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=www.growtopia1.com", key, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
    var names = new SubjectAlternativeNameBuilder(); names.AddDnsName("www.growtopia1.com"); request.CertificateExtensions.Add(names.Build());
    request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
    using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(10));
    var backend = new TcpListener(IPAddress.Loopback, 0); backend.Start();
    int backendPort = ((IPEndPoint)backend.LocalEndpoint).Port;
    _ = Task.Run(async () =>
    {
        using var c = await backend.AcceptTcpClientAsync(); var s = c.GetStream(); var buffer = new byte[4096];
        int n = await s.ReadAsync(buffer); string first = System.Text.Encoding.ASCII.GetString(buffer, 0, n).Split(' ')[0];
        string body = "server|127.0.0.1" + (char)10 + first;
        await s.WriteAsync(System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK" + Crlf + "Content-Length: " + body.Length + Crlf + "Connection: close" + Crlf + Crlf + body));
    });
    int securePort = FreeTcpPort(), plainPort = FreeTcpPort();
    using var front = new TlsFront(certificate.ExportCertificatePem(), key.ExportPkcs8PrivateKeyPem(), IPAddress.Loopback, new IPEndPoint(IPAddress.Loopback, backendPort), securePort, plainPort);
    front.Start();
    using var tcp = new TcpClient(); await tcp.ConnectAsync(IPAddress.Loopback, securePort);
    using var ssl = new System.Net.Security.SslStream(tcp.GetStream(), false, (_, c, _, _) =>
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust; chain.ChainPolicy.CustomTrustStore.Add(certificate);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(X509CertificateLoader.LoadCertificate(c!.GetRawCertData()));
    });
    await ssl.AuthenticateAsClientAsync("www.growtopia1.com");
    await ssl.WriteAsync(System.Text.Encoding.ASCII.GetBytes("POST /growtopia/server_data.php HTTP/1.1" + Crlf + "Host: www.growtopia1.com" + Crlf + "Content-Length: 0" + Crlf + Crlf));
    string reply = await new StreamReader(ssl).ReadToEndAsync();
    Assert(reply.Contains("server|127.0.0.1") && reply.EndsWith("POST"), "TLS üzerinden yanıt aktarılmadı: " + reply);
    backend.Stop();
});
await Run("Profil doğrulama / atomik kayıt / yeniden okuma", () =>
{
    string directory = Path.Combine(Path.GetTempPath(), "zeus-test-" + Guid.NewGuid().ToString("N"));
    var store = new ProfileStore(directory); var profile = new Profile { ServerHost = "example.com", Bookmarks = ["ZEUS", "START"] };
    store.Save(profile); var read = store.Load(); Assert(read.ServerHost == profile.ServerHost && read.Bookmarks.SequenceEqual(profile.Bookmarks), "profil değişti");
    bool rejected = false; try { (profile with { LocalPort = 0 }).Validate(); } catch (ArgumentException) { rejected = true; }
    Assert(rejected, "geçersiz port kabul edildi");
    rejected = false; try { (profile with { Meta = "x\nserver|bad" }).Validate(); } catch (ArgumentException) { rejected = true; }
    Assert(rejected, "meta satır enjeksiyonu kabul edildi");
    File.Delete(store.FilePath); Directory.Delete(directory); return Task.CompletedTask;
});
await Run("HTTP bootstrap / keşif / kapatma", async () =>
{
    int port = FreeTcpPort();
    var profile = new Profile { EnableBootstrap = true, BootstrapPort = port, Meta = "metadata" };
    await using var bootstrap = new BootstrapServer(); await bootstrap.StartAsync(profile, default);
    using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
    string data = await http.GetStringAsync($"http://127.0.0.1:{port}/growtopia/server_data.php");
    var discovered = Discovery.Parse(data, profile with { LocalPort = 17192 }); Assert(discovered.ServerHost == "127.0.0.1" && discovered.ServerPort == 17191 && discovered.Meta == "metadata", "bootstrap yanıtı yanlış");
    using var notFound = await http.GetAsync($"http://127.0.0.1:{port}/game/../../profile.json"); Assert(notFound.StatusCode == HttpStatusCode.NotFound, "bilinmeyen yol servis edildi");
    using var method = await http.PutAsync($"http://127.0.0.1:{port}/growtopia/server_data.php", null); Assert(method.StatusCode == HttpStatusCode.MethodNotAllowed, "yanlış HTTP metodu kabul edildi");
});
await Run("Güncel giriş adresi ve ek sunucu alanlarının korunması", () =>
{
    string upstream = "server|213.179.209.175\nport|17042\nloginurl|login.growtopiagame.com\ntype|1\nmeta|sample\nfuture_field|preserve-this\nRTENDMARKERBS1001\n";
    var p = Discovery.Parse(upstream, new Profile());
    string local = BootstrapServer.BuildServerData(p);
    Assert(Protocol.Field(local, "server") == "127.0.0.1" && Protocol.Field(local, "port") == "17191", "yerel adres yazılmadı");
    Assert(Protocol.Field(local, "loginurl") == "login.growtopiagame.com" && Protocol.Field(local, "future_field") == "preserve-this", "giriş veya gelecekteki alan kayboldu");
    return Task.CompletedTask;
});
await Run("Başlat / durdur / portları serbest bırak", async () =>
{
    ushort port; using (var p = new NativeHost()) port = p.Port;
    await using var relay = new RelayEngine();
    for (int i = 0; i < 3; i++) { await relay.StartAsync(new Profile { LocalPort = port }); await relay.StopAsync(); using var rebound = new NativeHost(port); }
    Assert(!relay.Running, "iş parçacığı çalışmaya devam ediyor");
});
await Run("TLS bootstrap / kullanıcıya özel sertifika", async () =>
{
    if (!OperatingSystem.IsWindows()) return;
    using var cert = CertificateManager.GetOrCreate(); using var again = CertificateManager.GetOrCreate();
    Assert(cert.HasPrivateKey && cert.Thumbprint == again.Thumbprint, "sertifika yeniden kullanılmıyor");
    int port = FreeTcpPort();
    await using var server = new BootstrapServer(); await server.StartAsync(new Profile { BootstrapPort = port, BootstrapTls = true }, default);
    // Test trusts only this exact generated certificate; production discovery uses default TLS validation.
    using var handler = new HttpClientHandler { UseProxy = false, ServerCertificateCustomValidationCallback = (_, remote, _, _) => remote?.Thumbprint == cert.Thumbprint };
    using var http = new HttpClient(handler);
    string data = await http.GetStringAsync($"https://127.0.0.1:{port}/health"); Assert(data.Contains("Zeus Proxy"), "TLS health yanıtı yok");
});
await Run("Mod Detect: görünmez OnNameChanged ve görünür OnSpawn tespiti + ban/exit aksiyonları", async () =>
{
    Assert(!GameFeatures.IsModSpawn("spawn|avatar\nnetID|1\nname|`wBen\nmstate|1\ntype|local\n"), "yerel oyuncu mod sayıldı");
    Assert(GameFeatures.IsModSpawn("spawn|avatar\nnetID|9\nname|`#@Misafir\nmstate|0\n"), "@ isimli oyuncu mod sayılmadı");
    Assert(GameFeatures.IsModSpawn("spawn|avatar\nnetID|9\nname|`wMod\nmstate|1\n"), "mstate=1 mod sayılmadı");
    Assert(GameFeatures.IsModName("`#@Moderator``"), "IsModName @ yakalamadı");
    Assert(GameFeatures.IsLevelBreakWarning(SpinPacket("OnTalkBubble", 1, "`4You need to be Level 7 to break that!", 0), "OnTalkBubble"), "Level 7 uyarisi yakalanmadi");
    Assert(GameFeatures.IsLevelBreakWarning(GameFeatures.TextOverlayPacket("You need to be Level 7 to break that!"), "OnTextOverlay"), "Level 7 overlay yakalanmadi");

    string directory = Path.Combine(Path.GetTempPath(), "zeus-mod-" + Guid.NewGuid().ToString("N"));
    RelayEngine.SettingsPath = Path.Combine(directory, "settings.json");
    new GameSettings(ModDetect: true, ModExitWorld: true, ModBanAll: true, ModUnaccess: true).Save(RelayEngine.SettingsPath);
    try
    {
        using var server = new NativeHost(); ushort port; using (var p = new NativeHost()) port = p.Port;
        await using var relay = new RelayEngine(); await relay.StartAsync(new Profile { LocalPort = port, ServerPort = server.Port });
        using var client = new NativeHost(); client.Connect("127.0.0.1", port);
        await Pump(() => server.Connected && client.Connected, client, server);

        var clientLogs = new List<string>();
        var notifications = new List<string>();
        var serverTexts = new List<string>();
        void CollectClient(NativeEvent e)
        {
            if (e.Type != 3) return;
            if (Protocol.Type(e.Data) == 3) clientLogs.Add(Protocol.Text(e.Data));
            else if (GameFeatures.FunctionName(e.Data) == "OnConsoleMessage")
                clientLogs.Add(Protocol.ReadVariants(e.Data)!.First(v => v.Index == 1).Text);
            else if (GameFeatures.FunctionName(e.Data) == "OnAddNotification")
                notifications.Add(Protocol.ReadVariants(e.Data)!.First(v => v.Index == 2).Text);
        }
        void CollectServer(NativeEvent e)
        {
            if (e.Type == 3 && Protocol.Type(e.Data) is 2 or 3) serverTexts.Add(Protocol.Text(e.Data));
        }

        // Local player (netID 1) and a normal player (netID 2, Alice) spawn in world.
        server.Send(Protocol.FunctionPacket([Variant.String(0, "OnSpawn"), Variant.String(1, "spawn|avatar\nnetID|1\nname|`wBen\ntype|local\n")]));
        server.Send(Protocol.FunctionPacket([Variant.String(0, "OnSpawn"), Variant.String(1, "spawn|avatar\nnetID|2\nname|`wAlice\n")]));
        var spawned = new List<string>();
        await Pump(() => spawned.Count >= 2, server, client, e =>
        {
            CollectClient(e);
            if (e.Type == 3 && GameFeatures.FunctionName(e.Data) == "OnSpawn") spawned.Add("ok");
        });

        // Normal player's OnNameChanged must NOT trigger mod detect.
        server.Send(GameFeatures.NameChangedPacket(2, "`wAlice"));
        await Task.Delay(50);
        await Pump(() => true, server, client, CollectClient);
        Assert(notifications.Count == 0, "normal oyuncu mod sayıldı");

        // Hidden mod (netID 99, never spawned) sends OnNameChanged -> MUST trigger Mod Detect + Ban Alice + Unaccess + Quit after delay.
        server.Send(GameFeatures.NameChangedPacket(99, "`#@ModHidden"));
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 4000 && !(notifications.Count >= 1 && clientLogs.Any(l => l.Contains("MOD TESPIT")) && serverTexts.Any(t => t.Contains("/ban Alice")) && serverTexts.Any(t => t.Contains("action|quit_to_exit"))))
        {
            while (server.Poll() is { } se) CollectServer(se);
            while (client.Poll() is { } ce) CollectClient(ce);
            server.Flush(); client.Flush();
            await Task.Delay(5);
        }
        Assert(notifications.Count >= 1 && notifications[0].Contains("ModHidden"), "mod bildirimi gelmedi");
        Assert(clientLogs.Any(l => l.Contains("MOD TESPIT")), "mod konsol mesaji gelmedi");
        Assert(serverTexts.Any(t => t.Contains("/ban Alice")), "/ban Alice gonderilmedi");
        Assert(serverTexts.Any(t => t.Contains("/unaccess")), "unaccess gonderilmedi");
        Assert(serverTexts.Any(t => t.Contains("action|quit_to_exit")), "quit_to_exit gonderilmedi");
    }
    finally { RelayEngine.SettingsPath = null; if (Directory.Exists(directory)) Directory.Delete(directory, true); }
});
await Run("/unacc komutu ve sadece ModUnaccess: unaccess + Yes gönderir, onay penceresini gizler", async () =>
{
    string directory = Path.Combine(Path.GetTempPath(), "zeus-unacc-" + Guid.NewGuid().ToString("N"));
    RelayEngine.SettingsPath = Path.Combine(directory, "settings.json");
    new GameSettings(ModDetect: true, ModExitWorld: false, ModBanAll: false, ModUnaccess: true).Save(RelayEngine.SettingsPath);
    try
    {
        using var server = new NativeHost(); ushort port; using (var p = new NativeHost()) port = p.Port;
        await using var relay = new RelayEngine(); await relay.StartAsync(new Profile { LocalPort = port, ServerPort = server.Port });
        using var client = new NativeHost(); client.Connect("127.0.0.1", port);
        await Pump(() => server.Connected && client.Connected, client, server);

        var clientLogs = new List<string>();
        var clientDialogs = new List<string>();
        var serverTexts = new List<string>();
        void CollectClient(NativeEvent e)
        {
            if (e.Type != 3) return;
            if (Protocol.Type(e.Data) == 3) clientLogs.Add(Protocol.Text(e.Data));
            else if (GameFeatures.FunctionName(e.Data) == "OnDialogRequest")
                clientDialogs.Add(Protocol.ReadVariants(e.Data)!.First(v => v.Index == 1).Text);
        }
        void CollectServer(NativeEvent e)
        {
            if (e.Type == 3 && Protocol.Type(e.Data) is 2 or 3) serverTexts.Add(Protocol.Text(e.Data));
        }

        // 1) Direct /unacc command from client
        client.Send(Protocol.TextPacket(2, "action|input\n|text|/unacc"));
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 2500 && !(serverTexts.Any(t => t.Contains("dialog_name|unaccess") && t.Contains("buttonClicked|Yes")) && clientLogs.Any(l => l.Contains("Unaccess"))))
        {
            while (server.Poll() is { } se) CollectServer(se);
            while (client.Poll() is { } ce) CollectClient(ce);
            server.Flush(); client.Flush();
            await Task.Delay(5);
        }
        Assert(serverTexts.Any(t => t.Contains("|text|/unaccess")), "/unaccess komutu sunucuya gitmedi");
        Assert(serverTexts.Any(t => t.Contains("dialog_name|unaccess") && t.Contains("buttonClicked|Yes")), "unaccess Yes onayi gitmedi");
        Assert(clientLogs.Any(l => l.Contains("Unaccess")), "istemciye Unaccess mesaji gelmedi");

        // Server sends back the unaccess confirmation dialog -> Zeus MUST suppress it from reaching the client
        server.Send(GameFeatures.DialogPacket("add_label_with_icon|big|`wUnaccess?||32|\nend_dialog|unaccess|No|Yes|\n"));
        await Task.Delay(60);
        while (client.Poll() is { } ce) CollectClient(ce);
        Assert(clientDialogs.Count == 0, "unaccess onay penceresi gizlenmedi: " + string.Join(",", clientDialogs));

        // 2) ModUnaccess-only trigger (ModBanAll=false, ModExitWorld=false): must send /unaccess + Yes, NO /ban, NO quit_to_exit
        serverTexts.Clear();
        server.Send(Protocol.FunctionPacket([Variant.String(0, "OnSpawn"), Variant.String(1, "spawn|avatar\nnetID|1\nname|`wBen\ntype|local\n")]));
        server.Send(Protocol.FunctionPacket([Variant.String(0, "OnSpawn"), Variant.String(1, "spawn|avatar\nnetID|55\nname|`#@ModOnlyUnacc\nmstate|1\n")]));
        sw.Restart();
        while (sw.ElapsedMilliseconds < 2500 && !serverTexts.Any(t => t.Contains("dialog_name|unaccess") && t.Contains("buttonClicked|Yes")))
        {
            while (server.Poll() is { } se) CollectServer(se);
            while (client.Poll() is { } ce) CollectClient(ce);
            server.Flush(); client.Flush();
            await Task.Delay(5);
        }
        Assert(serverTexts.Any(t => t.Contains("|text|/unaccess")), "ModUnaccess /unaccess gondermedi");
        Assert(serverTexts.Any(t => t.Contains("buttonClicked|Yes")), "ModUnaccess Yes gondermedi");
        Assert(!serverTexts.Any(t => t.Contains("/ban ")), "ModBanAll kapali iken ban gonderildi");
        Assert(!serverTexts.Any(t => t.Contains("quit_to_exit")), "ModExitWorld kapali iken dunyadan cikildi");
    }
    finally { RelayEngine.SettingsPath = null; if (Directory.Exists(directory)) Directory.Delete(directory, true); }
});
await Run("Mod Tracker: ekran bildirimi (OnTextOverlay) ve global mod yayin yakalama", async () =>
{
    Assert(!GameFeatures.TryModBroadcast("<Oyuncu> selam @Mod", out _), "normal sohbet mod yayini sayildi");
    Assert(GameFeatures.TryModBroadcast("** @ModAlpha entered CASINO", out string b1) && b1.Contains("@ModAlpha"), "mod dunya giris mesaji yakalanmadi");
    Assert(GameFeatures.TryModBroadcast("CASINO was nuked by Moderator!", out string b2) && b2.Contains("nuked"), "nuke mesaji yakalanmadi");

    string directory = Path.Combine(Path.GetTempPath(), "zeus-modtrk-" + Guid.NewGuid().ToString("N"));
    RelayEngine.SettingsPath = Path.Combine(directory, "settings.json");
    new GameSettings(ModDetect: true, ModTracker: true).Save(RelayEngine.SettingsPath);
    try
    {
        using var server = new NativeHost(); ushort port; using (var p = new NativeHost()) port = p.Port;
        await using var relay = new RelayEngine(); await relay.StartAsync(new Profile { LocalPort = port, ServerPort = server.Port });
        using var client = new NativeHost(); client.Connect("127.0.0.1", port);
        await Pump(() => server.Connected && client.Connected, client, server);

        var overlays = new List<string>();
        void CollectClient(NativeEvent e)
        {
            if (e.Type == 3 && GameFeatures.FunctionName(e.Data) == "OnTextOverlay")
                overlays.Add(Protocol.ReadVariants(e.Data)!.First(v => v.Index == 1).Text);
        }

        // Broadcast message from server while ModTracker is active -> must produce OnTextOverlay
        server.Send(Protocol.FunctionPacket([Variant.String(0, "OnConsoleMessage"), Variant.String(1, "** `#@ModAlpha`o entered `wCASINO`o.")]));
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 2500 && !overlays.Any(o => o.Contains("@ModAlpha")))
        {
            while (server.Poll() is { }) { }
            while (client.Poll() is { } ce) CollectClient(ce);
            server.Flush(); client.Flush();
            await Task.Delay(5);
        }
        Assert(overlays.Any(o => o.Contains("@ModAlpha") && o.Contains("CASINO")), "mod ekran bildirimi gelmedi");
    }
    finally { RelayEngine.SettingsPath = null; if (Directory.Exists(directory)) Directory.Delete(directory, true); }
});
await Run("SOCKS5 UDP tüneli: kimlik doğrulama, UDP Associate ve çift yönlü ENet aktarımı", async () =>
{
    using var gameServer = new NativeHost();
    using var socksRelay = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    int relayUdpPort = ((IPEndPoint)socksRelay.Client.LocalEndPoint!).Port;
    var socksTcp = new TcpListener(IPAddress.Loopback, 0);
    socksTcp.Start();
    int socksTcpPort = ((IPEndPoint)socksTcp.LocalEndpoint).Port;

    using var cts = new CancellationTokenSource();
    var tcpTask = Task.Run(async () =>
    {
        using var c = await socksTcp.AcceptTcpClientAsync(cts.Token);
        var s = c.GetStream();
        var buf = new byte[64];
        int n = await s.ReadAsync(buf, cts.Token); // greeting
        Assert(n >= 3 && buf[0] == 5, "SOCKS5 greeting hatali");
        await s.WriteAsync(new byte[] { 5, 2 }, cts.Token); // require user/pass
        n = await s.ReadAsync(buf, cts.Token);
        Assert(buf[0] == 1 && buf[1] == 4, "SOCKS5 auth uzunlugu hatali");
        await s.WriteAsync(new byte[] { 1, 0 }, cts.Token); // auth ok
        n = await s.ReadAsync(buf, cts.Token);
        Assert(n >= 10 && buf[0] == 5 && buf[1] == 3, "SOCKS5 UDP ASSOCIATE bekleniyordu");
        var reply = new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, (byte)(relayUdpPort >> 8), (byte)(relayUdpPort & 0xFF) };
        await s.WriteAsync(reply, cts.Token);
        await Task.Delay(-1, cts.Token);
    });

    using var forwarder = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    IPEndPoint? bridgeClientEp = null;
    var udpInTask = Task.Run(async () =>
    {
        while (!cts.IsCancellationRequested)
        {
            var r = await socksRelay.ReceiveAsync(cts.Token);
            bridgeClientEp = r.RemoteEndPoint;
            if (r.Buffer.Length <= 10 || r.Buffer[3] != 1) continue;
            var dstIp = new IPAddress(r.Buffer.AsSpan(4, 4));
            int dstPort = BinaryPrimitives.ReadUInt16BigEndian(r.Buffer.AsSpan(8, 2));
            await forwarder.SendAsync(r.Buffer[10..], new IPEndPoint(dstIp, dstPort), cts.Token);
        }
    });
    var udpOutTask = Task.Run(async () =>
    {
        while (!cts.IsCancellationRequested)
        {
            var r = await forwarder.ReceiveAsync(cts.Token);
            if (bridgeClientEp == null) continue;
            var wrapped = new byte[10 + r.Buffer.Length];
            wrapped[3] = 1;
            r.RemoteEndPoint.Address.GetAddressBytes().CopyTo(wrapped, 4);
            BinaryPrimitives.WriteUInt16BigEndian(wrapped.AsSpan(8, 2), (ushort)r.RemoteEndPoint.Port);
            r.Buffer.CopyTo(wrapped, 10);
            await socksRelay.SendAsync(wrapped, bridgeClientEp, cts.Token);
        }
    });

    try
    {
        ushort localPort; using (var p = new NativeHost()) localPort = p.Port;
        await using var relay = new RelayEngine();
        await relay.StartAsync(new Profile
        {
            ServerHost = "127.0.0.1", ServerPort = gameServer.Port, LocalPort = localPort,
            UseSocks5 = true, Socks5Host = "127.0.0.1", Socks5Port = socksTcpPort, Socks5User = "zeus", Socks5Pass = "sifre"
        });
        using var client = new NativeHost();
        client.Connect("127.0.0.1", localPort);
        await Pump(() => gameServer.Connected && client.Connected, client, gameServer);

        var received = new List<string>();
        client.Send(Protocol.TextPacket(2, "action|input\n|text|socks5_ok"));
        await Pump(() => received.Count == 1, client, gameServer, e => { if (e.Type == 3) received.Add(Protocol.Text(e.Data)); });
        Assert(received[0] == "action|input\n|text|socks5_ok", "SOCKS5 uzerinden paket aktarilmadi");
    }
    finally
    {
        cts.Cancel();
        socksTcp.Stop();
    }
});
Console.WriteLine($"SONUÇ: {passed} başarılı, {failed} başarısız.");
Environment.ExitCode = failed == 0 ? 0 : 1;

async Task Run(string name, Func<Task> test)
{
    try { await test(); passed++; Console.WriteLine("PASS " + name); }
    catch(Exception e) { failed++; Console.WriteLine("FAIL " + name + ": " + e); }
}
static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }
static int FreeTcpPort() { var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); int port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop(); return port; }
static async Task Pump(Func<bool> done, NativeHost sender, NativeHost receiver, Action<NativeEvent>? receive = null)
{
    var timeout = Stopwatch.StartNew();
    while (!done())
    {
        while(sender.Poll() != null) { }
        NativeEvent? e; while((e = receiver.Poll()) != null) receive?.Invoke(e);
        sender.Flush(); receiver.Flush();
        if(timeout.ElapsedMilliseconds > 5000) throw new TimeoutException("ENet test zaman aşımı");
        await Task.Delay(2);
    }
}
static byte[] SpinPacket(string function, int netId, string text, int delay)
{
    var values = new List<Variant> { Variant.String(0, function) };
    if (function == "OnTalkBubble") { values.Add(Variant.UInt(1, (uint)netId, 9)); values.Add(Variant.String(2, text)); }
    else values.Add(Variant.String(1, text));
    byte[] packet = Protocol.FunctionPacket(values);
    BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(24), delay);
    return packet;
}
