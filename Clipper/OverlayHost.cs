using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using SD = System.Drawing;
using SDI = System.Drawing.Imaging;
using WF = System.Windows.Forms;

namespace Clipper;

/// <summary>
/// Renders a web page the way an OBS browser source does: at a fixed size, with a transparent
/// background, never on screen. The page's frames are taken from the browser's own
/// screencast (so transparency survives) and re-emitted at a steady 60 per second, which keeps
/// the video side fed even when the page stops drawing.
/// </summary>
public sealed class OverlayHost : IDisposable
{
    public const int Fps = 60;

    // The scale factor is forced to 1 because the screencast otherwise follows the display's
    // scaling: at 125% an 800x600 page arrived as 1000x750 and had to be shrunk, which blurs it.
    private const string BrowserArguments =
        "--force-device-scale-factor=1 --autoplay-policy=no-user-gesture-required --disable-features=CalculateNativeWinOcclusion --disable-backgrounding-occluded-windows --disable-renderer-backgrounding";
    private static readonly SD.Point OffScreen = new(-20000, -20000);

    private readonly string _url;
    private readonly int _pageWidth, _pageHeight, _cropX, _cropY, _cropWidth, _cropHeight; // the page's own size, and the kept part of it
    private readonly int _turn;          // 0 / 90 / 180 / 270 degrees clockwise, applied to the kept part
    private readonly bool _flip;         // mirrored left to right, before turning
    private readonly byte[]? _kept;      // the kept part before turning (browser thread only); null when nothing is turned or mirrored
    private readonly bool _gated;        // drawn only for a while after ShowFor
    private long _showFrom = long.MinValue / 2, _showUntil = long.MinValue / 2; // Environment.TickCount64
    private bool _showing;               // pacer thread: the last frame handed out was not empty
    private const int FadeInMs = 150, FadeOutMs = 300;

    /// <summary>How long coming in and going out take, in milliseconds.</summary>
    public const int EnterMs = 450, LeaveMs = 400;

    /// <summary>
    /// How the layer comes in and goes out, and the part of the frame that moves (the kept part of the page, where the
    /// frame is the whole page) with the turn and mirroring still to be applied to it, so "from the left" is the left of the finished picture.
    /// </summary>
    private sealed record Motion(string Entrance, string Exit, int X, int Y, int W, int H, int Turn, bool Flip);
    private volatile Motion? _motion;
    private long _moveFrom = long.MinValue / 2;                                // when the layer last started coming in
    private long _tryFrom = long.MinValue / 2, _tryUntil = long.MinValue / 2; // a showing played for the layer editor
    private int[] _columns = [];                                               // pacer thread: where each column comes from while the picture is scaled
    private readonly Thread _browserThread, _pacerThread;
    private readonly object _gate = new();
    private readonly byte[] _latest;   // newest page frame (BGRA, premultiplied alpha), guarded by _gate
    private readonly byte[] _emitted;  // what the pacer hands out
    private HostForm? _form;
    private WebView2? _view;
    private volatile bool _disposed;
    private long _pageFrames, _emittedFrames;

    public int Width { get; }
    public int Height { get; }

    /// <summary>The page loaded and at least one frame has arrived from it.</summary>
    public bool Ready => Failed == null && Interlocked.Read(ref _pageFrames) > 0;

    /// <summary>Why the page could not be shown, or null. Never contains the URL (it carries a token).</summary>
    public string? Failed { get; private set; }

    /// <summary>The browser's main process once it is running, else 0. Its sound (a layer's video) is captured through this.</summary>
    public int BrowserProcessId { get; private set; }

    /// <summary>Called (on the browser's thread) with the reason when the page fails. Set right after the host is made.</summary>
    public Action<string>? OnFailed { get; set; }

    public long PageFrames => Interlocked.Read(ref _pageFrames);
    public long EmittedFrames => Interlocked.Read(ref _emittedFrames);

    /// <summary>
    /// Raised 60 times a second with the newest frame: BGRA with the colour already multiplied by
    /// its alpha (that is how the browser's frames arrive; measured, not assumed), Width*Height*4
    /// bytes, top row first. The buffer is reused. Fully transparent until the page draws.
    /// </summary>
    public event Action<byte[]>? Frame;

