using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Clipper;

/// <summary>
/// "Record separately" mode: keeps the overlay as its own small rolling video next to the game
/// buffer, so it can be put into a clip afterwards. Ordinary codecs cannot store transparency,
/// so each frame is twice as wide as the overlay: colour on the left, transparency (as grey)
/// on the right.
/// </summary>
public sealed class OverlayRecorder : IDisposable
{
    private const int SegmentSeconds = ReplayRecorder.SegmentSeconds;
    private const double PageLatencySeconds = 0.050;

    // Tried in order; one that fails straight away is skipped for the rest of the session.
    private static readonly string[][] Encoders =
    [
        ["-c:v", "h264_nvenc", "-preset", "p4", "-rc", "vbr", "-cq", "20", "-b:v", "0"],
        ["-c:v", "h264_amf", "-rc", "cqp", "-qp_i", "20", "-qp_p", "20"],
        ["-c:v", "libx264", "-preset", "veryfast", "-crf", "18"]
    ];

    private readonly Settings _settings;
    private readonly OverlayHost _host;
    private readonly string _layerId;
    private readonly bool _wholePage;
    private readonly string _bufferDir;
    private readonly SemaphoreSlim _fileLock = new(1, 1);
    private readonly Timer _pruneTimer;
    private readonly List<(int FirstNumber, DateTime FirstFrameUtc)> _runs = [];
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private int _encoderIndex;
    private volatile bool _encoding;

