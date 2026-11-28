using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Clipper;

/// <summary>Something the kill feed shows happening to the player.</summary>
public enum FeedEvent { Kill, Death }

/// <summary>
/// Finds the player's own kills in Valorant's kill feed (top-right of the screen) by looking
/// at captured frames. Valorant has no event API, so this is the only signal available
/// without touching the game.
///
/// What an own-kill row looks like (measured on real 1440p footage): a pale-yellow outline
/// whose top edge starts solid yellow on the left, a teal (ally colour) killer side, and a
/// red (enemy colour) victim side to its right. A row where the player died is the mirror
/// image: red killer side, then a short teal side with the yellow outline at the right end.
/// Other players' rows have no yellow outline.
/// </summary>
public sealed class ValorantKillFeed
{
    // Region of the screen holding the kill feed, and the size frames are scaled to.
    // All pixel constants below are in this frame's coordinates (1:1 with a 2560x1440 screen).
    public const double RoiX = 0.70, RoiY = 0.05, RoiW = 0.30, RoiH = 0.35;
    public const int FrameWidth = 768, FrameHeight = 504, Fps = 5;

    private const int MinYellowRun = 80;      // kill row: solid-yellow part of the outline's top edge (left side)
    private const int MinDeathYellowRun = 55; // death row: the yellow part sits over the portrait at the right end
    private const int DeathRightMargin = 70;  // ...and must reach this close to the frame's right edge
    private const int DeathSearchWidth = 420; // how far left of that run the entry's body is examined
    private const int BandTop = 5, BandBottom = 38; // rows of the entry's body, below the top edge
    private const int MinTeal = 1800, MinRed = 500;           // kill row: pixels of each colour in the body
    private const int MinDeathTeal = 900, MinDeathRed = 1500; // death row: the teal (my) side is short
    private const int RowPitch = 52;          // distance between consecutive feed entries
    private const double HoldSeconds = 0.6;   // how long a row may go undetected before it is forgotten
    private const int PositionTolerance = 14; // detection jitter in a row's Y between frames

    private readonly RowTracker _kills = new(), _deaths = new();

    /// <summary>Feeds one frame; returns what just happened to the player (usually nothing).</summary>
    public List<FeedEvent> ProcessFrame(byte[] bgr, int width, int height, double time,
        out List<int> killRows, out List<int> deathRows)
    {
        killRows = [];
        deathRows = [];
        FindOwnRows(bgr, width, height, killRows, deathRows);

        var events = new List<FeedEvent>();
        for (int i = _kills.Update(killRows, time); i > 0; i--) events.Add(FeedEvent.Kill);
        for (int i = _deaths.Update(deathRows, time); i > 0; i--) events.Add(FeedEvent.Death);
        return events;
    }

    /// <summary>Follows one kind of row across frames and reports how many new ones appeared.</summary>
    private sealed class RowTracker
    {
        private readonly List<(int Y, double Seen)> _tracks = [];  // rows currently on screen
        private List<int> _candidates = [];                         // rows first seen in the previous frame

        public int Update(List<int> rows, double time)
        {
            int confirmed = 0;

            // Feed entries only ever move up (older ones expire from the top) and new ones are
            // added at the bottom. So a detected row is a known one if it sits at or above where
            // a tracked row was; anything lower than every unmatched track is new.
            _tracks.RemoveAll(t => time - t.Seen > HoldSeconds);
            _tracks.Sort((x, y) => x.Y.CompareTo(y.Y));
            var matched = new bool[_tracks.Count];
            var fresh = new List<int>();

            foreach (int y in rows)
            {
                int hit = -1;
                for (int i = 0; i < matched.Length; i++)
                {
                    if (!matched[i] && _tracks[i].Y >= y - PositionTolerance) { hit = i; break; }
                }

                if (hit >= 0)
                {
                    matched[hit] = true;
                    _tracks[hit] = (y, time);
                }
                else if (_candidates.Any(c => c >= y - PositionTolerance))
                {
                    // Seen in two consecutive frames: real. (One-frame glitches never get here.)
                    _candidates.Remove(_candidates.First(c => c >= y - PositionTolerance));
                    _tracks.Add((y, time));
                    confirmed++;
                }
                else
                {
                    fresh.Add(y);
                }
            }
            _candidates = fresh;
            return confirmed;
        }
    }

    /// <summary>
    /// Finds the feed entries involving the player and adds each one's top-edge Y to
    /// <paramref name="kills"/> (I am the killer) or <paramref name="deaths"/> (I am the victim).
    /// </summary>
    public static void FindOwnRows(byte[] bgr, int width, int height, List<int> kills, List<int> deaths)
    {
        int lastTop = -RowPitch;

        for (int y = 0; y < height - BandBottom - 1; y++)
        {
            if (y - lastTop < RowPitch - 5) continue; // still inside the previous entry (incl. its bottom outline)

            int runStart = LongestYellowRun(bgr, width, y, out int runLength);
            if (runLength < MinDeathYellowRun) continue;

            // Kill: the outline starts at the entry's left end; my teal side, then the red victim.
            if (runLength >= MinYellowRun)
            {
                CountBody(bgr, width, y, runStart, out long teal, out double tealX, out long red, out double redX);
                if (teal >= MinTeal && red >= MinRed && tealX < redX)
                {
                    kills.Add(y);
                    lastTop = y;
                    continue;
                }
            }

            // Death: mirrored. The outline sits at the right end; red killer, then my teal side.
            if (runStart + runLength >= width - DeathRightMargin)
            {
                CountBody(bgr, width, y, Math.Max(0, runStart - DeathSearchWidth),
                    out long teal, out double tealX, out long red, out double redX);
                if (teal >= MinDeathTeal && red >= MinDeathRed && redX < tealX)
                {
                    deaths.Add(y);
                    lastTop = y;
                }
            }
        }
    }