    /// <summary>
    /// A layer's page as recording uses it: cropped, turned and mirrored as the layer says, and
    /// (for a layer shown only on a kill or death) empty until <see cref="ShowFor"/> is called.
    /// </summary>
    /// <param name="wholePage">Hand out the whole page as it is; crop and turn are then applied later, when it is blended into a clip.</param>
    public static OverlayHost FromLayer(OverlayLayer l, bool wholePage = false)
    {
        var host = wholePage
            ? new OverlayHost(OverlayMedia.Address(l), l.Width, l.Height, gated: l.Conditional)
            : new OverlayHost(OverlayMedia.Address(l), l.Width, l.Height, OverlayLayout.Source(l), OverlayLayout.Turned(l), l.Flip, l.Conditional);
        if (l.Conditional) host.SetMotion(l, wholePage);
        return host;
    }

    /// <summary>Takes the layer's way of coming in and going out. <paramref name="wholePage"/>: this host hands out the whole page, uncropped and unturned.</summary>
    public void SetMotion(OverlayLayer l, bool wholePage)
    {
        string enter = l.Entrance.Trim().ToLowerInvariant(), leave = l.Exit.Trim().ToLowerInvariant();
        if (Array.IndexOf(OverlayMedia.Entrances, enter) <= 0) enter = "none";
        if (Array.IndexOf(OverlayMedia.Entrances, leave) <= 0) leave = "none";
        if (enter == "none" && leave == "none")
        {
            _motion = null;
            return;
        }
        var box = wholePage ? OverlayLayout.Source(l) : (X: 0, Y: 0, W: Width, H: Height);
        int x = Math.Clamp(box.X, 0, Width - 1), y = Math.Clamp(box.Y, 0, Height - 1);
        _motion = new Motion(enter, leave, x, y, Math.Clamp(box.W, 1, Width - x), Math.Clamp(box.H, 1, Height - y),
            wholePage ? OverlayLayout.Turned(l) : 0, wholePage && l.Flip);
    }

    /// <summary>For the layer editor (a host that always draws): plays the coming in, a short stay and the going out once.</summary>
    public void TryMotion(double staySeconds = 1.0)
    {
        long now = Environment.TickCount64;
        Interlocked.Exchange(ref _tryFrom, now);
        Interlocked.Exchange(ref _tryUntil, now + EnterMs + (long)(staySeconds * 1000) + LeaveMs);
    }

    /// <param name="crop">The part of the page to hand out, in page pixels; null for all of it.</param>
    /// <param name="turn">Quarter turns clockwise in degrees (0, 90, 180, 270). Width and Height are the size after cropping and turning.</param>
    public OverlayHost(string url, int width, int height, (int X, int Y, int W, int H)? crop = null, int turn = 0, bool flip = false, bool gated = false)
    {
        _url = url;
        _pageWidth = Math.Clamp(width, 16, 3840) / 2 * 2;
        _pageHeight = Math.Clamp(height, 16, 2160) / 2 * 2;
        var c = crop ?? (0, 0, _pageWidth, _pageHeight);
        _cropX = Math.Clamp(c.X, 0, _pageWidth - 16);
        _cropY = Math.Clamp(c.Y, 0, _pageHeight - 16);
        _cropWidth = Math.Clamp(c.W, 16, _pageWidth - _cropX) / 2 * 2;
        _cropHeight = Math.Clamp(c.H, 16, _pageHeight - _cropY) / 2 * 2;
        _turn = turn is 90 or 180 or 270 ? turn : 0;
        _flip = flip;
        _gated = gated;
        (Width, Height) = _turn is 90 or 270 ? (_cropHeight, _cropWidth) : (_cropWidth, _cropHeight);
        if (_turn != 0 || _flip) _kept = new byte[_cropWidth * _cropHeight * 4];
        _latest = new byte[Width * Height * 4];
        _emitted = new byte[Width * Height * 4];

        _browserThread = new Thread(RunBrowser) { IsBackground = true, Name = "overlay-browser" };
        _browserThread.SetApartmentState(ApartmentState.STA);
        _browserThread.Start();

        _pacerThread = new Thread(RunPacer) { IsBackground = true, Name = "overlay-pacer" };
        _pacerThread.Start();
    }

