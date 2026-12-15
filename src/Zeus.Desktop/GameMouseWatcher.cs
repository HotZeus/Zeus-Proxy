using System.Diagnostics;
using System.Runtime.InteropServices;
using Zeus.Core;

namespace Zeus.Desktop;

/// <summary>
/// Watches left clicks and wheel turns inside the Growtopia window (low-level mouse hook) and hands
/// them to the relay for path mode. Clicks in other windows are ignored and nothing is stored.
/// Every click and wheel turn still reaches the game unchanged.
/// </summary>
internal sealed class GameMouseWatcher : IDisposable
{
    private const int WH_KEYBOARD_LL = 13, WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101, WM_SYSKEYDOWN = 0x0104, WM_SYSKEYUP = 0x0105;
    private const int VK_CONTROL = 0x11, VK_MENU = 0x12, WM_MBUTTONDOWN = 0x0207, WM_XBUTTONDOWN = 0x020B;
    // Keys down now, with their last WM_KEYDOWN: a held key repeats it (~30 ms apart) and a hotkey fires
    // once; a gap of over 600 ms is a new press (a key-up lost to a focus change cannot block the key).
    private readonly Dictionary<int, long> held = [];
    private readonly HookProc keyCallback;
    private IntPtr keyHook;
    private const int WH_MOUSE_LL = 14, WM_LBUTTONDOWN = 0x0201, WM_RBUTTONDOWN = 0x0204, WM_MOUSEWHEEL = 0x020A, VK_SHIFT = 0x10;
    private readonly HookProc callback;
    private IntPtr hook;
    private IntPtr cachedWindow; private bool cachedIsGame;

    public GameMouseWatcher(Func<bool> pathActive)
    {
        callback = OnMouse;
        hook = SetWindowsHookEx(WH_MOUSE_LL, callback, GetModuleHandle(null), 0);
        RelayEngine.MouseHookActive = hook != IntPtr.Zero;
        keyCallback = OnKey;
        keyHook = SetWindowsHookEx(WH_KEYBOARD_LL, keyCallback, GetModuleHandle(null), 0);
    }

    // Hotkeys: every key chord in the game window goes to Zeus (which runs it only if it is bound);
    // the game still gets the key.
    private IntPtr OnKey(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0)
        {
            try
            {
                int vk = Marshal.ReadInt32(data);
                if (message == WM_KEYUP || message == WM_SYSKEYUP) held.Remove(vk);
                else if (message == WM_KEYDOWN || message == WM_SYSKEYDOWN)
                {
                    long now = Environment.TickCount64;
                    bool fresh = !held.TryGetValue(vk, out long last) || now - last > 600;
                    held[vk] = now;
                    if (fresh && IsGameWindow(GetForegroundWindow()))
                        Hotkey(HotkeyNames.Key(vk, Down(VK_CONTROL), Down(VK_MENU), Down(VK_SHIFT)));
                }
            }
            catch (Exception) { }
        }
        return CallNextHookEx(keyHook, code, message, data);
    }
    private static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;
    private static void Hotkey(string? chord)
    {
        if (chord != null && RelayEngine.HotkeyPresses.Count < 16) RelayEngine.HotkeyPresses.Enqueue(chord);
    }

    private IntPtr OnMouse(int code, IntPtr message, IntPtr data)
    {
        // Mouse hotkeys: middle and side buttons, and left/right with Ctrl or Alt.
        if (code >= 0 && (message == WM_LBUTTONDOWN || message == WM_RBUTTONDOWN || message == WM_MBUTTONDOWN || message == WM_XBUTTONDOWN))
        {
            try
            {
                if (IsGameWindow(GetForegroundWindow()))
                {
                    int button = message == WM_LBUTTONDOWN ? 1 : message == WM_RBUTTONDOWN ? 2 : message == WM_MBUTTONDOWN ? 3
                        : (Marshal.PtrToStructure<MouseInfo>(data).MouseData >> 16) == 1 ? 4 : 5;
                    Hotkey(HotkeyNames.Mouse(button, Down(VK_CONTROL), Down(VK_MENU), Down(VK_SHIFT)));
                }
            }
            catch (Exception) { }
        }
        // Which button was pressed last in the game (wrench mode: left and right clicks do different things).
        if (code >= 0 && (message == WM_LBUTTONDOWN || message == WM_RBUTTONDOWN))
        {
            try
            {
                if (IsGameWindow(GetForegroundWindow()))
                {
                    if (message == WM_RBUTTONDOWN) RelayEngine.RightClickAt = Stopwatch.GetTimestamp();
                    else RelayEngine.LeftClickAt = Stopwatch.GetTimestamp();
                }
            }
            catch (Exception) { }
        }
        if (code >= 0 && (message == WM_LBUTTONDOWN || message == WM_MOUSEWHEEL))
        {
            try
            {
                var info = Marshal.PtrToStructure<MouseInfo>(data);
                IntPtr window = GetForegroundWindow();
                if (IsGameWindow(window) && GetClientRect(window, out var rect))
                {
                    var point = info.Point;
                    ScreenToClient(window, ref point);
                    if (point.X >= 0 && point.Y >= 0 && point.X < rect.Right && point.Y < rect.Bottom && RelayEngine.MouseEvents.Count < 128)
                    {
                        bool wheel = message == WM_MOUSEWHEEL;
                        RelayEngine.MouseEvents.Enqueue(new MouseEvent(wheel ? MouseEventKind.Wheel : MouseEventKind.LeftDown,
                            point.X, point.Y, rect.Right, rect.Bottom, (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0,
                            wheel ? (short)(info.MouseData >> 16) / 120.0 : 0, Stopwatch.GetTimestamp(), window.ToInt64()));
                    }
                }
            }
            catch (Exception) { /* never disturb the user's mouse */ }
        }
        return CallNextHookEx(hook, code, message, data);
    }

    private bool IsGameWindow(IntPtr window)
    {
        if (window == IntPtr.Zero) return false;
        if (window == cachedWindow) return cachedIsGame;
        cachedWindow = window; cachedIsGame = false;
        GetWindowThreadProcessId(window, out uint pid);
        try { using var process = Process.GetProcessById((int)pid); cachedIsGame = process.ProcessName.Equals("Growtopia", StringComparison.OrdinalIgnoreCase); }
        catch (Exception) { }
        return cachedIsGame;
    }

    public void Dispose()
    {
        if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
        hook = IntPtr.Zero;
        if (keyHook != IntPtr.Zero) UnhookWindowsHookEx(keyHook);
        keyHook = IntPtr.Zero;
        RelayEngine.MouseHookActive = false;
    }

    private delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInfo { public NativePoint Point; public uint MouseData, Flags, Time; public IntPtr ExtraInfo; }
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int id, HookProc callback, IntPtr module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr window, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr window, ref NativePoint point);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
}
