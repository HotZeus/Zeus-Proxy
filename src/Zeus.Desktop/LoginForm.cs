using System.Runtime.InteropServices;
using Zeus.Core;

namespace Zeus.Desktop;

/// <summary>
/// Zeus's console: green text on black. It signs the user in (first time on a PC: activation code,
/// then a user name of choice; afterwards the user name only) and then stays open as the main window,
/// showing the start-up steps and the connection as it goes. The control panel runs behind it (F2).
/// </summary>
internal sealed class LoginForm : Form
{
    /// <summary>
    /// Zeus's palette, led by the gold of his lightning: Gold for prompts and success, Bright (the
    /// flash) for the words that matter, Cream for information, Amber for warnings, Ember for errors,
    /// Ash for what is secondary, Input for what the user types. Warm black behind all of it.
    /// </summary>
    internal enum Tone { Gold, Bright, Cream, Amber, Ember, Ash, Input }
    private static readonly Color Back = Color.FromArgb(15, 13, 9);
    private static Color ColorOf(Tone tone) => tone switch
    {
        Tone.Gold => Color.FromArgb(245, 197, 66), Tone.Bright => Color.FromArgb(255, 228, 92), Tone.Cream => Color.FromArgb(230, 213, 168),
        Tone.Amber => Color.FromArgb(255, 159, 28), Tone.Ember => Color.FromArgb(255, 90, 79), Tone.Ash => Color.FromArgb(138, 127, 106),
        _ => Color.FromArgb(255, 255, 255),
    };
    private readonly BannerStrip header = new() { Dock = DockStyle.Top };
    private readonly TerminalBox term = new()
    {
        Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, BackColor = Back, ForeColor = ColorOf(Tone.Gold),
        Font = new Font("Consolas", 11f), DetectUrls = false, ScrollBars = RichTextBoxScrollBars.Vertical,
        ShortcutsEnabled = false, WordWrap = true, ReadOnly = true,
    };
    private readonly bool autoStart, manual;
    private readonly Font bold = new("Consolas", 11f, FontStyle.Bold);
    private readonly Font regular = new("Consolas", 11f);
    // The live event feed is smaller than the prompts and startup lines.
    private readonly Font small = new("Consolas", 9f);
    private string input = "";
    private bool accepting;
    private Action<string>? onLine;
    private int maxLength = 32;
    private string code = "";
    private MainForm? panel;
    private DiscordPresence? discord;
    private bool exiting;
    public string Username { get; private set; } = "";

    public LoginForm(bool autoStart = false, bool manual = false)
    {
        this.autoStart = autoStart; this.manual = manual;
        Text = "Zeus Proxy";
        BackColor = Back; ClientSize = new Size(970, 480); StartPosition = FormStartPosition.CenterScreen;
        Padding = new Padding(8, 10, 0, 0);
        KeyPreview = true;
        try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch (Exception) { }
        Controls.Add(header);
        Controls.Add(term);
        term.BringToFront(); // the text fills what the header leaves
        term.KeyPress += OnKeyPress;
        term.KeyDown += OnKeyDown;
        term.MouseUp += (_, _) => CaretToEnd();
        HandleCreated += (_, _) =>
        {
            int dark = 1; DwmSetWindowAttribute(Handle, 20, ref dark, 4);
            int caption = Rgb(Back), text = Rgb(ColorOf(Tone.Gold)), border = Rgb(Color.FromArgb(120, 92, 20));
            DwmSetWindowAttribute(Handle, 35, ref caption, 4); DwmSetWindowAttribute(Handle, 36, ref text, 4); DwmSetWindowAttribute(Handle, 34, ref border, 4);
        };
        Shown += (_, _) => { term.Focus(); Start(); };
        FormClosing += OnClosingConsole;
    }

    // ---------------------------------------------------------------- sign-in

    private void Start()
    {
        if (LicenseClient.SavedUsername() != null) AskUsername();
        else AskCode("Aktivasyon Kodu Giriniz:");
    }

