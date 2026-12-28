using System.Diagnostics;
using System.Text;

namespace ReforgerMcp;

// Takes the mouse and the foreground away from a test client: its calls to confine or move the cursor and to activate
// itself do nothing, and its window is placed behind the others by the call that shows it. This is set in its import
// table while it starts, about half a second before it has a window.
// Input still reaches the client when the user clicks into it.
// Only the diagnostic client that was started as a background test (-nofocus), which runs without BattlEye. The normal
// game is never opened, read or changed.
internal static class GameMouse
{
    internal const string Executable = "ArmaReforgerSteamDiag";
    internal static readonly string[] Blocked = ["ClipCursor", "SetCursorPos", "SetForegroundWindow", "SetActiveWindow", "BringWindowToTop"];
    // mov eax,1 / ret: the call reports success.
    private static readonly byte[] Stub = [0xb8, 1, 0, 0, 0, 0xc3];

    internal static bool Applies(string processName, string[] arguments) =>
        processName.Equals(Executable, StringComparison.OrdinalIgnoreCase) && arguments.Contains("-nofocus", StringComparer.OrdinalIgnoreCase);

    // Same arguments, but hWndInsertAfter = HWND_BOTTOM and SWP_NOACTIVATE added, then on to the original.
    internal static readonly byte[] Behind = [0xba, 1, 0, 0, 0, 0x83, 0x4c, 0x24, 0x38, 0x10, 0xff, 0x25, 0, 0, 0, 0];
    private const string Show = "SetWindowPos";
    private const int BehindOffset = 64;

    // The number of calls redirected now; 0 when an earlier pass already did it, null while Windows still loads the client.
    internal static int? Release(Process process)
    {
        var module = process.MainModule!;
        var hp = NativeWorkbench.N.OpenProcess(0x438, false, process.Id); // query, VM operation, read, write
        if (hp == 0) throw new System.ComponentModel.Win32Exception();
        try
        {
            byte[] Read(nint address, int size)
            {
                var bytes = new byte[size];
                return NativeWorkbench.N.ReadProcessMemory(hp, address, bytes, (nuint)size, out var got) && got == (nuint)size ? bytes : throw new System.ComponentModel.Win32Exception();
            }
            void Check(bool ok) { if (!ok) throw new System.ComponentModel.Win32Exception(); }
            var slots = Slots(rva => Read(module.BaseAddress + rva, 8)).Where(s => s.Name == Show || Blocked.Contains(s.Name)).ToArray();
            if (slots.Length != Blocked.Length + 1) throw new InvalidOperationException("The client does not import the expected mouse functions.");
            var targets = slots.Select(s => (s.Name, s.Rva, Target: BitConverter.ToInt64(Read(module.BaseAddress + s.Rva, 8)))).ToArray();
            // Before Windows has resolved the imports, a slot holds an offset into the file.
            if (targets.Any(t => t.Target < uint.MaxValue)) return null;
            var open = targets.Where(t => (t.Name == Show ? Behind : Stub) is var stub && !Read((nint)t.Target, stub.Length).SequenceEqual(stub)).ToArray();
            if (open.Length == 0) return 0;
            var code = NativeWorkbench.N.VirtualAllocEx(hp, 0, 4096, 0x3000, 4);
            var original = open.FirstOrDefault(t => t.Name == Show).Target;
            byte[] stubs = [.. Stub, .. new byte[BehindOffset - Stub.Length], .. Behind, .. BitConverter.GetBytes(original)];
            Check(code != 0 && NativeWorkbench.N.WriteProcessMemory(hp, code, stubs, (nuint)stubs.Length, out _) && NativeWorkbench.N.VirtualProtectEx(hp, code, 4096, 0x20, out _));
            foreach (var (name, rva, _) in open)
            {
                var slot = module.BaseAddress + rva;
                Check(NativeWorkbench.N.VirtualProtectEx(hp, slot, 8, 4, out var old));
                var written = NativeWorkbench.N.WriteProcessMemory(hp, slot, BitConverter.GetBytes((long)code + (name == Show ? BehindOffset : 0)), 8, out _);
                // Slots share pages and the game may still be starting: leave each page as it was.
                Check(NativeWorkbench.N.VirtualProtectEx(hp, slot, 8, old, out _) && written);
            }
            return open.Length;
        }
        finally { NativeWorkbench.N.CloseHandle(hp); }
    }

    // USER32 import slots of a mapped 64-bit image. read returns 8 bytes at an RVA.
    internal static IEnumerable<(string Name, int Rva)> Slots(Func<int, byte[]> read)
    {
        int Int(int rva) => BitConverter.ToInt32(read(rva));
        string Text(int rva)
        {
            var text = new StringBuilder();
            for (; text.Length < 64; rva += 8)
                foreach (var b in read(rva)) { if (b == 0) return text.ToString(); text.Append((char)b); }
            return text.ToString();
        }
        for (var entry = Int(Int(0x3c) + 24 + 120); Int(entry + 12) != 0; entry += 20)
        {
            if (!Text(Int(entry + 12)).Equals("USER32.dll", StringComparison.OrdinalIgnoreCase)) continue;
            int names = Int(entry), slots = Int(entry + 16);
            for (var i = 0; BitConverter.ToInt64(read(names + i * 8)) is not 0 and var name; i++)
                if (name > 0) yield return (Text((int)name + 2), slots + i * 8);
        }
    }
}
