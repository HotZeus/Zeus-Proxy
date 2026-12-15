namespace Zeus.Desktop;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length == 3 && args[0] == "--hosts-helper") { Environment.ExitCode = OfficialSession.RunHostsHelper(args); return; }
        if (args.Length == 2 && args[0] == "--self-test")
        {
            try { File.WriteAllText(args[1], Zeus.Core.LocalDiagnostics.RunAsync().GetAwaiter().GetResult()); }
            catch (Exception error) { File.WriteAllText(args[1], "FAIL: " + error.Message); Environment.ExitCode = 1; }
            return;
        }
        try
        {
            string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZeusProxy");
            Directory.CreateDirectory(data);
            Zeus.Core.Telemetry.LogFilePath = Path.Combine(data, "zeus.log");
            Zeus.Core.RelayEngine.SettingsPath = Path.Combine(data, "settings.json");
            Zeus.Core.Translator.Language = Zeus.Core.GameSettings.Load(Zeus.Core.RelayEngine.SettingsPath).Language;
            Zeus.Core.RelayEngine.MapDumpDirectory = data;
            File.AppendAllText(Zeus.Core.Telemetry.LogFilePath, $"{Environment.NewLine}=== Zeus Proxy {Application.ProductVersion} başladı {DateTime.Now:yyyy-MM-dd HH:mm:ss} ==={Environment.NewLine}");
        }
        catch (IOException) { Zeus.Core.Telemetry.LogFilePath = null; }
        string appVersion = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "";
        if (args.Length >= 2 && args[0] == "--banner-preview") { using var preview = Zeus.Desktop.GameBanner.Draw(appVersion); preview.Save(args[1]); File.WriteAllBytes(args[1] + ".rttex", Zeus.Desktop.GameBanner.Encode(preview)); return; }
        if (args.Length >= 2 && args[0] == "--marks-preview") { using var marks = Zeus.Desktop.HostMarks.Draw(); marks.Save(args[1]); return; }
        // The banner of the in-game /news panel, written into the game's cache.
        Zeus.Desktop.GameBanner.Install(appVersion);
        // The host's P1 / P2 markers: Zeus's own texture and two local-only items (before the items load).
        Zeus.Desktop.HostMarks.Install();
        // Zeus uses little CPU; a higher priority class lets it answer each packet at once even while the
        // game keeps the processor busy.
        try { System.Diagnostics.Process.GetCurrentProcess().PriorityClass = System.Diagnostics.ProcessPriorityClass.AboveNormal; } catch (Exception) { }
        // items.dat is read now, in the background, so entering the first world does not pause the relay.
        Zeus.Core.RelayEngine.PreloadItems();
        // Path mode: Shift + left click in the game walks there. Key state is read the moment the click arrives.
        Zeus.Core.RelayEngine.IsShiftDown = () => (GetAsyncKeyState(0x10) & 0x8000) != 0;
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => MessageBox.Show(e.Exception.Message, "Zeus Proxy");
        // The console is Zeus's main window: it signs in (the license server must accept this PC),
        // then starts the proxy and shows its progress. Started on its own (no arguments) Zeus makes the
        // one-click official connection; --start keeps the saved profile, --manual starts nothing.
        bool start = args.Contains("--start", StringComparer.Ordinal), manual = args.Contains("--manual", StringComparer.Ordinal);
        Application.Run(new LoginForm(start, manual));
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
}
