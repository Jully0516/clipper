using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.VisualBasic.FileIO;
using Microsoft.Win32;

namespace Clipper;

/// <summary>Housekeeping for saved clips: merging several into one, and clearing out old ones.</summary>
public static partial class ClipTools
{
    // Only files Clipper named itself (…_2026-11-23_16-17-28.mp4) are ever cleaned up automatically.
    [GeneratedRegex(@"_\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2}\.mp4$", RegexOptions.IgnoreCase)]
    private static partial Regex ClipNamePattern();

    /// <summary>
    /// Moves clips older than <see cref="Settings.AutoDeleteDays"/> to the Recycle Bin (so a
    /// clip removed by mistake can still be restored). Does nothing when the setting is 0.
    /// </summary>
    public static int RemoveOldClips(Settings settings)
    {
        if (settings.AutoDeleteDays <= 0 || !Directory.Exists(settings.OutputDir)) return 0;

        var cutoff = DateTime.Now.AddDays(-settings.AutoDeleteDays);
        int removed = 0;
        foreach (var file in new DirectoryInfo(settings.OutputDir).GetFiles("*.mp4"))
        {
            if (file.LastWriteTime >= cutoff || !ClipNamePattern().IsMatch(file.Name)) continue;
            try
            {
                FileSystem.DeleteFile(file.FullName, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                DeleteOverlay(file.FullName);
                removed++;
            }
            catch (Exception ex)
            {
                Log.Write($"cleanup: could not remove {file.Name}: {ex.Message}");
            }
        }
        if (removed > 0) Log.Write($"cleanup: moved {removed} clip(s) older than {settings.AutoDeleteDays} days to the Recycle Bin");
        return removed;
    }

    /// <summary>
    /// Joins clips end to end, in the order given, without re-encoding. The clips must share a
    /// codec and resolution (true for clips recorded with the same settings). Returns the new file.
    /// </summary>
    public static async Task<string> MergeAsync(Settings settings, IReadOnlyList<string> clips, string prefix = "Highlights")
    {
        if (clips.Count < 2) throw new InvalidOperationException("합치려면 클립을 두 개 이상 선택하세요.");
        var ffmpeg = FfmpegLocator.Find(settings) ?? throw new FileNotFoundException("ffmpeg.exe를 찾을 수 없습니다.");

        Directory.CreateDirectory(settings.OutputDir);
        string output = Path.Combine(settings.OutputDir, $"{prefix}_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.mp4");
        string listPath = Path.Combine(Path.GetTempPath(), $"clipper-merge-{Guid.NewGuid():N}.txt");

        var list = new StringBuilder();
        foreach (var clip in clips)
            list.Append("file '").Append(clip.Replace('\\', '/').Replace("'", @"'\''")).Append("'\n");
        await File.WriteAllTextAsync(listPath, list.ToString(), new UTF8Encoding(false)).ConfigureAwait(false);

        try
        {
            var psi = new ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            foreach (var arg in new[]
                     {
                         "-hide_banner", "-loglevel", "error", "-y", "-f", "concat", "-safe", "0", "-i", listPath,
                         "-c", "copy", "-movflags", "+faststart", output
                     })
                psi.ArgumentList.Add(arg);

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg를 시작할 수 없습니다.");
            string err = await proc.StandardError.ReadToEndAsync().ConfigureAwait(false);
            await proc.WaitForExitAsync().ConfigureAwait(false);

            if (proc.ExitCode != 0 || !File.Exists(output))
            {
                try { File.Delete(output); } catch { /* nothing usable was written */ }
                string first = err.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
                throw new InvalidOperationException($"합치기 실패 (코덱이나 해상도가 다른 클립일 수 있습니다): {first}");
            }
            Log.Write($"merged {clips.Count} clips into {output}");
            return output;
        }
        finally
        {
            try { File.Delete(listPath); } catch { /* temp file */ }
        }
    }
}

public static partial class ClipTools
{
    /// <summary>
    /// Saves the part of a clip between <paramref name="start"/> and <paramref name="end"/>
    /// (seconds) as a new file next to it. The video is re-encoded on the GPU so the cut lands
    /// on the exact frame; if no GPU encoder works, it falls back to a lossless copy, which can
    /// only start on a keyframe (up to 2 seconds earlier than asked). Returns the new file and
    /// whether the cut is frame-exact.
    /// </summary>
    public static async Task<(string Path, bool Exact)> TrimAsync(Settings settings, string input, double start, double end)
    {
        if (end - start < 0.5) throw new InvalidOperationException("잘라낼 구간이 너무 짧습니다 (0.5초 이상).");
        var ffmpeg = FfmpegLocator.Find(settings) ?? throw new FileNotFoundException("ffmpeg.exe를 찾을 수 없습니다.");

        string dir = Path.GetDirectoryName(input)!, stem = Path.GetFileNameWithoutExtension(input);
        string output = Path.Combine(dir, $"{stem}_cut.mp4");
        for (int n = 2; File.Exists(output); n++) output = Path.Combine(dir, $"{stem}_cut{n}.mp4");

        string N(double v) => v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        string codec = await ProbeVideoCodecAsync(ffmpeg, input).ConfigureAwait(false);

        // Same codec as the source, at a slightly higher quality than recording uses, so one
        // extra encode does not visibly cost anything.
        string quality = codec switch { "av1" => "30", "hevc" => "24", _ => "22" };
        var attempts = new List<(string[] Video, bool Exact)>();
        if (codec is "av1" or "hevc" or "h264")
        {
            attempts.Add(([ "-c:v", $"{codec}_nvenc", "-preset", "p5", "-rc", "vbr", "-cq", quality, "-b:v", "0" ], true));
            attempts.Add(([ "-c:v", $"{codec}_amf", "-rc", "cqp", "-qp_i", quality, "-qp_p", quality ], true));
        }
        attempts.Add(([ "-c:v", "copy" ], false));

        string lastError = "";
        foreach (var (video, exact) in attempts)
        {
            var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y", "-ss", N(start), "-i", input, "-t", N(end - start) };
            args.AddRange(video);
            if (codec == "hevc") args.AddRange(["-tag:v", "hvc1"]);
            args.AddRange(["-c:a", "copy", "-movflags", "+faststart", output]);

            var (code, err) = await RunAsync(ffmpeg, args).ConfigureAwait(false);
            if (code == 0 && File.Exists(output) && new FileInfo(output).Length > 0)
            {
                Log.Write($"trimmed {Path.GetFileName(input)} [{N(start)}–{N(end)}s] -> {Path.GetFileName(output)} ({(exact ? "re-encoded" : "copy")})");
                return (output, exact);
            }
            lastError = err;
            try { File.Delete(output); } catch { /* nothing usable was written */ }
        }
        string first = lastError.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        throw new InvalidOperationException($"자르기 실패: {first}");
    }

