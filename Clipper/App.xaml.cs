using System.Diagnostics;
using System.Windows;
using SD = System.Drawing;
using WF = System.Windows.Forms;

namespace Clipper;

public partial class App : Application
{
    private Mutex? _mutex;
    private EventWaitHandle? _quitSignal;
    private long _problemToldAt = long.MinValue / 2;
    private Settings _settings = new();
    private ReplayRecorder? _recorder;
    private GlobalHotkey? _hotkey;
    private WF.NotifyIcon? _tray;
    private MainWindow? _window;
    private bool _saving;
    private ValorantWatcher? _valorant;
    private readonly ValorantKillFeed _valorantFeed = new();
    private readonly long _clock = Stopwatch.GetTimestamp();
    private HighlightAggregator? _highlights;
    private string _appliedCapture = "";
    private List<(OverlayHost Host, OverlayLayer Layer)> _overlays = []; // the layers' pages while recording, bottom one first
    private readonly List<OverlayRecorder> _overlayRecorders = [];
    private Task _overlayWork = Task.CompletedTask; // the latest overlay export / composite, so tests can wait for it
    private readonly object _overlayGate = new();
    private readonly List<string> _sessionKillClips = new(); // kill clips saved since Valorant started, for the end-of-session highlights

    /// <summary>The settings that need a capture restart when they change.</summary>
    private string CaptureKey => $"{_settings.MonitorIndex}|{_settings.VideoCodec}|{_settings.QualityLevel}|{_settings.AudioMode}" +
                                 $"|{_settings.OverlayMode}|{string.Join(";", _settings.ActiveLayers.Select(l => l.CaptureKey))}";

    public bool IsExiting { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Every window gets a dark title bar to go with its dark inside.
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((sender, _) => DarkTitleBar.Apply((Window)sender)));