    /// <summary>
    /// For a layer shown only on a kill or death: draws it for this many seconds from now
    /// (fading in and out), and starts its file over. Called again while it is still showing,
    /// it stays that much longer.
    /// </summary>
    public void ShowFor(double seconds)
    {
        if (!_gated) return;
        long now = Environment.TickCount64;
        if (now >= Interlocked.Read(ref _showUntil)) Interlocked.Exchange(ref _showFrom, now); // not showing: fade in afresh
        Interlocked.Exchange(ref _showUntil, now + (long)(Math.Clamp(seconds, 0.5, 60) * 1000));
        Interlocked.Exchange(ref _moveFrom, now); // it comes in again each time, as its file starts over each time
        RunScript("window.clipperShow&&window.clipperShow()");
    }

    /// <summary>How solid a layer shown from one moment until another is right now, 0 to 1.</summary>
    private static double GateLevel(long now, long from, long until)
    {
        if (now >= until || now < from) return 0;
        return Math.Clamp(Math.Min((now - from + 1) / (double)FadeInMs, (until - now) / (double)FadeOutMs), 0, 1);
    }

    /// <summary>
    /// Where the picture is while coming in or going out: how far aside (as a fraction of its width and height, in the
    /// finished picture's directions), how large, and how solid. (0, 0, 1, 1) while it simply stands there.
    /// </summary>
    private static (double Fx, double Fy, double Scale, double Alpha) Move(Motion m, long sinceIn, long untilOut)
    {
        double fx = 0, fy = 0, scale = 1, alpha = 1;
        if (untilOut < LeaveMs && m.Exit != "none")
        {
            // Going out: slowly at first, then faster.
            double x = Math.Clamp(1 - untilOut / (double)LeaveMs, 0, 1), q = x * x;
            switch (m.Exit)
            {
                case "left": fx = -q; break;
                case "right": fx = q; break;
                case "up": fy = -q; break;
                case "down": fy = q; break;
                case "pop": scale = 1 - 0.7 * q; alpha = 1 - x; break;
                case "zoom": scale = 1 + 0.7 * q; alpha = 1 - x; break;
                case "fade": alpha = 1 - x; break;
            }
        }
        else if (sinceIn < EnterMs && m.Entrance != "none")
        {
            // Coming in: fast at first, settling at the end.
            double e = Math.Clamp(sinceIn / (double)EnterMs, 0, 1), k = 1 - Math.Pow(1 - e, 3);
            switch (m.Entrance)
            {
                case "left": fx = -(1 - k); break;
                case "right": fx = 1 - k; break;
                case "up": fy = 1 - k; break;
                case "down": fy = -(1 - k); break;
                case "pop": scale = e < 0.6 ? 0.3 + 0.76 * (e / 0.6) : 1.06 - 0.06 * ((e - 0.6) / 0.4); alpha = Math.Min(1, e / 0.6); break;
                case "zoom": scale = 1.7 - 0.7 * k; alpha = k; break;
                case "fade": alpha = e; break;
            }
        }
        return (fx, fy, scale, alpha);
    }

