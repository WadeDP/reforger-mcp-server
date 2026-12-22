using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ReforgerMcp;

public sealed partial class WindowCapture
{
    private readonly HashSet<int> recording = [];

    public async Task<object> Audio(string windowId, int seconds, CancellationToken token)
    {
        if (seconds is < 1 or > 30) throw new ArgumentException("seconds must be 1-30.");
        Selection target;
        lock (gate)
        {
            target = selections.GetValueOrDefault(windowId) ?? throw new ArgumentException("Select a window from capture_windows.");
            Validate(target);
            if (recording.Count >= 4 || !recording.Add(target.ProcessId))
                throw new InvalidOperationException("Audio capture busy for this process or four recordings active.");
        }
        try
        {
            using var process = Process.GetProcessById(target.ProcessId);
            _ = process.Handle; // Keep the process identity pinned throughout activation.
            Validate(target);
            var result = await ProcessAudio.Record(target.ProcessId, seconds, token);
            Validate(target);
            var path = Path.Combine(configuration.DataDirectory, "audio", $"{Guid.NewGuid():N}.wav");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, result.Wave, token);
            return new { path, target.ProcessId, result.Start, result.Discontinuities, result.Packets,
                sampleRate = ProcessAudio.Rate, channels = 2, intervalMs = 100, levels = result.Levels };
        }
        finally { lock (gate) recording.Remove(target.ProcessId); }
    }
}

// WASAPI virtual endpoint. Never substitute a default render or capture device.
internal static class ProcessAudio
{
    internal const int Rate = 48000;
    internal record Level(double Rms, double Peak);
    internal record Recording(byte[] Wave, DateTimeOffset Start, int Discontinuities, int Packets, Level[] Levels);

    internal static async Task<Recording> Record(int pid, int seconds, CancellationToken token)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348) || !Environment.Is64BitProcess)
            throw new PlatformNotSupportedException("Process loopback needs Windows build 20348+ and x64.");
        token.ThrowIfCancellationRequested();
        var completion = new Completion();
        var activation = Marshal.AllocHGlobal(12);
        try
        {
            Marshal.Copy(new[] { 1, pid, 0 }, 0, activation, 3); // PROCESS_LOOPBACK, INCLUDE_TARGET_PROCESS_TREE
            var prop = new Blob { Type = 65, Size = 12, Data = activation };
            var iid = typeof(IClient).GUID;
            Marshal.ThrowExceptionForHR(ActivateAudioInterfaceAsync(@"VAD\Process_Loopback", ref iid, ref prop, completion, out var operation));
            try
            {
                var client = await completion.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                return await Task.Run(() => Read(client, seconds, token));
            }
            finally { Marshal.ReleaseComObject(operation); }
        }
        finally { Marshal.FreeHGlobal(activation); }
    }

    private static Recording Read(IClient client, int seconds, CancellationToken token)
    {
        using var signal = new AutoResetEvent(false);
        try
        {
            var format = new Format { Tag = 1, Channels = 2, Rate = Rate, Bytes = Rate * 4, Align = 4, Bits = 16 };
            client.Initialize(0, 0x60000, 200000, 0, ref format, 0);
            client.SetEventHandle(signal.SafeWaitHandle.DangerousGetHandle());
            var iid = typeof(IPackets).GUID;
            client.GetService(ref iid, out var packets);
            try
            {
                byte[] pcm = new byte[Rate * seconds * 4];
                int lost = 0, count = 0;
                token.ThrowIfCancellationRequested();
                var start = DateTimeOffset.UtcNow;
                var timer = Stopwatch.StartNew();
                var origin = (ulong)(Stopwatch.GetTimestamp() * (10000000.0 / Stopwatch.Frequency));
                client.Start();
                try
                {
                    while (timer.Elapsed.TotalSeconds < seconds + 0.05)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!signal.WaitOne(30)) continue;
                        while (packets.GetNextPacketSize() > 0)
                        {
                            packets.GetBuffer(out var data, out var frames, out var flags, out _, out var qpc);
                            try
                            {
                                if ((flags & 4) != 0) throw new InvalidOperationException("Invalid WASAPI timestamp.");
                                if ((flags & 1) != 0 && count > 0) lost++;
                                count++;
                                // Preserve initial silence and gaps between render streams.
                                int offset = (int)Math.Round(((long)qpc - (long)origin) * (Rate / 10000000.0));
                                int skip = Math.Max(0, -offset);
                                int length = Math.Min((int)frames - skip, pcm.Length / 4 - Math.Max(0, offset));
                                if (length > 0 && (flags & 2) == 0)
                                    Marshal.Copy(data + skip * 4, pcm, Math.Max(0, offset) * 4, length * 4);
                            }
                            finally { packets.ReleaseBuffer(frames); }
                        }
                    }
                }
                finally { client.Stop(); }
                return new(Wav(pcm), start, lost, count, Analyze(pcm));
            }
            finally { Marshal.ReleaseComObject(packets); }
        }
        finally { Marshal.ReleaseComObject(client); }
    }

    internal static Level[] Analyze(byte[] pcm)
    {
        var samples = MemoryMarshal.Cast<byte, short>(pcm);
        const int width = Rate * 2 / 10;
        var levels = new Level[samples.Length / width];
        for (int i = 0; i < levels.Length; i++)
        {
            double energy = 0, peak = 0;
            foreach (short sample in samples.Slice(i * width, width))
            {
                var value = sample / 32768.0;
                energy += value * value;
                peak = Math.Max(peak, Math.Abs(value));
            }
            levels[i] = new(Math.Round(Math.Sqrt(energy / width), 7), peak);
        }
        return levels;
    }

    internal static byte[] Wav(byte[] pcm)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8); writer.Write(36 + pcm.Length); writer.Write("WAVEfmt "u8);
        writer.Write(16); writer.Write((short)1); writer.Write((short)2); writer.Write(Rate);
        writer.Write(Rate * 4); writer.Write((short)4); writer.Write((short)16);
        writer.Write("data"u8); writer.Write(pcm.Length); writer.Write(pcm);
        return stream.ToArray();
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct Format
    {
        public ushort Tag, Channels;
        public int Rate, Bytes;
        public ushort Align, Bits, Extra;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct Blob
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public int Size;
        [FieldOffset(16)] public nint Data;
    }

    [DllImport("Mmdevapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int ActivateAudioInterfaceAsync(string path, ref Guid iid, ref Blob parameters,
        ICompletion handler, out IOperation operation);

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IOperation
    {
        void GetActivateResult(out int hr, [MarshalAs(UnmanagedType.IUnknown)] out object result);
    }

    [ComVisible(true), Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface ICompletion { void ActivateCompleted(IOperation operation); }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class Completion : ICompletion
    {
        internal readonly TaskCompletionSource<IClient> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void ActivateCompleted(IOperation operation)
        {
            try
            {
                operation.GetActivateResult(out var hr, out var result);
                Marshal.ThrowExceptionForHR(hr);
                Ready.TrySetResult((IClient)result);
            }
            catch (Exception ex) { Ready.TrySetException(ex); }
        }
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IClient
    {
        void Initialize(int mode, uint flags, long duration, long period, ref Format format, nint session);
        void GetBufferSize();
        void GetStreamLatency();
        void GetCurrentPadding();
        void IsFormatSupported();
        void GetMixFormat();
        void GetDevicePeriod();
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(nint handle);
        void GetService(ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IPackets packets);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPackets
    {
        void GetBuffer(out nint data, out uint frames, out uint flags, out ulong position, out ulong timestamp);
        void ReleaseBuffer(uint frames);
        uint GetNextPacketSize();
    }
}
