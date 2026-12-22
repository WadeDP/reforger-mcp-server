using System.Runtime.InteropServices;
using ReforgerMcp;

internal static class AudioChecks
{
    [DllImport("winmm.dll", EntryPoint = "PlaySoundW")]
    private static extern bool PlaySound(byte[] wave, nint module, uint flags);

    private static byte[] Tone()
    {
        short[] samples = new short[ProcessAudio.Rate];
        for (int i = 0; i < samples.Length; i += 2)
            samples[i] = samples[i+1] = (short)(1600 * Math.Sin(i * Math.PI * 600 / ProcessAudio.Rate));
        return MemoryMarshal.AsBytes(samples.AsSpan()).ToArray();
    }

    internal static void Run()
    {
        var pcm = Tone();
        var wave = ProcessAudio.Wav(pcm);
        if (wave.Length != pcm.Length + 44 || !wave.AsSpan(44).SequenceEqual(pcm) ||
            ProcessAudio.Analyze(pcm) is not { Length: 5 } levels ||
            levels.Any(l => l.Rms is < 0.034 or > 0.035 || l.Peak is < 0.048 or > 0.049) ||
            ProcessAudio.Analyze(new byte[19200]).Single().Peak != 0)
            throw new Exception("WAV or meter mismatch.");
    }

    // Integration exercise of the same configured target binding and disk output as capture_audio.
    internal static async Task Configured(string config, int pid, int seconds)
    {
        using var capture = new WindowCapture(Configuration.Load(config));
        var tools = new CaptureTools(capture);
        var windows = System.Text.Json.JsonSerializer.SerializeToElement(tools.Windows(), Configuration.Json);
        var target = windows.GetProperty("windows").EnumerateArray().First(w =>
            w.GetProperty("processId").GetInt32() == pid && !w.GetProperty("minimized").GetBoolean());
        var result = await tools.Audio(target.GetProperty("windowId").GetString()!, seconds);
        var json = System.Text.Json.JsonSerializer.SerializeToElement(result, Configuration.Json);
        var file = json.GetProperty("path").GetString()!;
        if (new FileInfo(file).Length != seconds * ProcessAudio.Rate * 4 + 44 ||
            json.GetProperty("levels").GetArrayLength() != seconds * 10) throw new Exception("Unexpected recording length.");
        Console.WriteLine($"{file} {json.GetProperty("start")} packets={json.GetProperty("packets")} discontinuities={json.GetProperty("discontinuities")}");
    }

    internal static async Task Live()
    {
        var recording = ProcessAudio.Record(Environment.ProcessId, 3, CancellationToken.None);
        await Task.Delay(1000);
        if (!PlaySound(ProcessAudio.Wav(Tone()), 0, 6)) throw new Exception("Test sound failed.");
        var audio = await recording;
        Console.WriteLine($"Packets {audio.Packets}, discontinuities {audio.Discontinuities}, RMS {string.Join(' ', audio.Levels.Select(l => l.Rms))}");
        if (audio.Levels.Count(l => l.Peak > 0.0001) is < 4 or > 9 || audio.Levels[^1].Peak > 0.0001)
            throw new Exception("Expected isolated half-second tone followed by silence.");
    }
}
