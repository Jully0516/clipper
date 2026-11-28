using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace Clipper;

/// <summary>Somewhere raw PCM audio comes from.</summary>
internal interface IAudioSource : IDisposable
{
    int SampleRate { get; }
    int Channels { get; }
    int BytesPerSecond { get; }
    int BlockAlign { get; }

    /// <summary>ffmpeg raw-audio format name, e.g. "f32le" or "s16le".</summary>
    string SampleFormat { get; }

    /// <summary>Short text for the status line and the log.</summary>
    string Description { get; }

    /// <summary>Buffer (reused between calls) and the number of valid bytes in it.</summary>
    event Action<byte[], int>? DataAvailable;

    /// <summary>Raised when the source ends on its own (device changed, process exited).</summary>
    event Action? Stopped;

    void Start();
}

/// <summary>Everything the default playback device is playing (WASAPI loopback).</summary>
internal sealed class DeviceLoopbackSource : IAudioSource
{
    private static readonly Guid IeeeFloatSubFormat = new("00000003-0000-0010-8000-00aa00389b71");

    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly MMDevice _device;
    private readonly WasapiLoopbackCapture _capture;
    private readonly WasapiOut? _silence;
    private readonly DeviceWatcher _watcher;
    private volatile bool _disposed;

    public int SampleRate => _capture.WaveFormat.SampleRate;
    public int Channels => _capture.WaveFormat.Channels;
    public int BytesPerSecond => _capture.WaveFormat.AverageBytesPerSecond;
    public int BlockAlign => _capture.WaveFormat.BlockAlign;
    public string SampleFormat { get; }
    public string Description => "PC 전체 소리";

    public event Action<byte[], int>? DataAvailable;
    public event Action? Stopped;

    public DeviceLoopbackSource()
    {
        _device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        _capture = new WasapiLoopbackCapture(_device);

        var format = _capture.WaveFormat;
        bool isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat
                       || (format is WaveFormatExtensible ext && ext.SubFormat == IeeeFloatSubFormat);
        SampleFormat = isFloat
            ? "f32le"
            : format.BitsPerSample switch
            {
                16 => "s16le",
                24 => "s24le",
                32 => "s32le",
                _ => throw new NotSupportedException($"Unsupported audio format: {format}")
            };

        // Keeps the device's audio engine running so loopback starts delivering promptly.
        try
        {
            _silence = new WasapiOut(_device, AudioClientShareMode.Shared, true, 200);
            _silence.Init(new SilenceProvider(format));
            _silence.Play();
        }
        catch (Exception ex)
        {
            Log.Write($"silence keep-alive unavailable: {ex.Message}");
            _silence = null;
        }

        _watcher = new DeviceWatcher(() => { if (!_disposed) Stopped?.Invoke(); });
        _enumerator.RegisterEndpointNotificationCallback(_watcher);
    }

    public void Start()
    {
        _capture.DataAvailable += (_, e) => DataAvailable?.Invoke(e.Buffer, e.BytesRecorded);
        _capture.RecordingStopped += (_, e) =>
        {
            if (_disposed) return;
            if (e.Exception != null) Log.Write($"audio capture stopped: {e.Exception.Message}");
            Stopped?.Invoke();
        };
        _capture.StartRecording();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Try(() => _enumerator.UnregisterEndpointNotificationCallback(_watcher));
        Try(_capture.StopRecording);
        Try(() => _silence?.Stop());
        Try(() => _silence?.Dispose());
        Try(_capture.Dispose);
        Try(_device.Dispose);
        Try(_enumerator.Dispose);
    }

    private static void Try(Action action)
    {
        try { action(); }
        catch (Exception ex) { Log.Write($"audio cleanup: {ex.Message}"); }
    }

    /// <summary>Signals when the user switches the default playback device (e.g. speakers to headset).</summary>
    private sealed class DeviceWatcher(Action onDefaultChanged) : IMMNotificationClient
    {
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (flow == DataFlow.Render && role == Role.Multimedia) onDefaultChanged();
        }

        public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
        public void OnDeviceAdded(string pwstrDeviceId) { }
        public void OnDeviceRemoved(string deviceId) { }
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
    }
}

