using System.Text.Json;

namespace Clipper;

public sealed class Settings
{
    /// <summary>Length of a saved clip, counted back from the moment of the trigger.</summary>
    public int ClipSeconds { get; set; } = 30;

    /// <summary>How much footage is kept on disk in the rolling buffer.</summary>
    public int BufferSeconds { get; set; } = 180;

    public int Fps { get; set; } = 60;

    /// <summary>Index of the monitor to capture (0 = first output of the primary GPU).</summary>
    public int MonitorIndex { get; set; } = 0;

    public string Hotkey { get; set; } = "Ctrl+Alt+C";

    /// <summary>auto | nvenc | amf | x264</summary>
    public string Encoder { get; set; } = "auto";

    /// <summary>av1 | hevc | h264. AV1 gives the smallest files; H.264 plays everywhere.</summary>
    public string VideoCodec { get; set; } = "av1";

    /// <summary>high | medium | low</summary>
    public string QualityLevel { get; set; } = "medium";

    public int MaxBitrateMbps { get; set; } = 40;

    public bool CaptureAudio { get; set; } = true;

    /// <summary>game = only Valorant's own sound; system = everything the PC plays.</summary>
    public string AudioMode { get; set; } = "game";

    /// <summary>Shift the audio relative to the video if they are out of sync (positive = delay audio).</summary>
    public int AudioOffsetMs { get; set; } = 0;

    public bool DrawCursor { get; set; } = true;

    /// <summary>Record only while Valorant is running; otherwise record whenever Clipper is open.</summary>
    public bool RecordOnlyInGame { get; set; } = true;

    /// <summary>Clip my Valorant kills automatically (detected from the on-screen kill feed).</summary>
    public bool ValorantEnabled { get; set; } = true;

    /// <summary>Also clip the moments I die.</summary>
    public bool ValorantClipDeaths { get; set; } = false;

    /// <summary>Valorant: seconds kept before the first kill and after the last one.</summary>
    public int ValorantPreSeconds { get; set; } = 12;
    public int ValorantPostSeconds { get; set; } = 5;

    // ---- browser overlay (an OBS-style browser source drawn into clips) ----

    /// <summary>off | separate | separate-auto | live</summary>
    public string OverlayMode { get; set; } = "off";

    /// <summary>
    /// The pages to draw, each with its own crop and place. Drawn in this order, so a later
    /// layer lies over an earlier one. The addresses may contain secret tokens: never log them.
    /// </summary>
    public List<OverlayLayer> OverlayLayers { get; set; } = [];

    /// <summary>When Valorant closes, join that session's kill clips into one file.</summary>
    public bool ValorantAutoHighlights { get; set; }

    /// <summary>Named sets of layers that can be swapped in from the layer editor.</summary>
    public List<OverlayPreset> OverlayPresets { get; set; } = [];

    /// <summary>The layers that are switched on and have something to show: an address, or a file that is still there.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<OverlayLayer> ActiveLayers => OverlayLayers.Where(l => l.Enabled && l.HasSource && (!l.IsFile || File.Exists(l.File))).Take(OverlayLayer.Max).ToList();

    [System.Text.Json.Serialization.JsonIgnore]
    public bool OverlayRecords => OverlayMode.Trim().ToLowerInvariant() is "separate" or "separate-auto" or "live";

    [System.Text.Json.Serialization.JsonIgnore]
    public bool OverlayActive => OverlayRecords && ActiveLayers.Count > 0;

    /// <summary>Values this version no longer has a property for; read once by <see cref="Migrate"/>, never written back.</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, JsonElement>? Legacy { get; set; }