    /// <summary>
    /// Makes a small H.264 copy of a clip for previewing. WPF's player cannot decode AV1 (and
    /// HEVC only where the Windows extension is installed), but it always plays H.264. The copy
    /// has the same timeline as the original, so positions picked on it apply to the original.
    /// </summary>
    public static async Task<string> MakePreviewProxyAsync(Settings settings, string input)
    {
        var ffmpeg = FfmpegLocator.Find(settings) ?? throw new FileNotFoundException("ffmpeg.exe를 찾을 수 없습니다.");
        string output = Path.Combine(Path.GetTempPath(), $"clipper-preview-{Guid.NewGuid():N}.mp4");

        // Short GOP so scrubbing lands close to the requested frame.
        string[][] encoders =
        [
            ["-c:v", "h264_nvenc", "-preset", "p1", "-rc", "vbr", "-cq", "28", "-b:v", "0", "-g", "30"],
            ["-c:v", "h264_amf", "-rc", "cqp", "-qp_i", "28", "-qp_p", "28", "-g", "30"],
            ["-c:v", "libx264", "-preset", "ultrafast", "-crf", "26", "-g", "30", "-pix_fmt", "yuv420p"]
        ];
        string lastError = "";
        foreach (var encoder in encoders)
        {
            var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y", "-i", input, "-vf", "scale=-2:720" };
            args.AddRange(encoder);
            args.AddRange(["-c:a", "aac", "-b:a", "128k", "-movflags", "+faststart", output]);
            var (code, err) = await RunAsync(ffmpeg, args).ConfigureAwait(false);
            if (code == 0 && File.Exists(output) && new FileInfo(output).Length > 0) return output;
            lastError = err;
            try { File.Delete(output); } catch { /* nothing usable was written */ }
        }
        throw new InvalidOperationException(lastError.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "변환 실패");
    }