/// <summary>
/// Only the sound one process (and its children) makes, whichever device it plays on. Uses
/// Windows' process-loopback capture (Windows 10 2004 and later), the same OS feature OBS's
/// "Application Audio Capture" uses. It reads the audio engine's copy of the stream: nothing
/// is opened, read or injected in the target process.
/// </summary>
internal sealed class ProcessLoopbackSource : IAudioSource
{
    private const int Rate = 48000, ChannelCount = 2, Bits = 16;

    private readonly int _processId;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private Exception? _startError;
    private volatile bool _started, _stop;

    public int SampleRate => Rate;
    public int Channels => ChannelCount;
    public int BlockAlign => ChannelCount * Bits / 8;
    public int BytesPerSecond => Rate * BlockAlign;
    public string SampleFormat => "s16le";
    public string Description { get; }

    public event Action<byte[], int>? DataAvailable;
    public event Action? Stopped;

    /// <summary>Throws if process-loopback capture cannot be set up (old Windows, process gone).</summary>
    public ProcessLoopbackSource(int processId, string description = "게임 소리만")
    {
        Description = description;
        _processId = processId;
        _thread = new Thread(Run) { IsBackground = true, Name = "process-audio" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();

        if (!_ready.Wait(TimeSpan.FromSeconds(8))) _startError = new TimeoutException("process audio capture did not start");
        if (_startError != null)
        {
            _stop = true;
            throw _startError;
        }
    }

    public void Start() => _started = true;

    private void Run()
    {
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        IntPtr format = IntPtr.Zero;
        bool running = false;
        try
        {
            client = Activate(_processId);

            var wave = new WAVEFORMATEX
            {
                wFormatTag = 1, // PCM
                nChannels = ChannelCount,
                nSamplesPerSec = Rate,
                wBitsPerSample = Bits,
                nBlockAlign = (ushort)BlockAlign,
                nAvgBytesPerSec = (uint)BytesPerSecond,
                cbSize = 0
            };
            format = Marshal.AllocHGlobal(Marshal.SizeOf<WAVEFORMATEX>());
            Marshal.StructureToPtr(wave, format, false);

            const uint Loopback = 0x00020000, EventCallback = 0x00040000, AutoConvertPcm = 0x80000000, SrcDefaultQuality = 0x08000000;
            client.Initialize(0 /* shared */, Loopback | EventCallback | AutoConvertPcm | SrcDefaultQuality, 200_000, 0, format, IntPtr.Zero);

            using var dataReady = new AutoResetEvent(false);
            client.SetEventHandle(dataReady.SafeWaitHandle.DangerousGetHandle());

            var captureId = typeof(IAudioCaptureClient).GUID;
            client.GetService(ref captureId, out object service);
            capture = (IAudioCaptureClient)service;

            client.Start();
            running = true;
            _ready.Set();

            var buffer = new byte[BytesPerSecond / 5];
            var lastAliveCheck = Stopwatch.StartNew();
            while (!_stop)
            {
                dataReady.WaitOne(100);

                while (!_stop)
                {
                    capture.GetNextPacketSize(out uint packetFrames);
                    if (packetFrames == 0) break;

                    capture.GetBuffer(out IntPtr data, out uint frames, out uint flags, out _, out _);
                    int bytes = (int)frames * BlockAlign;
                    if (bytes > buffer.Length) buffer = new byte[bytes];
                    const uint Silent = 0x2;
                    if ((flags & Silent) != 0) Array.Clear(buffer, 0, bytes);
                    else Marshal.Copy(data, buffer, 0, bytes);
                    capture.ReleaseBuffer(frames);

                    if (_started && bytes > 0) DataAvailable?.Invoke(buffer, bytes);
                }

                // The stream simply goes quiet when the game closes, so check for that ourselves.
                if (lastAliveCheck.ElapsedMilliseconds > 1000)
                {
                    lastAliveCheck.Restart();
                    if (!IsAlive(_processId)) break;
                }
            }
        }
        catch (Exception ex)
        {
            if (!_ready.IsSet) _startError = ex;
            else Log.Write($"process audio capture failed: {ex.Message}");
        }
        finally
        {
            try { if (running) client!.Stop(); } catch { /* shutting down */ }
            if (capture != null) Marshal.ReleaseComObject(capture);
            if (client != null) Marshal.ReleaseComObject(client);
            if (format != IntPtr.Zero) Marshal.FreeHGlobal(format);
            bool endedByItself = !_stop && _ready.IsSet;
            _ready.Set();
            if (endedByItself) Stopped?.Invoke();
        }
    }

    private static bool IsAlive(int processId)
    {
        try
        {
            using var p = Process.GetProcessById(processId);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        _stop = true;
        if (Thread.CurrentThread != _thread) _thread.Join(TimeSpan.FromSeconds(2));
    }

    // ---------------------------------------------------------------- activation

    private static IAudioClient Activate(int processId)
    {
        var parameters = new AUDIOCLIENT_ACTIVATION_PARAMS
        {
            ActivationType = 1,       // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
            TargetProcessId = (uint)processId,
            ProcessLoopbackMode = 0   // include the target process tree
        };
        int size = Marshal.SizeOf<AUDIOCLIENT_ACTIVATION_PARAMS>();
        IntPtr blob = Marshal.AllocHGlobal(size);
        IntPtr variant = Marshal.AllocHGlobal(Marshal.SizeOf<PROPVARIANT_BLOB>());
        try
        {
            Marshal.StructureToPtr(parameters, blob, false);
            Marshal.StructureToPtr(new PROPVARIANT_BLOB { vt = 65 /* VT_BLOB */, cbSize = (uint)size, pBlobData = blob }, variant, false);

            var handler = new CompletionHandler();
            var clientId = typeof(IAudioClient).GUID;
            Marshal.ThrowExceptionForHR(ActivateAudioInterfaceAsync(@"VAD\Process_Loopback", ref clientId, variant, handler, out var operation));

            if (!handler.Done.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("audio activation timed out");
            operation.GetActivateResult(out int result, out object activated);
            Marshal.ThrowExceptionForHR(result);
            return (IAudioClient)activated;
        }
        finally
        {
            Marshal.FreeHGlobal(variant);
            Marshal.FreeHGlobal(blob);
        }
    }

    private sealed class CompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public ManualResetEventSlim Done { get; } = new();
        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation) => Done.Set();
    }

    // ---------------------------------------------------------------- Windows interop

    [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = true)]
    private static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        ref Guid riid,
        IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation operation);

    [StructLayout(LayoutKind.Sequential)]
    private struct AUDIOCLIENT_ACTIVATION_PARAMS
    {
        public int ActivationType;
        public uint TargetProcessId;
        public int ProcessLoopbackMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT_BLOB
    {
        public ushort vt;
        public ushort reserved1, reserved2, reserved3;
        public uint cbSize;
        public IntPtr pBlobData;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation);
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        void GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
    }

    /// <summary>Marker: the completion handler may be called on any thread.</summary>
    [ComImport, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgileObject
    {
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        void Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr audioSessionGuid);
        void GetBufferSize(out uint bufferFrames);
        void GetStreamLatency(out long latency);
        void GetCurrentPadding(out uint paddingFrames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);
        void GetMixFormat(out IntPtr deviceFormat);
        void GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(IntPtr eventHandle);
        void GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        void GetBuffer(out IntPtr data, out uint framesToRead, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        void ReleaseBuffer(uint framesRead);
        void GetNextPacketSize(out uint framesInNextPacket);
    }
}

