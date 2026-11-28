using System.Net;
using System.Windows.Media.Imaging;

namespace Clipper;

/// <summary>
/// A layer that shows a file from the PC (a picture, an animated GIF or a video) instead of a
/// web page. The file is shown by the same browser page as any other layer, through a small
/// page written for it, so cropping, placing, recording and blending all work unchanged.
/// </summary>
public static class OverlayMedia
{
    private static readonly string[] VideoTypes = [".mp4", ".webm", ".mov", ".m4v", ".mkv", ".ogv"];

    /// <summary>What the file dialog offers.</summary>
    public const string DialogFilter =
        "이미지 · GIF · 영상|*.png;*.jpg;*.jpeg;*.gif;*.webp;*.bmp;*.svg;*.avif;*.apng;*.mp4;*.webm;*.mov;*.m4v;*.mkv;*.ogv|모든 파일|*.*";

    /// <summary>The longest side a file's page is given by default; a larger picture is shown scaled down.</summary>
    private const int MaxSide = 1920;

    public static bool IsVideo(string path) => VideoTypes.Contains(Path.GetExtension(path).ToLowerInvariant());

    /// <summary>Everything about a layer that changes the page it is shown through; when this changes the page must be opened again.</summary>
    public static string PageKey(OverlayLayer l) => l.IsFile
        ? $"file|{l.File}|{l.Width}x{l.Height}|{l.MediaLoop}|{l.MediaSpeed}|{l.MediaSound}|{l.Conditional}"
        : l.IsText
            ? $"text|{l.Text}|{l.Width}x{l.Height}|{l.TextFont}|{l.TextSize}|{l.TextColor}|{l.TextBold}|{l.TextOutline}|{l.TextOutlineColor}|{l.Conditional}"
            : $"url|{l.Url}|{l.Width}x{l.Height}";

    /// <summary>
    /// The ways a layer shown on a kill or death can come in and go out (the same words for both). Coming in: left / right =
    /// from that side, up = from below, down = from above, pop = springs up, zoom = shrinks into place. Going out: left /
    /// right / up / down = that way, pop = shrinks away, zoom = grows away. The movement is done on the layer's frames
    /// (<see cref="OverlayHost"/>), so it works for any page, not only the ones written here.
    /// </summary>
    public static readonly string[] Entrances = ["none", "fade", "left", "right", "up", "down", "pop", "zoom"];