    /// <summary>Overlay footage saved for a clip: the file, how far into it the clip begins, its size, and the layer that places it.</summary>
    /// <param name="Full">The footage is of the whole page, unturned: the layer's crop and turn are still to be applied.</param>
    private sealed record RecordedOverlay(string File, double Offset, int Width, int Height, OverlayLayer Layer, bool Full);

    /// <summary>
    /// The overlay footage saved for a clip, bottom layer first. Each file is matched to its
    /// layer in the settings by the id in its name, so the layer's place, size and opacity as
    /// they are now apply. A layer that has been switched off since is left out. Footage from
    /// before layers existed goes with the first layer; footage of a layer deleted since is
    /// drawn at the default place, on top.
    /// </summary>
    private static async Task<List<RecordedOverlay>> RecordedOverlaysAsync(Settings settings, string ffprobe, string clip)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var found = new List<(int Order, RecordedOverlay Item)>();
        foreach (var (path, id) in OverlayRecorder.FilesFor(clip))
        {
            // "clipper-overlay offset=1.234 width=800 height=600 ...", written when the overlay was saved.
            var tag = TitlePattern().Match(await ProbeAsync(ffprobe, path, "format_tags=title", null).ConfigureAwait(false));
            if (!tag.Success)
            {
                Log.Write($"overlay file without its details skipped: {Path.GetFileName(path)}");
                continue;
            }
            int order = id == null ? (settings.OverlayLayers.Count > 0 ? 0 : -1) : settings.OverlayLayers.FindIndex(l => l.Id == id);
            var layer = order >= 0 ? settings.OverlayLayers[order] : new OverlayLayer();
            if (!layer.Enabled) continue;
            found.Add((order < 0 ? int.MaxValue : order, new RecordedOverlay(path, double.Parse(tag.Groups[1].Value, inv),
                int.Parse(tag.Groups[2].Value, inv), int.Parse(tag.Groups[3].Value, inv), layer, tag.Groups[4].Value == "1")));
        }
        return found.OrderBy(x => x.Order).Select(x => x.Item).ToList();
    }