/// <summary>
/// One source with others mixed into it. The first source sets the pace (a game plays all the
/// time); the others (a layer's video, which plays now and then) are added to it as they come.
/// While the first is silent the others pass through on their own. All must be 48 kHz 16-bit stereo.
/// </summary>
internal sealed class MixedSource : IAudioSource
{
    private readonly IAudioSource _main;
    private readonly Extra[] _extras;
    private readonly Timer _timer;
    private readonly object _gate = new();
    private byte[] _mix = new byte[19200];
    private long _mainHeardAt = long.MinValue / 2; // Environment.TickCount64
    private volatile bool _disposed;

    /// <summary>What has come from one added source and is waiting to be mixed in.</summary>
    private sealed class Extra(IAudioSource source)
    {
        public readonly IAudioSource Source = source;
        public byte[] Waiting = new byte[192000];
        public int Count;
        public bool Flowing; // enough has gathered to play without gaps
    }

    public int SampleRate => _main.SampleRate;
    public int Channels => _main.Channels;
    public int BytesPerSecond => _main.BytesPerSecond;
    public int BlockAlign => _main.BlockAlign;
    public string SampleFormat => _main.SampleFormat;
    public string Description { get; }

    public event Action<byte[], int>? DataAvailable;
    public event Action? Stopped;

