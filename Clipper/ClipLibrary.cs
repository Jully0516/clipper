using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Clipper;

/// <summary>One row of the clip list.</summary>
public sealed class ClipItem(string name, string path, string created, string size, string kind, string category) : INotifyPropertyChanged
{
    private ImageSource? _thumbnail;

    public string Name { get; } = name;
    public string Path { get; } = path;
    public string Created { get; } = created;
    public string Size { get; } = size;

    /// <summary>What the clip holds, as shown in the list: "3킬", "데스", "수동", …</summary>
    public string Kind { get; } = kind;

    /// <summary>kill | death | manual | other; what the list's filter goes by.</summary>
    public string Category { get; } = category;

    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            _thumbnail = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Reads what a clip is from the name Clipper gave it.</summary>
public static partial class ClipKinds
{
    public const string Kill = "kill", Death = "death", Manual = "manual", Other = "other";

    [GeneratedRegex(@"^Valorant_(\d+)Kills_", RegexOptions.IgnoreCase)]
    private static partial Regex MultiKill();

    [GeneratedRegex(@"_(cut|overlay|vertical)\d*$", RegexOptions.IgnoreCase)]
    private static partial Regex EditSuffix();

    /// <summary>The label and filter category for a clip's file name.</summary>
    public static (string Kind, string Category) Describe(string fileName)
    {
        string stem = System.IO.Path.GetFileNameWithoutExtension(fileName);

        // "_cut", "_overlay", "_vertical" (possibly several) mark copies made from a clip.
        var edits = new List<string>();
        for (var m = EditSuffix().Match(stem); m.Success; m = EditSuffix().Match(stem))
        {
            edits.Insert(0, m.Groups[1].Value.ToLowerInvariant() switch { "cut" => "자름", "overlay" => "오버레이", _ => "세로" });
            stem = stem[..m.Index];
        }
        string suffix = edits.Count > 0 ? " · " + string.Join(" · ", edits) : "";

        var multi = MultiKill().Match(stem);
        if (multi.Success) return ($"{multi.Groups[1].Value}킬{suffix}", Kill);
        if (stem.StartsWith("Valorant_Kill_", StringComparison.OrdinalIgnoreCase)) return ($"1킬{suffix}", Kill);
        if (stem.StartsWith("Valorant_Death_", StringComparison.OrdinalIgnoreCase)) return ($"데스{suffix}", Death);
        if (stem.Contains("Highlights_", StringComparison.OrdinalIgnoreCase)) return ($"하이라이트{suffix}", Other);
        if (stem.StartsWith("Valorant_", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("Clip_", StringComparison.OrdinalIgnoreCase))
            return ($"수동{suffix}", Manual);
        return (edits.Count > 0 ? string.Join(" · ", edits) : "기타", Other);
    }
}

/// <summary>
/// Small pictures for the clip list. Each is made once with ffmpeg and kept as a JPEG in the
/// data folder, keyed by the clip's name, size and time, so a changed file gets a new one.
/// </summary>
public static class ClipThumbnails
{
    private const int Width = 192;
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);
    private static readonly Dictionary<string, BitmapSource> Loaded = new();

    private static string Folder => Path.Combine(Settings.AppDataDir, "thumbs");

    private static string KeyFor(FileInfo file) =>
        $"{Path.GetFileNameWithoutExtension(file.Name)}_{file.Length}_{file.LastWriteTimeUtc.Ticks}.jpg";

    /// <summary>The picture if it is already in memory.</summary>
    public static BitmapSource? TryGet(FileInfo file)
    {
        lock (Loaded) return Loaded.GetValueOrDefault(KeyFor(file));
    }

    /// <summary>The picture for a clip, made if needed; null when it cannot be made.</summary>
    public static async Task<BitmapSource?> GetAsync(Settings settings, FileInfo file)
    {
        string key = KeyFor(file);
        lock (Loaded)
        {
            if (Loaded.TryGetValue(key, out var ready)) return ready;
        }
        string path = Path.Combine(Folder, key);
        try
        {
            if (!File.Exists(path))
            {
                var ffmpeg = FfmpegLocator.Find(settings);
                if (ffmpeg == null) return null;
                Directory.CreateDirectory(Folder);
                await OneAtATime.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (!File.Exists(path)) await MakeAsync(ffmpeg, file.FullName, path).ConfigureAwait(false);
                }
                finally
                {
                    OneAtATime.Release();
                }
            }
            if (!File.Exists(path)) return null;

            // Read first: the picture object must be made and finished on one thread, and an await may hop to another.
            byte[] bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = new MemoryStream(bytes);
            image.EndInit();
            image.Freeze();
            lock (Loaded) Loaded[key] = image;
            return image;
        }
        catch (Exception ex)
        {
            Log.Write($"thumbnail for {file.Name} failed: {ex.Message}");
            return null;
        }
    }

    private static async Task MakeAsync(string ffmpeg, string clip, string output)
    {
        string temp = output + ".tmp.jpg";
        // A few seconds in rather than the first frame; a clip shorter than that falls back to its start.
        foreach (string at in new[] { "3", "0" })
        {
            var psi = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in new[] { "-v", "error", "-y", "-ss", at, "-i", clip, "-frames:v", "1", "-vf", $"scale={Width}:-2", "-q:v", "5", temp })
                psi.ArgumentList.Add(arg);
            using var proc = Process.Start(psi);
            if (proc == null) return;
            try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { /* already finished */ }
            await proc.WaitForExitAsync().ConfigureAwait(false);
            if (File.Exists(temp) && new FileInfo(temp).Length > 0)
            {
                File.Move(temp, output, overwrite: true);
                return;
            }
        }
        try { File.Delete(temp); } catch { /* nothing was written */ }
    }

    /// <summary>Removes stored pictures whose clip is gone.</summary>
    public static void Prune(IEnumerable<FileInfo> clips)
    {
        try
        {
            if (!Directory.Exists(Folder)) return;
            var keep = clips.Select(KeyFor).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.GetFiles(Folder, "*.jpg"))
            {
                if (keep.Contains(Path.GetFileName(path))) continue;
                try { File.Delete(path); } catch { /* in use; next time */ }
            }
        }
        catch { /* housekeeping only */ }
    }
}
