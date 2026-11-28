using System.Diagnostics;
using System.Globalization;
using System.Text;

using WF = System.Windows.Forms;

namespace Clipper;

/// <summary>
/// Keeps a rolling buffer of the screen on disk as short MPEG-TS segments (written by a
/// long-running ffmpeg process) and stitches the most recent ones into an MP4 on demand.
/// Capture uses the Desktop Duplication API, so nothing is injected into the game.
/// </summary>
public sealed class ReplayRecorder : IDisposable
{
    public const int SegmentSeconds = 2;

    private readonly Settings _settings;
    private readonly string _bufferDir;
    private readonly SemaphoreSlim _fileLock = new(1, 1);
    private readonly Timer _pruneTimer;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private readonly object _lifecycle = new();
    private string _idleText = "중지됨";
    private volatile bool _encoding;
    private string? _encoder;       // nvenc | amf | x264
    private string _codec = "h264"; // av1 | hevc | h264 actually in use (after fallback)

    public event Action<string>? StatusChanged;

    /// <summary>Raised after a clip is written: its path, when it starts (UTC), and its length in seconds.</summary>
    public event Action<string, DateTime, double>? ClipSaved;
    public string Status { get; private set; } = "중지됨";
    public bool IsEncoding => _encoding;

    /// <summary>Optional low-rate copy of a screen region for image analysis. Set before <see cref="Start"/>.</summary>
    public FrameTap? Tap { get; set; }

    /// <summary>
    /// The browser overlay layers that are running, bottom one first. In overlay mode "live"
    /// their frames are blended into the recording itself; in the other modes the recorder
    /// ignores them.
    /// </summary>
    public IReadOnlyList<(OverlayHost Host, OverlayLayer Layer)> Overlays { get; set; } = [];