    public MixedSource(IAudioSource main, IReadOnlyList<IAudioSource> extras, string description)
    {
        foreach (var source in extras.Prepend(main))
        {
            if (source.SampleFormat != "s16le" || source.SampleRate != 48000 || source.Channels != 2)
                throw new NotSupportedException("mixing needs 48 kHz 16-bit stereo sources");
        }
        _main = main;
        _extras = extras.Select(e => new Extra(e)).ToArray();
        Description = description;
        _timer = new Timer(_ => PassExtrasAlone(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public void Start()
    {
        _main.DataAvailable += OnMain;
        _main.Stopped += () => Stopped?.Invoke();
        foreach (var extra in _extras)
        {
            extra.Source.DataAvailable += (buffer, count) => OnExtra(extra, buffer, count);
            // An added source ending (the layers' browser closed) is not a reason to restart the recording.
            extra.Source.Stopped += () => Log.Write($"audio: {extra.Source.Description} ended; recording goes on without it");
            extra.Source.Start();
        }
        _main.Start();
        _timer.Change(10, 10);
    }

    private void OnExtra(Extra extra, byte[] buffer, int count)
    {
        lock (_gate)
        {
            // More than a second waiting means nothing is taking it: keep only the newest.
            if (extra.Count + count > extra.Waiting.Length)
            {
                int drop = Math.Min(extra.Count, (extra.Count + count - extra.Waiting.Length + 3) / 4 * 4);
                Buffer.BlockCopy(extra.Waiting, drop, extra.Waiting, 0, extra.Count - drop);
                extra.Count -= drop;
            }
            count = Math.Min(count, extra.Waiting.Length - extra.Count);
            Buffer.BlockCopy(buffer, 0, extra.Waiting, extra.Count, count);
            extra.Count += count;
            // About 30 ms gathered before it starts, so the uneven arrival of its packets leaves no gaps.
            if (!extra.Flowing && extra.Count >= BytesPerSecond * 3 / 100) extra.Flowing = true;
        }
    }

    private void OnMain(byte[] buffer, int count)
    {
        lock (_gate)
        {
            _mainHeardAt = Environment.TickCount64;
            if (_mix.Length < count) _mix = new byte[count];
            Buffer.BlockCopy(buffer, 0, _mix, 0, count);
            foreach (var extra in _extras) AddInto(extra, _mix, count);
            DataAvailable?.Invoke(_mix, count);
        }
    }

    /// <summary>With the first source silent (it sends nothing then), what the others have goes out on its own.</summary>
    private void PassExtrasAlone()
    {
        if (_disposed) return;
        lock (_gate)
        {
            if (Environment.TickCount64 - _mainHeardAt < 60) return;
            int count = 0;
            foreach (var extra in _extras)
                if (extra.Flowing) count = Math.Max(count, extra.Count);
            count = Math.Min(count, _mix.Length) / 4 * 4;
            if (count == 0) return;
            Array.Clear(_mix, 0, count);
            foreach (var extra in _extras) AddInto(extra, _mix, count);
            DataAvailable?.Invoke(_mix, count);
        }
    }

    /// <summary>Adds up to <paramref name="count"/> bytes of an added source's waiting sound into the mix, sample by sample, without wrapping.</summary>
    private static void AddInto(Extra extra, byte[] mix, int count)
    {
        if (!extra.Flowing) return;
        int take = Math.Min(count, extra.Count) / 2 * 2;
        var into = MemoryMarshal.Cast<byte, short>(mix.AsSpan(0, take));
        var from = MemoryMarshal.Cast<byte, short>(extra.Waiting.AsSpan(0, take));
        for (int i = 0; i < into.Length; i++) into[i] = (short)Math.Clamp(into[i] + from[i], short.MinValue, short.MaxValue);
        Buffer.BlockCopy(extra.Waiting, take, extra.Waiting, 0, extra.Count - take);
        extra.Count -= take;
        if (extra.Count == 0) extra.Flowing = false; // ran dry: gather again before the next sound
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Dispose();
        foreach (var extra in _extras)
        {
            try { extra.Source.Dispose(); } catch (Exception ex) { Log.Write($"audio cleanup: {ex.Message}"); }
        }
        _main.Dispose();
    }
}