    /// <param name="layerId">Which layer this is; it names the buffer folder and the files saved next to clips.</param>
    /// <param name="wholePage">The host hands out the whole, unturned page; noted in the saved files so crop and turn are applied when blending.</param>
    public OverlayRecorder(Settings settings, OverlayHost host, string layerId, bool wholePage = false)
    {
        _wholePage = wholePage;
        _settings = settings;
        _host = host;
        _layerId = SafeId(layerId);
        _bufferDir = Path.Combine(Settings.AppDataDir, "overlay-buffer", _layerId);
        _pruneTimer = new Timer(_ => Prune(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public void Start()
    {
        if (_loop != null) return;
        Directory.CreateDirectory(_bufferDir);
        ClearBuffer();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _loop = Task.Run(() => RunLoopAsync(ct));
        _pruneTimer.Change(5000, 5000);
    }

    public void Stop()
    {
        if (_loop == null) return;
        _pruneTimer.Change(Timeout.Infinite, Timeout.Infinite);
        _cts!.Cancel();
        try { _loop.Wait(TimeSpan.FromSeconds(6)); }
        catch { /* the loop logs its own failures */ }
        _loop = null;
        _cts.Dispose();
        _cts = null;
    }

    public void Dispose()
    {
        Stop();
        _pruneTimer.Dispose();
        ClearBuffer();
    }

    // ---------------------------------------------------------------- recording

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Write($"overlay recorder: {ex.Message}");
            }
            try { await Task.Delay(2000, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        var ffmpeg = FfmpegLocator.Find(_settings) ?? throw new FileNotFoundException("ffmpeg.exe를 찾을 수 없습니다.");
        // Numbered from the clock like the game's segments, so no file name is ever reused.
        int firstNumber = Math.Max(ListSegments().Select(s => s.Index).DefaultIfEmpty(-1).Max() + 1,
            (int)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() / SegmentSeconds % 1_000_000_000));

        using var pipe = new OverlayPipe(_host);
        // Frame k of this run was emitted k/60 s after the first one, so segment n starts
        // exactly (n - firstNumber) * 2 s after this moment.
        pipe.FirstFrameWritten += utc => { lock (_runs) _runs.Add((firstNumber, utc)); };

        var psi = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardErrorEncoding = Encoding.UTF8
        };
        string fps = OverlayHost.Fps.ToString(CultureInfo.InvariantCulture);
        string gop = (OverlayHost.Fps * SegmentSeconds).ToString(CultureInfo.InvariantCulture);
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "warning", "-nostats",
            "-f", "rawvideo", "-pix_fmt", "bgra", "-video_size", $"{_host.Width}x{_host.Height}", "-framerate", fps, "-i", pipe.PipePath,
            // colour | transparency, side by side
            "-filter_complex", "[0:v]split[c][a];[c]format=bgr24[c2];[a]alphaextract,format=bgr24[m];[c2][m]hstack,format=yuv420p[v]",
            "-map", "[v]"
        };
        args.AddRange(Encoders[_encoderIndex]);
        args.AddRange(
        [
            "-g", gop, "-force_key_frames", $"expr:gte(t,n_forced*{SegmentSeconds})",
            "-f", "segment", "-segment_time", SegmentSeconds.ToString(CultureInfo.InvariantCulture),
            "-segment_format", "matroska", "-reset_timestamps", "1",
            "-segment_start_number", firstNumber.ToString(CultureInfo.InvariantCulture),
            Path.Combine(_bufferDir, "ovl_%d.mkv")
        ]);
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg를 시작할 수 없습니다.");
        ChildProcessJob.Add(proc);
        var started = Stopwatch.StartNew();
        var tail = new Queue<string>();
        var stderrTask = Task.Run(async () =>
        {
            while (await proc.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                lock (tail)
                {
                    tail.Enqueue(line);
                    if (tail.Count > 6) tail.Dequeue();
                }
            }
        });

        _encoding = true;
        try
        {
            var exitTask = proc.WaitForExitAsync(CancellationToken.None);
            var done = await Task.WhenAny(exitTask, Task.Delay(Timeout.Infinite, ct)).ConfigureAwait(false);
            if (done != exitTask)
            {
                try
                {
                    proc.StandardInput.Write("q");
                    proc.StandardInput.Flush();
                }
                catch { /* already gone */ }
                if (await Task.WhenAny(exitTask, Task.Delay(3000)).ConfigureAwait(false) != exitTask)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
                    await exitTask.ConfigureAwait(false);
                }
            }
            await stderrTask.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            // An encoder that dies within seconds is not usable on this machine: try the next.
            if (started.Elapsed.TotalSeconds < 5 && _encoderIndex < Encoders.Length - 1) _encoderIndex++;
            string detail;
            lock (tail) detail = string.Join(" | ", tail);
            throw new InvalidOperationException($"ffmpeg ended (code {proc.ExitCode}): {detail}");
        }
        finally
        {
            _encoding = false;
        }
    }

    // ---------------------------------------------------------------- export

    /// <summary>
    /// Writes "&lt;clip&gt;.overlay.mkv": the overlay footage covering a clip that starts at
    /// <paramref name="clipStartUtc"/> and lasts <paramref name="seconds"/>. Its title records
    /// how far into the file the clip begins. Returns the path, or null when the buffer has
    /// nothing for that stretch of time.
    /// </summary>
    public async Task<string?> ExportAsync(string clipPath, DateTime clipStartUtc, double seconds)
    {
        await _fileLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var clipEnd = clipStartUtc.AddSeconds(seconds);

            // The segment holding the clip's last moments may still be open: wait for the next one to begin.
            var deadline = DateTime.UtcNow.AddSeconds(SegmentSeconds * 2 + 1);
            while (_encoding && DateTime.UtcNow < deadline)
            {
                var newest = ListSegments().LastOrDefault();
                if (newest == null || StartOf(newest) is not { } newestStart || newestStart >= clipEnd) break;
                await Task.Delay(100).ConfigureAwait(false);
            }

            var all = ListSegments();
            var chosen = new List<(Segment Segment, DateTime Start)>();
            for (int i = 0; i < all.Count; i++)
            {
                if (StartOf(all[i]) is not { } start) continue;
                bool complete = i < all.Count - 1 || !_encoding;
                if (complete && start < clipEnd && start.AddSeconds(SegmentSeconds) > clipStartUtc) chosen.Add((all[i], start));
            }
            // Only an unbroken run is usable: a gap would shift everything after it.
            for (int i = 1; i < chosen.Count; i++)
            {
                if (chosen[i].Segment.Index != chosen[i - 1].Segment.Index + 1)
                {
                    chosen = chosen.GetRange(0, i);
                    break;
                }
            }
            if (chosen.Count == 0) return null;

            var ffmpeg = FfmpegLocator.Find(_settings) ?? throw new FileNotFoundException("ffmpeg.exe를 찾을 수 없습니다.");
            string output = PathFor(clipPath, _layerId);
            string listPath = Path.Combine(_bufferDir, "concat.txt");
            var list = new StringBuilder();
            foreach (var (segment, _) in chosen)
                list.Append("file '").Append(segment.Path.Replace('\\', '/').Replace("'", @"'\''")).Append("'\n")
                    .Append("duration ").Append(SegmentSeconds.ToString(CultureInfo.InvariantCulture)).Append('\n'); // exact length: no gap at the joins
            await File.WriteAllTextAsync(listPath, list.ToString(), new UTF8Encoding(false)).ConfigureAwait(false);

            // A page change takes about 50 ms to come out of the browser as a frame (measured: the
            // overlay trailed the screen by 33-67 ms), so the overlay is read that much further in.
            double offset = (clipStartUtc - chosen[0].Start).TotalSeconds + PageLatencySeconds; // negative if the overlay begins after the clip does
            string title = string.Create(CultureInfo.InvariantCulture, $"clipper-overlay offset={offset:0.000} width={_host.Width} height={_host.Height} layer={_layerId} full={(_wholePage ? 1 : 0)}");

            var psi = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (var arg in new[]
                     {
                         "-hide_banner", "-loglevel", "error", "-y", "-f", "concat", "-safe", "0", "-i", listPath,
                         "-c", "copy", "-metadata", $"title={title}", output
                     })
                psi.ArgumentList.Add(arg);
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg를 시작할 수 없습니다.");
            string err = await proc.StandardError.ReadToEndAsync().ConfigureAwait(false);
            await proc.WaitForExitAsync().ConfigureAwait(false);
            if (proc.ExitCode != 0 || !File.Exists(output))
            {
                Log.Write($"overlay export failed: {err.Split('\n').FirstOrDefault()?.Trim()}");
                return null;
            }
            Log.Write($"overlay saved for {Path.GetFileName(clipPath)} ({chosen.Count} segments, offset {offset:0.000}s)");
            return output;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    private const string Marker = ".overlay.";

    private static string SafeId(string id)
    {
        string kept = new(id.Where(char.IsAsciiLetterOrDigit).Take(16).ToArray());
        return kept.Length > 0 ? kept : "layer";
    }

    /// <summary>Where a layer's footage for a clip is kept: "&lt;clip&gt;.overlay.&lt;layer&gt;.mkv".</summary>
    public static string PathFor(string clipPath, string layerId) => Path.ChangeExtension(clipPath, $"{Marker}{SafeId(layerId)}.mkv");

    /// <summary>
    /// The overlay footage saved for a clip, with the id of the layer each file belongs to.
    /// A file from before layers existed ("&lt;clip&gt;.overlay.mkv") has no id (null).
    /// </summary>
    public static List<(string Path, string? LayerId)> FilesFor(string clipPath)
    {
        var result = new List<(string, string?)>();
        string old = Path.ChangeExtension(clipPath, ".overlay.mkv");
        if (File.Exists(old)) result.Add((old, null));
        string? dir = Path.GetDirectoryName(clipPath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return result;
        string prefix = Path.GetFileNameWithoutExtension(clipPath) + Marker;
        foreach (var file in Directory.EnumerateFiles(dir, "*.mkv"))
        {
            string name = Path.GetFileName(file);
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || name.Length <= prefix.Length + 4) continue;
            string id = name[prefix.Length..^4];
            if (id.Length > 0 && id.All(char.IsAsciiLetterOrDigit)) result.Add((file, id));
        }
        return result;
    }

    // ---------------------------------------------------------------- buffer housekeeping

    private sealed record Segment(int Index, string Path);

    private DateTime? StartOf(Segment segment)
    {
        lock (_runs)
        {
            for (int i = _runs.Count - 1; i >= 0; i--)
            {
                if (_runs[i].FirstNumber <= segment.Index)
                    return _runs[i].FirstFrameUtc.AddSeconds((segment.Index - _runs[i].FirstNumber) * (double)SegmentSeconds);
            }
        }
        return null;
    }

    private List<Segment> ListSegments()
    {
        var result = new List<Segment>();
        if (!Directory.Exists(_bufferDir)) return result;
        foreach (var file in Directory.EnumerateFiles(_bufferDir, "ovl_*.mkv"))
        {
            if (int.TryParse(Path.GetFileNameWithoutExtension(file).AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out int index))
                result.Add(new Segment(index, file));
        }
        result.Sort((x, y) => x.Index.CompareTo(y.Index));
        return result;
    }

    private void Prune()
    {
        if (!_fileLock.Wait(0)) return; // never delete while an export is reading these files
        try
        {
            int keepSeconds = Math.Max(_settings.BufferSeconds, _settings.ClipSeconds + 10);
            int keep = keepSeconds / SegmentSeconds + 3;
            var segments = ListSegments();
            foreach (var s in segments.Take(Math.Max(0, segments.Count - keep)))
            {
                try { File.Delete(s.Path); }
                catch { /* retried on the next tick */ }
            }
        }
        finally
        {
            _fileLock.Release();
        }
    }

    private void ClearBuffer()
    {
        if (!Directory.Exists(_bufferDir)) return;
        foreach (var file in Directory.EnumerateFiles(_bufferDir))
        {
            try { File.Delete(file); }
            catch { /* leftover files are pruned later */ }
        }
    }
}
