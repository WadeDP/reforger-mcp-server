using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ReforgerMcp;

// Keeps test games away from the person at the PC. Woken by window events; nothing is polled.
// Error dialogs: a diagnostic build stops behind a modal dialog on every script error, so clients time out and a test
// never ends. Launches from these tools pass -nothrow. This answers Ignore for any other launch. The engine has
// already written the error to console.log when the dialog opens.
// Mouse: a client confines the cursor to its window while it believes it is active, which can be wrong. GameMouse takes
// that ability away when the window is created. The window then goes behind the others, where no click lands on it.
internal sealed class GameWindows(ILogger<GameWindows> logger) : BackgroundService
{
    internal const string NoThrow = "-nothrow";
    // What the base game's own automated tests pass; without -forceupdate an inactive client stands still.
    internal const string Background = "-window -nofocus -forceupdate";
    private const string ClientClass = "Arma Reforger";
    private const uint ObjectCreated = 0x8000, ObjectShown = 0x8002, OutOfContext = 0, SkipOwnProcess = 2, Quit = 0x12, Click = 0xF5, KeepSizePlaceAndFocus = 0x13;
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
        WinEvent handler = (_, type, window, objectId, _, _, _) =>
        {
            if (objectId != 0) return;
            if (type == ObjectCreated) FreeMouse(window);
            else if (type != ObjectShown) return;
            else if (IsErrorDialog(window)) _ = Answer(window, ct);
            else MoveBack(window);
        };
        var hook = SetWinEventHook(ObjectCreated, ObjectShown, 0, handler, 0, 0, OutOfContext | SkipOwnProcess);
        if (hook == 0) throw new InvalidOperationException("Window events unavailable.");
        EnumWindows((window, unused) => { if (IsWindowVisible(window)) { if (IsErrorDialog(window)) _ = Answer(window, ct); else { FreeMouse(window); MoveBack(window); } } return true; }, 0);
        var thread = GetCurrentThreadId();
        using var stop = ct.Register(() => PostThreadMessage(thread, Quit, 0, 0));
        while (!ct.IsCancellationRequested && GetMessage(out var message, 0, 0, 0) > 0) DispatchMessage(ref message);
        UnhookWinEvent(hook);
        GC.KeepAlive(handler);
    }

    private void FreeMouse(nint window)
    {
        try
        {
            using var process = BackgroundClient(window);
            // A client that was already running may hold the cursor and can no longer release it itself.
            if (process is not null && GameMouse.Release(process) > 0 && GetClipCursor(out var clip) && ConfinedTo(clip, window)) ClipCursor(0);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { logger.LogWarning(ex, "A test client can still take the mouse."); }
    }

    private static void MoveBack(nint window)
    {
        using var process = BackgroundClient(window);
        if (process is not null) SetWindowPos(window, Bottom, 0, 0, 0, 0, KeepSizePlaceAndFocus);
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

    private static Process? BackgroundClient(nint window)
    {
        if (Text(window, GetClassName) != ClientClass) return null;
        CaptureNative.GetWindowThreadProcessId(window, out var id);
        Process? process = null;
        try
        {
            process = Process.GetProcessById((int)id);
            // The name first: the normal game must not even be opened.
            if (process.ProcessName.Equals(GameMouse.Executable, StringComparison.OrdinalIgnoreCase) && GameMouse.Applies(process.ProcessName, MultiplayerProcess.Arguments(process.Handle).Item1)) return process;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        process?.Dispose();
        return null;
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
    private delegate bool WindowCallback(nint window, nint value);
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Rectangle { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, nint value);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool ClipCursor(nint area);
    [DllImport("user32.dll")] private static extern bool GetClipCursor(out Rectangle area);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint window, out Rectangle area);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint window, ref Point point);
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