    public ReplayRecorder(Settings settings)
    {
        _settings = settings;
        _bufferDir = Path.Combine(Settings.AppDataDir, "buffer");
        _pruneTimer = new Timer(_ => Prune(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>Text shown while not recording (e.g. "waiting for the game").</summary>
    public void SetIdleText(string text)
    {
        lock (_lifecycle)
        {
            _idleText = text;
            if (_loop == null) SetStatus(text);
        }
    }

    // Start and Stop are called from the UI thread and from the game watcher's timer.
    public void Start()
    {
        lock (_lifecycle)
        {
            if (_loop != null) return;
            Directory.CreateDirectory(_bufferDir);
            ClearBuffer();
            _encoder = null; // re-detect: settings may have changed
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _loop = Task.Run(() => RunLoopAsync(ct));
            _pruneTimer.Change(5000, 5000);
        }
    }

    /// <summary>
    /// Stops capturing. The buffer stays on disk, so the last moments can still be saved
    /// as a clip until the next <see cref="Start"/>.
    /// </summary>
    public void Stop()
    {
        lock (_lifecycle)
        {
            if (_loop == null) return;
            _pruneTimer.Change(Timeout.Infinite, Timeout.Infinite);
            _cts!.Cancel();
            try { _loop.Wait(TimeSpan.FromSeconds(8)); }
            catch { /* the loop logs its own failures */ }
            _loop = null;
            _cts.Dispose();
            _cts = null;
            SetStatus(_idleText);
        }
    }

    public void Dispose()
    {
        Stop();
        _pruneTimer.Dispose();
        ClearBuffer();
    }

    // ---------------------------------------------------------------- recording loop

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
                Log.Write($"recorder: {ex.Message}");
                Log.Report($"녹화 오류: {FirstLine(ex.Message)}");
                SetStatus($"오류 — 재시도 중: {FirstLine(ex.Message)}");
            }

            try { await Task.Delay(2000, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        var ffmpeg = FfmpegLocator.Find(_settings)
                     ?? throw new FileNotFoundException("ffmpeg.exe를 찾을 수 없습니다. 설치하거나 settings.json의 FfmpegPath를 지정하세요.");

        SetStatus("시작하는 중…");
        _encoder ??= await DetectEncoderAsync(ffmpeg, ct).ConfigureAwait(false);

        AudioPipe? audio = null;
        if (_settings.CaptureAudio)
        {
            try { audio = new AudioPipe(OpenAudioSource()); }
            catch (Exception ex)
            {
                Log.Write($"audio disabled for this run: {ex.Message}");
                Log.Report($"소리를 녹음하지 못하고 있습니다 (영상만 녹화됩니다): {FirstLine(ex.Message)}");
            }
        }

        var overlay = new List<(OverlayPipe Pipe, OverlayLayer Layer)>();
        if (_settings.OverlayMode.Trim().Equals("live", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var (host, layer) in Overlays) overlay.Add((new OverlayPipe(host), layer));
        }
        try
        {
            // Numbered from the clock (one number per segment length), so numbers keep rising across
            // restarts and no file name is ever reused.
            int startNumber = Math.Max(ListSegments().Select(s => s.Index).DefaultIfEmpty(-1).Max() + 1,
                (int)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() / SegmentSeconds % 1_000_000_000));
            audio?.Start();

            var tap = Tap;
            using var proc = StartProcess(ffmpeg, BuildRecordArgs(_encoder, audio, startNumber, tap, overlay), redirectStdin: true, redirectStdout: tap != null);
            // Must always be drained, or ffmpeg blocks on a full pipe and recording stalls.
            var tapTask = tap == null ? Task.CompletedTask : Task.Run(() =>
            {
                // Analysis frame n was captured n / fps seconds into this run's video. While ffmpeg
                // starts up they arrive late, then settle to a small steady delay, so the earliest
                // "arrival minus n / fps" seen is the best estimate of when the video's time zero was.
                var run = new CaptureRun(startNumber);
                lock (_runs) _runs.Add(run);
                PumpTap(proc.StandardOutput.BaseStream, tap, n =>
                {
                    long zero = DateTime.UtcNow.Ticks - (long)(n * (double)TimeSpan.TicksPerSecond / tap.Fps);
                    lock (_runs) run.ZeroTicks = Math.Min(run.ZeroTicks, zero);
                });
            });
            try { proc.PriorityClass = ProcessPriorityClass.AboveNormal; } catch { /* best effort */ }

            var tail = new Queue<string>();
            var stderrTask = Task.Run(async () =>
            {
                while (await proc.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    Log.Write($"ffmpeg: {line}");
                    lock (tail)
                    {
                        tail.Enqueue(line);
                        if (tail.Count > 8) tail.Dequeue();
                    }
                }
            });

            _encoding = true;
            SetStatus($"녹화 중 ({_encoder} {_codec}{(audio == null ? ", 오디오 없음" : $", {audio.Description}")})");
            Log.Write($"recording started: {_encoder} {_codec} {_settings.QualityLevel}, audio {(audio == null ? "off" : $"{audio.Description} {audio.SampleFormat} {audio.SampleRate}Hz {audio.Channels}ch")}");

            var exitTask = proc.WaitForExitAsync(CancellationToken.None);
            var cancelTask = Task.Delay(Timeout.Infinite, ct);
            var faultTask = audio?.Faulted ?? Task.Delay(Timeout.Infinite, ct);
            var done = await Task.WhenAny(exitTask, cancelTask, faultTask).ConfigureAwait(false);

            if (done != exitTask)
            {
                // Ask ffmpeg to finish the current segment cleanly, then insist.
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
            await tapTask.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            if (done == exitTask)
            {
                string detail;
                lock (tail) detail = string.Join(" | ", tail);
                throw new InvalidOperationException($"ffmpeg가 종료됨 (코드 {proc.ExitCode}): {detail}");
            }
            // Otherwise the audio device changed: fall through and let the loop restart capture.
            Log.Write("audio device changed; restarting capture");
        }
        finally
        {
            _encoding = false;
            audio?.Dispose();
            foreach (var (pipe, _) in overlay) pipe.Dispose();
        }
    }

    /// <summary>Gives the game's process id while it is running, so its sound can be captured on its own.</summary>
    public Func<int?>? GameProcessId { get; set; }

    /// <summary>Gives the process id of the layers' browser when a layer plays sound that belongs in the clip, else null. May wait a moment for the browser to start.</summary>
    public Func<int?>? OverlaySoundProcessId { get; set; }

    private IAudioSource OpenAudioSource()
    {
        if (_settings.AudioMode.Trim().ToLowerInvariant() == "game" && GameProcessId?.Invoke() is int pid)
        {
            try
            {
                var game = new ProcessLoopbackSource(pid);
                // A layer's video that plays its sound: taken from the layers' browser and mixed in,
                // since "game sound only" would otherwise leave it out of the clip.
                if (OverlaySoundProcessId?.Invoke() is int browser)
                {
                    try
                    {
                        return new MixedSource(game, [new ProcessLoopbackSource(browser, "레이어 소리")], "게임 소리 + 레이어 소리");
                    }
                    catch (Exception ex)
                    {
                        Log.Write($"layer sound not mixed in: {ex.Message}");
                        Log.Report("레이어 영상의 소리를 클립에 섞지 못했습니다. 게임 소리만 녹음됩니다.");
                    }
                }
                return game;
            }
            catch (Exception ex)
            {
                // Older Windows, or the game went away: recording everything beats recording silence.
                Log.Write($"game-only audio unavailable, using system audio: {ex.Message}");
                Log.Report("게임 소리만 따로 녹음할 수 없어 PC 전체 소리로 녹음합니다.");
            }
        }
        return new DeviceLoopbackSource();
    }

    private async Task<string> DetectEncoderAsync(string ffmpeg, CancellationToken ct)
    {
        string wanted = _settings.VideoCodec.Trim().ToLowerInvariant();
        if (wanted is not ("av1" or "hevc" or "h264")) wanted = "av1";

        var requested = _settings.Encoder.Trim().ToLowerInvariant();
        if (requested == "x264") { _codec = "h264"; return requested; }
        string[] families = requested is "nvenc" or "amf" ? [requested] : ["nvenc", "amf"];

        // Probe the real pipeline (screen capture -> GPU encoder) rather than trusting a
        // list of compiled-in encoders, which says nothing about this machine's hardware.
        // If the GPU cannot do the chosen codec, H.264 is the fallback every GPU has.
        foreach (string codec in wanted == "h264" ? new[] { "h264" } : [wanted, "h264"])
        {
            foreach (string family in families)
            {
                var args = new List<string> { "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", VideoSource(family, 30), "-frames:v", "5" };
                args.AddRange(EncoderArgs(family, codec, 30));
                args.AddRange(["-f", "null", "-"]);

                var (code, err) = await RunToEndAsync(ffmpeg, args, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
                if (code == 0)
                {
                    _codec = codec;
                    return family;
                }
                Log.Write($"encoder probe {family}/{codec} failed: {FirstLine(err)}");
            }
        }
        _codec = "h264";
        Log.Report("GPU 인코더를 쓸 수 없어 CPU(x264)로 녹화합니다. 게임 성능에 영향을 줄 수 있습니다.");
        return "x264";
    }

    // ---------------------------------------------------------------- ffmpeg arguments

    private string VideoSource(string encoder, int fps)
    {
        var src = $"ddagrab=output_idx={_settings.MonitorIndex}:framerate={fps}:draw_mouse={(_settings.DrawCursor ? 1 : 0)}";
        // GPU encoders take the captured D3D11 texture directly; x264 needs it in system memory.
        return encoder == "x264" ? src + ",hwdownload,format=bgra" : src;
    }

    /// <summary>
    /// Constant-quality level per codec and preset. Chosen by measuring real 1440p60 Valorant
    /// footage: "medium" keeps VMAF at about 98-99 for every codec; AV1 needs the least data.
    /// </summary>
    private int QualityValue(string codec)
    {
        int level = _settings.QualityLevel.Trim().ToLowerInvariant() switch { "high" => 0, "low" => 2, _ => 1 };
        return codec switch
        {
            "av1" => new[] { 32, 38, 44 }[level],
            "hevc" => new[] { 25, 29, 33 }[level],
            _ => new[] { 23, 27, 31 }[level]
        };
    }

    private IEnumerable<string> EncoderArgs(string encoder, string codec, int fps)
    {
        string q = QualityValue(codec).ToString(CultureInfo.InvariantCulture);
        int maxRate = Math.Clamp(_settings.MaxBitrateMbps, 2, 200);
        string gop = (fps * SegmentSeconds).ToString(CultureInfo.InvariantCulture);

        return encoder switch
        {
            "nvenc" =>
            [
                "-c:v", $"{codec}_nvenc", "-preset", "p4", "-tune", "hq", "-rc", "vbr", "-cq", q, "-b:v", "0",
                "-maxrate", $"{maxRate}M", "-bufsize", $"{maxRate * 2}M", "-g", gop, "-forced-idr", "1"
            ],
            "amf" =>
            [
                "-c:v", $"{codec}_amf", "-quality", "balanced", "-rc", "cqp", "-qp_i", q, "-qp_p", q, "-g", gop
            ],
            _ =>
            [
                "-c:v", "libx264", "-preset", "ultrafast", "-crf", q, "-pix_fmt", "yuv420p",
                "-maxrate", $"{maxRate}M", "-bufsize", $"{maxRate * 2}M", "-g", gop
            ]
        };
    }
    private List<string> BuildRecordArgs(string encoder, AudioPipe? audio, int startNumber, FrameTap? tap, List<(OverlayPipe Pipe, OverlayLayer Layer)> overlay)
    {
        int fps = Math.Clamp(_settings.Fps, 15, 240);
        var a = new List<string> { "-hide_banner", "-loglevel", "warning", "-nostats", "-f", "lavfi", "-i", VideoSource(encoder, fps) };

        if (audio != null)
        {
            a.AddRange(
            [
                "-f", audio.SampleFormat,
                "-ar", audio.SampleRate.ToString(CultureInfo.InvariantCulture),
                "-ac", audio.Channels.ToString(CultureInfo.InvariantCulture),
                "-thread_queue_size", "1024"
            ]);
            if (_settings.AudioOffsetMs != 0)
                a.AddRange(["-itsoffset", (_settings.AudioOffsetMs / 1000.0).ToString("0.###", CultureInfo.InvariantCulture)]);
            a.AddRange(["-i", audio.PipePath]);
        }

        foreach (var (pipe, _) in overlay)
        {
            // An overlay page's frames: raw BGRA at a steady 60 per second.
            a.AddRange(
            [
                "-f", "rawvideo", "-pix_fmt", "bgra", "-video_size", $"{pipe.Width}x{pipe.Height}",
                "-framerate", OverlayHost.Fps.ToString(CultureInfo.InvariantCulture), "-thread_queue_size", "64",
                "-i", pipe.PipePath
            ]);
        }

        string? graph = FilterGraph(encoder, tap, overlay, overlayInput: audio != null ? 2 : 1);
        if (graph != null) a.AddRange(["-filter_complex", graph, "-map", "[rec]"]);
        else a.AddRange(["-map", "0:v:0"]);
        if (audio != null) a.AddRange(["-map", "1:a:0"]);

        a.AddRange(EncoderArgs(encoder, _codec, fps));
        // A keyframe exactly every segment so each segment is independently playable.
        a.AddRange(["-force_key_frames", $"expr:gte(t,n_forced*{SegmentSeconds})"]);

        if (audio != null)
            a.AddRange(["-c:a", "aac", "-b:a", "192k", "-ac", "2", "-af", "aresample=48000"]);

        // MPEG-TS cannot carry AV1; those segments are Matroska with per-segment timestamps
        // (which is what lets them be stitched back together cleanly).
        bool matroska = _codec == "av1";
        a.AddRange(
        [
            "-f", "segment",
            "-segment_time", SegmentSeconds.ToString(CultureInfo.InvariantCulture),
            "-segment_format", matroska ? "matroska" : "mpegts",
            "-reset_timestamps", matroska ? "1" : "0",
            "-segment_start_number", startNumber.ToString(CultureInfo.InvariantCulture),
            Path.Combine(_bufferDir, matroska ? "seg_%08d.mkv" : "seg_%08d.ts")
        ]);
        // Second output: the analysis frames, as raw BGR on stdout.
        if (tap != null) a.AddRange(["-map", "[tap]", "-f", "rawvideo", "-pix_fmt", "bgr24", "pipe:1"]);
        return a;
    }

    // ---------------------------------------------------------------- saving clips

    /// <summary>Saves the last <paramref name="seconds"/> seconds to an MP4 and returns its path.</summary>
    public async Task<string> SaveClipAsync(int seconds, string? label = null)
    {
        await _fileLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var segments = ListSegments();
            if (segments.Count == 0) throw new InvalidOperationException("아직 녹화된 버퍼가 없습니다.");

            // The newest segment is still being written. Wait for ffmpeg to move on to the
            // next one so the clip includes everything up to the trigger.
            int target = segments[^1].Index;
            var deadline = DateTime.UtcNow.AddSeconds(SegmentSeconds * 2 + 2);
            while (_encoding && DateTime.UtcNow < deadline && ListSegments()[^1].Index <= target)
                await Task.Delay(100).ConfigureAwait(false);

            int count = (int)Math.Ceiling(seconds / (double)SegmentSeconds) + 1;
            var chosen = ListSegments().Where(s => s.Index <= target).TakeLast(count).ToList();
            if (chosen.Count == 0) throw new InvalidOperationException("아직 녹화된 버퍼가 없습니다.");

            var ffmpeg = FfmpegLocator.Find(_settings) ?? throw new FileNotFoundException("ffmpeg.exe를 찾을 수 없습니다.");

            Directory.CreateDirectory(_settings.OutputDir);
            string name = $"{Sanitize(label ?? "Clip")}_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.mp4";
            string output = Path.Combine(_settings.OutputDir, name);

            // Stream copy: no re-encode, so saving takes a fraction of a second.
            var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y" };
            if (chosen.All(s => s.Path.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)))
            {
                // MPEG-TS segments keep the recording's own running timestamps, so joining the
                // files byte for byte reproduces the original timeline exactly.
                args.AddRange(["-i", "concat:" + string.Join("|", chosen.Select(s => s.Path))]);
            }
            else
            {
                // Matroska segments (AV1) each restart at zero, so they are joined by a list. Each
                // holds exactly SegmentSeconds of picture but reports a length about 23 ms longer
                // (one audio packet); left alone every join would add that as a gap (measured: an
                // 8 s clip came out 8.095 s long). Stating the true length keeps it continuous.
                string listPath = Path.Combine(_bufferDir, "concat.txt");
                var list = new StringBuilder();
                foreach (var s in chosen)
                {
                    list.Append("file '").Append(s.Path.Replace('\\', '/').Replace("'", @"'\''")).Append("'\n");
                    list.Append("duration ").Append(SegmentSeconds.ToString(CultureInfo.InvariantCulture)).Append('\n');
                }
                await File.WriteAllTextAsync(listPath, list.ToString(), new UTF8Encoding(false)).ConfigureAwait(false);
                args.AddRange(["-f", "concat", "-safe", "0", "-i", listPath]);
            }
            args.AddRange(["-c", "copy"]);
            if (_codec == "hevc") args.AddRange(["-tag:v", "hvc1"]); // required by most players for HEVC in MP4
            args.AddRange(["-movflags", "+faststart", output]);
            var (code, err) = await RunToEndAsync(ffmpeg, args, TimeSpan.FromSeconds(60), CancellationToken.None).ConfigureAwait(false);
            if (code != 0 || !File.Exists(output))
                throw new InvalidOperationException($"클립 저장 실패: {FirstLine(err)}");

            Log.Write($"saved {output} ({chosen.Count} segments)");
            try { ClipSaved?.Invoke(output, SegmentStartUtc(chosen[0]), chosen.Count * SegmentSeconds); }
            catch (Exception ex) { Log.Write($"clip-saved handler failed: {ex.Message}"); }
            return output;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    // ---------------------------------------------------------------- buffer housekeeping

    /// <summary>One ffmpeg run: its first segment number and when its video's time zero was (UTC ticks).</summary>
    private sealed class CaptureRun(int startNumber)
    {
        public int StartNumber { get; } = startNumber;
        public long ZeroTicks { get; set; } = long.MaxValue;
    }

    private readonly List<CaptureRun> _runs = [];

    /// <summary>When the first frame of a segment was captured (UTC).</summary>
    private DateTime SegmentStartUtc(Segment segment)
    {
        lock (_runs)
        {
            for (int i = _runs.Count - 1; i >= 0; i--)
            {
                if (_runs[i].StartNumber <= segment.Index && _runs[i].ZeroTicks != long.MaxValue)
                    return new DateTime(_runs[i].ZeroTicks, DateTimeKind.Utc)
                        .AddSeconds((segment.Index - _runs[i].StartNumber) * (double)SegmentSeconds)
                        .AddMilliseconds(-EncoderDelayMs);
            }
        }
        // No capture-time anchor (no analysis tap): the file's creation time is close, though
        // it trails the capture by the encoder's delay.
        return File.GetCreationTimeUtc(segment.Path);
    }

    /// <summary>
    /// How long a frame spends inside the encoder before it comes out. ffmpeg holds the analysis
    /// frames back by the same amount to keep its outputs in step, so their arrival times run
    /// late by this much. Measured on NVENC (preset p4, tune hq) by flashing a patch on screen
    /// at a known instant, then refined with the overlay timing page once clips kept exact time:
    /// AV1 350 ms, H.264 360 ms, HEVC 395 ms. Other encoders
    /// are an estimate; the hand cam's own offset setting covers the difference.
    /// </summary>
    private int EncoderDelayMs => (_encoder, _codec) switch
    {
        ("nvenc", "av1") => 350,
        ("nvenc", "hevc") => 395,
        ("nvenc", _) => 360,
        ("amf", _) => 150,
        _ => 50
    };

    private sealed record Segment(int Index, string Path);

    private List<Segment> ListSegments()
    {
        var result = new List<Segment>();
        if (!Directory.Exists(_bufferDir)) return result;
        foreach (var file in Directory.EnumerateFiles(_bufferDir, "seg_*"))
        {
            var stem = Path.GetFileNameWithoutExtension(file);
            if (int.TryParse(stem.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out int index))
                result.Add(new Segment(index, file));
        }
        result.Sort((x, y) => x.Index.CompareTo(y.Index));
        return result;
    }

    private void Prune()
    {
        // Never delete while a clip is being assembled from these files.
        if (!_fileLock.Wait(0)) return;
        try
        {
            int keepSeconds = Math.Max(_settings.BufferSeconds, _settings.ClipSeconds + 10);
            int keep = keepSeconds / SegmentSeconds + 2;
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
            catch { /* leftover files are overwritten or pruned later */ }
        }
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// The video filter graph, or null when the capture goes straight to the encoder.
    /// With a tap, the capture is split first and the analysis copy is taken from the untouched
    /// screen, so a blended-in overlay can never disturb kill detection.
    /// </summary>
    private string? FilterGraph(string encoder, FrameTap? tap, List<(OverlayPipe Pipe, OverlayLayer Layer)> overlay, int overlayInput)
    {
        if (tap == null && overlay.Count == 0) return null;
        string N(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);
        var parts = new List<string>();
        string recording = "[0:v]";

        if (tap != null)
        {
            // GPU paths carry D3D11 textures, so drop to the tap rate first and download only those frames.
            string download = encoder == "x264" ? "" : "hwdownload,format=bgra,";
            string label = overlay.Count == 0 ? "[rec]" : "[cap]";
            parts.Add($"[0:v]split=2{label}[t0]");
            parts.Add($"[t0]fps={tap.Fps},{download}" +
                      $"crop=iw*{N(tap.W)}:ih*{N(tap.H)}:iw*{N(tap.X)}:ih*{N(tap.Y)}," +
                      $"scale={tap.OutWidth}:{tap.OutHeight}:flags=bilinear,format=bgr24[tap]");
            recording = "[cap]";
        }

        if (overlay.Count > 0)
        {
            var screen = ScreenSize();
            // Blending happens in system memory, and the picture stays BGRA from capture to
            // encoder: measured at 74% of one core that way, against 96% via YUV.
            string toMemory = encoder == "x264" ? "null" : "hwdownload,format=bgra";
            string encoderFormat = encoder == "amf" ? "bgr0" : "bgra";
            parts.Add($"{recording}{toMemory}[m0]");
            for (int i = 0; i < overlay.Count; i++)
            {
                var (pipe, layer) = overlay[i];
                var (x, y, w, h) = OverlayLayout.Place(layer, screen.Width, screen.Height, pipe.Width, pipe.Height);
                double opacity = OverlayLayout.Opacity(layer);
                string fade = opacity < 0.995 ? $",format=bgra,colorchannelmixer=aa={N(opacity)}" : "";
                var effects = OverlayLayout.Effects(layer, $"e{i}", w, h, w / (double)pipe.Width, "bgra", x, y);
                parts.Add($"[{overlayInput + i}:v]scale={w}:{h}:flags=bilinear{fade}{effects.Chain}[o{i}]");
                // Layers go on in order, each over the ones before it; the last step hands the picture to the encoder.
                string next = i == overlay.Count - 1 ? $",format={encoderFormat}[rec]" : $"[m{i + 1}]";
                parts.Add($"[m{i}][o{i}]overlay=x={effects.X}:y={effects.Y}:format=auto{next}");
            }
        }
        return string.Join(";", parts);
    }

    /// <summary>Pixel size of the captured monitor.</summary>
    private (int Width, int Height) ScreenSize()
    {
        var screens = WF.Screen.AllScreens;
        var bounds = screens[Math.Clamp(_settings.MonitorIndex, 0, screens.Length - 1)].Bounds;
        return (bounds.Width, bounds.Height);
    }
    private static void PumpTap(Stream stream, FrameTap tap, Action<long> onFrameArrived)
    {
        var frame = new byte[tap.OutWidth * tap.OutHeight * 3];
        long index = 0;
        try
        {
            while (true)
            {
                stream.ReadExactly(frame);
                onFrameArrived(index++);
                try { tap.OnFrame(frame, tap.OutWidth, tap.OutHeight); }
                catch (Exception ex) { Log.Write($"frame analysis failed: {ex.Message}"); }
            }
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException or ObjectDisposedException)
        {
            // ffmpeg exited.
        }
    }

    private static Process StartProcess(string exe, IEnumerable<string> args, bool redirectStdin, bool redirectStdout = false)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardInput = redirectStdin,
            RedirectStandardOutput = redirectStdout,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        var proc = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg를 시작할 수 없습니다.");
        ChildProcessJob.Add(proc);
        return proc;
    }

    private static async Task<(int Code, string Stderr)> RunToEndAsync(string exe, IEnumerable<string> args, TimeSpan timeout, CancellationToken ct)
    {
        using var proc = StartProcess(exe, args, redirectStdin: false);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var stderrTask = proc.StandardError.ReadToEndAsync();
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
            ct.ThrowIfCancellationRequested();
            return (-1, "시간 초과");
        }
        return (proc.ExitCode, await stderrTask.ConfigureAwait(false));
    }

    private string _baseStatus = "중지됨", _note = "";

    /// <summary>Extra text shown after the status (e.g. the overlay's state); empty to clear it.</summary>
    public void SetStatusNote(string note)
    {
        _note = note;
        SetStatus(_baseStatus);
    }

    private void SetStatus(string status)
    {
        _baseStatus = status;
        Status = _note.Length == 0 ? status : $"{status} · {_note}";
        StatusChanged?.Invoke(Status);
    }

    private static string FirstLine(string text)
    {
        var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        return line.Length > 160 ? line[..160] : line;
    }

    private static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return clean.Length == 0 ? "Clip" : clean;
    }
}

/// <summary>
/// A region of the screen (normalized 0..1) delivered as BGR24 frames of a fixed size, so
/// analysis is independent of the monitor's resolution. The buffer passed to
/// <paramref name="OnFrame"/> is reused: copy it if it must outlive the call.
/// </summary>
public sealed record FrameTap(double X, double Y, double W, double H, int OutWidth, int OutHeight, int Fps,
    Action<byte[], int, int> OnFrame);
