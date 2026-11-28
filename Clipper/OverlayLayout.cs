namespace Clipper;

/// <summary>Where an overlay layer goes on the picture, and how big.</summary>
public static class OverlayLayout
{
    /// <summary>
    /// Size (even numbers) and top-left position of a layer on a picture of the given size.
    /// Position and width are stored as fractions of the picture, so the same layout holds at
    /// any resolution. The layer keeps its shape, and one too big for the picture is shrunk
    /// until it fits; it never ends up partly outside.
    /// </summary>
    /// <param name="vertical">Use the layer's placement for a vertical (9:16) export.</param>
    public static (int X, int Y, int W, int H) Place(OverlayLayer l, int screenWidth, int screenHeight, int overlayWidth, int overlayHeight, bool vertical = false)
    {
        double w = Math.Clamp(Finite(vertical ? l.VerticalWidth : l.WidthFraction, 0.3), 0.02, 1.0) * screenWidth;
        double h = w * overlayHeight / overlayWidth;
        if (w > screenWidth || h > screenHeight)
        {
            double fit = Math.Min(screenWidth / w, screenHeight / h);
            w *= fit;
            h *= fit;
        }
        int width = Math.Max(2, (int)Math.Round(w) / 2 * 2), height = Math.Max(2, (int)Math.Round(h) / 2 * 2);
        int left = Math.Clamp((int)Math.Round(Finite(vertical ? l.VerticalLeft : l.Left, 0) * screenWidth), 0, Math.Max(0, screenWidth - width));
        int top = Math.Clamp((int)Math.Round(Finite(vertical ? l.VerticalTop : l.Top, 0) * screenHeight), 0, Math.Max(0, screenHeight - height));
        return (left, top, width, height);
    }

    /// <summary>The page's own size as it is used: even, and within what a browser page can be.</summary>
    public static (int W, int H) Page(OverlayLayer l) => (Math.Clamp(l.Width, 16, 3840) / 2 * 2, Math.Clamp(l.Height, 16, 2160) / 2 * 2);

    /// <summary>
    /// The part of the page that is kept after cropping, in page pixels. The size is even
    /// (the encoders need that) and never smaller than 16.
    /// </summary>
    public static (int X, int Y, int W, int H) Source(OverlayLayer l)
    {
        var (pageWidth, pageHeight) = Page(l);
        var (x, w) = Span(l.CropLeft, l.CropRight, pageWidth);
        var (y, h) = Span(l.CropTop, l.CropBottom, pageHeight);
        return (x, y, w, h);

        static (int Start, int Length) Span(double before, double after, int total)
        {
            before = Math.Clamp(Finite(before, 0), 0, 1);
            after = Math.Clamp(Finite(after, 0), 0, 1);
            int start = Math.Clamp((int)Math.Round(before * total), 0, total - 16);
            int length = (int)Math.Round((1 - before - after) * total) / 2 * 2;
            return (start, Math.Clamp(length, 16, (total - start) / 2 * 2));
        }
    }

    /// <summary>The layer's turn as one of 0, 90, 180, 270 (degrees clockwise).</summary>
    public static int Turned(OverlayLayer l) => ((int)Math.Round(l.Rotation / 90.0) % 4 + 4) % 4 * 90;

    /// <summary>The size of what the layer hands out: the kept part of the page, turned.</summary>
    public static (int W, int H) Output(OverlayLayer l)
    {
        var source = Source(l);
        return Turned(l) is 90 or 270 ? (source.H, source.W) : (source.W, source.H);
    }

    /// <summary>What is left of the layer's turn after the nearest quarter turn: -45 to 45 degrees clockwise.</summary>
    public static double Tilt(OverlayLayer l) => l.Rotation - Math.Round(l.Rotation / 90.0) * 90;

    /// <summary>The layer has rounded corners, an outline, a shadow or a tilt: things done as it is blended in.</summary>
    public static bool HasEffects(OverlayLayer l) => l.Corner > 0 || l.Outline > 0 || l.Shadow > 0 || Math.Abs(Tilt(l)) >= 0.5;

    /// <summary>A colour as ffmpeg and CSS both take it ("#RRGGBB"), or the fallback when it is not one.</summary>
    public static string Colour(string? value, string fallback) =>
        value != null && System.Text.RegularExpressions.Regex.IsMatch(value.Trim(), "^#[0-9a-fA-F]{6}$") ? value.Trim().ToUpperInvariant() : fallback;

    /// <summary>
    /// The sizes the effects are drawn with for a layer placed <paramref name="w"/> x <paramref name="h"/> pixels, all in
    /// those pixels: the corner radius, the outline's width and how far its shape is blurred to spread it, the shadow's
    /// blur and how far it is moved, and the room all of it needs around the layer.
    /// </summary>
    public static (int Radius, int Line, int LineBlur, int Blur, int Drop, int Room) EffectSizes(OverlayLayer l, int w, int h, double scale)
    {
        int shorter = Math.Min(w, h);
        int radius = (int)Math.Round(Math.Clamp(l.Corner, 0, 50) / 100.0 * shorter);
        int line = l.Outline > 0 ? Math.Clamp((int)Math.Round(l.Outline * scale), 1, 60) : 0;
        int blur = l.Shadow > 0 ? Math.Clamp((int)Math.Round(shorter * 0.025), 2, 24) : 0;
        int drop = l.Shadow > 0 ? Math.Max(1, (int)Math.Round(blur * 0.6)) : 0;
        int lineBlur = line > 0 ? (int)Math.Round(line * 1.15) + 1 : 0;
        return (radius, line, lineBlur, blur, drop, line + 2 * blur + drop + (line + blur > 0 ? 2 : 0));
    }