    private void AskUsername() => Prompt("Kullanıcı Adı Giriniz:", 16, async line =>
    {
        string name = line.Trim();
        if (name.Length == 0) { AskUsername(); return; }
        var result = await LicenseClient.LoginAsync(name);
        if (result.Ok) { SignedIn(result.Username); return; }
        if (result.Message.Contains("bulunamadı", StringComparison.Ordinal))
        {
            Write(" Hata: ", Tone.Ember); Write("Kullanıcı adı bulunamadı.\n\n", Tone.Gold);
            Write(" Kullanıcı adınızı unuttuysanız yöneticinin size yardımcı olması mümkün değildir.\n", Tone.Gold);
            Write(" Yöneticiden kullanıcı adı istemek engellenmenize neden olur.\n\n", Tone.Gold);
            Write(" Bir dahaki sefere lütfen kullanıcı adınızı unutmayın!\n\n\n", Tone.Gold);
            Write(" Henüz bir ", Tone.Cream); Write("Kullanıcı Adı", Tone.Bright); Write(" oluşturmadıysanız ve bir ", Tone.Cream);
            Write("Lisans Anahtarınız", Tone.Bright); Write(" varsa,\n", Tone.Cream);
            Write(" › ", Tone.Bright); Write("Lisans Anahtarınızı", Tone.Bright); Write(" buraya yazın:", Tone.Gold);
            AskCode("", inline: true);
            return;
        }
        Error(result.Message);
        AskUsername();
    });

    private void AskCode(string text, bool inline = false) => Prompt(text, 24, line =>
    {
        code = NormalizeCode(line);
        if (code.Length != 24) { Error("Aktivasyon kodu geçersiz. Kodu kontrol edip yeniden girin."); AskCode("Aktivasyon Kodu Giriniz:"); return; }
        ChooseUsername();
    }, inline);

    private void ChooseUsername() => Prompt("Kullanıcı Adı Giriniz:", 16, async line =>
    {
        string name = line.Trim();
        if (name.Length == 0) { ChooseUsername(); return; }
        var result = await LicenseClient.ActivateAsync(code, name);
        if (result.Ok) { SignedIn(result.Username); return; }
        Error(result.Message);
        if (result.Message.Contains("ullanıcı adı", StringComparison.Ordinal)) ChooseUsername();
        else AskCode("Aktivasyon Kodu Giriniz:");
    });