    /// <summary>
    /// Adds each overlay file to <paramref name="args"/> as an input (they follow the
    /// <paramref name="firstInput"/> - 1 inputs already there) and returns the filter steps
    /// that draw them, in order, over <paramref name="under"/>; the result is labelled [v].
    /// </summary>
    /// <param name="fps">Frames a second to cut the overlay footage down to before anything else is done with it; 0 to keep them all.</param>
    private static string OverlayGraph(List<RecordedOverlay> overlays, List<string> args, int firstInput, string under, int width, int height, bool vertical, int fps = 0)
    {
        string thin = fps > 0 ? $"fps={fps}," : "";
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var parts = new List<string>();
        for (int i = 0; i < overlays.Count; i++)
        {
            var o = overlays[i];
            // Line the overlay up with the clip: skip its lead-in, or delay it if it starts later.
            args.AddRange(o.Offset >= 0
                ? ["-ss", o.Offset.ToString("0.###", inv), "-i", o.File]
                : ["-itsoffset", (-o.Offset).ToString("0.###", inv), "-i", o.File]);

            // Footage of the whole page is cut and turned now, as the layer says today, so both can
            // be changed after recording. The crop is taken as fractions of the recorded picture.
            string shape = "";
            int shapedWidth = o.Width, shapedHeight = o.Height;
            if (o.Full)
            {
                var recorded = o.Layer.Clone();
                (recorded.Width, recorded.Height) = (o.Width, o.Height);
                var source = OverlayLayout.Source(recorded);
                if (source.W != o.Width || source.H != o.Height) shape += $",crop={source.W}:{source.H}:{source.X}:{source.Y}:exact=1";
                if (o.Layer.Flip) shape += ",hflip";
                shape += OverlayLayout.Turned(o.Layer) switch { 90 => ",transpose=clock", 180 => ",hflip,vflip", 270 => ",transpose=cclock", _ => "" };
                (shapedWidth, shapedHeight) = OverlayLayout.Output(recorded);
            }
            var (x, y, w, h) = OverlayLayout.Place(o.Layer, width, height, shapedWidth, shapedHeight, vertical);
            var effects = OverlayLayout.Effects(o.Layer, $"e{i}", w, h, w / (double)shapedWidth, "rgba", x, y);
            // Opacity is applied to the transparency plane alone, so the colours are not touched.
            double opacity = OverlayLayout.Opacity(o.Layer);
            string fade = opacity < 0.995 ? $",lut=y=val*{opacity.ToString("0.###", inv)}" : "";
            string over = i == overlays.Count - 1 ? "[v]" : $"[p{i}]";
            // Left half is colour, right half is transparency: put them back together.
            // (The colour half is pinned to its own format: otherwise ffmpeg settles the two halves
            // on one format and the colour comes out grey. Transparency is read back through RGB
            // so it spans the full 0-255 again.)
            parts.Add($"[{firstInput + i}:v]{thin}split[l{i}][r{i}];[l{i}]crop=iw/2:ih:0:0,format=yuv420p[c{i}];" +
                      $"[r{i}]crop=iw/2:ih:iw/2:0,format=gbrp,extractplanes=g{fade}[a{i}];" +
                      $"[c{i}][a{i}]alphamerge,format=rgba{shape},scale={w}:{h}:flags=bilinear{effects.Chain}[o{i}];{under}[o{i}]overlay=x={effects.X}:y={effects.Y}:eof_action=pass{over}");
            under = over;
        }
        return string.Join(";", parts);
    }

