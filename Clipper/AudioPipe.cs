using System.Collections.Concurrent;
using System.IO.Pipes;

namespace Clipper;

/// <summary>
/// Serves an audio source's raw PCM on a named pipe that ffmpeg reads as its audio input,
/// paced to real time so the audio track stays in step with the video.
/// </summary>
internal sealed class AudioPipe : IDisposable
{
    private readonly IAudioSource _source;
    private readonly NamedPipeServerStream _pipe;
    private readonly BlockingCollection<byte[]> _queue = new(boundedCapacity: 2000);
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource _faulted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _connected;
    private volatile bool _disposed;
    private long _captured, _dropped, _written, _filled; // bytes, for the diagnostic line logged on shutdown

    public string PipePath { get; }
    public int SampleRate => _source.SampleRate;
    public int Channels => _source.Channels;
    public string SampleFormat => _source.SampleFormat;
    public string Description => _source.Description;

    /// <summary>Completes when capture can no longer continue (device removed or changed, game exited).</summary>
    public Task Faulted => _faulted.Task;

    public AudioPipe(IAudioSource source)
    {
        _source = source;
        string name = $"clipper-audio-{Environment.ProcessId}-{Guid.NewGuid():N}";
        PipePath = $@"\\.\pipe\{name}";
        _pipe = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 0, 1 << 20);
    }

    public void Start()
    {
        _source.DataAvailable += (buffer, count) =>
        {
            Interlocked.Add(ref _captured, count);
            // Audio captured before ffmpeg connects is dropped so the track starts "now".
            if (!_connected || count == 0) return;
            var chunk = new byte[count];
            Buffer.BlockCopy(buffer, 0, chunk, 0, count);
            // If ffmpeg stalls, drop rather than block the capture thread.
            if (!_queue.TryAdd(chunk)) Interlocked.Add(ref _dropped, count);
        };
        _source.Stopped += () =>
        {
            if (!_disposed) _faulted.TrySetResult();
        };
        _source.Start();
        _ = Task.Run(Pump);
    }

    private async Task Pump()
    {
        try
        {
            await _pipe.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);
            _connected = true;

            // The encoder timestamps audio by counting samples, so the stream must advance at
            // exactly real-time speed or it drifts out of sync with the video. Sources give no
            // data while nothing is playing, so gaps are filled with silence, and if the
            // source's clock runs fast the excess is dropped.
            int bytesPerSecond = _source.BytesPerSecond;
            int blockAlign = _source.BlockAlign;
            var silence = new byte[bytesPerSecond / 10 / blockAlign * blockAlign];
            var clock = System.Diagnostics.Stopwatch.StartNew();
            long sent = 0;

            while (!_cts.IsCancellationRequested)
            {
                bool got = _queue.TryTake(out var chunk, 20, _cts.Token);
                long due = clock.ElapsedMilliseconds * bytesPerSecond / 1000;

                if (got)
                {
                    if (sent - due > bytesPerSecond * 3 / 10)
                    {
                        Interlocked.Add(ref _dropped, chunk!.Length); // more than 300 ms ahead of real time
                        continue;
                    }
                    _pipe.Write(chunk!, 0, chunk!.Length);
                    sent += chunk.Length;
                }
                else if (due - sent > bytesPerSecond * 3 / 10)
                {
                    // More than 300 ms behind: nothing is playing. Catch up to 100 ms behind.
                    long fill = (due - sent - bytesPerSecond / 10) / blockAlign * blockAlign;
                    while (fill > 0)
                    {
                        int n = (int)Math.Min(fill, silence.Length);
                        _pipe.Write(silence, 0, n);
                        sent += n;
                        fill -= n;
                        Interlocked.Add(ref _filled, n);
                    }
                }
                Interlocked.Exchange(ref _written, sent);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
            // ffmpeg closed its end; the recorder notices the process exit on its own.
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Log.Write($"audio ({_source.Description}): captured {_captured / 1024} KB, sent to encoder {_written / 1024} KB, " +
                  $"silence filled {_filled / 1024} KB, dropped {_dropped / 1024} KB, connected={_connected}");
        try { _cts.Cancel(); } catch { /* already disposed */ }
        try { _source.Dispose(); } catch (Exception ex) { Log.Write($"audio cleanup: {ex.Message}"); }
        try { _pipe.Dispose(); } catch { /* already closed */ }
    }
}