    /// <summary>Accepts "ZEUSABCD...", lower case or without dashes: back to ZEUS-XXXX-XXXX-XXXX-XXXX.</summary>
    private static string NormalizeCode(string text)
    {
        string raw = new(text.ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
        if (raw.StartsWith("ZEUS", StringComparison.Ordinal)) raw = raw[4..];
        if (raw.Length != 16) return "";
        return "ZEUS-" + string.Join("-", Enumerable.Range(0, 4).Select(i => raw.Substring(i * 4, 4)));
    }

    // ---------------------------------------------------------------- after sign-in: start-up log

    private void SignedIn(string username)
    {
        VendNetwork.Install(username);
        Username = username;
        try { if (Telemetry.LogFilePath is { } log) File.AppendAllText(log, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [BİLGİ] Lisans: {username} olarak giriş yapıldı.{Environment.NewLine}"); }
        catch (IOException) { }
        Text = $"Zeus Proxy v{typeof(LoginForm).Assembly.GetName().Version?.ToString(3)}";
        term.Clear();
        Line($"Kullanıcı adıyla başarıyla giriş yapıldı: {username}", Tone.Gold);
        Line("Lisans durumu: Aktif", Tone.Gold);
        try
        {
            var items = ItemDatabase.Load(ItemDatabase.DefaultPath);
            Line($"items.dat sürümü: {items.Version} ({items.Items.Count} eşya)", Tone.Cream);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Write("Eşya verileri yüklenemedi. ", Tone.Ember);
            Line($"Growtopia şu konumda olmalı: {Path.GetDirectoryName(ItemDatabase.DefaultPath)}\\", Tone.Bright);
        }
        Line("Ayarlar yüklendi.", Tone.Cream);

        // The control panel runs the proxy; it stays hidden behind the console until F2.
        panel = new MainForm(autoStart, official: !autoStart && !manual) { HideOnClose = true };
        panel.Progress += (text, tone) => Invoke(() => Line(text, tone));
        discord = new DiscordPresence();
        FormClosed += (_, _) => discord?.Dispose();
        panel.Engine.Telemetry.Logged += row => { if (IsHandleCreated && !IsDisposed) BeginInvoke(() => ShowEvent(row)); };
        panel.Engine.Telemetry.Logged += row =>
        {
            // The Discord card follows the connection: in game after the welcome, waiting after a drop.
            if (row.Message.Contains("Proxy bağlantısı başarıyla kuruldu", StringComparison.Ordinal)) discord?.Show("Oyunda", "Lisans: Zeus Kullanıcısı");
            else if (row.Message is "Uzak sunucu bağlantıyı kapattı." or "İstemci ayrıldı.") discord?.Show("Proxy açık", "Oyun bekleniyor");
        };
        // The live feed: what happens in game, one timestamped Turkish line each.
        panel.Engine.Activity += (kind, text) => { if (IsHandleCreated && !IsDisposed) BeginInvoke(() => Event(text, kind switch
        {
            ActivityKind.Good => Tone.Gold, ActivityKind.Warn => Tone.Amber, ActivityKind.Game => Tone.Bright, ActivityKind.Chat => Tone.Input, _ => Tone.Cream,
        })); };
        panel.FormClosed += (_, _) => { if (!exiting) { exiting = true; Close(); } };
        _ = panel.Handle;
        panel.Begin();
    }

    // Selected engine events, in plain Turkish (the full log stays in zeus.log and the panel).
    // Each event line at most once every few seconds (a login passes through two servers).
    private readonly Dictionary<string, DateTime> shownAt = new();

    /// <summary>One feed line: "[18:05:12] Oyuncu geldi: Ahmet". The same line twice within 2 s is shown once.</summary>
    private void Event(string text, Tone tone, double dedupeSeconds = 2)
    {
        if (term.IsDisposed) return;
        text = Translator.Apply(text);
        if (shownAt.TryGetValue(text, out var at) && DateTime.Now - at < TimeSpan.FromSeconds(dedupeSeconds)) return;
        shownAt[text] = DateTime.Now;
        if (shownAt.Count > 500) shownAt.Clear();
        Write($" [{DateTime.Now:HH:mm:ss}] ", Tone.Ash, font: small);
        // The feed stays quiet: grey text, only errors keep their red.
        Write(text + "\n", tone == Tone.Ember ? Tone.Ember : Tone.Ash, font: small);
        // Keep the console light: only the latest part stays.
        if (term.TextLength > 120_000)
        {
            term.SelectionStart = 0; term.SelectionLength = term.GetFirstCharIndexFromLine(Math.Min(400, term.Lines.Length - 1));
            Edit(() => term.SelectedText = "");
            CaretToEnd();
        }
    }
    private void ShowEvent(LogRow row)
    {
        (string Text, Tone Tone)? line = row.Message switch
        {
            "Yerel istemci bağlandı." => ("Oyun istemcisi proxy'ye bağlandı.", Tone.Gold),
            "Uzak sunucuyla bağlantı kuruldu." => ("Growtopia sunucusuna bağlanıldı.", Tone.Gold),
            "Uzak sunucu bağlantıyı kapattı." => ("Sunucu bağlantısı kapandı; oyun yeniden bağlanıyor.", Tone.Amber),
            "İstemci ayrıldı." => ("Oyun istemcisi bağlantıyı kapattı.", Tone.Amber),
            _ when row.Message.Contains("Proxy bağlantısı başarıyla kuruldu", StringComparison.Ordinal) => ("Growtopia'ya giriş yapıldı. İyi oyunlar!", Tone.Gold),
            _ when row.Message.StartsWith("Harita okundu: ", StringComparison.Ordinal) => ("Dünyaya girildi: " + row.Message[15..].Split(' ')[0], Tone.Ash),
            _ when row.Level == "HATA" => (row.Message, Tone.Ember),
            _ => null,
        };
        if (line is not { } shown) return;
        Event(shown.Text, shown.Tone, dedupeSeconds: 5);
    }

    private void OnClosingConsole(object? sender, FormClosingEventArgs e)
    {
        // Closing the console closes Zeus: the panel stops the proxy (and the hosts block) first.
        if (panel == null || panel.IsDisposed || exiting) return;
        e.Cancel = true;
        exiting = true;
        panel.FormClosed += (_, _) => BeginInvoke(Close);
        panel.Exit();
    }

    // ---------------------------------------------------------------- terminal

    internal void Line(string text, Tone tone)
    {
        if (text.Length > 0) Write(" » ", Tone.Ash);
        Write(text + "\n", tone);
    }

    private void Write(string text, Tone tone, bool scroll = true, bool bold = false, Font? font = null)
    {
        term.SelectionStart = term.TextLength; term.SelectionLength = 0;
        term.SelectionColor = ColorOf(tone);
        term.SelectionFont = font ?? (tone == Tone.Bright || bold ? this.bold : regular);
        Edit(() => term.AppendText(text));
        term.SelectionColor = ColorOf(Tone.Gold);
        if (scroll) CaretToEnd();
    }

    private void Error(string message) { Write(" Hata: ", Tone.Ember); Write(message + "\n\n", Tone.Cream); }

    private void Prompt(string text, int max, Action<string> then, bool inline = false)
    {
        if (text.Length > 0) { Write(" › ", Tone.Bright); Write(text + " ", Tone.Gold); }
        else if (inline) Write(" ", Tone.Gold);
        input = ""; maxLength = max; onLine = then; accepting = true;
    }

    // Removes the last `count` characters (the user's own typing) straight through the edit control:
    // select them and replace them with nothing (EM_REPLACESEL works on a read-only box).
    private void Erase(int count)
    {
        int end = term.TextLength;
        term.Select(Math.Max(0, end - count), count);
        SendMessage(term.Handle, EM_REPLACESEL, IntPtr.Zero, "");
        CaretToEnd();
    }
    private const int EM_REPLACESEL = 0x00C2;
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, string lParam);

    // Zeus's own changes: the only moment the box is writable.
    private void Edit(Action change)
    {
        term.ReadOnly = false;
        try { change(); } finally { term.ReadOnly = true; }
    }

    private void CaretToEnd()
    {
        term.SelectionStart = term.TextLength; term.SelectionLength = 0;
        term.ScrollToCaret();
    }

    private void OnKeyPress(object? sender, KeyPressEventArgs e)
    {
        e.Handled = true;
        if (!accepting) return;
        if (char.IsControl(e.KeyChar) || input.Length >= maxLength) return;
        input += e.KeyChar;
        Write(e.KeyChar.ToString(), Tone.Input);
    }

    // Backspace removes only what the user typed at the current prompt; Zeus's and the server's lines
    // stay. Taken before the box sees it (the read-only box would swallow it).
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        // Enter is taken here: a read-only text box plays the Windows "ding" when the key reaches it.
        if (keyData is Keys.Enter or Keys.Escape or Keys.Tab)
        {
            if (keyData == Keys.Enter) Submit();
            return true;
        }
        if (keyData is Keys.Back or (Keys.Back | Keys.Control))
        {
            if (accepting && input.Length > 0)
            {
                int remove = keyData == Keys.Back ? 1 : input.Length; // Ctrl+Backspace: the whole input
                input = input[..^remove];
                Erase(remove);
            }
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void Submit()
    {
        if (!accepting) return;
        accepting = false;
        Write("\n", Tone.Gold);
        onLine?.Invoke(input);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        // Typing only at the end of the prompt: no moving back into earlier lines, deleting them or cutting.
        if (e.Control && e.KeyCode == Keys.V)
        {
            e.SuppressKeyPress = true;
            if (accepting && Clipboard.ContainsText())
                foreach (char c in Clipboard.GetText().Trim().Split('\n')[0])
                    if (!char.IsControl(c) && input.Length < maxLength) { input += c; Write(c.ToString(), Tone.Input); }
            return;
        }
        if (e.KeyCode is Keys.Left or Keys.Right or Keys.Up or Keys.Down or Keys.Home or Keys.End or Keys.Delete or Keys.PageUp or Keys.PageDown
            || (e.Control && e.KeyCode is Keys.A or Keys.X or Keys.Z or Keys.Y))
            e.SuppressKeyPress = true;
    }

    /// <summary>
    /// The "ZEUS · PROXY  v1.2.3" header between two double rules, painted in window pixels: the version
    /// is right-aligned to the exact end of the rules on every screen, scale and PC (text in the console
    /// box could not promise that: letter widths differ between bold, regular and fallback fonts).
    /// </summary>
    private sealed class BannerStrip : Control
    {
        private readonly string version = "v" + (typeof(LoginForm).Assembly.GetName().Version?.ToString(3) ?? "");
        public BannerStrip()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Back; TabStop = false;
            Height = Scaled(74);
        }
        private int Scaled(float pixels) => (int)Math.Round(pixels * DeviceDpi / 96f);
        protected override void OnDpiChangedAfterParent(EventArgs e)
        {
            base.OnDpiChangedAfterParent(e);
            Height = Scaled(74); Invalidate();
        }
        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Height = Scaled(74); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Back);
            int left = Scaled(10), right = Math.Min(Width - Scaled(12), left + Scaled(464));
            int top = Scaled(4), bottom = Scaled(50);
            using (var rule = new Pen(ColorOf(Tone.Gold), Math.Max(1, Scaled(1))))
                foreach (int y in new[] { top, top + Scaled(3), bottom, bottom + Scaled(3) })
                    g.DrawLine(rule, left, y, right, y);
            using var bold = new Font("Consolas", Scaled(15), FontStyle.Bold, GraphicsUnit.Pixel);
            using var regular = new Font("Consolas", Scaled(15), FontStyle.Regular, GraphicsUnit.Pixel);
            const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;
            int textTop = top + Scaled(3), textHeight = bottom - textTop;
            int x = left + Scaled(16);
            void Part(string text, Font font, Color color)
            {
                var size = TextRenderer.MeasureText(g, text, font, Size.Empty, flags);
                TextRenderer.DrawText(g, text, font, new Rectangle(x, textTop, size.Width, textHeight), color, flags);
                x += size.Width;
            }
            Part("Z E U S", bold, ColorOf(Tone.Bright));
            Part("  ·  ", bold, ColorOf(Tone.Ash));
            Part("P R O X Y", bold, ColorOf(Tone.Gold));
            // Right edge of the version = right edge of the rules.
            var versionSize = TextRenderer.MeasureText(g, version, regular, Size.Empty, flags);
            TextRenderer.DrawText(g, version, regular, new Rectangle(right - versionSize.Width, textTop, versionSize.Width, textHeight), ColorOf(Tone.Ash), flags);
        }
    }