    /// <summary>
    /// Makes a copy of a clip with its separately recorded overlay layers blended in, each at
    /// the place, size and opacity its layer has now (so they can be changed after recording).
    /// The original is kept.
    /// </summary>
    /// <param name="preview">
    /// Make a quick, smaller copy (720 high, 30 frames a second, H.264) in the temporary folder
    /// instead, to look at before the real thing; whoever asks for it deletes it.
    /// </param>
    public static async Task<string> AddOverlayAsync(Settings settings, string clip, bool preview = false)
    {
        if (!HasOverlay(clip))
            throw new InvalidOperationException("이 클립에는 오버레이 녹화가 없습니다. 오버레이를 \"따로 녹화\"로 켠 뒤에 저장된 클립에만 넣을 수 있습니다.");
        var ffmpeg = FfmpegLocator.Find(settings) ?? throw new FileNotFoundException("ffmpeg.exe를 찾을 수 없습니다.");
        string ffprobe = Path.Combine(Path.GetDirectoryName(ffmpeg) ?? "", "ffprobe.exe");
        if (!File.Exists(ffprobe)) throw new FileNotFoundException("ffprobe.exe를 찾을 수 없습니다.");

        var video = (await ProbeAsync(ffprobe, clip, "stream=codec_name,width,height", "v:0").ConfigureAwait(false)).Split(',');
        if (video.Length < 3 || !int.TryParse(video[1], out int width) || !int.TryParse(video[2], out int height))
            throw new InvalidOperationException("클립의 해상도를 읽을 수 없습니다.");
        string codec = video[0].ToLowerInvariant();

        var overlays = await RecordedOverlaysAsync(settings, ffprobe, clip).ConfigureAwait(false);
        if (overlays.Count == 0)
            throw new InvalidOperationException("합성할 오버레이가 없습니다. 이 클립에 녹화된 레이어가 모두 꺼져 있거나 파일 정보를 읽을 수 없습니다.");
        var inputs = new List<string> { "-hide_banner", "-loglevel", "error", "-y", "-i", clip };
        string graph;
        if (preview)
        {
            // Everything is done on a small picture at 30 frames a second: the same layout, a fraction of the work.
            int smallHeight = Math.Min(720, height) / 2 * 2, smallWidth = (int)Math.Round(width * (double)smallHeight / height) / 2 * 2;
            graph = $"[0:v]fps=30,scale={smallWidth}:{smallHeight}:flags=bilinear[b];" +
                    OverlayGraph(overlays, inputs, 1, "[b]", smallWidth, smallHeight, vertical: false, fps: 30);
        }
        else
        {
            graph = OverlayGraph(overlays, inputs, 1, "[0:v]", width, height, vertical: false);
        }

        string dir = Path.GetDirectoryName(clip)!, stem = Path.GetFileNameWithoutExtension(clip);
        string output = Path.Combine(dir, $"{stem}_overlay.mp4");
        for (int n = 2; File.Exists(output); n++) output = Path.Combine(dir, $"{stem}_overlay{n}.mp4");

        string quality = codec switch { "av1" => "30", "hevc" => "24", _ => "22" };
        var encoders = new List<string[]>();
        if (preview)
        {
            // The same picture, made small and fast: WPF's player always plays H.264.
            output = Path.Combine(Path.GetTempPath(), $"clipper-overlay-preview-{Guid.NewGuid():N}.mp4");
            encoders.Add(["-c:v", "h264_nvenc", "-preset", "p1", "-rc", "vbr", "-cq", "27", "-b:v", "0", "-g", "30", "-pix_fmt", "yuv420p"]);
            encoders.Add(["-c:v", "h264_amf", "-rc", "cqp", "-qp_i", "27", "-qp_p", "27", "-g", "30", "-pix_fmt", "yuv420p"]);
            encoders.Add(["-c:v", "libx264", "-preset", "ultrafast", "-crf", "25", "-g", "30", "-pix_fmt", "yuv420p"]);
        }
        else
        {
            if (codec is "av1" or "hevc" or "h264")
            {
                encoders.Add(["-c:v", $"{codec}_nvenc", "-preset", "p5", "-rc", "vbr", "-cq", quality, "-b:v", "0"]);
                encoders.Add(["-c:v", $"{codec}_amf", "-rc", "cqp", "-qp_i", quality, "-qp_p", quality]);
            }
            encoders.Add(["-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p"]);
        }

        string lastError = "";
        foreach (var encoder in encoders)
        {
            var args = new List<string>(inputs);
            args.AddRange(["-filter_complex", graph, "-map", "[v]", "-map", "0:a?"]);
            args.AddRange(encoder);
            if (codec == "hevc" && encoder[1].StartsWith("hevc")) args.AddRange(["-tag:v", "hvc1"]);
            args.AddRange(preview ? ["-c:a", "aac", "-b:a", "128k", "-movflags", "+faststart", output] : ["-c:a", "copy", "-movflags", "+faststart", output]);

            var (code, err) = await RunAsync(ffmpeg, args).ConfigureAwait(false);
            if (code == 0 && File.Exists(output) && new FileInfo(output).Length > 0)
            {
                Log.Write($"overlay {(preview ? "preview made" : "added")}: {Path.GetFileName(output)} ({overlays.Count} layer(s), {encoder[1]})");
                return output;
            }
            lastError = err;
            try { File.Delete(output); } catch { /* nothing usable was written */ }
        }
        throw new InvalidOperationException($"오버레이 합성 실패: {lastError.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault()}");
    }

    /// <summary>
    /// The files to join for a highlights reel, in the order given: each clip that still exists,
    /// and its copy with the overlay blended in ("…_overlay.mp4") where there is one.
    /// </summary>
    public static List<string> ForHighlights(IEnumerable<string> clips)
    {
        var result = new List<string>();
        foreach (var clip in clips)
        {
            string blended = Path.Combine(Path.GetDirectoryName(clip) ?? "", Path.GetFileNameWithoutExtension(clip) + "_overlay.mp4");
            if (File.Exists(blended)) result.Add(blended);
            else if (File.Exists(clip)) result.Add(clip);
        }
        return result;
    }

    public const int VerticalWidth = 1080, VerticalHeight = 1920;

    /// <summary>The 9:16 column cut from the middle of a picture: its left edge and width (even).</summary>
    public static (int X, int W) VerticalColumn(int width, int height)
    {
        int w = Math.Min(width, (int)Math.Round(height * 9 / 16.0)) / 2 * 2;
        return ((width - w) / 2 / 2 * 2, w);
    }