    /// <summary>Settings from before layers had one overlay, kept in separate values: that becomes the first layer. True when a layer was made.</summary>
    private bool Migrate()
    {
        var old = Legacy;
        Legacy = null;
        if (old == null || OverlayLayers.Count > 0) return false;

        string Text(string name) => old.TryGetValue(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        double Number(string name, double fallback) => old.TryGetValue(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : fallback;

        string url = Text("OverlayUrl");
        if (string.IsNullOrWhiteSpace(url)) return false;
        var layer = new OverlayLayer
        {
            Name = "레이어 1", Url = url,
            Width = (int)Number("OverlayWidth", 800), Height = (int)Number("OverlayHeight", 600),
            CropLeft = Number("OverlayCropLeft", 0), CropTop = Number("OverlayCropTop", 0),
            CropRight = Number("OverlayCropRight", 0), CropBottom = Number("OverlayCropBottom", 0),
            Opacity = (int)Number("OverlayOpacity", 100),
            VerticalLeft = Number("OverlayVerticalLeft", 0.1), VerticalTop = Number("OverlayVerticalTop", 0.66), VerticalWidth = Number("OverlayVerticalWidth", 0.8)
        };
        string corner = Text("OverlayCorner").Trim().ToLowerInvariant();
        if (corner == "custom")
        {
            layer.Left = Number("OverlayLeft", layer.Left);
            layer.Top = Number("OverlayTop", layer.Top);
            layer.WidthFraction = Number("OverlayCustomWidth", layer.WidthFraction);
        }
        else
        {
            // A corner, a margin (for a 1440-high picture) and a scale: worked out for the captured screen.
            var screens = System.Windows.Forms.Screen.AllScreens;
            var screen = screens[Math.Clamp(MonitorIndex, 0, screens.Length - 1)].Bounds;
            var source = OverlayLayout.Source(layer);
            double width = Math.Min(1, source.W * Math.Clamp(Number("OverlayScale", 100), 10, 400) / 100 / screen.Width);
            double height = width * screen.Width * source.H / source.W / screen.Height;
            double margin = Math.Max(0, Number("OverlayMargin", 24)) / 1440;
            layer.WidthFraction = width;
            layer.Left = corner.EndsWith("right") ? 1 - width - margin * screen.Height / screen.Width : margin * screen.Height / screen.Width;
            layer.Top = corner.StartsWith("top") ? margin : 1 - height - margin;
        }
        OverlayLayers.Add(layer);
        Log.Write("settings: the single overlay became layer 1");
        return true;
    }

    /// <summary>Move clips older than this many days to the Recycle Bin. 0 = keep everything.</summary>
    public int AutoDeleteDays { get; set; } = 0;

    public string OutputDir { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Clipper");

    /// <summary>Look for a newer version (the public release list of the repository below) at start and once a day.</summary>
    public bool CheckUpdates { get; set; } = true;

    /// <summary>"owner/name" of the GitHub repository whose releases carry the installer. Empty: the built-in one (<see cref="Updater.DefaultRepo"/>).</summary>
    public string UpdateRepo { get; set; } = "";

    /// <summary>Optional explicit path to ffmpeg.exe. Leave null to auto-detect.</summary>
    public string? FfmpegPath { get; set; }

    /// <summary>
    /// Where settings, the log and the buffers live. CLIPPER_DATA_DIR overrides it, so automated
    /// checks can run against a scratch folder and never touch the user's real settings.
    /// </summary>
    public static string AppDataDir { get; } =
        Environment.GetEnvironmentVariable("CLIPPER_DATA_DIR") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Clipper");

    private static string FilePath => Path.Combine(AppDataDir, "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>A second copy of the settings as last saved: what is gone back to if the settings file cannot be read.</summary>
    private static string BackupPath => Path.Combine(AppDataDir, "settings.backup.json");

    private static Settings Read(string path)
    {
        var loaded = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path)) ?? throw new InvalidDataException("empty settings file");
        loaded.OverlayLayers ??= [];
        loaded.OverlayLayers.RemoveAll(l => l == null);
        loaded.OverlayPresets ??= [];
        loaded.OverlayPresets.RemoveAll(x => x == null);
        return loaded;
    }

    public static Settings Load()
    {
        if (!File.Exists(FilePath)) return new Settings();
        try
        {
            var loaded = Read(FilePath);
            if (loaded.Migrate())
            {
                // Written back at once, so the new layer keeps one id from here on (recorded
                // overlay files are matched to it by that). The old file is kept beside it.
                try { File.Copy(FilePath, Path.Combine(AppDataDir, "settings.before-layers.json"), overwrite: false); }
                catch (IOException) { /* already kept */ }
                loaded.Save();
            }
            return loaded;
        }
        catch (Exception ex)
        {
            // A file cut short or damaged (a crash or power loss while it was written, a hand edit gone wrong).
            // It is put aside rather than overwritten, and the settings from before the last save are used if they can be.
            Log.Write($"settings load failed: {ex.Message}");
            string kept = $"settings.broken-{DateTime.Now:yyyyMMdd-HHmmss}.json";
            try { File.Copy(FilePath, Path.Combine(AppDataDir, kept), overwrite: true); }
            catch (Exception copy) { Log.Write($"settings: the unreadable file could not be put aside: {copy.Message}"); }
            try
            {
                if (File.Exists(BackupPath))
                {
                    var restored = Read(BackupPath);
                    restored.Legacy = null;
                    restored.Write();
                    Log.Report($"설정 파일을 읽을 수 없어 백업해 둔 설정으로 되돌렸습니다. 읽지 못한 파일은 {kept}(으)로 남겨 두었습니다.");
                    return restored;
                }
            }
            catch (Exception backup)
            {
                Log.Write($"settings: the backup could not be read either: {backup.Message}");
            }
            Log.Report($"설정 파일을 읽을 수 없어 기본 설정으로 시작했습니다. 읽지 못한 파일은 {kept}(으)로 남겨 두었습니다.");
            return new Settings();
        }
    }

    private static readonly object SaveGate = new();

    /// <summary>Saves the settings, and a second copy beside them as the backup.</summary>
    public void Save()
    {
        lock (SaveGate)
        {
            Write();
            try { File.Copy(FilePath, BackupPath, overwrite: true); }
            catch (Exception ex) { Log.Write($"settings: backup not refreshed: {ex.Message}"); }
        }
    }

    /// <summary>Written to a new file first and then swapped in, so a crash part-way never leaves half a settings file.</summary>
    private void Write()
    {
        Directory.CreateDirectory(AppDataDir);
        string fresh = FilePath + ".new";
        File.WriteAllText(fresh, JsonSerializer.Serialize(this, JsonOptions));
        File.Move(fresh, FilePath, overwrite: true);
    }
}

/// <summary>One overlay page: what to load, which part of it to keep, and where it goes on the picture.</summary>
public sealed class OverlayLayer
{
    /// <summary>More than this many pages at once is not supported (each one is a browser page and a video input).</summary>
    public const int Max = 6;

    /// <summary>Stays the same for the layer's life; recorded overlay files are matched to their layer by it.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

    public string Name { get; set; } = "";

    /// <summary>The page to draw. May contain a secret token: never log it.</summary>
    public string Url { get; set; } = "";

    /// <summary>A picture, animated GIF or video on this PC to show instead of a web page. When set, it is what the layer shows.</summary>
    public string File { get; set; } = "";

    /// <summary>Words to show instead of a web page or a file. A file, when set, comes first; then these; then the address.</summary>
    public string Text { get; set; } = "";
    public string TextFont { get; set; } = "Malgun Gothic";
    /// <summary>Letter height in page pixels.</summary>
    public int TextSize { get; set; } = 72;
    public string TextColor { get; set; } = "#FFFFFF";
    public bool TextBold { get; set; } = true;
    /// <summary>Width of the line drawn around the letters, in page pixels; 0 for none.</summary>
    public int TextOutline { get; set; } = 4;
    public string TextOutlineColor { get; set; } = "#000000";

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsFile => !string.IsNullOrWhiteSpace(File);

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsText => !IsFile && !string.IsNullOrWhiteSpace(Text);

    /// <summary>Shown through a page Clipper writes itself (a file or words), not somebody else's web page.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool OwnPage => IsFile || IsText;

    /// <summary>The layer has something to show: a file, words or an address.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasSource => IsFile || IsText || !string.IsNullOrWhiteSpace(Url);

    public bool Enabled { get; set; } = true;

    /// <summary>The page's own size, like the width and height of an OBS browser source.</summary>
    public int Width { get; set; } = 800;
    public int Height { get; set; } = 600;

    /// <summary>Left edge and width as fractions of the picture's width, top edge as a fraction of its height.</summary>
    public double Left { get; set; } = 0.01;
    public double Top { get; set; } = 0.57;
    public double WidthFraction { get; set; } = 0.31;

    /// <summary>How much of the page to cut away on each side, as fractions of the page's width (left, right) and height (top, bottom).</summary>
    public double CropLeft { get; set; }
    public double CropTop { get; set; }
    public double CropRight { get; set; }
    public double CropBottom { get; set; }

    /// <summary>How solid the layer is drawn, 10-100 percent.</summary>
    public int Opacity { get; set; } = 100;

    /// <summary>The same three placement values for a vertical (9:16) export.</summary>
    public double VerticalLeft { get; set; } = 0.1;
    public double VerticalTop { get; set; } = 0.66;
    public double VerticalWidth { get; set; } = 0.8;

    /// <summary>
    /// When the layer is drawn: always | kill | death | both | kill2 | kill3 | kill4 | kill5. All but the first: only for a
    /// few seconds after my kill / death; the numbered ones only on that kill of a run of kills (kill5: the fifth and every one after).
    /// </summary>
    public string ShowWhen { get; set; } = "always";

    /// <summary>Kills count as one run while each follows the one before within this many seconds, and I have not died.</summary>
    public const int StreakSeconds = 45;

    /// <summary>How long a layer shown on a kill or death stays, in seconds.</summary>
    public double ShowSeconds { get; set; } = 4;

    // A video file: whether it starts over when it ends, how fast it plays, and whether its sound is played.
    public bool MediaLoop { get; set; } = true;
    public double MediaSpeed { get; set; } = 1;
    public bool MediaSound { get; set; }

    /// <summary>A video file whose sound is played while recording.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool PlaysSound => MediaSound && !string.IsNullOrWhiteSpace(File) && OverlayMedia.IsVideo(File);

    /// <summary>Turn clockwise, in degrees. The nearest quarter turn is done exactly; the rest (up to 45 degrees either way) is a tilt.</summary>
    public int Rotation { get; set; }

    /// <summary>Rounded corners: the radius as a percentage of the layer's shorter side, 0-50.</summary>
    public int Corner { get; set; }

    /// <summary>A line around whatever the layer draws, in pixels of the kept part of the page; 0 for none.</summary>
    public int Outline { get; set; }
    public string OutlineColor { get; set; } = "#FFFFFF";

    /// <summary>A soft shadow under whatever the layer draws: how dark, 0-100.</summary>
    public int Shadow { get; set; }

    /// <summary>How a layer shown on a kill or death comes in: none | fade | left | right | up | down | pop | zoom.</summary>
    public string Entrance { get; set; } = "none";

    /// <summary>How it goes out again: the same words (see <see cref="OverlayMedia.Entrances"/>).</summary>
    public string Exit { get; set; } = "none";

    /// <summary>Mirrored left to right (before turning).</summary>
    public bool Flip { get; set; }

    /// <summary>Drawn only for a while after a kill or death, not all the time.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Conditional => ShowWhen.Trim().ToLowerInvariant() is "kill" or "death" or "both" or "kill2" or "kill3" or "kill4" or "kill5";

    /// <param name="streak">For a kill: which kill of the run it is (1 for a first kill).</param>
    public bool ShowsOn(FeedEvent what, int streak = 1) => ShowWhen.Trim().ToLowerInvariant() switch
    {
        "kill" => what == FeedEvent.Kill,
        "death" => what == FeedEvent.Death,
        "both" => true,
        "kill2" => what == FeedEvent.Kill && streak == 2,
        "kill3" => what == FeedEvent.Kill && streak == 3,
        "kill4" => what == FeedEvent.Kill && streak == 4,
        "kill5" => what == FeedEvent.Kill && streak >= 5,
        _ => false
    };

    public OverlayLayer Clone() => (OverlayLayer)MemberwiseClone();

    /// <summary>What recording depends on; a change here needs the capture restarted.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string CaptureKey => string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"{Id}|{Enabled}|{Url}|{File}|{Width}x{Height}|{Left:0.####}|{Top:0.####}|{WidthFraction:0.####}|{OverlayLayout.Source(this)}|{Opacity}" +
        $"|{ShowWhen}|{ShowSeconds:0.##}|{MediaLoop}|{MediaSpeed:0.##}|{MediaSound}|{Rotation}|{Flip}" +
        $"|{Corner}|{Outline}|{OutlineColor}|{Shadow}|{Entrance}|{Exit}|{OverlayMedia.PageKey(this)}");
}

/// <summary>A set of layers kept under a name.</summary>
public sealed class OverlayPreset
{
    public string Name { get; set; } = "";
    public List<OverlayLayer> Layers { get; set; } = [];
}

/// <summary>Something that went wrong and that the person using Clipper should get to see.</summary>
public sealed record Problem(DateTime At, string Text, int Times);

public static class Log
{
    private static readonly object Gate = new();
    private static readonly List<Problem> Reported = [];

