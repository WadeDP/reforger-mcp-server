using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ReforgerMcp;

// A diagnostic server or client stops behind a modal dialog on every script error, so clients time out and a test
// never ends. Launches from these tools pass -nothrow. This answers Ignore for games started any other way. The
// engine has already written the error to console.log when the dialog opens. Workbench dialogs are left alone.
// A window event wakes it; nothing is polled.
internal sealed class GameErrorDialogs(ILogger<GameErrorDialogs> logger) : BackgroundService
{
    internal const string NoThrow = "-nothrow";
    private const uint ObjectShown = 0x8002, OutOfContext = 0, SkipOwnProcess = 2, Quit = 0x12, Click = 0xF5;
    private static readonly string[] Titles = ["Virtual machine exception", "We have Error() Check stated Line!"];

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var ended = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            try { Listen(stoppingToken); }
            catch (Exception ex) { logger.LogWarning(ex, "Game error dialogs are not answered automatically."); }
            finally { ended.SetResult(); }
        }) { IsBackground = true, Name = "Game error dialogs" };
        thread.Start();
        return ended.Task;
    }

    private void Listen(CancellationToken ct)
    {
        WinEvent handler = (_, _, window, objectId, _, _, _) => { if (objectId == 0 && IsErrorDialog(window)) _ = Answer(window, ct); };
        var hook = SetWinEventHook(ObjectShown, ObjectShown, 0, handler, 0, 0, OutOfContext | SkipOwnProcess);
        if (hook == 0) throw new InvalidOperationException("Window events unavailable.");
        var thread = GetCurrentThreadId();
        using var stop = ct.Register(() => PostThreadMessage(thread, Quit, 0, 0));
        while (!ct.IsCancellationRequested && GetMessage(out var message, 0, 0, 0) > 0) DispatchMessage(ref message);
        UnhookWinEvent(hook);
        GC.KeepAlive(handler);
    }

    private static bool IsErrorDialog(nint window)
    {
        if (Text(window, GetClassName) != "#32770" || !Titles.Contains(Text(window, CaptureNative.GetWindowText), StringComparer.OrdinalIgnoreCase)) return false;
        CaptureNative.GetWindowThreadProcessId(window, out var id);
        try { using var process = Process.GetProcessById((int)id); return GameProcesses.IsGame(process.ProcessName); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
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
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32.dll")] private static extern int GetMessage(out Message message, nint window, uint first, uint last);
    [DllImport("user32.dll")] private static extern nint DispatchMessage(ref Message message);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint id, nint w, nint l);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint window, uint id, nint w, nint l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindowEx(nint parent, nint after, string type, string? title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, StringBuilder name, int maximum);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