    /// <summary>Whether a clip has a separately recorded overlay that can still be placed.</summary>
    public static bool HasOverlay(string clip) => OverlayRecorder.FilesFor(clip).Count > 0;

    /// <summary>The ids of the layers a clip has separately recorded footage for (footage from before layers existed counts as the first layer's).</summary>
    public static List<string> RecordedLayerIds(Settings settings, string clip) =>
        OverlayRecorder.FilesFor(clip).Select(f => f.LayerId ?? settings.OverlayLayers.FirstOrDefault()?.Id).OfType<string>().ToList();

    /// <summary>Size of a clip's picture.</summary>
    public static async Task<(int Width, int Height)> ProbeSizeAsync(Settings settings, string clip)
    {
        var ffmpeg = FfmpegLocator.Find(settings) ?? throw new FileNotFoundException("ffmpeg.exe를 찾을 수 없습니다.");
        string ffprobe = Path.Combine(Path.GetDirectoryName(ffmpeg) ?? "", "ffprobe.exe");
        var video = (await ProbeAsync(ffprobe, clip, "stream=width,height", "v:0").ConfigureAwait(false)).Split(',');
        if (video.Length < 2 || !int.TryParse(video[0], out int width) || !int.TryParse(video[1], out int height))
            throw new InvalidOperationException("클립의 해상도를 읽을 수 없습니다.");
        return (width, height);
    }

