using System.Collections.Concurrent;
using System.IO.Pipes;

namespace Clipper;

/// <summary>
/// Serves an overlay host's frames to ffmpeg as raw BGRA video on a named pipe. The host's
/// pacer is never blocked: frames are queued (a few at most) and written by a separate task,
/// and if ffmpeg is not keeping up the oldest queued frame is dropped.
/// </summary>
internal sealed class OverlayPipe : IDisposable
{
    private const int QueueLimit = 30; // half a second of backlog before anything is dropped

    private readonly OverlayHost _host;
    private readonly NamedPipeServerStream _pipe;
    private readonly BlockingCollection<byte[]> _queue = new();
    private readonly ConcurrentBag<byte[]> _pool = [];
    private readonly CancellationTokenSource _cts = new();
    private readonly Action<byte[]> _onFrame;
    private volatile bool _connected;
    private long _written, _dropped;

    /// <summary>Raised once, with the time (UTC) at which ffmpeg took the first frame: the overlay video's time zero.</summary>
    public event Action<DateTime>? FirstFrameWritten;

    public string PipePath { get; }
    public int Width => _host.Width;
    public int Height => _host.Height;

    public OverlayPipe(OverlayHost host)
    {
        _host = host;
        string name = $"clipper-overlay-{Environment.ProcessId}-{Guid.NewGuid():N}";
        PipePath = $@"\\.\pipe\{name}";
        _pipe = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 0, host.Width * host.Height * 4 * 2);

        _onFrame = frame =>
        {
            // Frames before ffmpeg connects are not part of the video.
            if (!_connected) return;
            if (!_pool.TryTake(out var copy)) copy = new byte[frame.Length];
            Buffer.BlockCopy(frame, 0, copy, 0, frame.Length);
            _queue.Add(copy);
            // Until ffmpeg takes its first frame it is still starting up: keep only the newest
            // frame, so the overlay's time zero is the moment ffmpeg begins reading it.
            int limit = Interlocked.Read(ref _written) == 0 ? 1 : QueueLimit;
            while (_queue.Count > limit && _queue.TryTake(out var old))
            {
                _pool.Add(old);
                if (limit > 1) Interlocked.Increment(ref _dropped); // start-up frames are not losses
            }
        };
        _host.Frame += _onFrame;
        _ = Task.Run(Pump);
    }

    private async Task Pump()
    {
        try
        {
            await _pipe.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);
            _connected = true;
            foreach (var frame in _queue.GetConsumingEnumerable(_cts.Token))
            {
                var emittedAt = DateTime.UtcNow; // this frame was taken from the page just now
                _pipe.Write(frame, 0, frame.Length);
                _pool.Add(frame);
                if (Interlocked.Increment(ref _written) == 1) FirstFrameWritten?.Invoke(emittedAt);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
            // ffmpeg closed its end.
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        _host.Frame -= _onFrame;
        Log.Write($"overlay pipe: {Interlocked.Read(ref _written)} frames sent, {Interlocked.Read(ref _dropped)} dropped, connected={_connected}");
        try { _cts.Cancel(); } catch { /* already disposed */ }
        try { _pipe.Dispose(); } catch { /* already closed */ }
    }
}