    private static int Rgb(Color c) => c.R | c.G << 8 | c.B << 16;
    /// <summary>A read-only RichTextBox that also refuses paste, cut, clear and undo coming from Windows itself.</summary>
    private sealed class TerminalBox : RichTextBox
    {
        private const int WM_CUT = 0x0300, WM_PASTE = 0x0302, WM_CLEAR = 0x0303, WM_UNDO = 0x0304, EM_UNDO = 0x00C7;
        // Setting Font on a RichTextBox rewrites every character with that font and the fore colour,
        // wiping Zeus's colours and bold. Windows does exactly that when the display scale changes
        // (Growtopia going fullscreen), so the font is set once and later changes are ignored.
        private bool fontSet;
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        [System.Diagnostics.CodeAnalysis.AllowNull] public override Font Font
        {
            get => base.Font;
            set { if (fontSet) return; fontSet = true; base.Font = value; }
        }
        // A display-scale change can also recreate the box, which brings the text back without any
        // formatting: the coloured text is kept across that.
        private string? keptRtf;
        // Moving the window to a screen with another scale makes WinForms send the box a new font
        // (WM_SETFONT), which turns all text into one plain font and colour. After the box is set up
        // that message is refused; the new scale is followed with ZoomFactor, which keeps the formatting.
        private const int WM_SETFONT = 0x0030, WM_DPICHANGED_AFTERPARENT = 0x02E3;
        private bool ready;
        private int baseDpi;
        protected override void OnHandleDestroyed(EventArgs e)
        {
            ready = false;
            if (RecreatingHandle) keptRtf = Rtf;
            base.OnHandleDestroyed(e);
        }
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ready = true;
            if (baseDpi == 0) baseDpi = DeviceDpi;
            FollowScale();
            if (keptRtf == null) return;
            // WinForms puts the plain text back after this; the coloured text goes in right after it.
            string rtf = keptRtf; keptRtf = null;
            BeginInvoke(() =>
            {
                bool readOnly = ReadOnly;
                ReadOnly = false;
                try { Rtf = rtf; } finally { ReadOnly = readOnly; }
                SelectionStart = TextLength; ScrollToCaret();
            });
        }
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public override Color ForeColor
        {
            get => base.ForeColor;
            set { if (IsHandleCreated) return; base.ForeColor = value; }
        }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg is WM_CUT or WM_PASTE or WM_CLEAR or WM_UNDO or EM_UNDO) return;
            if (m.Msg == WM_SETFONT && ready) return;
            base.WndProc(ref m);
            if (m.Msg == WM_DPICHANGED_AFTERPARENT) BeginInvoke(FollowScale);
        }
        private void FollowScale()
        {
            if (!IsHandleCreated || baseDpi == 0) return;
            float zoom = DeviceDpi / (float)baseDpi;
            if (Math.Abs(ZoomFactor - zoom) > 0.01f) ZoomFactor = zoom;
        }
    }

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