    /// <summary>
    /// Makes a 1080x1920 (9:16) copy of a clip for Shorts / Reels: the middle column of the
    /// picture, where the crosshair is. If the clip has separately recorded overlay layers they
    /// are drawn in at their vertical placement. H.264, so it plays and uploads anywhere.
    /// </summary>
    public static async Task<string> ExportVerticalAsync(Settings settings, string clip)
    {
        var ffmpeg = FfmpegLocator.Find(settings) ?? throw new FileNotFoundException("ffmpeg.exe를 찾을 수 없습니다.");
        string ffprobe = Path.Combine(Path.GetDirectoryName(ffmpeg) ?? "", "ffprobe.exe");
        if (!File.Exists(ffprobe)) throw new FileNotFoundException("ffprobe.exe를 찾을 수 없습니다.");
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var (width, height) = await ProbeSizeAsync(settings, clip).ConfigureAwait(false);
        var (columnX, columnWidth) = VerticalColumn(width, height);

        string dir = Path.GetDirectoryName(clip)!, stem = Path.GetFileNameWithoutExtension(clip);
        string output = Path.Combine(dir, $"{stem}_vertical.mp4");
        for (int n = 2; File.Exists(output); n++) output = Path.Combine(dir, $"{stem}_vertical{n}.mp4");

        string picture = $"[0:v]crop={columnWidth}:{height}:{columnX}:0,scale={VerticalWidth}:{VerticalHeight}:flags=bicubic";
        var inputs = new List<string> { "-hide_banner", "-loglevel", "error", "-y", "-i", clip };
        var overlays = await RecordedOverlaysAsync(settings, ffprobe, clip).ConfigureAwait(false);
        string graph = overlays.Count > 0
            ? picture + "[b];" + OverlayGraph(overlays, inputs, 1, "[b]", VerticalWidth, VerticalHeight, vertical: true)
            : picture + "[v]";

        string[][] encoders =
        [
            ["-c:v", "h264_nvenc", "-preset", "p5", "-rc", "vbr", "-cq", "21", "-b:v", "0", "-pix_fmt", "yuv420p"],
            ["-c:v", "h264_amf", "-rc", "cqp", "-qp_i", "21", "-qp_p", "21", "-pix_fmt", "yuv420p"],
            ["-c:v", "libx264", "-preset", "veryfast", "-crf", "19", "-pix_fmt", "yuv420p"]
        ];
        string lastError = "";
        foreach (var encoder in encoders)
        {
            var args = new List<string>(inputs);
            args.AddRange(["-filter_complex", graph, "-map", "[v]", "-map", "0:a?"]);
            args.AddRange(encoder);
            args.AddRange(["-c:a", "copy", "-movflags", "+faststart", output]);
            var (code, err) = await RunAsync(ffmpeg, args).ConfigureAwait(false);
            if (code == 0 && File.Exists(output) && new FileInfo(output).Length > 0)
            {
                Log.Write($"vertical export: {Path.GetFileName(output)} ({encoder[1]})");
                return output;
            }
            lastError = err;
            try { File.Delete(output); } catch { /* nothing usable was written */ }
        }
        string first = lastError.Split((char)10, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        throw new InvalidOperationException($"세로 내보내기 실패: {first}");
    }

    [GeneratedRegex(@"clipper-overlay offset=(-?[\d.]+) width=(\d+) height=(\d+)(?: layer=\w+)?(?: full=(\d))?")]
    private static partial Regex TitlePattern();

    private static async Task<string> ProbeAsync(string ffprobe, string input, string entries, string? stream)
    {
        var psi = new ProcessStartInfo(ffprobe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        var args = new List<string> { "-v", "error" };
        if (stream != null) args.AddRange(["-select_streams", stream]);
        args.AddRange(["-show_entries", entries, "-of", "csv=p=0", input]);
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("ffprobe를 시작할 수 없습니다.");
        string text = await proc.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
        await proc.WaitForExitAsync().ConfigureAwait(false);
        return text.Trim();
    }

    /// <summary>Removes the overlay recordings that belong to a clip, if there are any.</summary>
    public static void DeleteOverlay(string clipPath)
    {
        foreach (var (path, _) in OverlayRecorder.FilesFor(clipPath))
        {
            try { File.Delete(path); }
            catch { /* left behind; harmless */ }
        }
    }

    /// <summary>One frame of a clip (about a second in) as PNG bytes, e.g. to place an overlay against.</summary>
    public static async Task<byte[]> GrabFrameAsync(Settings settings, string clip)
    {
        var ffmpeg = FfmpegLocator.Find(settings) ?? throw new FileNotFoundException("ffmpeg.exe를 찾을 수 없습니다.");
        var psi = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var arg in new[] { "-v", "error", "-ss", "1", "-i", clip, "-frames:v", "1", "-f", "image2pipe", "-c:v", "png", "pipe:1" })
            psi.ArgumentList.Add(arg);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg를 시작할 수 없습니다.");
        using var buffer = new MemoryStream();
        await proc.StandardOutput.BaseStream.CopyToAsync(buffer).ConfigureAwait(false);
        await proc.WaitForExitAsync().ConfigureAwait(false);
        if (buffer.Length == 0) throw new InvalidOperationException("클립에서 장면을 가져올 수 없습니다.");
        return buffer.ToArray();
    }

    private static async Task<string> ProbeVideoCodecAsync(string ffmpeg, string input)
    {
        // ffprobe ships next to ffmpeg; without it, fall back to a plain copy.
        string ffprobe = Path.Combine(Path.GetDirectoryName(ffmpeg) ?? "", "ffprobe.exe");
        if (!File.Exists(ffprobe)) return "";
        var psi = new ProcessStartInfo(ffprobe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var arg in new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=codec_name", "-of", "csv=p=0", input })
            psi.ArgumentList.Add(arg);
        using var proc = Process.Start(psi);
        if (proc == null) return "";
        string text = await proc.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
        await proc.WaitForExitAsync().ConfigureAwait(false);
        return text.Trim().ToLowerInvariant();
    }

    private static async Task<(int Code, string Stderr)> RunAsync(string exe, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg를 시작할 수 없습니다.");
        string err = await proc.StandardError.ReadToEndAsync().ConfigureAwait(false);
        await proc.WaitForExitAsync().ConfigureAwait(false);
        return (proc.ExitCode, err);
    }
}

/// <summary>Start Clipper with Windows, via the current user's Run key (no admin rights needed).</summary>
public static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Clipper";

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string;
        }
    }

    /// <param name="exe">The program file to start; this one when not given.</param>
    public static void Set(bool enabled, string? exe = null)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled)
        {
            // "--tray": start hidden in the tray instead of opening the window at every login.
            key.SetValue(ValueName, $"\"{exe ?? Environment.ProcessPath}\" --tray");
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }
}