    /// <summary>Counts teal and red pixels in an entry's body from <paramref name="fromX"/> rightwards, with their mean X.</summary>
    private static void CountBody(byte[] bgr, int width, int top, int fromX,
        out long teal, out double tealMeanX, out long red, out double redMeanX)
    {
        long tealSum = 0, redSum = 0;
        teal = red = 0;
        for (int y = top + BandTop; y <= top + BandBottom; y++)
        {
            int offset = (y * width + fromX) * 3;
            for (int x = fromX; x < width; x++, offset += 3)
            {
                switch (Classify(bgr[offset], bgr[offset + 1], bgr[offset + 2]))
                {
                    case Colour.Teal: teal++; tealSum += x; break;
                    case Colour.Red: red++; redSum += x; break;
                }
            }
        }
        tealMeanX = teal > 0 ? tealSum / (double)teal : 0;
        redMeanX = red > 0 ? redSum / (double)red : 0;
    }
    private static int LongestYellowRun(byte[] bgr, int width, int y, out int bestLength)
    {
        int bestStart = 0, start = -1, gap = 0;
        bestLength = 0;
        int offset = y * width * 3;
        for (int x = 0; x < width; x++, offset += 3)
        {
            if (Classify(bgr[offset], bgr[offset + 1], bgr[offset + 2]) == Colour.Yellow)
            {
                if (start < 0) start = x;
                gap = 0;
                int length = x - start + 1;
                if (length > bestLength) { bestLength = length; bestStart = start; }
            }
            else if (start >= 0 && ++gap > 2)
            {
                start = -1; // tolerate 1-2 px of compression noise, no more
            }
        }
        return bestStart;
    }

    private enum Colour { Other, Yellow, Teal, Red }

    private static Colour Classify(byte b, byte g, byte r)
    {
        int max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        int delta = max - min;
        if (max < 120 || delta * 100 < max * 22) return Colour.Other; // too dark or too grey

        double hue;
        if (max == r) hue = 60.0 * (g - b) / delta;
        else if (max == g) hue = 60.0 * (2 + (b - r) / (double)delta);
        else hue = 60.0 * (4 + (r - g) / (double)delta);
        if (hue < 0) hue += 360;

        int saturation = delta * 100 / max;
        if (hue is >= 50 and <= 100 && max >= 175) return Colour.Yellow;
        if (hue is >= 150 and <= 185 && saturation >= 25) return Colour.Teal;
        if ((hue <= 15 || hue >= 345) && saturation >= 30 && max >= 150) return Colour.Red;
        return Colour.Other;
    }

    // ---------------------------------------------------------------- offline check

    /// <summary>
    /// Runs the detector over a recorded clip exactly as it would run live, and writes one
    /// line per detected kill (plus the rows seen each frame) to <paramref name="reportPath"/>.
    /// </summary>
    public static void AnalyzeFile(string ffmpeg, string videoPath, string reportPath)
    {
        string N(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);
        var psi = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        };
        foreach (var arg in new[]
                 {
                     "-v", "error", "-i", videoPath, "-vf",
                     $"fps={Fps},crop=iw*{N(RoiW)}:ih*{N(RoiH)}:iw*{N(RoiX)}:ih*{N(RoiY)},scale={FrameWidth}:{FrameHeight}:flags=bilinear,format=bgr24",
                     "-f", "rawvideo", "-pix_fmt", "bgr24", "pipe:1"
                 })
            psi.ArgumentList.Add(arg);

        var report = new StringBuilder();
        var feed = new ValorantKillFeed();
        var frame = new byte[FrameWidth * FrameHeight * 3];
        using var proc = Process.Start(psi)!;
        var stream = proc.StandardOutput.BaseStream;
        int index = 0, kills = 0, deaths = 0;
        string previousRows = "";
        try
        {
            while (true)
            {
                stream.ReadExactly(frame);
                double t = index++ / (double)Fps;
                var events = feed.ProcessFrame(frame, FrameWidth, FrameHeight, t, out var killRows, out var deathRows);
                string rowText = $"kills[{string.Join(",", killRows)}] deaths[{string.Join(",", deathRows)}]";
                if (rowText != previousRows)
                {
                    report.AppendLine(string.Create(CultureInfo.InvariantCulture, $"  {t:0.0}s {rowText}"));
                    previousRows = rowText;
                }
                foreach (var e in events)
                {
                    if (e == FeedEvent.Kill) kills++; else deaths++;
                    report.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{(e == FeedEvent.Kill ? "KILL" : "DEATH")} {t:0.0}s"));
                }
            }        }
        catch (EndOfStreamException)
        {
        }
        proc.WaitForExit();
        report.Insert(0, $"{Path.GetFileName(videoPath)}: {kills} kills, {deaths} deaths, {index} frames{Environment.NewLine}");
        File.AppendAllText(reportPath, report.ToString());
    }
}
