namespace Clipper;

/// <summary>
/// The outline and shadow of a layer, worked out from one frame of its page the same way the
/// blend into a clip does it (<see cref="OverlayLayout.Effects"/>): the outline is the layer's
/// shape spread outwards, the shadow a blurred dark copy of layer and outline moved down and to
/// the right. The layer editor draws this under the layer's picture, so what is placed there
/// looks as it will in the clip.
/// </summary>
public static class OverlayUnderlay
{
    /// <param name="Pixels">BGRA with the colour already multiplied by its alpha, top row first.</param>
    /// <param name="Room">How far the picture reaches past the kept part of the page on every side, in page pixels.</param>
    public sealed record Result(byte[] Pixels, int Width, int Height, double Room);

    /// <param name="frame">The whole page (BGRA, straight alpha).</param>
    /// <param name="scale">Picture pixels per pixel of the kept part of the page, as the layer is placed.</param>
    /// <returns>Null when the layer has neither outline nor shadow.</returns>
    public static Result? Make(OverlayLayer l, byte[] frame, int pageWidth, int pageHeight, double scale)
    {
        var kept = OverlayLayout.Source(l);
        if (!(scale > 0) || frame.Length < pageWidth * pageHeight * 4 || kept.X + kept.W > pageWidth || kept.Y + kept.H > pageHeight) return null;
        var output = OverlayLayout.Output(l);
        int placedWidth = Math.Max(1, (int)Math.Round(output.W * scale)), placedHeight = Math.Max(1, (int)Math.Round(output.H * scale));
        var sizes = OverlayLayout.EffectSizes(l, placedWidth, placedHeight, scale);
        if (sizes.Line == 0 && sizes.Blur == 0) return null;

        // Worked out at the size the layer is placed at, or smaller for a large one (it is only a preview): t work pixels per page pixel.
        double t = Math.Min(Math.Min(scale, 1), 640.0 / Math.Max(kept.W, kept.H)), perPlaced = t / scale;
        int Scaled(int v) => v > 0 ? Math.Max(1, (int)Math.Round(v * perPlaced)) : 0;
        int line = Scaled(sizes.Line), lineBlur = Scaled(sizes.LineBlur), blur = Scaled(sizes.Blur), drop = Scaled(sizes.Drop);
        double radius = sizes.Radius * perPlaced;
        int w = Math.Max(1, (int)Math.Round(kept.W * t)), h = Math.Max(1, (int)Math.Round(kept.H * t));
        int room = line + 2 * blur + drop + 2, width = w + 2 * room, height = h + 2 * room;

        // The layer's own shape: how solid each pixel is, after its opacity and its rounded corners.
        var shape = new float[width * height];
        double opacity = OverlayLayout.Opacity(l);
        for (int j = 0; j < h; j++)
        {
            int sy = kept.Y + Math.Min(kept.H - 1, (int)((j + 0.5) / t));
            double qy = Math.Abs(j - (h - 1) / 2.0) - (h / 2.0 - radius);
            for (int i = 0; i < w; i++)
            {
                int sx = kept.X + Math.Min(kept.W - 1, (int)((i + 0.5) / t));
                double solid = frame[(sy * pageWidth + sx) * 4 + 3] / 255.0 * opacity;
                if (solid <= 0) continue;
                if (radius > 0)
                {
                    double qx = Math.Abs(i - (w - 1) / 2.0) - (w / 2.0 - radius);
                    double distance = Math.Sqrt(Math.Max(qx, 0) * Math.Max(qx, 0) + Math.Max(qy, 0) * Math.Max(qy, 0)) + Math.Min(Math.Max(qx, qy), 0) - radius;
                    solid *= Math.Clamp(0.5 - distance, 0, 1);
                }
                shape[(j + room) * width + i + room] = (float)solid;
            }
        }

        float[]? outline = null;
        if (line > 0)
        {
            outline = Blur(shape, width, height, lineBlur);
            for (int i = 0; i < outline.Length; i++) outline[i] = Math.Min(1, outline[i] * 8);
        }
        float[]? shadow = null;
        if (blur > 0)
        {
            float strength = (float)(Math.Clamp(l.Shadow, 0, 100) / 100.0 * 0.85);
            var both = new float[shape.Length];
            for (int i = 0; i < both.Length; i++) both[i] = (outline == null ? shape[i] : outline[i] + shape[i] * (1 - outline[i])) * strength;
            shadow = Blur(Blur(both, width, height, blur), width, height, blur);
        }

        // Down and to the right in the finished picture: taken back through the turn and the mirroring to the page's own directions.
        var (dx, dy) = OverlayLayout.Turned(l) switch { 90 => (drop, -drop), 180 => (-drop, -drop), 270 => (-drop, drop), _ => (drop, drop) };
        if (l.Flip) dx = -dx;
        var colour = System.Drawing.ColorTranslator.FromHtml(OverlayLayout.Colour(l.OutlineColor, "#FFFFFF"));
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                float lineHere = outline?[y * width + x] ?? 0, shadowHere = 0;
                if (shadow != null)
                {
                    int fromX = x - dx, fromY = y - dy;
                    if (fromX >= 0 && fromX < width && fromY >= 0 && fromY < height) shadowHere = shadow[fromY * width + fromX];
                }
                float alpha = lineHere + shadowHere * (1 - lineHere);
                if (alpha <= 0) continue;
                int at = (y * width + x) * 4;
                pixels[at] = (byte)(colour.B * lineHere);
                pixels[at + 1] = (byte)(colour.G * lineHere);
                pixels[at + 2] = (byte)(colour.R * lineHere);
                pixels[at + 3] = (byte)Math.Min(255, alpha * 255 + 0.5f);
            }
        }
        return new Result(pixels, width, height, room / t);
    }

    /// <summary>The mean over a square of 2 * radius + 1 pixels around each one (across, then down); outside the picture counts as empty.</summary>
    private static float[] Blur(float[] from, int width, int height, int radius)
    {
        float per = 1f / (2 * radius + 1);
        var across = new float[from.Length];
        for (int y = 0; y < height; y++)
        {
            int row = y * width;
            float sum = 0;
            for (int x = 0; x < Math.Min(radius, width); x++) sum += from[row + x];
            for (int x = 0; x < width; x++)
            {
                if (x + radius < width) sum += from[row + x + radius];
                across[row + x] = sum * per;
                if (x - radius >= 0) sum -= from[row + x - radius];
            }
        }
        var down = new float[from.Length];
        for (int x = 0; x < width; x++)
        {
            float sum = 0;
            for (int y = 0; y < Math.Min(radius, height); y++) sum += across[y * width + x];
            for (int y = 0; y < height; y++)
            {
                if (y + radius < height) sum += across[(y + radius) * width + x];
                down[y * width + x] = sum * per;
                if (y - radius >= 0) sum -= across[(y - radius) * width + x];
            }
        }
        return down;
    }
}