    /// <summary>
    /// What the browser is to open for a layer: its address, or the page that shows its file or words.
    /// </summary>
    /// <param name="preview">
    /// For the layer editor: the file plays at once and without sound, whatever the layer's
    /// settings, so it can be seen and placed. Otherwise a layer that is shown only on a kill
    /// or death waits (hidden, a video paused at its start) until <c>clipperShow()</c> is called in the page.
    /// </param>
    public static string Address(OverlayLayer layer, bool preview = false)
    {
        if (!layer.OwnPage) return layer.Url;
        var inv = System.Globalization.CultureInfo.InvariantCulture;

        const string fill = "position:absolute;left:0;top:0;width:100%;height:100%;";
        bool video = layer.IsFile && IsVideo(layer.File), waits = layer.Conditional && !preview, sound = layer.MediaSound && !preview;
        string hidden = waits ? "visibility:hidden;" : "";
        string speed = Math.Clamp(double.IsFinite(layer.MediaSpeed) ? layer.MediaSpeed : 1, 0.1, 8).ToString("0.###", inv);
        string element;
        if (layer.IsFile)
        {
            // The file fills the page; where its shape differs from the page's it is fitted inside, never cut or stretched.
            string source = WebUtility.HtmlEncode(new Uri(Path.GetFullPath(layer.File)).AbsoluteUri);
            element = video
                ? $"<video id=\"m\" src=\"{source}\" style=\"{fill}object-fit:contain;{hidden}\" playsinline preload=\"auto\"{(sound ? "" : " muted")}></video>"
                : $"<img id=\"m\" src=\"{source}\" style=\"{fill}object-fit:contain;{hidden}\">";
        }
        else
        {
            // Words, in the middle of the page. The line around the letters is drawn first and twice as wide, so the letters keep their weight.
            string font = new(layer.TextFont.Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.').Take(80).ToArray());
            int size = Math.Clamp(layer.TextSize, 8, 600), line = Math.Clamp(layer.TextOutline, 0, 60);
            string stroke = line > 0 ? $"-webkit-text-stroke:{line * 2}px {OverlayLayout.Colour(layer.TextOutlineColor, "#000000")};paint-order:stroke fill;" : "";
            element = $"<div id=\"m\" style=\"{fill}display:flex;align-items:center;justify-content:center;text-align:center;white-space:pre-wrap;" +
                      $"line-height:1.25;font-family:'{font}','Malgun Gothic',sans-serif;font-size:{size}px;font-weight:{(layer.TextBold ? 700 : 400)};" +
                      $"color:{OverlayLayout.Colour(layer.TextColor, "#FFFFFF")};{stroke}{hidden}\">{WebUtility.HtmlEncode(layer.Text.Trim())}</div>";
        }

        // clipperShow() brings it in from the start (a video from its first frame, a GIF by loading it again);
        // clipperHide() empties the page while it is not being drawn, so the next showing never begins with the last one's end.
        string script = "const m=document.getElementById('m'),video=m.tagName==='VIDEO',picture=m.tagName==='IMG',src=m.getAttribute('src');" +
                        "m.onerror=()=>{m.style.visibility='hidden'};" +
                        $"if(video){{m.loop={(layer.MediaLoop ? "true" : "false")};m.defaultPlaybackRate=m.playbackRate={speed};" +
                        $"m.onended=()=>{{m.style.visibility='hidden'}};{(waits ? "" : "m.play();")}}}" +
                        $"window.clipperShow=()=>{{m.style.visibility='visible';if(video){{m.currentTime=0;m.playbackRate={speed};m.play();}}else if(picture){{m.src=src+'?r='+Date.now();}}}};" +
                        "window.clipperHide=()=>{m.style.visibility='hidden';if(video)m.pause();};";
        const string head = "<meta charset=\"utf-8\">";
        string html = $"<!doctype html><html><head>{head}</head>" +
                      $"<body style=\"margin:0;background:transparent;overflow:hidden\">{element}<script>{script}</script></body></html>";

        string folder = Path.Combine(Settings.AppDataDir, "overlay-pages");
        Directory.CreateDirectory(folder);
        string id = new(layer.Id.Where(char.IsAsciiLetterOrDigit).Take(16).ToArray());
        string page = Path.Combine(folder, $"{(id.Length > 0 ? id : "layer")}{(preview ? ".preview" : "")}.html");
        try
        {
            if (!File.Exists(page) || File.ReadAllText(page) != html) File.WriteAllText(page, html);
        }
        catch (IOException)
        {
            // Another copy of the same layer is writing the same text.
        }
        return new Uri(page).AbsoluteUri;
    }

    /// <summary>
    /// The page size that just holds a text layer's words: measured with the same font, with room for the line around
    /// the letters and a margin (the browser's letters are not exactly as wide as the ones measured here).
    /// </summary>
    public static (int Width, int Height) TextPageSize(OverlayLayer l)
    {
        var typeface = new System.Windows.Media.Typeface(new System.Windows.Media.FontFamily($"{l.TextFont}, Malgun Gothic"), System.Windows.FontStyles.Normal,
            l.TextBold ? System.Windows.FontWeights.Bold : System.Windows.FontWeights.Normal, System.Windows.FontStretches.Normal);
        int size = Math.Clamp(l.TextSize, 8, 600), line = Math.Clamp(l.TextOutline, 0, 60);
        string[] lines = l.Text.Trim().Replace("\r", "").Split('\n');
        double widest = 0;
        foreach (string text in lines)
        {
            var measured = new System.Windows.Media.FormattedText(text.Length == 0 ? " " : text, System.Globalization.CultureInfo.CurrentUICulture,
                System.Windows.FlowDirection.LeftToRight, typeface, size, System.Windows.Media.Brushes.White, 1.0);
            widest = Math.Max(widest, measured.WidthIncludingTrailingWhitespace);
        }
        int width = (int)Math.Ceiling(widest * 1.1 + 2 * line + size * 0.5), height = (int)Math.Ceiling(lines.Length * size * 1.25 + 2 * line + size * 0.4);
        return (Math.Clamp(width, 16, 3840) / 2 * 2, Math.Clamp(height, 16, 2160) / 2 * 2);
    }

    /// <summary>
    /// The page size to give a file: its own size in pixels (even, at least 16), scaled down
    /// if its longer side is over 1920. Null when the size cannot be read.
    /// </summary>
    public static async Task<(int Width, int Height)?> PageSizeAsync(Settings settings, string path)
    {
        try
        {
            int width, height;
            if (IsVideo(path))
            {
                (width, height) = await ClipTools.ProbeSizeAsync(settings, path).ConfigureAwait(false);
            }
            else
            {
                using var stream = File.OpenRead(path);
                var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
                (width, height) = (frame.PixelWidth, frame.PixelHeight);
            }
            if (width <= 0 || height <= 0) return null;
            double scale = Math.Min(1.0, MaxSide / (double)Math.Max(width, height));
            return (Math.Max(16, (int)Math.Round(width * scale) / 2 * 2), Math.Max(16, (int)Math.Round(height * scale) / 2 * 2));
        }
        catch (Exception ex)
        {
            Log.Write($"overlay file: size not read ({ex.GetType().Name})");
            return null;
        }
    }
}
