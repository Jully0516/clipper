namespace Clipper;

/// <summary>A request to save a clip covering the last <paramref name="Seconds"/> seconds.</summary>
public sealed record ClipRequest(string Label, int Seconds);

/// <summary>
/// Turns individual kills and deaths into clip requests. Events close together (a multikill,
/// a fight) extend one pending clip instead of producing several overlapping files, and the
/// clip is named after what it contains: "Valorant_Kill", "Valorant_3Kills", "Valorant_Death".
/// </summary>
public sealed class HighlightAggregator : IDisposable
{
    private readonly Settings _settings;
    private readonly object _gate = new();
    private readonly Timer _timer;
    private DateTime _first, _last;
    private int _kills, _deaths, _pre, _post;
    private bool _pending;

    public event Action<ClipRequest>? ClipRequested;

    public HighlightAggregator(Settings settings)
    {
        _settings = settings;
        _timer = new Timer(_ => Flush(force: false), null, 500, 500);
    }

    /// <param name="preSeconds">Footage to keep before the first event.</param>
    /// <param name="postSeconds">Footage to record after the last event.</param>
    public void Mark(FeedEvent what, int preSeconds, int postSeconds)
    {
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            if (!_pending)
            {
                _pending = true;
                _first = now;
                _kills = _deaths = 0;
                _pre = Math.Clamp(preSeconds, 2, 120);
            }
            _last = now;
            _post = Math.Clamp(postSeconds, 0, 60);
            if (what == FeedEvent.Kill) _kills++;
            else _deaths++;
        }
        Log.Write($"event {what}");
    }

    /// <summary>Emits the pending clip if it has gone quiet, or immediately when forced.</summary>
    public void Flush(bool force)
    {
        ClipRequest request;
        lock (_gate)
        {
            if (!_pending) return;

            var now = DateTime.UtcNow;
            int maxSeconds = Math.Max(20, _settings.BufferSeconds - 10);
            double length = (now - _first).TotalSeconds + _pre;
            bool quiet = (now - _last).TotalSeconds >= _post;
            // Also cut when the action has run so long that its start is about to leave the buffer.
            if (!force && !quiet && length + _post < maxSeconds) return;

            // Named by plain count: no "ace" or "double kill" claims, which depend on rounds
            // and timing the kill feed alone does not show.
            string label = _kills switch
            {
                0 => "Valorant_Death",
                1 => "Valorant_Kill",
                _ => $"Valorant_{_kills}Kills"
            };
            request = new ClipRequest(label, (int)Math.Ceiling(Math.Min(length, maxSeconds)));
            _pending = false;
        }
        ClipRequested?.Invoke(request);
    }

    public void Dispose() => _timer.Dispose();
}