    /// <summary>
    /// The ffmpeg filter steps for a layer's rounded corners, outline, shadow and tilt. They go
    /// after the step that scales the layer to <paramref name="w"/> x <paramref name="h"/>, in
    /// the same chain (the text begins with a comma, or is empty when the layer has none of
    /// these). The outline and shadow follow whatever the layer draws, so they come and go with
    /// it. The picture grows to make room, so where to draw it moves too: that is returned.
    /// </summary>
    /// <param name="tag">Letters that make the labels used inside unique in the whole graph.</param>
    /// <param name="scale">Picture pixels per pixel of the kept part of the page; the outline's width is given in the latter.</param>
    /// <param name="format">The packed pixel format the chain works in: "rgba" or "bgra".</param>
    public static (string Chain, int X, int Y) Effects(OverlayLayer l, string tag, int w, int h, double scale, string format, int x, int y)
    {
        if (!HasEffects(l)) return ("", x, y);
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        string N(double v) => v.ToString("0.####", inv);
        var chain = new System.Text.StringBuilder($",format={format}");
        var (radius, line, lineBlur, blur, drop, room) = EffectSizes(l, w, h, scale);
        if (radius > 0)
        {
            // The corners' shape is worked out once, as a single picture, and multiplied into the transparency of every frame.
            string qx = $"abs(X-(W-1)/2)-(W/2-{radius})", qy = $"abs(Y-(H-1)/2)-(H/2-{radius})";
            chain.Append($",split[{tag}c][{tag}d];[{tag}d]alphaextract[{tag}a];" +
                         $"color=white:s={w}x{h}:r=1:d=1,format=gray,geq=lum='255*clip(0.5-(hypot(max({qx},0),max({qy},0))+min(max({qx},{qy}),0)-{radius}),0,1)'[{tag}m];" +
                         $"[{tag}a][{tag}m]blend=all_mode=multiply[{tag}b];[{tag}c][{tag}b]alphamerge");
        }

        int width = w + 2 * room, height = h + 2 * room;
        if (room > 0) chain.Append($",pad={width}:{height}:{room}:{room}:color=black@0");
        if (line > 0)
        {
            // A copy in the outline's colour, its shape spread outwards, drawn underneath. (Only the transparency is blurred:
            // the colour is the same everywhere, and blurring it too cost about a third more processor time for the same picture.)
            var c = System.Drawing.ColorTranslator.FromHtml(Colour(l.OutlineColor, "#FFFFFF"));
            chain.Append($",split[{tag}e][{tag}f];[{tag}f]lutrgb=r={c.R}:g={c.G}:b={c.B},format=gbrap,boxblur=lr=1:lp=0:cr=1:cp=0:ar={lineBlur}:ap=1," +
                         $"format={format},lutrgb=a='clip(val*8,0,255)'[{tag}g];[{tag}g][{tag}e]overlay=format=auto");
        }
        if (blur > 0)
        {
            // A black copy, blurred and moved down and to the right, drawn underneath.
            chain.Append($",split[{tag}h][{tag}i];[{tag}i]lutrgb=r=0:g=0:b=0:a='val*{N(Math.Clamp(l.Shadow, 0, 100) / 100.0 * 0.85)}',format=gbrap," +
                         $"boxblur=lr=1:lp=0:cr=1:cp=0:ar={blur}:ap=2,format={format},crop=iw-{drop}:ih-{drop}:0:0,pad=iw+{drop}:ih+{drop}:{drop}:{drop}:color=black@0[{tag}j];" +
                         $"[{tag}j][{tag}h]overlay=format=auto");
        }

        double tilt = Tilt(l);
        if (Math.Abs(tilt) >= 0.5)
        {
            double radians = tilt * Math.PI / 180, cos = Math.Abs(Math.Cos(radians)), sin = Math.Abs(Math.Sin(radians));
            int turnedWidth = (int)Math.Ceiling(width * cos + height * sin), turnedHeight = (int)Math.Ceiling(width * sin + height * cos);
            chain.Append($",rotate={N(radians)}:ow={turnedWidth}:oh={turnedHeight}:c=black@0");
            (width, height) = (turnedWidth, turnedHeight);
        }
        // Around the same middle as the plain layer.
        return (chain.ToString(), (int)Math.Round(x + w / 2.0 - width / 2.0), (int)Math.Round(y + h / 2.0 - height / 2.0));
    }

    /// <summary>How solid the layer is drawn, 0.1 to 1.</summary>
    public static double Opacity(OverlayLayer l) => Math.Clamp(l.Opacity, 10, 100) / 100.0;

    private static double Finite(double value, double fallback) => double.IsFinite(value) ? value : fallback;
}