        // "--analyze <report> <video>..." runs the Valorant kill detector over recorded clips.
        // Handled before the single-instance check so it works while Clipper itself is running.
        if (e.Args.Length >= 3 && e.Args[0] == "--analyze")
        {
            string ffmpeg = FfmpegLocator.Find(Settings.Load()) ?? "";
            try
            {
                foreach (var video in e.Args.Skip(2)) ValorantKillFeed.AnalyzeFile(ffmpeg, video, e.Args[1]);
            }
            catch (Exception ex)
            {
                File.AppendAllText(e.Args[1], $"ERROR: {ex}{Environment.NewLine}");
            }
            Shutdown();
            return;
        }
        // "--trim-test <report> <clip> <start> <end>": opens the trim preview, reports whether
        // it loaded, cuts the range, and writes both results.
        if (e.Args.Length >= 5 && e.Args[0] == "--trim-test")
        {
            _ = RunTrimTestAsync(e.Args[1], e.Args[2], double.Parse(e.Args[3], System.Globalization.CultureInfo.InvariantCulture),
                double.Parse(e.Args[4], System.Globalization.CultureInfo.InvariantCulture));
            return;
        }
        // "--overlay-test <report> <url> <seconds> [stallAfter]": runs the overlay page off-screen
        // and reports how many frames arrived and how transparent the last one is.
        if (e.Args.Length >= 4 && e.Args[0] == "--overlay-test")
        {
            _ = RunOverlayTestAsync(e.Args[1], e.Args[2], int.Parse(e.Args[3]), e.Args.Length > 4 ? int.Parse(e.Args[4]) : -1);
            return;
        }
        // "--layout-test <report>": where the overlay lands for a few known cases.
        if (e.Args.Length >= 2 && e.Args[0] == "--layout-test")
        {
            string Line(OverlayLayer l, int sw, int sh, bool vertical = false) { var p = OverlayLayout.Place(l, sw, sh, 800, 600, vertical); return $"{p.X},{p.Y},{p.W},{p.H}"; }
            File.WriteAllLines(e.Args[1],
            [
                Line(new OverlayLayer(), 2560, 1440),
                Line(new OverlayLayer { Left = 0.5, Top = 0.25, WidthFraction = 0.25 }, 2560, 1440),
                Line(new OverlayLayer { Left = 0.5, Top = 0.25, WidthFraction = 0.25 }, 1920, 1080),
                Line(new OverlayLayer { Left = 0.9, Top = 0.9, WidthFraction = 0.5 }, 2560, 1440),
                Line(new OverlayLayer { WidthFraction = double.NaN, Left = -3, Top = 7 }, 2560, 1440),
                Line(new OverlayLayer(), 1080, 1920, vertical: true)
            ]);
            Shutdown();
            return;
        }
        // "--overlay-add-test <report> <clip>": blends a clip's recorded overlay into it and reports the result.
        if (e.Args.Length >= 3 && e.Args[0] == "--overlay-add-test")
        {
            string result;
            var watch = Stopwatch.StartNew();
            try { result = Task.Run(() => ClipTools.AddOverlayAsync(Settings.Load(), e.Args[2])).GetAwaiter().GetResult(); }
            catch (Exception ex) { result = $"ERROR: {ex.Message}"; }
            File.WriteAllLines(e.Args[1], [result, watch.Elapsed.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)]);
            Shutdown();
            return;
        }
        // "--preview-test <report> <clip>": opens the overlay preview of a clip (off screen), reports whether it loaded, then
        // saves the real blend from it and reports that too.
        if (e.Args.Length >= 3 && e.Args[0] == "--preview-test")
        {
            _ = RunPreviewTestAsync(e.Args[1], e.Args[2]);
            return;
        }
        // "--layout-drag-test <report>": performs a few drags in the layout window's own arithmetic and writes the resulting pixel layouts.
        if (e.Args.Length >= 2 && e.Args[0] == "--layout-drag-test")
        {
            var lines = new List<string>();
            try
            {
                static Settings With(params OverlayLayer[] layers) => new() { OverlayLayers = [.. layers] };
                string Show(string what, (int X, int Y, int W, int H) p) => $"{what}: {p.X},{p.Y},{p.W},{p.H}";
                // 800x600 page shown 800 wide at 100,200 on a 2560x1440 picture: one page pixel is one picture pixel.
                OverlayLayer At() => new() { Id = "one", Name = "one", Left = 100 / 2560.0, Top = 200 / 1440.0, WidthFraction = 800 / 2560.0 };

                var window = new LayoutWindow(With(At()), 2560, 1440, null);
                lines.Add(Show("start", window.SimulateDrag("move", 0, 0)));
                lines.Add(Show("move right 0.25, down 0.25", window.SimulateDrag("move", 0.25, 0.25)));
                lines.Add(Show("bottom-right grip out by 0.1 of the width", window.SimulateDrag("br", 0.1, 0)));
                lines.Add(Show("top-left grip in by 0.1 of the width", window.SimulateDrag("tl", 0.1, 0)));
                lines.Add(Show("move far past the bottom-right", window.SimulateDrag("move", 5, 5)));
                lines.Add(Show("bottom-right grip far out (no room)", window.SimulateDrag("br", 5, 5)));
                lines.Add(Show("top-left grip far out (fills what fits)", window.SimulateDrag("tl", -5, -5)));
                window.Close();

                // Cropping with Alt + grip.
                window = new LayoutWindow(With(At()), 2560, 1440, null);
                lines.Add(Show("crop start", window.SimulateDrag("move", 0, 0)));
                lines.Add(Show("crop: bottom-right in by 200,100 px", window.SimulateDrag("br", -200 / 2560.0, -100 / 1440.0, true)) + Show(" source", window.SourceNow()));
                lines.Add(Show("crop: top-left in by 100,50 px", window.SimulateDrag("tl", 100 / 2560.0, 50 / 1440.0, true)) + Show(" source", window.SourceNow()));
                lines.Add(Show("resize cropped: bottom-right out by 500 px", window.SimulateDrag("br", 500 / 2560.0, 0)) + Show(" source", window.SourceNow()));
                lines.Add(Show("crop: top-left far out (all given back)", window.SimulateDrag("tl", -5, -5, true)) + Show(" source", window.SourceNow()));
                window.Close();

                window = new LayoutWindow(With(At()), 2560, 1440, null);
                var trim = window.SimulateTrim(206, 106, 400, 300);
                lines.Add(Show("auto trim to 400x300 at 206,106", trim.Place) + Show(" source", trim.Source));
                window.Close();

                // Side grips and snapping.
                window = new LayoutWindow(With(At()), 2560, 1440, null);
                lines.Add(Show("right grip out by 200 px", window.SimulateDrag("r", 200 / 2560.0, 0)));
                lines.Add(Show("top grip down by 150 px", window.SimulateDrag("t", 0, 150 / 1440.0)));
                lines.Add(Show("crop: left grip in by 100 px", window.SimulateDrag("l", 100 / 2560.0, 0, true)) + Show(" source", window.SourceNow()));
                window.Close();

                window = new LayoutWindow(With(At()), 2560, 1440, null);
                double reach = 8 / 2560.0;
                lines.Add(Show("move left by 95 px (5 from the edge: sticks)", window.SimulateDrag("move", -95 / 2560.0, 0, false, reach)));
                lines.Add(Show("move by 884,223 px (4 and 3 from the middle: sticks)", window.SimulateDrag("move", 884 / 2560.0, 223 / 1440.0, false, reach)));
                lines.Add(Show("move by 20,20 px (too far: free)", window.SimulateDrag("move", 20 / 2560.0, 20 / 1440.0, false, reach)));
                window.Close();

                // The crop view: mark a part of the page by dragging over it, then adjust the mark.
                window = new LayoutWindow(With(At()), 2560, 1440, null);
                var cut = window.SimulateCropView("new", 200, 100, 600, 400);
                lines.Add(Show("crop view: drag from 200,100 to 600,400", cut.Place) + Show(" source", cut.Source));
                cut = window.SimulateCropView("new", 700, 450, 300, 150);
                lines.Add(Show("crop view: drag backwards from 700,450 to 300,150", cut.Place) + Show(" source", cut.Source));
                cut = window.SimulateCropView("l", 300, 0, 350, 0);
                lines.Add(Show("crop view: left grip in by 50", cut.Place) + Show(" source", cut.Source));
                cut = window.SimulateCropView("move", 0, 0, -100, -50);
                lines.Add(Show("crop view: move the mark by -100,-50", cut.Place) + Show(" source", cut.Source));
                cut = window.SimulateCropView("new", 400, 300, 403, 302);
                lines.Add(Show("crop view: a 3 px slip (ignored)", cut.Place) + Show(" source", cut.Source));
                cut = window.SimulateCropView("new", -500, -500, 5000, 5000);
                lines.Add(Show("crop view: drag past every edge (whole page)", cut.Place) + Show(" source", cut.Source));
                window.Close();

                // Layers: each keeps its own place and crop, and the order can be changed.
                var two = With(At(), new OverlayLayer { Id = "two", Name = "two", Left = 0.5, Top = 0.5, WidthFraction = 0.25, CropLeft = 0.5 });
                window = new LayoutWindow(two, 2560, 1440, null);
                string Order(IEnumerable<OverlayLayer> layers) => string.Join(" < ", layers.Select(l => l.Name));
                lines.Add($"layers: {window.LayerCount}, bottom to top: {Order(two.OverlayLayers)}");
                window.SelectLayer(0);
                lines.Add(Show("layer one moved by 100,100 px", window.SimulateDrag("move", 100 / 2560.0, 100 / 1440.0)));
                window.SelectLayer(1);
                lines.Add(Show("layer two untouched", window.SimulateDrag("move", 0, 0)) + Show(" source", window.SourceNow()));
                window.SelectLayer(0);
                window.Press("forward");
                window.Press("duplicate");
                window.Press("add");
                var saved = window.SaveNow();
                lines.Add($"after forward, duplicate, add: {Order(saved)}; ids distinct: {saved.Select(l => l.Id).Distinct().Count() == saved.Count}");
                var one = saved.First(l => l.Id == "one");
                lines.Add(Show("saved place of one", OverlayLayout.Place(one, 2560, 1440, 800, 600)));
                window.SelectLayer(0);
                window.Press("delete");
                window.Press("delete");
                window.Press("delete");
                window.Press("delete");
                window.Press("delete"); // nothing left to delete: must do nothing
                lines.Add($"after deleting all: {window.SaveNow().Count} layer(s)");
                for (int i = 0; i < OverlayLayer.Max + 2; i++) window.Press("add");
                lines.Add($"after adding {OverlayLayer.Max + 2}: {window.SaveNow().Count} layer(s)");
                window.Close();

                // Vertical placement goes back to the layer it belongs to, and nothing else changes.
                var v = With(At(), new OverlayLayer { Id = "two", Name = "two" });
                window = new LayoutWindow(v, 1080, 1920, null, vertical: true, onlyIds: ["two"]);
                lines.Add($"vertical: {window.LayerCount} layer(s) shown");
                lines.Add(Show("vertical: move by 54,96 px", window.SimulateDrag("move", 54 / 1080.0, 96 / 1920.0)));
                window.SaveNow();
                lines.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"vertical saved: two at {v.OverlayLayers[1].VerticalLeft:0.###},{v.OverlayLayers[1].VerticalTop:0.###}; its normal place still {v.OverlayLayers[1].Left:0.###},{v.OverlayLayers[1].Top:0.###}; layers {v.OverlayLayers.Count}"));
                window.Close();

                // Turning and mirroring keep the middle; every step can be taken back and redone.
                window = new LayoutWindow(With(At()), 2560, 1440, null) { MergeQuickEdits = false };
                (int X, int Y, int W, int H) Do(string button) { window.Press(button); return window.PlaceNow(); }
                lines.Add(Show("turn 90", Do("rotate")));
                cut = window.SimulateCropView("new", 0, 0, 400, 600);
                lines.Add(Show("turned, cropped to the left half of the page", cut.Place) + Show(" source", cut.Source));
                lines.Add(Show("undo the crop", Do("undo")) + Show(" source", window.SourceNow()));
                lines.Add(Show("undo the turn", Do("undo")));
                lines.Add(Show("undo with nothing left", Do("undo")));
                lines.Add(Show("redo the turn", Do("redo")));
                lines.Add(Show("turn three more times (back upright)", (Do("rotate"), Do("rotate"), Do("rotate")).Item3));
                lines.Add(Show("flip", Do("flip")));
                window.SimulateDrag("move", 100 / 2560.0, 0);
                lines.Add(Show("moved 100 right, then undo", Do("undo")));
                lines.Add($"saved: turn {window.SaveNow()[0].Rotation}, flip {window.SaveNow()[0].Flip}");

                // Sets of layers: kept under a name, brought back, and the bringing back can be undone.
                lines.Add(window.Preset("save", "하나"));
                window.Press("duplicate");
                lines.Add(window.Preset("save", "둘"));
                lines.Add(window.Preset("load", "하나") + $" -> {window.LayerCount}: {window.Names()}");
                lines.Add(window.Preset("load", "둘") + $" -> {window.LayerCount}: {window.Names()}");
                window.Press("undo");
                lines.Add($"undo the load -> {window.LayerCount}: {window.Names()}");
                lines.Add(window.Preset("load", "없는 것"));
                lines.Add(window.Preset("save", "  "));
                window.Close();
                lines.Add($"sets stored: {string.Join(", ", Settings.Load().OverlayPresets.Select(x => $"{x.Name}({x.Layers.Count})"))}");

                // Words: the page fits them, and the letters keep their place when their size changes.
                window = new LayoutWindow(With(At()), 2560, 1440, null) { MergeQuickEdits = false };
                string Page() { var l = window.SaveNow()[0]; return $"page {l.Width}x{l.Height}"; }
                string Middle() { var q = window.PlaceNow(); return $"middle {q.X + q.W / 2},{q.Y + q.H / 2} size {q.W}x{q.H}"; }
                lines.Add($"before text: {Page()}, {Middle()}");
                window.EditSelected(l => l.Text = "더블 킬!");
                lines.Add($"text set: {Page()}, {Middle()}, text layer {window.SaveNow()[0].IsText}");
                window.EditSelected(l => l.TextSize = 144);
                lines.Add($"letters twice as big: {Page()}, {Middle()}");
                window.EditSelected(l => l.Text = "첫 줄\n둘째 줄은 더 길다");
                lines.Add($"two lines: {Page()}, {Middle()}");
                window.EditSelected(l => l.TextColor = "#FF0000");
                lines.Add($"colour only: {Page()}, {Middle()}");
                window.Press("undo");
                window.Press("undo");
                lines.Add($"two undone: {Page()}, {Middle()}, text '{window.SaveNow()[0].Text}'");
                window.EditSelected(l => l.Text = "");
                lines.Add($"text emptied: text layer {window.SaveNow()[0].IsText}, has something to show {window.SaveNow()[0].HasSource}");
                window.Close();

                // Tilt and effects: a quarter turn keeps the tilt, and the blended picture stays around the same middle.
                window = new LayoutWindow(With(At()), 2560, 1440, null) { MergeQuickEdits = false };
                string Fx()
                {
                    var l = window.SaveNow()[0];
                    var q = window.PlaceNow();
                    var fx = OverlayLayout.Effects(l, "e0", q.W, q.H, q.W / (double)OverlayLayout.Output(l).W, "rgba", q.X, q.Y);
                    return string.Create(System.Globalization.CultureInfo.InvariantCulture,
                        $"turn {OverlayLayout.Turned(l)} tilt {OverlayLayout.Tilt(l):0.#} box {q.X},{q.Y},{q.W},{q.H} drawn at {fx.X},{fx.Y} steps {fx.Chain.Split(',').Length - 1}");
                }
                lines.Add($"plain: {Fx()}");
                window.EditSelected(l => l.Rotation = 10);
                lines.Add($"tilt 10: {Fx()}");
                window.Press("rotate");
                lines.Add($"plus a quarter turn: {Fx()}");
                window.EditSelected(l => { l.Rotation = -30; l.Corner = 20; l.Outline = 6; l.Shadow = 60; });
                lines.Add($"tilt -30 with corner, outline, shadow: {Fx()}");
                lines.Add($"chain: {OverlayLayout.Effects(window.SaveNow()[0], "e0", 800, 600, 1, "rgba", 100, 200).Chain}");
                window.EditSelected(l => { l.Rotation = 0; l.Outline = 0; l.Shadow = 0; l.Corner = 0; });
                lines.Add($"all off again: {Fx()}");
                window.Close();

                // Grips of a tilted layer: the corner opposite the dragged one stays where it is on the screen.
                window = new LayoutWindow(With(At()), 2560, 1440, null) { MergeQuickEdits = false };
                window.EditSelected(l => l.Rotation = 30);
                (double X, double Y) Corner(int sx, int sy)
                {
                    var q = window.PlaceNow();
                    double cx = q.X + q.W / 2.0, cy = q.Y + q.H / 2.0, ox = sx * q.W / 2.0, oy = sy * q.H / 2.0, r = 30 * Math.PI / 180;
                    return (cx + ox * Math.Cos(r) - oy * Math.Sin(r), cy + ox * Math.Sin(r) + oy * Math.Cos(r));
                }
                string At2((double X, double Y) c) => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{c.X:0},{c.Y:0}");
                var topLeft = Corner(-1, -1);
                var grip = Corner(1, 1);
                lines.Add(Show("tilted 30", window.PlaceNow()) + $"; top-left corner on screen {At2(topLeft)}, bottom-right {At2(grip)}");
                // Pull the bottom-right grip 200 px further along the box's own diagonal direction.
                var box = window.PlaceNow();
                double along = Math.Atan2(box.H, box.W) + 30 * Math.PI / 180;
                window.SimulateDrag("br", 200 * Math.Cos(along) / 2560.0, 200 * Math.Sin(along) / 1440.0);
                lines.Add(Show("bottom-right grip pulled 200 px along the tilted diagonal", window.PlaceNow()) + $"; top-left corner on screen {At2(Corner(-1, -1))}, bottom-right {At2(Corner(1, 1))} (was {At2(grip)})");
                var right = Corner(1, 0);
                window.SimulateDrag("l", -100 * Math.Cos(30 * Math.PI / 180) / 2560.0, -100 * Math.Sin(30 * Math.PI / 180) / 1440.0);
                lines.Add(Show("left grip pulled 100 px outwards along the tilt", window.PlaceNow()) + $"; middle of the right side on screen {At2(Corner(1, 0))} (was {At2(right)})");
                window.Close();

                // Runs of kills.
                string Shows(string when) => string.Join("", Enumerable.Range(1, 6).Select(n => new OverlayLayer { ShowWhen = when }.ShowsOn(FeedEvent.Kill, n) ? "1" : "0"));
                lines.Add($"shown on kill 1-6: kill {Shows("kill")} kill2 {Shows("kill2")} kill3 {Shows("kill3")} kill4 {Shows("kill4")} kill5 {Shows("kill5")} death {Shows("death")}; kill3 on a death {new OverlayLayer { ShowWhen = "kill3" }.ShowsOn(FeedEvent.Death, 3)}");
            }
            catch (Exception ex)
            {
                lines.Add($"ERROR: {ex.Message}");
            }
            File.WriteAllLines(e.Args[1], lines);
            Shutdown();
            return;
        }
        // "--layout-shot <png> <clip> <url> [crop]": draws the layer window (off screen) over a frame of a clip, with
        // two layers of the page (optionally with the crop view open), and saves a picture of it.
        if (e.Args.Length >= 4 && e.Args[0] == "--layout-shot")
        {
            _ = RunLayoutShotAsync(e.Args[1], e.Args[2], e.Args[3], e.Args.Length > 4 && e.Args[4] == "crop");
            return;
        }
        // "--vertical-test <report> <clip>": makes the 9:16 copy of a clip and writes its path (or the error).
        if (e.Args.Length >= 3 && e.Args[0] == "--vertical-test")
        {
            string result;
            try { result = Task.Run(() => ClipTools.ExportVerticalAsync(Settings.Load(), e.Args[2])).GetAwaiter().GetResult(); }
            catch (Exception ex) { result = $"ERROR: {ex.Message}"; }
            File.WriteAllText(e.Args[1], result);
            Shutdown();
            return;
        }
        // "--settings-test <report>": loads the settings (bringing an old file up to date), saves them again when
        // running against a scratch data folder, and writes what the layers are. Addresses are never written out.
        if (e.Args.Length >= 2 && e.Args[0] == "--settings-test")
        {
            var loaded = Settings.Load();
            if (Environment.GetEnvironmentVariable("CLIPPER_DATA_DIR") is { Length: > 0 }) loaded.Save();
            var lines = new List<string> { $"mode {loaded.OverlayMode}, layers {loaded.OverlayLayers.Count}, active {loaded.ActiveLayers.Count}, records {loaded.OverlayActive}" };
            lines.AddRange(loaded.OverlayLayers.Select(l => l.CaptureKey.Replace(l.Url.Length > 0 ? l.Url : "\n", $"<address of {l.Url.Length} characters>") + $" name={l.Name}"));
            File.WriteAllLines(e.Args[1], lines);
            Shutdown();
            return;
        }
        // "--media-size-test <report> <file>...": the page size a file layer would be given for each file.
        if (e.Args.Length >= 3 && e.Args[0] == "--media-size-test")
        {
            var settings = Settings.Load();
            File.WriteAllLines(e.Args[1], e.Args.Skip(2).Select(file =>
            {
                var size = Task.Run(() => OverlayMedia.PageSizeAsync(settings, file)).GetAwaiter().GetResult();
                return $"{Path.GetFileName(file)}: {(size is { } s ? $"{s.Width}x{s.Height}" : "unreadable")} video={OverlayMedia.IsVideo(file)}";
            }));
            Shutdown();
            return;
        }
        // "--library-test <report> <name>...": what the clip list would call each file name.
        if (e.Args.Length >= 3 && e.Args[0] == "--library-test")
        {
            File.WriteAllLines(e.Args[1], e.Args.Skip(2).Select(name => { var d = ClipKinds.Describe(name); return $"{name} -> {d.Kind} [{d.Category}]"; }));
            Shutdown();
            return;
        }
        // "--window-shot <png>": draws the main window (off screen) with the clip list filled in and saves a picture of it.
        if (e.Args.Length >= 2 && e.Args[0] == "--window-shot")
        {
            _ = RunWindowShotAsync(e.Args[1], e.Args.Length > 2 ? e.Args[2] : "");
            return;
        }
        // "--merge <report> <clip>..." joins clips into one file and writes its path (or the error).
        if (e.Args.Length >= 4 && e.Args[0] == "--merge")
        {
            string result;
            try { result = Task.Run(() => ClipTools.MergeAsync(Settings.Load(), e.Args.Skip(2).ToList())).GetAwaiter().GetResult(); }
            catch (Exception ex) { result = $"ERROR: {ex.Message}"; }
            File.WriteAllText(e.Args[1], result);
            Shutdown();
            return;
        }
        // "--install" (or the installer's own file started plain) and "--uninstall"; "--quiet" skips the questions.
        bool quiet = e.Args.Contains("--quiet");
        if (e.Args.Contains("--install") || (Installer.IsSetupExe && e.Args.Length == 0))
        {
            RunInstall(quiet);
            return;
        }
        if (e.Args.Contains("--uninstall"))
        {
            RunUninstall(quiet);
            return;
        }
        // "--install-test <report>": installs into, then removes from, the folder named by CLIPPER_INSTALL_TEST_ROOT and writes what happened.
        if (e.Args.Length >= 2 && e.Args[0] == "--install-test")
        {
            var lines = new List<string>();
            try
            {
                if (Environment.GetEnvironmentVariable("CLIPPER_INSTALL_TEST_ROOT") is not { Length: > 0 } root) throw new InvalidOperationException("no test folder given");
                lines.Add($"install: {string.Join(", ", Installer.Install())}");
                lines.Add($"program file there: {File.Exists(Installer.InstalledExe)}, files {Directory.GetFiles(Installer.InstallDir, "*", SearchOption.AllDirectories).Length}");
                lines.Add($"shortcut: {string.Join(", ", Directory.GetFiles(Path.Combine(root, "menu")).Select(Path.GetFileName))}");
                lines.Add($"again over it: {string.Join(", ", Installer.Install())}");
                lines.Add($"uninstall: {string.Join(", ", Installer.Uninstall())}");
                lines.Add($"left: program folder {Directory.Exists(Installer.InstallDir)}, shortcuts {Directory.GetFiles(Path.Combine(root, "menu")).Length}");
            }
            catch (Exception ex)
            {
                lines.Add($"ERROR: {ex.Message}");
            }
            File.WriteAllLines(e.Args[1], lines);
            Shutdown();
            return;
        }
        // "--effects-shot <png> <clip>": blends the settings' picture-file layers over a frame of a clip with the same filter
        // steps a real blend uses, and saves the picture: what the layer editor's drawing is compared against.
        if (e.Args.Length >= 3 && e.Args[0] == "--effects-shot")
        {
            try
            {
                var settings = Settings.Load();
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                string frame = Path.Combine(Path.GetTempPath(), $"clipper-effects-shot-{Environment.ProcessId}.png");
                File.WriteAllBytes(frame, Task.Run(() => ClipTools.GrabFrameAsync(settings, e.Args[2])).GetAwaiter().GetResult());
                var size = Task.Run(() => ClipTools.ProbeSizeAsync(settings, e.Args[2])).GetAwaiter().GetResult();
                var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y", "-i", frame };
                var parts = new List<string>();
                string under = "[0:v]";
                var layers = settings.ActiveLayers.Where(l => l.IsFile).ToList();
                for (int i = 0; i < layers.Count; i++)
                {
                    var l = layers[i];
                    args.AddRange(["-i", l.File]);
                    var source = OverlayLayout.Source(l);
                    string shape = $",scale={l.Width}:{l.Height},crop={source.W}:{source.H}:{source.X}:{source.Y}:exact=1";
                    if (l.Flip) shape += ",hflip";
                    shape += OverlayLayout.Turned(l) switch { 90 => ",transpose=clock", 180 => ",hflip,vflip", 270 => ",transpose=cclock", _ => "" };
                    var shaped = OverlayLayout.Output(l);
                    var (x, y, w, h) = OverlayLayout.Place(l, size.Width, size.Height, shaped.W, shaped.H);
                    var effects = OverlayLayout.Effects(l, $"e{i}", w, h, w / (double)shaped.W, "rgba", x, y);
                    double opacity = OverlayLayout.Opacity(l);
                    string fade = opacity < 0.995 ? $",colorchannelmixer=aa={opacity.ToString("0.###", inv)}" : "";
                    string over = i == layers.Count - 1 ? "[v]" : $"[p{i}]";
                    parts.Add($"[{i + 1}:v]format=rgba{shape},scale={w}:{h}:flags=bilinear{fade}{effects.Chain}[o{i}];{under}[o{i}]overlay=x={effects.X}:y={effects.Y}:format=auto{over}");
                    under = over;
                }
                args.AddRange(["-filter_complex", string.Join(";", parts), "-map", "[v]", "-frames:v", "1", e.Args[1]]);
                var psi = new ProcessStartInfo(FfmpegLocator.Find(settings)!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
                foreach (string a in args) psi.ArgumentList.Add(a);
                using var proc = Process.Start(psi)!;
                string err = proc.StandardError.ReadToEnd();
                proc.WaitForExit();
                File.Delete(frame);
                if (proc.ExitCode != 0) File.WriteAllText(e.Args[1] + ".error.txt", err);
            }
            catch (Exception ex)
            {
                File.WriteAllText(e.Args[1] + ".error.txt", ex.ToString());
            }
            Shutdown();
            return;
        }
        // "--motion-test <report> <file> <page>": shows layers of a picture file and of a web page for a moment, as a kill would,
        // and writes where the drawn part of the frame was while they came in, stood and went out.
        if (e.Args.Length >= 4 && e.Args[0] == "--motion-test")
        {
            _ = RunMotionTestAsync(e.Args[1], e.Args[2], e.Args[3]);
            return;
        }
        // "--update-test <report>": what the update check finds (at CLIPPER_UPDATE_TEST_BASE), and whether the installer it names is fetched and accepted.
        if (e.Args.Length >= 2 && e.Args[0] == "--update-test")
        {
            var lines = new List<string>();
            try
            {
                var settings = Settings.Load();
                lines.Add($"repository: '{Updater.Repo(settings)}', this version {Installer.Version}");
                var found = Task.Run(() => Updater.CheckAsync(settings)).GetAwaiter().GetResult();
                lines.Add(found == null ? "found: nothing newer" : $"found: {found.Version}, {found.Size} bytes");
                if (found != null)
                {
                    string file = Task.Run(() => Updater.FetchAsync(found, null, CancellationToken.None)).GetAwaiter().GetResult();
                    lines.Add($"fetched: {Path.GetFileName(file)}, {new FileInfo(file).Length} bytes");
                    File.Delete(file);
                }
            }
            catch (Exception ex)
            {
                lines.Add($"ERROR: {ex.Message}");
            }
            lines.Add($"left in the temporary folder: {(Directory.Exists(Path.Combine(Path.GetTempPath(), "clipper-update")) ? Directory.GetFiles(Path.Combine(Path.GetTempPath(), "clipper-update")).Length : 0)}");
            File.WriteAllLines(e.Args[1], lines);
            Shutdown();
            return;
        }
        // "--ffmpeg-setup-test <report>": fetches ffmpeg into the scratch data folder (from CLIPPER_FFMPEG_TEST_URL) and writes what happened.
        if (e.Args.Length >= 2 && e.Args[0] == "--ffmpeg-setup-test")
        {
            var lines = new List<string>();
            try
            {
                if (Environment.GetEnvironmentVariable("CLIPPER_DATA_DIR") is not { Length: > 0 }) throw new InvalidOperationException("no scratch data folder");
                long last = 0, total = 0;
                var progress = new Progress<(long Done, long Total)>(x => { last = Math.Max(last, x.Done); total = x.Total; });
                string got = Task.Run(() => FfmpegSetup.GetAsync(progress, CancellationToken.None)).GetAwaiter().GetResult();
                lines.Add($"got: {Path.GetFileName(got)} in the data folder {got.StartsWith(Settings.AppDataDir, StringComparison.OrdinalIgnoreCase)}");
                lines.Add($"files: {string.Join(", ", Directory.GetFiles(FfmpegSetup.Folder).Select(Path.GetFileName).Order())}");
                lines.Add($"found by the locator: {string.Equals(FfmpegLocator.Find(new Settings()), got, StringComparison.OrdinalIgnoreCase) || FfmpegLocator.Find(new Settings()) != null}");
            }
            catch (Exception ex)
            {
                lines.Add($"ERROR: {ex.Message}");
                lines.Add($"left behind: {(Directory.Exists(FfmpegSetup.Folder) ? string.Join(", ", Directory.GetFiles(FfmpegSetup.Folder).Select(Path.GetFileName)) : "")}");
            }
            File.WriteAllLines(e.Args[1], lines);
            Shutdown();
            return;
        }
        // "--settings-safety-test <report>": what loading makes of a damaged settings file, in the scratch data folder.
        if (e.Args.Length >= 2 && e.Args[0] == "--settings-safety-test")
        {
            var lines = new List<string>();
            try
            {
                if (Environment.GetEnvironmentVariable("CLIPPER_DATA_DIR") is not { Length: > 0 }) throw new InvalidOperationException("no scratch data folder");
                string file = Path.Combine(Settings.AppDataDir, "settings.json");
                foreach (string old in Directory.GetFiles(Settings.AppDataDir, "settings*")) File.Delete(old);
                var first = new Settings { ClipSeconds = 45, OverlayLayers = [new OverlayLayer { Name = "하나" }] };
                first.Save();
                first.ClipSeconds = 60;
                first.Save();
                lines.Add($"saved twice: loads {Settings.Load().ClipSeconds}s, backup there {File.Exists(Path.Combine(Settings.AppDataDir, "settings.backup.json"))}");
                File.WriteAllText(file, "{ \"ClipSeconds\": 9");
                var recovered = Settings.Load();
                lines.Add($"cut short: loads {recovered.ClipSeconds}s with {recovered.OverlayLayers.Count} layer(s); problems {Log.Problems.Count}; put aside {Directory.GetFiles(Settings.AppDataDir, "settings.broken-*").Length}");
                lines.Add($"file readable again: {Settings.Load().ClipSeconds}s, problems still {Log.Problems.Count}");
                File.WriteAllText(file, "");
                File.Delete(Path.Combine(Settings.AppDataDir, "settings.backup.json"));
                var fresh = Settings.Load();
                lines.Add($"empty and no backup: loads {fresh.ClipSeconds}s (the default); problems {Log.Problems.Count}");
                lines.AddRange(Log.Problems.Select(x => $"  {x.Text} x{x.Times}"));
                Log.Report("같은 문제");
                Log.Report("같은 문제");
                lines.Add($"the same problem twice: {Log.Problems.Count} listed, last x{Log.Problems[^1].Times}");
            }
            catch (Exception ex)
            {
                lines.Add($"ERROR: {ex.Message}");
            }
            File.WriteAllLines(e.Args[1], lines);
            Shutdown();
            return;
        }
        _mutex = new Mutex(true, "Clipper.SingleInstance", out bool isFirst);
        if (!isFirst)
        {
            MessageBox.Show("Clipper가 이미 실행 중입니다. 트레이 아이콘을 확인하세요.", "Clipper");
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Write($"unhandled: {args.Exception}");
            Log.Report($"예기치 못한 오류: {args.Exception.Message}");
            args.Handled = true;
        };

        // An installer (or uninstaller) asks a running Clipper to quit through this, so its files can be replaced.
        _quitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, Installer.QuitEventName);
        ThreadPool.RegisterWaitForSingleObject(_quitSignal, (_, _) => Dispatcher.BeginInvoke(Quit), null, Timeout.Infinite, executeOnlyOnce: true);

        _settings = Settings.Load();
        // A stand-in "game" for the automated check of sound: the process whose id is given.
        Func<int?> game = int.TryParse(Environment.GetEnvironmentVariable("CLIPPER_TEST_GAME_PID"), out int testGame) && e.Args.Contains("--selftest")
            ? () => testGame
            : ValorantWatcher.FindProcessId;
        _recorder = new ReplayRecorder(_settings) { GameProcessId = game, OverlaySoundProcessId = LayerSoundProcessId };
        _recorder.ClipSaved += (path, startUtc, seconds) => _overlayWork = SaveOverlayForClipAsync(path, startUtc, seconds);

        if (e.Args.Length >= 2 && e.Args[0] == "--selftest")
        {
            // An optional third value: seconds into the run at which a kill is pretended, to test layers shown on a kill;
            // an optional fourth: how many kills, a second apart.
            _ = RunSelfTestAsync(e.Args[1], e.Args.Length > 2 ? double.Parse(e.Args[2], System.Globalization.CultureInfo.InvariantCulture) : -1,
                e.Args.Length > 3 ? int.Parse(e.Args[3]) : 1);
            return;
        }

        _hotkey = new GlobalHotkey();
        _hotkey.Pressed += () => _ = SaveClipAsync(ManualLabel());

        CreateTray();
        // A new problem while the window is closed: say so from the tray, at most once a minute.
        Log.ProblemsChanged += () => Dispatcher.BeginInvoke(() =>
        {
            if (Log.Problems.LastOrDefault() is not { Times: 1 } latest || _window?.IsVisible == true) return;
            if (Environment.TickCount64 - _problemToldAt < 60_000) return;
            _problemToldAt = Environment.TickCount64;
            _tray?.ShowBalloonTip(5000, "Clipper에 문제가 있습니다", latest.Text, WF.ToolTipIcon.Warning);
        });

        // A newer version: looked for a little after starting, then once a day; said once from the tray when the window is closed.
        Updater.FoundChanged += () => Dispatcher.BeginInvoke(() =>
        {
            if (Updater.Found is { } found && _window?.IsVisible != true)
                _tray?.ShowBalloonTip(8000, "Clipper 새 버전", $"버전 {found.Version}이(가) 나왔습니다. Clipper 창을 열면 받아서 설치할 수 있습니다.", WF.ToolTipIcon.Info);
        });
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30));
            while (!IsExiting)
            {
                if (_settings.CheckUpdates) await Updater.CheckAsync(_settings);
                await Task.Delay(TimeSpan.FromHours(24));
            }
        });

        // Detected kills go through an aggregator, which merges a fight into one clip.
        _highlights = new HighlightAggregator(_settings);
        _highlights.ClipRequested += request =>
            Dispatcher.BeginInvoke(() => _ = SaveClipAsync(request.Label, request.Seconds));


        _valorant = new ValorantWatcher();
        // The kill-feed corner of the screen, a few frames a second. Always tapped (it is cheap);
        // frames are only analysed while Valorant is running and its auto-clips are enabled.
        _recorder.Tap = new FrameTap(ValorantKillFeed.RoiX, ValorantKillFeed.RoiY, ValorantKillFeed.RoiW, ValorantKillFeed.RoiH,
            ValorantKillFeed.FrameWidth, ValorantKillFeed.FrameHeight, ValorantKillFeed.Fps, OnValorantFrame);

        _window = new MainWindow(_settings, _recorder, _valorant, () => _ = SaveClipAsync(ManualLabel()), ApplySettings);
        // "--tray" (used by start-with-Windows) keeps the window closed until asked for.
        if (!e.Args.Contains("--tray")) _window.Show();
        Task.Run(() => ClipTools.RemoveOldClips(_settings));

        RegisterHotkey();
        _appliedCapture = CaptureKey;
        // If already recording when the game starts or exits, restart so the audio source follows it.
        _valorant.StatusChanged += _ => SyncRecording(restart: !_settings.RecordOnlyInGame && _settings.AudioMode == "game");
        _valorant.StatusChanged += _ =>
        {
            if (_valorant?.IsRunning == false) Task.Run(MergeSessionAsync);
        };
        SyncRecording();
    }

    /// <summary>
    /// Entry point every clip goes through: the hotkey uses the configured clip length, the
    /// kill detector passes a label and the length that covers the fight.
    /// </summary>
    public async Task SaveClipAsync(string? label = null, int? seconds = null)
    {
        if (_recorder == null || _saving) return;
        _saving = true;
        try
        {
            string path = await _recorder.SaveClipAsync(seconds ?? _settings.ClipSeconds, label);
            if (label != null && label.StartsWith("Valorant_", StringComparison.Ordinal) && label.Contains("Kill"))
            {
                lock (_sessionKillClips) _sessionKillClips.Add(path);
            }
            System.Media.SystemSounds.Asterisk.Play();
            _tray?.ShowBalloonTip(2500, "클립 저장됨", Path.GetFileName(path), WF.ToolTipIcon.Info);
            _ = Task.Run(() => ClipTools.RemoveOldClips(_settings));
            _window?.RefreshClips();
        }
        catch (Exception ex)
        {
            Log.Write($"save failed: {ex.Message}");
            Log.Report($"클립 저장 실패: {ex.Message}");
            System.Media.SystemSounds.Hand.Play();
            _tray?.ShowBalloonTip(4000, "클립 저장 실패", ex.Message, WF.ToolTipIcon.Error);
        }
        finally
        {
            _saving = false;
        }
    }

    /// <summary>
    /// When Valorant closes: joins the kill clips saved while it ran into one file, oldest
    /// first (if that is switched on and there are at least two). The clips themselves stay.
    /// </summary>
    private async Task MergeSessionAsync()
    {
        List<string> clips;
        lock (_sessionKillClips)
        {
            clips = [.. _sessionKillClips];
            _sessionKillClips.Clear();
        }
        if (!_settings.ValorantAutoHighlights || clips.Count < 2) return;
        try
        {
            // Let the last clip, and an overlay being blended into it, finish first.
            await Task.Delay(3000).ConfigureAwait(false);
            try { await _overlayWork.ConfigureAwait(false); } catch { /* reported where it happened */ }

            string output = await ClipTools.MergeAsync(_settings, ClipTools.ForHighlights(clips), "Valorant_Highlights").ConfigureAwait(false);
            _ = Dispatcher.BeginInvoke(() =>
            {
                _tray?.ShowBalloonTip(3000, "하이라이트 저장됨", Path.GetFileName(output), WF.ToolTipIcon.Info);
                _window?.RefreshClips();
            });
        }
        catch (Exception ex)
        {
            Log.Write($"session highlights failed: {ex.Message}");
            Log.Report($"게임 종료 후 킬 클립 합치기 실패: {ex.Message}");
        }
    }

    private void OnValorantFrame(byte[] frame, int width, int height)
    {
        if (_valorant?.IsRunning != true || !_settings.ValorantEnabled) return;

        double time = Stopwatch.GetElapsedTime(_clock).TotalSeconds;
        foreach (var what in _valorantFeed.ProcessFrame(frame, width, height, time, out _, out _))
        {
            ShowLayersFor(what);
            if (what == FeedEvent.Death && !_settings.ValorantClipDeaths) continue;
            _highlights?.Mark(what, _settings.ValorantPreSeconds, _settings.ValorantPostSeconds);
        }
    }
    /// <summary>Manual clips taken while Valorant runs are tagged, so they are easy to find later.</summary>
    private string? ManualLabel() => _valorant?.IsRunning == true ? "Valorant" : null;

    private async Task RunOverlayTestAsync(string report, string url, int seconds, int stallAfter)
    {
        string line;
        try
        {
            // Size and crop from the first layer in the settings (800x600, whole page, when there is none).
            var layer = Settings.Load().OverlayLayers.FirstOrDefault()?.Clone() ?? new OverlayLayer();
            // A path instead of an address tests a file layer (picture, GIF or video).
            if (System.IO.File.Exists(url)) layer.File = url;
            else layer.Url = url;
            using var host = OverlayHost.FromLayer(layer);
            byte[]? last = null;
            host.Frame += frame => last = frame; // the host reuses one buffer, so this is always the newest
            if (stallAfter >= 0)
            {
                await Task.Delay(stallAfter * 1000);
                host.RunScript("document.body.innerHTML = ''; while (true) {}");
                await Task.Delay((seconds - stallAfter) * 1000);
            }
            else
            {
                await Task.Delay(seconds * 1000);
            }

            long transparent = 0, partial = 0, opaque = 0;
            if (last != null)
            {
                for (int i = 3; i < last.Length; i += 4)
                {
                    if (last[i] == 0) transparent++;
                    else if (last[i] == 255) opaque++;
                    else partial++;
                }
            }
            double total = Math.Max(1, transparent + partial + opaque);
            line = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"size={host.Width}x{host.Height} page={host.PageFrames} emitted={host.EmittedFrames} ready={host.Ready} failed={host.Failed} transparent={100 * transparent / total:0.0} partial={100 * partial / total:0.0} opaque={100 * opaque / total:0.0}");
        }
        catch (Exception ex)
        {
            line = $"ERROR: {ex.Message}";
        }
        File.WriteAllText(report, line);
        Shutdown();
    }

    private async Task RunWindowShotAsync(string png, string what)
    {
        try
        {
            var settings = Settings.Load();
            using var recorder = new ReplayRecorder(settings);
            using var valorant = new ValorantWatcher();
            var window = new MainWindow(settings, recorder, valorant, () => { }, () => { })
            {
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = -6000, ShowInTaskbar = false, ShowActivated = false
            };
            window.Show();
            await Task.Delay(8000); // thumbnails are made one at a time
            if (what == "settings") window.ShowSettings(true);
            else if (what != "empty") window.ChooseFirstClip();
            await Task.Delay(3000);
            if (what.StartsWith("play:"))
            {
                // "play:<report>": plays the first clip here in the window and writes how that went.
                var lines = new List<string> { $"before: {window.PlayerState()}" };
                window.PressPlay();
                for (int i = 0; i < 40 && !window.PlayerState().StartsWith("playing"); i++) await Task.Delay(500);
                lines.Add($"after pressing play: {window.PlayerState()}");
                await Task.Delay(1500);
                lines.Add($"1.5 s later: {window.PlayerState()}");
                window.PressPlay();
                await Task.Delay(300);
                lines.Add($"after pressing again: {window.PlayerState()}");
                window.ShowSettings(true);
                window.ShowSettings(false);
                window.Close();
                await Task.Delay(300);
                lines.Add($"after closing the window: {window.PlayerState()}");
                File.WriteAllLines(what[5..], lines);
                Shutdown();
                return;
            }

            var content = (FrameworkElement)window.Content;
            var shot = new System.Windows.Media.Imaging.RenderTargetBitmap((int)content.ActualWidth, (int)content.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            if (content is System.Windows.Controls.Panel panel && panel.Background == null) panel.Background = window.Background; // the window's own colour is not part of its content
            await Task.Delay(100);
            shot.Render(content);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(shot));
            using (var file = File.Create(png)) encoder.Save(file);
            IsExiting = true;
            window.Close();
        }
        catch (Exception ex)
        {
            File.WriteAllText(png + ".error.txt", ex.ToString());
        }
        Shutdown();
    }

    private async Task RunLayoutShotAsync(string png, string clip, string url, bool cropView)
    {
        try
        {
            // "settings" in place of an address: the layers of the settings in the data folder.
            var settings = url == "settings" ? Settings.Load() : new Settings
            {
                OverlayLayers =
                [
                    new OverlayLayer { Name = "전체", Url = url, Left = 0.04, Top = 0.5, WidthFraction = 0.28 },
                    new OverlayLayer { Name = "잘라낸 것", Url = url, Left = 0.6, Top = 0.1, WidthFraction = 0.2, CropLeft = 0.5, CropBottom = 0.5, Opacity = 60 }
                ]
            };
            var image = new System.Windows.Media.Imaging.BitmapImage();
            image.BeginInit();
            image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            image.StreamSource = new MemoryStream(await ClipTools.GrabFrameAsync(settings, clip));
            image.EndInit();

            var window = new LayoutWindow(settings, image.PixelWidth, image.PixelHeight, image)
            {
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = -6000, ShowInTaskbar = false, ShowActivated = false
            };
            window.Show();
            await Task.Delay(4000); // let the pages load and a few frames arrive
            if (cropView)
            {
                window.ShowCropView();
                await Task.Delay(500);
            }

            var content = (FrameworkElement)window.Content;
            var shot = new System.Windows.Media.Imaging.RenderTargetBitmap((int)content.ActualWidth, (int)content.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            if (content is System.Windows.Controls.Panel panel && panel.Background == null) panel.Background = window.Background; // the window's own colour is not part of its content
            await Task.Delay(100);
            shot.Render(content);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(shot));
            using (var file = File.Create(png)) encoder.Save(file);
            window.Close();
        }
        catch (Exception ex)
        {
            File.WriteAllText(png + ".error.txt", ex.ToString());
        }
        Shutdown();
    }

    private async Task RunPreviewTestAsync(string report, string clip)
    {
        var lines = new List<string>();
        try
        {
            var watch = Stopwatch.StartNew();
            var window = new PreviewWindow(Settings.Load(), clip, _ => Task.FromResult(false))
            {
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = -6000, ShowInTaskbar = false, ShowActivated = false
            };
            window.Show();
            var opened = await Task.WhenAny(window.Opened, Task.Delay(90000)) == window.Opened ? await window.Opened : "failed: timeout";
            lines.Add($"preview: {opened} after {watch.Elapsed.TotalSeconds:0.0}s");
            lines.Add($"copies in the temporary folder while open: {Directory.GetFiles(Path.GetTempPath(), "clipper-overlay-preview-*.mp4").Length}");
            window.Close();
            await Task.Delay(2500);
            lines.Add($"copies left after closing: {Directory.GetFiles(Path.GetTempPath(), "clipper-overlay-preview-*.mp4").Length}");
        }
        catch (Exception ex)
        {
            lines.Add($"ERROR: {ex.Message}");
        }
        File.WriteAllLines(report, lines);
        Shutdown();
    }

    private async Task RunTrimTestAsync(string report, string clip, double start, double end)
    {
        var lines = new List<string>();
        try
        {
            var settings = Settings.Load();
            var window = new TrimWindow(settings, clip);
            window.Show();
            var opened = await Task.WhenAny(window.Opened, Task.Delay(15000)) == window.Opened ? await window.Opened : "failed: timeout";
            lines.Add($"preview: {opened}");
            window.Close();

            var (output, exact) = await ClipTools.TrimAsync(settings, clip, start, end);
            lines.Add($"trim: {output}");
            lines.Add($"exact: {exact}");
        }
        catch (Exception ex)
        {
            lines.Add($"ERROR: {ex.Message}");
        }
        File.WriteAllLines(report, lines);
        Shutdown();
    }

    /// <summary>
    /// Opens the overlay layers' pages (if any are configured and they are not already open) and
    /// hands them to whatever uses them in the current mode. The pages only run while recording does.
    /// </summary>
    private void StartOverlay()
    {
        var recorder = _recorder;
        if (recorder == null) return;
        lock (_overlayGate)
        {
            if (!_settings.OverlayActive)
            {
                recorder.Overlays = [];
                recorder.SetStatusNote("");
                return;
            }
            if (_overlays.Count == 0)
            {
                // Copies: editing the layers later must not change a recording under way (applying them restarts it).
                // Recorded separately, a layer's whole page is kept, so its crop and turn can still be changed afterwards.
                bool wholePage = _settings.OverlayMode.Trim().ToLowerInvariant() is "separate" or "separate-auto";
                var started = _overlays = _settings.ActiveLayers.Select(l => l.Clone()).Select(l => (Host: OverlayHost.FromLayer(l, wholePage), Layer: l)).ToList();
                foreach (var (host, layer) in started)
                {
                    string name = string.IsNullOrWhiteSpace(layer.Name) ? "이름 없는 레이어" : layer.Name.Trim();
                    host.OnFailed = reason => Log.Report($"오버레이 레이어 '{name}': {reason}");
                    if (host.Failed is { } already) Log.Report($"오버레이 레이어 '{name}': {already}");
                }
                Log.Write($"overlay: {started.Count} layer(s), mode {_settings.OverlayMode}");
                recorder.SetStatusNote("오버레이 연결 중");
                // Say plainly whether the overlays made it: a clip silently missing one is worse than a note.
                _ = Task.Run(async () =>
                {
                    for (int i = 0; i < 20 && started.Any(o => !o.Host.Ready && o.Host.Failed == null); i++) await Task.Delay(500);
                    lock (_overlayGate)
                    {
                        if (!ReferenceEquals(_overlays, started)) return;
                        int ready = started.Count(o => o.Host.Ready);
                        recorder.SetStatusNote(ready == 0 ? "오버레이 없음" : started.Count == 1 ? "오버레이" : $"오버레이 {ready}/{started.Count}");
                    }
                });
            }
            recorder.Overlays = _overlays;

            // "Record separately": each layer gets its own rolling buffer next to the game's.
            bool separate = _settings.OverlayMode.Trim().ToLowerInvariant() is "separate" or "separate-auto";
            if (separate && _overlayRecorders.Count == 0)
            {
                foreach (var (host, layer) in _overlays)
                {
                    var overlayRecorder = new OverlayRecorder(_settings, host, layer.Id, wholePage: true);
                    overlayRecorder.Start();
                    _overlayRecorders.Add(overlayRecorder);
                }
            }
        }
    }

    /// <summary>
    /// The layers' browser process, when one of the running layers is a video that plays its sound; null otherwise.
    /// Called as recording starts, right after the pages were opened, so it waits a few seconds for the browser.
    /// </summary>
    private int? LayerSoundProcessId()
    {
        List<(OverlayHost Host, OverlayLayer Layer)> overlays;
        lock (_overlayGate) overlays = _overlays;
        var sounding = overlays.Where(o => o.Layer.PlaysSound).Select(o => o.Host).ToList();
        if (sounding.Count == 0) return null;
        for (int i = 0; i < 50; i++)
        {
            if (sounding.FirstOrDefault(h => h.BrowserProcessId != 0) is { } host) return host.BrowserProcessId;
            if (sounding.All(h => h.Failed != null)) break;
            Thread.Sleep(100);
        }
        Log.Write("layer sound: the browser did not start in time; not mixed in for this run");
        return null;
    }

    /// <summary>In the separate modes: keeps the overlay footage that belongs to a clip just saved, and blends it in if set to.</summary>
    private async Task SaveOverlayForClipAsync(string clip, DateTime startUtc, double seconds)
    {
        List<OverlayRecorder> recorders;
        lock (_overlayGate) recorders = [.. _overlayRecorders];
        if (recorders.Count == 0) return;
        try
        {
            var saved = await Task.WhenAll(recorders.Select(r => r.ExportAsync(clip, startUtc, seconds))).ConfigureAwait(false);
            if (saved.All(path => path == null) || _settings.OverlayMode.Trim().ToLowerInvariant() != "separate-auto") return;
            await ClipTools.AddOverlayAsync(_settings, clip).ConfigureAwait(false);
            _ = Dispatcher.BeginInvoke(() => _window?.RefreshClips());
        }
        catch (Exception ex)
        {
            Log.Write($"overlay for clip failed: {ex.Message}");
            Log.Report($"클립의 오버레이 처리 실패: {ex.Message}");
        }
    }

    /// <summary>Brings up the layers that are shown only on this kind of moment, for as long as each is set to stay.</summary>
    private void ShowLayersFor(FeedEvent what)
    {
        lock (_overlayGate)
        {
            // Which kill of a run this is: kills count as one run while each follows the last within a while and I have not died.
            long now = Environment.TickCount64;
            if (what == FeedEvent.Kill)
            {
                _killStreak = now - _lastKillAt <= OverlayLayer.StreakSeconds * 1000 ? _killStreak + 1 : 1;
                _lastKillAt = now;
            }
            else if (what == FeedEvent.Death)
            {
                _killStreak = 0;
            }
            foreach (var (host, layer) in _overlays)
            {
                if (layer.ShowsOn(what, _killStreak)) host.ShowFor(layer.ShowSeconds);
            }
        }
    }

    private async Task RunMotionTestAsync(string report, string file, string page)
    {
        var lines = new List<string>();
        try
        {
            var cases = new (string Name, OverlayLayer Layer, bool Whole)[]
            {
                ("file, in from the left, out downwards", new OverlayLayer { File = file, Width = 400, Height = 200, ShowWhen = "kill", Entrance = "left", Exit = "down" }, false),
                ("web page, left half kept, turned 90, whole page: in from below, out shrinking",
                    new OverlayLayer { Url = page, ShowWhen = "kill", CropRight = 0.5, Rotation = 90, Entrance = "up", Exit = "pop" }, true),
                ("web page, in shrinking into place, out fading", new OverlayLayer { Url = page, ShowWhen = "both", Entrance = "zoom", Exit = "fade" }, false),
                ("web page, no movement chosen", new OverlayLayer { Url = page, ShowWhen = "kill" }, false),
            };
            foreach (var (name, layer, whole) in cases)
            {
                using var host = OverlayHost.FromLayer(layer, whole);
                var samples = new List<(long At, int X0, int Y0, int X1, int Y1, int Alpha)>();
                long start = 0;
                host.Frame += frame =>
                {
                    if (start == 0) return;
                    int w = host.Width, h = host.Height, x0 = w, y0 = h, x1 = -1, y1 = -1, alpha = 0;
                    for (int y = 0; y < h; y += 2)
                    {
                        for (int x = 0; x < w; x += 2)
                        {
                            int a = frame[(y * w + x) * 4 + 3];
                            if (a == 0) continue;
                            if (a > alpha) alpha = a;
                            if (x < x0) x0 = x;
                            if (x > x1) x1 = x;
                            if (y < y0) y0 = y;
                            if (y > y1) y1 = y;
                        }
                    }
                    lock (samples) samples.Add((Environment.TickCount64 - start, x0, y0, x1, y1, alpha));
                };
                for (int i = 0; i < 40 && !host.Ready; i++) await Task.Delay(250);
                await Task.Delay(1500);
                start = Environment.TickCount64;
                await Task.Delay(100);
                long shown = Environment.TickCount64 - start;
                host.ShowFor(1.5);
                await Task.Delay(2100);
                lines.Add($"{name} ({host.Width}x{host.Height}, ready {host.Ready}):");
                List<(long At, int X0, int Y0, int X1, int Y1, int Alpha)> taken;
                lock (samples) taken = [.. samples];
                foreach (int at in new[] { -50, 60, 150, 300, 440, 800, 1150, 1300, 1420, 1480, 1600 })
                {
                    var s = taken.OrderBy(x => Math.Abs(x.At - shown - at)).First();
                    lines.Add(s.X1 < 0 ? $"  {at,5} ms: empty" : $"  {at,5} ms: x {s.X0}-{s.X1}, y {s.Y0}-{s.Y1}, solid {s.Alpha * 100 / 255}%");
                }
            }
        }
        catch (Exception ex)
        {
            lines.Add($"ERROR: {ex.Message}");
        }
        File.WriteAllLines(report, lines);
        Shutdown();
    }

    private int _killStreak;
    private long _lastKillAt = long.MinValue / 2;

    private void StopOverlay()
    {
        lock (_overlayGate)
        {
            if (_recorder is { } recorder)
            {
                recorder.Overlays = [];
                recorder.SetStatusNote("");
            }
            foreach (var overlayRecorder in _overlayRecorders) overlayRecorder.Dispose();
            _overlayRecorders.Clear();
            foreach (var (host, _) in _overlays) host.Dispose();
            _overlays = [];
        }
    }

    private void RunInstall(bool quiet)
    {
        bool update = Installer.IsInstalled;
        if (!quiet && MessageBox.Show(
                $"Clipper {Installer.Version}을(를) 이 PC에 {(update ? "다시 설치(업데이트)" : "설치")}합니다.\n\n위치: {Installer.InstallDir}\n" +
                "시작 메뉴에 바로 가기가 생기고, Windows의 '설치된 앱'에서 제거할 수 있습니다.\n설정과 저장된 클립은 그대로 유지됩니다. 실행 중인 Clipper는 잠시 종료됩니다.\n\n계속할까요?",
                "Clipper 설치", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
        {
            Shutdown();
            return;
        }
        try
        {
            Installer.Install();
            Process.Start(new ProcessStartInfo(Installer.InstalledExe) { UseShellExecute = true });
            if (!quiet) MessageBox.Show($"설치했습니다. Clipper를 시작합니다.\n\n{Installer.InstallDir}", "Clipper 설치");
        }
        catch (Exception ex)
        {
            Log.Write($"install failed: {ex}");
            if (!quiet) MessageBox.Show($"설치하지 못했습니다: {ex.Message}", "Clipper 설치", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        Shutdown();
    }

    private void RunUninstall(bool quiet)
    {
        if (!quiet && MessageBox.Show(
                $"Clipper를 이 PC에서 제거합니다.\n\n위치: {Installer.InstallDir}\n설정과 저장된 클립은 지우지 않습니다.\n\n계속할까요?",
                "Clipper 제거", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
        {
            Shutdown();
            return;
        }
        try
        {
            Installer.Uninstall();
            if (!quiet) MessageBox.Show($"제거했습니다. 설정과 로그는 {Settings.AppDataDir}에, 클립은 저장 폴더에 그대로 있습니다.", "Clipper 제거");
        }
        catch (Exception ex)
        {
            Log.Write($"uninstall failed: {ex}");
            if (!quiet) MessageBox.Show($"제거하지 못했습니다: {ex.Message}", "Clipper 제거", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        Shutdown();
    }

    private bool ShouldRecord => !_settings.RecordOnlyInGame || _valorant?.IsRunning == true;

    /// <summary>
    /// Starts or stops capture to match the settings and whether Valorant is running.
    /// Runs off the calling thread because stopping waits for ffmpeg to close its last segment.
    /// </summary>
    private void SyncRecording(bool restart = false)
    {
        var recorder = _recorder;
        if (recorder == null) return;
        string idleText = _settings.RecordOnlyInGame ? "대기 중 — Valorant를 켜면 녹화 시작" : "중지됨";
        bool record = ShouldRecord;
        Task.Run(() =>
        {
            recorder.SetIdleText(idleText);
            if (restart || !record)
            {
                recorder.Stop();
                StopOverlay();
            }
            if (record)
            {
                StartOverlay();
                recorder.Start();
            }
        });
    }

    private void ApplySettings()
    {
        _settings.Save();
        RegisterHotkey();

        // Monitor, codec and quality need a capture restart (which empties the replay buffer).
        bool captureChanged = _appliedCapture != CaptureKey;
        _appliedCapture = CaptureKey;
        SyncRecording(restart: captureChanged);
    }

    /// <summary>Releases the global hotkey while the settings window captures a new one.</summary>
    public void SuspendHotkey() => _hotkey?.Unregister();

    /// <summary>Registers the configured hotkey again; false if the combination is unavailable.</summary>
    public bool ResumeHotkey()
    {
        if (_hotkey == null) return true;
        bool ok = _hotkey.Register(_settings.Hotkey);
        if (_tray != null) _tray.Text = $"Clipper — {_settings.Hotkey}로 클립 저장";
        return ok;
    }

    private void RegisterHotkey()
    {
        if (_hotkey == null) return;
        if (!_hotkey.Register(_settings.Hotkey))
        {
            _tray?.ShowBalloonTip(5000, "단축키 등록 실패",
                $"'{_settings.Hotkey}'을(를) 등록할 수 없습니다. 다른 프로그램이 사용 중이거나 형식이 잘못됐습니다.",
                WF.ToolTipIcon.Warning);
        }
        if (_tray != null) _tray.Text = $"Clipper — {_settings.Hotkey}로 클립 저장";
    }

    private void CreateTray()
    {
        var menu = new WF.ContextMenuStrip();
        menu.Items.Add("열기", null, (_, _) => ShowWindow());
        menu.Items.Add("지금 클립 저장", null, (_, _) => _ = SaveClipAsync(ManualLabel()));
        menu.Items.Add("클립 폴더 열기", null, (_, _) => OpenFolder(_settings.OutputDir));
        menu.Items.Add(new WF.ToolStripSeparator());
        menu.Items.Add("종료", null, (_, _) => Quit());

        _tray = new WF.NotifyIcon
        {
            Icon = CreateIcon(),
            Visible = true,
            Text = "Clipper",
            ContextMenuStrip = menu
        };
        _tray.DoubleClick += (_, _) => ShowWindow();
    }

    private static SD.Icon CreateIcon()
    {
        using var bmp = new SD.Bitmap(32, 32);
        using (var g = SD.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SD.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(SD.Color.Transparent);
            using var ring = new SD.SolidBrush(SD.Color.FromArgb(32, 34, 40));
            using var dot = new SD.SolidBrush(SD.Color.FromArgb(232, 64, 64));
            g.FillEllipse(ring, 1, 1, 30, 30);
            g.FillEllipse(dot, 8, 8, 16, 16);
        }
        return SD.Icon.FromHandle(bmp.GetHicon());
    }

    private void ShowWindow()
    {
        if (_window == null) return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    public static void OpenFolder(string dir)
    {
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
    }

    private void Quit()
    {
        IsExiting = true;
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _hotkey?.Dispose();
        _valorant?.Dispose();
        StopOverlay();
        _highlights?.Dispose();
        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.Dispose();
        }
        _recorder?.Dispose();
        _quitSignal?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }

    /// <summary>
    /// Headless check of the whole pipeline: record for a few seconds, save a clip, write the
    /// result (clip path, or "ERROR: ...") to <paramref name="resultFile"/> and exit.
    /// </summary>
    private async Task RunSelfTestAsync(string resultFile, double killAt = -1, int kills = 1)
    {
        string result;
        try
        {
            // Same capture pipeline as a normal run (the analysis tap is what dates each frame).
            _recorder!.Tap ??= new FrameTap(ValorantKillFeed.RoiX, ValorantKillFeed.RoiY, ValorantKillFeed.RoiW, ValorantKillFeed.RoiH,
                ValorantKillFeed.FrameWidth, ValorantKillFeed.FrameHeight, ValorantKillFeed.Fps, (_, _, _) => { });
            StartOverlay();
            _recorder.Start();
            if (killAt >= 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(killAt));
                for (int i = 0; i < kills; i++)
                {
                    if (i > 0) await Task.Delay(1000);
                    ShowLayersFor(FeedEvent.Kill);
                }
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, 14 - killAt - (kills - 1))));
            }
            else
            {
                await Task.Delay(TimeSpan.FromSeconds(14));
            }
            string status = _recorder.Status;
            string path = await _recorder.SaveClipAsync(6, "SelfTest");
            await _overlayWork;
            result = $"{path}{Environment.NewLine}{status}";
        }
        catch (Exception ex)
        {
            result = $"ERROR: {ex.Message}{Environment.NewLine}{_recorder?.Status}";
        }
        File.WriteAllText(resultFile, result);
        Quit();
    }
}