    /// <summary>Writes the newest page frame into the outgoing one, its moving part shifted or scaled; the rest of the frame is left empty. Called with the frame lock held.</summary>
    private void DrawMoved(Motion m, (double Fx, double Fy, double Scale, double Alpha) move)
    {
        // The finished picture's directions, taken back through the turn and the mirroring to the frame's own.
        var (bx, by) = m.Turn switch
        {
            90 => (move.Fy, -move.Fx),
            180 => (-move.Fx, -move.Fy),
            270 => (-move.Fy, move.Fx),
            _ => (move.Fx, move.Fy)
        };
        if (m.Flip) bx = -bx;
        int dx = (int)Math.Round(bx * m.W), dy = (int)Math.Round(by * m.H), w = Width;
        Array.Clear(_emitted);

        if (move.Scale == 1)
        {
            int x0 = Math.Max(m.X, m.X + dx), x1 = Math.Min(m.X + m.W, m.X + m.W + dx);
            if (x1 <= x0) return;
            for (int y = m.Y; y < m.Y + m.H; y++)
            {
                int sy = y - dy;
                if (sy < m.Y || sy >= m.Y + m.H) continue;
                Buffer.BlockCopy(_latest, (sy * w + x0 - dx) * 4, _emitted, (y * w + x0) * 4, (x1 - x0) * 4);
            }
            return;
        }

        // Scaled about the middle of the moving part; each pixel takes the nearest one of the page.
        if (_columns.Length < m.W) _columns = new int[m.W];
        double cx = m.X + m.W / 2.0, cy = m.Y + m.H / 2.0, inverse = 1 / move.Scale;
        for (int i = 0; i < m.W; i++)
        {
            int sx = (int)Math.Floor(cx + (m.X + i + 0.5 - cx) * inverse);
            _columns[i] = sx >= m.X && sx < m.X + m.W ? sx : -1;
        }
        var source = MemoryMarshal.Cast<byte, uint>(_latest.AsSpan());
        var target = MemoryMarshal.Cast<byte, uint>(_emitted.AsSpan());
        for (int y = m.Y; y < m.Y + m.H; y++)
        {
            int sy = (int)Math.Floor(cy + (y + 0.5 - cy) * inverse);
            if (sy < m.Y || sy >= m.Y + m.H) continue;
            int from = sy * w, to = y * w + m.X;
            for (int i = 0; i < m.W; i++)
            {
                int c = _columns[i];
                if (c >= 0) target[to + i] = source[from + c];
            }
        }
    }

    // ---------------------------------------------------------------- browser

    private void RunBrowser()
    {
        try
        {
            _form = new HostForm
            {
                FormBorderStyle = WF.FormBorderStyle.None,
                ShowInTaskbar = false,
                StartPosition = WF.FormStartPosition.Manual,
                Location = OffScreen,
                ClientSize = new SD.Size(_pageWidth, _pageHeight)
            };
            _view = new WebView2 { Dock = WF.DockStyle.Fill, DefaultBackgroundColor = SD.Color.Transparent };
            _form.Controls.Add(_view);
            _form.Shown += async (_, _) => await StartPageAsync();
            WF.Application.Run(_form);
        }
        catch (Exception ex)
        {
            Fail($"브라우저를 시작할 수 없습니다: {ex.Message}");
        }
    }