    /// <summary>Raised (on any thread) when a problem is reported or the list is cleared.</summary>
    public static event Action? ProblemsChanged;

    /// <summary>What has gone wrong since the list was last cleared, oldest first.</summary>
    public static IReadOnlyList<Problem> Problems
    {
        get { lock (Gate) return [.. Reported]; }
    }

    /// <summary>
    /// Notes a problem for the window to show, and in the log. The same text again only counts up
    /// (a recorder that keeps retrying does not flood the list). Never pass an overlay address: it holds a token.
    /// </summary>
    public static void Report(string text)
    {
        lock (Gate)
        {
            int at = Reported.FindIndex(x => x.Text == text);
            int times = at >= 0 ? Reported[at].Times + 1 : 1;
            if (at >= 0) Reported.RemoveAt(at);
            Reported.Add(new Problem(DateTime.Now, text, times));
            if (Reported.Count > 30) Reported.RemoveAt(0);
            if (times == 1) Write($"problem: {text}");
        }
        try { ProblemsChanged?.Invoke(); } catch { /* a listener's trouble is not the reporter's */ }
    }

    public static void ClearProblems()
    {
        lock (Gate) Reported.Clear();
        try { ProblemsChanged?.Invoke(); } catch { /* as above */ }
    }

    private static string FilePath => Path.Combine(Settings.AppDataDir, "clipper.log");

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Settings.AppDataDir);
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > 2_000_000) info.Delete();
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never take the app down.
        }
    }
}
