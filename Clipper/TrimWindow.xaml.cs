using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;

namespace Clipper;

/// <summary>Preview a clip, mark where it should start and end, and save that part as a new file.</summary>
public partial class TrimWindow : Window
{
    private readonly Settings _settings;
    private readonly string _path;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly TaskCompletionSource<string> _opened = new();
    private double _duration, _start, _end;
    private bool _playing, _syncing, _saving, _usedProxy;
    private string? _proxy; // temporary H.264 copy used when the player cannot decode the clip itself

    /// <summary>The file written by "save", if any.</summary>
    public string? Result { get; private set; }

    /// <summary>Completes once the preview has loaded ("opened …") or failed ("failed: …").</summary>
    public Task<string> Opened => _opened.Task;

    public TrimWindow(Settings settings, string path)
    {
        InitializeComponent();
        _settings = settings;
        _path = path;
        Title = $"클립 자르기 — {Path.GetFileName(path)}";
        MessageText.Text = "불러오는 중…";

        _timer.Tick += (_, _) => Tick();
        Player.Source = new Uri(path);
        // Play then pause immediately: this is what makes the first frame appear.
        Player.Play();
        Player.Pause();
    }

    private void Player_MediaOpened(object sender, RoutedEventArgs e)
    {
        _duration = Player.NaturalDuration.HasTimeSpan ? Player.NaturalDuration.TimeSpan.TotalSeconds : 0;
        if (_duration <= 0)
        {
            Fail("영상 길이를 읽을 수 없습니다.");
            return;
        }

        _start = 0;
        _end = _duration;
        PositionSlider.Maximum = _duration;
        PositionSlider.IsEnabled = PlayButton.IsEnabled = SetStartButton.IsEnabled = SetEndButton.IsEnabled = SaveButton.IsEnabled = true;
        MessageText.Text = "슬라이더로 위치를 옮기고 시작과 끝을 지정하세요.";
        ShowRange();
        _timer.Start();
        _opened.TrySetResult($"opened {_duration:0.00}s {Player.NaturalVideoWidth}x{Player.NaturalVideoHeight}{(_usedProxy ? " via preview copy" : "")}");
    }

    private async void Player_MediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        string reason = e.ErrorException?.Message ?? "알 수 없는 오류";
        if (_proxy != null)
        {
            Fail(reason); // even the H.264 preview copy would not play
            return;
        }

        // The built-in player cannot decode this clip's codec (AV1, typically). Preview a small
        // H.264 copy instead; cutting still works on the original file.
        try
        {
            MessageText.Text = "미리보기용으로 변환하는 중…";
            _proxy = await ClipTools.MakePreviewProxyAsync(_settings, _path);
            _usedProxy = true;
            Player.Source = new Uri(_proxy);
            Player.Play();
            Player.Pause();
        }
        catch (Exception ex)
        {
            _proxy ??= "";
            Fail($"{reason} / 변환 실패: {ex.Message}");
        }
    }

    private void Fail(string reason)
    {
        MessageText.Text = $"미리보기를 열 수 없습니다: {reason}";
        _opened.TrySetResult($"failed: {reason}");
    }

    private double Position => Player.Position.TotalSeconds;

    private void Seek(double seconds)
    {
        seconds = Math.Clamp(seconds, 0, _duration);
        Player.Position = TimeSpan.FromSeconds(seconds);
        _syncing = true;
        PositionSlider.Value = seconds;
        _syncing = false;
        ShowPosition(seconds);
    }

    private void Tick()
    {
        if (!_playing) return;
        double position = Position;
        if (position >= _end)
        {
            // Playback previews exactly what will be saved, so it stops at the end marker.
            SetPlaying(false);
            position = _end;
        }
        _syncing = true;
        PositionSlider.Value = position;
        _syncing = false;
        ShowPosition(position);
    }

    private void PositionSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncing || _duration <= 0) return;
        // Moved by the user: scrub to that frame.
        Player.Position = TimeSpan.FromSeconds(e.NewValue);
        ShowPosition(e.NewValue);
    }

    private void Play_Click(object sender, RoutedEventArgs e)
    {
        if (!_playing && (Position >= _end - 0.05 || Position < _start)) Seek(_start);
        SetPlaying(!_playing);
    }

    private void SetPlaying(bool playing)
    {
        _playing = playing;
        if (playing) Player.Play();
        else Player.Pause();
        PlayButton.Content = playing ? "일시정지" : "재생";
    }

    private void SetStart_Click(object sender, RoutedEventArgs e)
    {
        _start = Math.Min(PositionSlider.Value, _duration - 0.5);
        if (_end < _start + 0.5) _end = _duration;
        ShowRange();
    }

    private void SetEnd_Click(object sender, RoutedEventArgs e)
    {
        _end = Math.Max(PositionSlider.Value, 0.5);
        if (_start > _end - 0.5) _start = 0;
        ShowRange();
    }

    private void ShowPosition(double seconds) => PositionText.Text = $"{seconds:0.0} / {_duration:0.0}초";

    private void ShowRange() =>
        RangeText.Text = $"시작 {_start:0.0}초  ·  끝 {_end:0.0}초  ·  길이 {_end - _start:0.0}초";

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_saving) return;
        _saving = true;
        SetPlaying(false);
        SaveButton.IsEnabled = false;
        MessageText.Text = "저장하는 중…";
        try
        {
            var (output, exact) = await ClipTools.TrimAsync(_settings, _path, _start, _end);
            Result = output;
            MessageText.Text = exact
                ? $"저장됨: {Path.GetFileName(output)}"
                : $"저장됨: {Path.GetFileName(output)} (GPU 인코더를 쓸 수 없어 시작 지점이 최대 2초 앞당겨졌을 수 있습니다)";
        }
        catch (Exception ex)
        {
            MessageText.Text = ex.Message;
        }
        finally
        {
            _saving = false;
            SaveButton.IsEnabled = true;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _timer.Stop();
        Player.Close(); // release the file so it can be deleted or overwritten afterwards
        if (!string.IsNullOrEmpty(_proxy))
        {
            // The player lets go of the file a moment after Close, so remove the copy shortly after.
            string proxy = _proxy;
            Task.Run(async () =>
            {
                for (int i = 0; i < 10; i++)
                {
                    await Task.Delay(500);
                    try { File.Delete(proxy); return; }
                    catch { /* still held; try again */ }
                }
            });
        }
        base.OnClosing(e);
    }
}
