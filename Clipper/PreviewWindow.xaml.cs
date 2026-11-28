using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;

namespace Clipper;

/// <summary>
/// Plays a clip with its separately recorded overlay layers drawn in as they are set now,
/// before anything is saved: a quick, smaller copy is made and played. The layers can be
/// edited from here (the copy is then made again), and the real blend saved once it looks right.
/// </summary>
public partial class PreviewWindow : Window
{
    private readonly Settings _settings;
    private readonly string _clip;
    private readonly Func<Window, Task<bool>> _editLayers;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly TaskCompletionSource<string> _opened = new();
    private string? _copy;       // the preview copy being played
    private double _duration;
    private bool _playing, _syncing, _busy;

    /// <summary>The file written by "save", if any.</summary>
    public string? Result { get; private set; }

    /// <summary>Completes once the first preview has loaded ("opened …") or failed ("failed: …").</summary>
    public Task<string> Opened => _opened.Task;

    /// <param name="editLayers">Opens the layer editor over this window; true when the layers were changed and saved.</param>
    public PreviewWindow(Settings settings, string clip, Func<Window, Task<bool>> editLayers)
    {
        InitializeComponent();
        _settings = settings;
        _clip = clip;
        _editLayers = editLayers;
        Title = $"오버레이 미리보기 — {Path.GetFileName(clip)}";
        _timer.Tick += (_, _) => Tick();
        Loaded += async (_, _) => await RenderAsync();
    }

    /// <summary>Makes the preview copy with the layers as they are now and loads it, at the position it was at.</summary>
    private async Task RenderAsync()
    {
        if (_busy) return;
        _busy = true;
        double resumeAt = _duration > 0 ? Player.Position.TotalSeconds : 0;
        SetPlaying(false);
        PlayButton.IsEnabled = EditButton.IsEnabled = SaveButton.IsEnabled = PositionSlider.IsEnabled = false;
        MessageText.Text = "미리보기를 만드는 중…";
        try
        {
            string copy = await ClipTools.AddOverlayAsync(_settings, _clip, preview: true);
            Player.Close();
            Discard(_copy);
            _copy = copy;
            _resumeAt = resumeAt;
            Player.Source = new Uri(copy);
            // Play then pause immediately: this is what makes the first frame appear.
            Player.Play();
            Player.Pause();
        }
        catch (Exception ex)
        {
            MessageText.Text = ex.Message;
            EditButton.IsEnabled = true; // a layer switched off or misplaced can be put right from here
            _opened.TrySetResult($"failed: {ex.Message}");
        }
        finally
        {
            _busy = false;
        }
    }

    private double _resumeAt;

    private void Player_MediaOpened(object sender, RoutedEventArgs e)
    {
        _duration = Player.NaturalDuration.HasTimeSpan ? Player.NaturalDuration.TimeSpan.TotalSeconds : 0;
        PositionSlider.Maximum = Math.Max(0.1, _duration);
        PlayButton.IsEnabled = EditButton.IsEnabled = SaveButton.IsEnabled = PositionSlider.IsEnabled = true;
        MessageText.Text = "레이어가 지금 설정대로 들어간 모습입니다 (미리보기는 화질을 낮춘 것입니다).";
        Seek(Math.Min(_resumeAt, Math.Max(0, _duration - 0.1)));
        _timer.Start();
        _opened.TrySetResult($"opened {_duration:0.00}s {Player.NaturalVideoWidth}x{Player.NaturalVideoHeight}");
    }

    private void Player_MediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        MessageText.Text = $"미리보기를 재생할 수 없습니다: {e.ErrorException?.Message ?? "알 수 없는 오류"}";
        EditButton.IsEnabled = true;
        _opened.TrySetResult($"failed: {e.ErrorException?.Message}");
    }

    private void Player_MediaEnded(object sender, RoutedEventArgs e) => SetPlaying(false);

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
        double position = Player.Position.TotalSeconds;
        _syncing = true;
        PositionSlider.Value = position;
        _syncing = false;
        ShowPosition(position);
    }

    private void PositionSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncing || _duration <= 0) return;
        Player.Position = TimeSpan.FromSeconds(e.NewValue);
        ShowPosition(e.NewValue);
    }

    private void ShowPosition(double seconds) => PositionText.Text = $"{seconds:0.0} / {_duration:0.0}초";

    private void Play_Click(object sender, RoutedEventArgs e)
    {
        if (!_playing && Player.Position.TotalSeconds >= _duration - 0.05) Seek(0);
        SetPlaying(!_playing);
    }

    private void SetPlaying(bool playing)
    {
        _playing = playing;
        if (playing) Player.Play();
        else Player.Pause();
        PlayButton.Content = playing ? "일시정지" : "재생";
    }

    private async void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        SetPlaying(false);
        if (await _editLayers(this)) await RenderAsync();
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        SetPlaying(false);
        SaveButton.IsEnabled = EditButton.IsEnabled = false;
        MessageText.Text = "원본 화질로 합성하는 중…";
        try
        {
            Result = await ClipTools.AddOverlayAsync(_settings, _clip);
            MessageText.Text = $"저장됨: {Path.GetFileName(Result)}";
        }
        catch (Exception ex)
        {
            MessageText.Text = ex.Message;
        }
        finally
        {
            _busy = false;
            SaveButton.IsEnabled = EditButton.IsEnabled = true;
        }
    }

    /// <summary>Removes a preview copy; the player lets go of the file a moment after it is closed, so this keeps trying for a while.</summary>
    private static void Discard(string? copy)
    {
        if (string.IsNullOrEmpty(copy)) return;
        Task.Run(async () =>
        {
            for (int i = 0; i < 10; i++)
            {
                try { File.Delete(copy); return; }
                catch { /* still held; try again */ }
                await Task.Delay(500);
            }
        });
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _timer.Stop();
        Player.Close();
        Discard(_copy);
        base.OnClosing(e);
    }
}
