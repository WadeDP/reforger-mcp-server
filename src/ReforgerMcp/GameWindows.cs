using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ReforgerMcp;

// Keeps test games away from the person at the PC. A window event wakes it; it looks at the mouse only while a client runs.
// Error dialogs: a diagnostic build stops behind a modal dialog on every script error, so clients time out and a test
// never ends. Launches from these tools pass -nothrow. This answers Ignore for any other launch. The engine has
// already written the error to console.log when the dialog opens.
// Mouse: a client confines the cursor to its window while that window is active. Clients started with -nofocus open
// inactive but on top, where a click meant for another program, or a closing window, activates them. They go to the back.
// A client also believes it is active after an activation that Windows refused or took back, and then holds the cursor
// from the background on every frame. WM_ACTIVATEAPP is what the engine takes its state from, so it gets the missing one.
internal sealed class GameWindows(ILogger<GameWindows> logger) : BackgroundService
{
    internal const string NoThrow = "-nothrow";
    // What the base game's own automated tests pass; without -forceupdate an inactive client stands still.
    internal const string Background = "-window -nofocus -forceupdate";
    private const string ClientClass = "Arma Reforger";
    private const uint ObjectShown = 0x8002, OutOfContext = 0, SkipOwnProcess = 2, Quit = 0x12, Click = 0xF5, KeepSizePlaceAndFocus = 0x13, ActivateApp = 0x1C;
    private const uint MouseCheckMilliseconds = 200;
    private const int ClipInset = 10; // The engine confines the cursor to its client area less this margin.
    private const nint Bottom = 1;
    private static readonly string[] Titles = ["Virtual machine exception", "We have Error() Check stated Line!"];

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var ended = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            try { Listen(stoppingToken); }
            catch (Exception ex) { logger.LogWarning(ex, "Game windows are not watched; error dialogs need an answer by hand."); }
            finally { ended.SetResult(); }
        }) { IsBackground = true, Name = "Game windows" };
        thread.Start();
        return ended.Task;
    }

    private void Listen(CancellationToken ct)
    {
        var clients = new HashSet<nint>();
        nint timer = 0;
        TimerCallback freeMouse = (_, _, _, _) =>
        {
            clients.RemoveWhere(window => !IsWindow(window));
            if (clients.Count == 0) { KillTimer(0, timer); timer = 0; return; }
            if (!GetClipCursor(out var clip)) return;
            var active = GetForegroundWindow();
            foreach (var window in clients)
                if (window != active && ConfinedTo(clip, window)) PostMessage(window, ActivateApp, 0, 0); // The engine then releases the cursor itself.
        };
        WinEvent handler = (_, _, window, objectId, _, _, _) => 
        {
            if (objectId != 0) return;
            if (IsErrorDialog(window)) _ = Answer(window, ct);
            else AddClient(window);
        };
        var hook = SetWinEventHook(ObjectShown, ObjectShown, 0, handler, 0, 0, OutOfContext | SkipOwnProcess);
        if (hook == 0) throw new InvalidOperationException("Window events unavailable.");
        EnumWindows((window, unused) => { if (IsWindowVisible(window)) { if (IsErrorDialog(window)) _ = Answer(window, ct); else AddClient(window); } return true; }, 0);
        var thread = GetCurrentThreadId();
        using var stop = ct.Register(() => PostThreadMessage(thread, Quit, 0, 0));
        while (!ct.IsCancellationRequested && GetMessage(out var message, 0, 0, 0) > 0) DispatchMessage(ref message);
        UnhookWinEvent(hook);
        if (timer != 0) KillTimer(0, timer);
        GC.KeepAlive(handler);
        GC.KeepAlive(freeMouse);

        void AddClient(nint window)
        {
            if (ClientArguments(window) is not { } arguments) return;
            if (arguments.Contains("-nofocus", StringComparer.OrdinalIgnoreCase)) SetWindowPos(window, Bottom, 0, 0, 0, 0, KeepSizePlaceAndFocus);
            clients.Add(window);
            if (timer == 0) timer = SetTimer(0, 0, MouseCheckMilliseconds, freeMouse);
        }
    }

    private static bool ConfinedTo(Rectangle clip, nint window)
    {
        if (!GetClientRect(window, out var area)) return false;
        var corner = default(Point);
        ClientToScreen(window, ref corner);
        // The corners are rounded when Windows scales the display.
        bool Near(int a, int b) => Math.Abs(a - b) <= ClipInset + 2;
        return Near(clip.Left, corner.X) && Near(clip.Top, corner.Y) && Near(clip.Right, corner.X + area.Right) && Near(clip.Bottom, corner.Y + area.Bottom);
    }

    private static bool IsErrorDialog(nint window)
    {
        if (Text(window, GetClassName) != "#32770" || !Titles.Contains(Text(window, CaptureNative.GetWindowText), StringComparer.OrdinalIgnoreCase)) return false;
        CaptureNative.GetWindowThreadProcessId(window, out var id);
        try { using var process = Process.GetProcessById((int)id); return process.ProcessName.StartsWith("ArmaReforger", StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    // Only diagnostic builds, never the game someone plays.
    private static string[]? ClientArguments(nint window)
    {
        if (Text(window, GetClassName) != ClientClass) return null;
        CaptureNative.GetWindowThreadProcessId(window, out var id);
        try
        {
            using var process = Process.GetProcessById((int)id);
            return GameProcesses.IsGame(process.ProcessName) && process.ProcessName.Contains("Diag", StringComparison.OrdinalIgnoreCase) ? MultiplayerProcess.Arguments(process.Handle).Item1 : null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    private async Task Answer(nint window, CancellationToken ct)
    {
        try
        {
            // The dialog can be shown before its message loop accepts input.
            for (var attempt = 0; attempt < 20; attempt++)
            {
                await Task.Delay(100, ct);
                if (!IsErrorDialog(window)) return;
                var button = IgnoreButton(window);
                if (button != 0) PostMessage(button, Click, 0, 0);
            }
            logger.LogWarning("A game error dialog did not close after choosing Ignore.");
        }
        catch (OperationCanceledException) { }
    }

    private static nint IgnoreButton(nint window)
    {
        for (nint child = 0; (child = FindWindowEx(window, child, "Button", null)) != 0;)
            if (Text(child, CaptureNative.GetWindowText).Replace("&", "") == "Ignore") return child;
        return 0;
    }

    private static string Text(nint window, Func<nint, StringBuilder, int, int> read)
    {
        var text = new StringBuilder(128);
        read(window, text, text.Capacity);
        return text.ToString();
    }

    private delegate void WinEvent(nint hook, uint type, nint window, int objectId, int childId, uint thread, uint time);
    [StructLayout(LayoutKind.Sequential)] private struct Message { public nint Window; public uint Id; public nint W, L; public uint Time; public int X, Y; }
    [DllImport("user32.dll")] private static extern nint SetWinEventHook(uint first, uint last, nint module, WinEvent handler, uint process, uint thread, uint flags);
    private delegate void TimerCallback(nint window, uint message, nuint id, uint time);
    private delegate bool WindowCallback(nint window, nint value);
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Rectangle { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, nint value);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetClipCursor(out Rectangle area);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint window, out Rectangle area);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint window, ref Point point);
    [DllImport("user32.dll")] private static extern nint SetTimer(nint window, nint id, uint milliseconds, TimerCallback callback);
    [DllImport("user32.dll")] private static extern bool KillTimer(nint window, nint id);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32.dll")] private static extern int GetMessage(out Message message, nint window, uint first, uint last);
    [DllImport("user32.dll")] private static extern nint DispatchMessage(ref Message message);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint id, nint w, nint l);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint window, uint id, nint w, nint l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindowEx(nint parent, nint after, string type, string? title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, StringBuilder name, int maximum);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