    private async Task StartPageAsync()
    {
        try
        {
            var options = new CoreWebView2EnvironmentOptions(BrowserArguments);
            var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(Settings.AppDataDir, "webview"), options);
            await _view!.EnsureCoreWebView2Async(environment);
            var core = _view.CoreWebView2;
            BrowserProcessId = (int)core.BrowserProcessId;

            core.NavigationCompleted += (_, e) =>
            {
                if (!e.IsSuccess) Fail($"페이지를 열 수 없습니다 ({e.WebErrorStatus})");
            };
            core.ProcessFailed += (_, e) => Fail($"브라우저 프로세스가 중단됐습니다 ({e.ProcessFailedKind})");

            // Like an OBS browser source: exactly Width x Height CSS pixels, whatever the display scaling.
            await core.CallDevToolsProtocolMethodAsync("Emulation.setDeviceMetricsOverride",
                $"{{\"width\":{_pageWidth},\"height\":{_pageHeight},\"deviceScaleFactor\":1,\"mobile\":false}}");
            await core.CallDevToolsProtocolMethodAsync("Emulation.setDefaultBackgroundColorOverride",
                "{\"color\":{\"r\":0,\"g\":0,\"b\":0,\"a\":0}}");

            core.GetDevToolsProtocolEventReceiver("Page.screencastFrame").DevToolsProtocolEventReceived += (_, e) =>
            {
                try
                {
                    using var doc = JsonDocument.Parse(e.ParameterObjectAsJson);
                    int session = doc.RootElement.GetProperty("sessionId").GetInt32();
                    // Acknowledge first: the browser sends the next frame only after this.
                    _ = core.CallDevToolsProtocolMethodAsync("Page.screencastFrameAck", $"{{\"sessionId\":{session}}}");
                    StoreFrame(doc.RootElement.GetProperty("data").GetBytesFromBase64());
                }
                catch (Exception ex)
                {
                    Log.Write($"overlay: bad frame: {ex.Message}");
                }
            };
            await core.CallDevToolsProtocolMethodAsync("Page.startScreencast", "{\"format\":\"png\",\"everyNthFrame\":1}");

            core.Navigate(_url);
        }
        catch (Exception ex)
        {
            // Typically: WebView2 runtime missing, or a malformed address.
            Fail($"오버레이 페이지를 시작할 수 없습니다: {ex.GetType().Name}");
            Log.Write($"overlay: start failed: {ex.GetType().Name}");
        }
    }

    private void StoreFrame(byte[] png)
    {
        // After a failure the browser shows its own (opaque) error page; that must never reach a clip.
        if (Failed != null) return;

        using var stream = new MemoryStream(png);
        using var decoded = new SD.Bitmap(stream);

        // Normally already the right size; scale only if the browser ignored the override.
        SD.Bitmap bitmap = decoded;
        if (Interlocked.Read(ref _pageFrames) == 0) Log.Write($"overlay: first frame {decoded.Width}x{decoded.Height} for a {_pageWidth}x{_pageHeight} page");
        if (decoded.Width != _pageWidth || decoded.Height != _pageHeight)
        {
            bitmap = new SD.Bitmap(_pageWidth, _pageHeight, SDI.PixelFormat.Format32bppArgb);
            using var g = SD.Graphics.FromImage(bitmap);
            g.DrawImage(decoded, 0, 0, _pageWidth, _pageHeight);
        }

        try
        {
            // Only the kept part of the page is read.
            var data = bitmap.LockBits(new SD.Rectangle(_cropX, _cropY, _cropWidth, _cropHeight), SDI.ImageLockMode.ReadOnly, SDI.PixelFormat.Format32bppArgb);
            try
            {
                int rowBytes = _cropWidth * 4;
                if (_kept == null)
                {
                    lock (_gate)
                    {
                        for (int y = 0; y < _cropHeight; y++)
                            Marshal.Copy(data.Scan0 + y * data.Stride, _latest, y * rowBytes, rowBytes);
                        Unpremultiply(_latest);
                    }
                }
                else
                {
                    for (int y = 0; y < _cropHeight; y++)
                        Marshal.Copy(data.Scan0 + y * data.Stride, _kept, y * rowBytes, rowBytes);
                    Unpremultiply(_kept);
                    lock (_gate) Turn(_kept, _latest);
                }
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
        }
        finally
        {
            if (!ReferenceEquals(bitmap, decoded)) bitmap.Dispose();
        }
        Interlocked.Increment(ref _pageFrames);
    }

    /// <summary>
    /// The browser's frames carry colour already multiplied by alpha (a half-transparent pure
    /// red arrives as R=128, A=128; measured). Everything downstream blends with straight
    /// alpha, so the colour is divided back out here. Only partly transparent pixels need it.
    /// </summary>
    private static void Unpremultiply(byte[] bgra)
    {
        for (int i = 3; i < bgra.Length; i += 4)
        {
            int a = bgra[i];
            if (a == 0 || a == 255) continue;
            bgra[i - 3] = (byte)Math.Min(255, bgra[i - 3] * 255 / a);
            bgra[i - 2] = (byte)Math.Min(255, bgra[i - 2] * 255 / a);
            bgra[i - 1] = (byte)Math.Min(255, bgra[i - 1] * 255 / a);
        }
    }

    /// <summary>Writes the kept part into the output, mirrored and then turned clockwise as set.</summary>
    private void Turn(byte[] kept, byte[] output)
    {
        int cw = _cropWidth, ch = _cropHeight, w = Width, h = Height;
        var source = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(kept.AsSpan());
        var target = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(output.AsSpan());
        for (int oy = 0; oy < h; oy++)
        {
            for (int ox = 0; ox < w; ox++)
            {
                // Where this output pixel comes from in the (mirrored) kept part.
                var (sx, sy) = _turn switch
                {
                    90 => (oy, ch - 1 - ox),
                    180 => (cw - 1 - ox, ch - 1 - oy),
                    270 => (cw - 1 - oy, ox),
                    _ => (ox, oy)
                };
                if (_flip) sx = cw - 1 - sx;
                target[oy * w + ox] = source[sy * cw + sx];
            }
        }
    }

    private void Fail(string reason)
    {
        if (Failed != null) return;
        Failed = reason;
        lock (_gate) Array.Clear(_latest); // back to fully transparent
        Log.Write($"overlay: {reason}");
        try { OnFailed?.Invoke(reason); } catch { /* the listener's trouble */ }
    }

    // ---------------------------------------------------------------- pacer

    private void RunPacer()
    {
        var clock = Stopwatch.StartNew();
        long n = 0;
        double frameMs = 1000.0 / Fps;
        while (!_disposed)
        {
            double due = n * frameMs, now = clock.Elapsed.TotalMilliseconds;
            if (now < due)
            {
                Thread.Sleep(Math.Max(1, (int)(due - now)));
                continue;
            }
            // Consumers timestamp frames by counting them, so after a short hiccup the missed
            // frames are sent right away to keep the count in step with the clock. Only a
            // long freeze (over half a second) is skipped.
            if (now - due > 500) n = (long)(now / frameMs);

            // A layer shown only for a while (after a kill or death; or once, for the layer editor) has a beginning and an end.
            long tick = Environment.TickCount64, from, until, moveFrom;
            bool timed = _gated;
            if (_gated)
            {
                (from, until, moveFrom) = (Interlocked.Read(ref _showFrom), Interlocked.Read(ref _showUntil), Interlocked.Read(ref _moveFrom));
            }
            else
            {
                from = moveFrom = Interlocked.Read(ref _tryFrom);
                until = Interlocked.Read(ref _tryUntil);
                timed = tick < until + 350; // a short gap after it has gone, then the page is simply shown again
            }
            var motion = _motion;
            double level = timed ? GateLevel(tick, from, until) : 1;
            if (level <= 0)
            {
                // Not being shown: hand out an empty picture, and let a video rest until the next time.
                if (_showing && _gated) RunScript("window.clipperHide&&window.clipperHide()");
                _showing = false;
                Array.Clear(_emitted);
            }
            else
            {
                _showing = true;
                var move = timed && motion != null ? Move(motion, tick - moveFrom, until - tick) : (Fx: 0.0, Fy: 0.0, Scale: 1.0, Alpha: 1.0);
                lock (_gate)
                {
                    if (motion != null && (move.Fx != 0 || move.Fy != 0 || move.Scale != 1)) DrawMoved(motion, move);
                    else Buffer.BlockCopy(_latest, 0, _emitted, 0, _latest.Length);
                }
                level *= move.Alpha;
                if (level < 1)
                {
                    int scale = (int)(level * 256);
                    for (int i = 3; i < _emitted.Length; i += 4) _emitted[i] = (byte)(_emitted[i] * scale >> 8);
                }
            }
            try { Frame?.Invoke(_emitted); }
            catch (Exception ex) { Log.Write($"overlay: frame consumer failed: {ex.Message}"); }
            Interlocked.Increment(ref _emittedFrames);
            n++;
        }
    }

    // ---------------------------------------------------------------- scripting / shutdown

    /// <summary>Runs JavaScript in the page (used by the stall test).</summary>
    public void RunScript(string script) => OnBrowserThread(form => { _view?.CoreWebView2?.ExecuteScriptAsync(script); });

    private void OnBrowserThread(Action<HostForm> action)
    {
        var form = _form;
        if (form == null || form.IsDisposed || !form.IsHandleCreated) return;
        try { form.BeginInvoke(() => action(form)); }
        catch { /* closing */ }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Log.Write($"overlay host: {PageFrames} frames from the page, {EmittedFrames} emitted");
        OnBrowserThread(form =>
        {
            try { _view?.Dispose(); } catch { /* already gone */ }
            form.Close();
        });
    }

    /// <summary>A window that never takes focus (it must not pull the player out of the game) and stays out of Alt+Tab.</summary>
    private sealed class HostForm : WF.Form
    {
        protected override bool ShowWithoutActivation => true;

        protected override WF.CreateParams CreateParams
        {
            get
            {
                const int WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }
    }
}
