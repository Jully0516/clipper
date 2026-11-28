using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.VisualBasic.FileIO;
using SD = System.Drawing;
using WF = System.Windows.Forms;

namespace Clipper;

public partial class MainWindow : Window
{
    private static readonly int[] ClipLengths = [15, 30, 45, 60, 90, 120];
    private static readonly string[] QualityLevels = ["high", "medium", "low"];
    private static readonly string[] Codecs = ["av1", "hevc", "h264"];
    private static readonly int[] AutoDeleteDays = [0, 7, 30, 90];
    private static readonly string[] OverlayModes = ["off", "separate", "separate-auto", "live"];
    private static readonly string?[] Filters = [null, ClipKinds.Kill, ClipKinds.Death, ClipKinds.Manual, ClipKinds.Other];
    private bool _loading = true; // suppresses change handlers while the controls are being filled in

    private readonly Settings _settings;
    private readonly ReplayRecorder _recorder;
    private readonly Action _saveClip;
    private readonly Action _applySettings;

    public MainWindow(Settings settings, ReplayRecorder recorder, ValorantWatcher valorant, Action saveClip, Action applySettings)
    {
        InitializeComponent();

        ValorantEnabledBox.IsChecked = settings.ValorantEnabled;
        OnlyInGameBox.IsChecked = settings.RecordOnlyInGame;
        ClipDeathsBox.IsChecked = settings.ValorantClipDeaths;
        AutoHighlightsBox.IsChecked = settings.ValorantAutoHighlights;
        foreach (string name in new[] { "전체", "킬", "데스", "수동", "편집·기타" }) FilterBox.Items.Add(name);
        FilterBox.SelectedIndex = 0;
        try { AutoStartBox.IsChecked = AutoStart.IsEnabled; } catch { AutoStartBox.IsEnabled = false; }
        foreach (string name in new[] { "안 함", "7일 후", "30일 후", "90일 후" }) AutoDeleteBox.Items.Add(name);
        AutoDeleteBox.SelectedIndex = Math.Max(0, Array.IndexOf(AutoDeleteDays, settings.AutoDeleteDays));
        valorant.StatusChanged += status => Dispatcher.BeginInvoke(() => ValorantStatusText.Text = status);
        ValorantStatusText.Text = valorant.Status;
        _settings = settings;
        _recorder = recorder;
        _saveClip = saveClip;
        _applySettings = applySettings;

        foreach (int s in ClipLengths) ClipLengthBox.Items.Add($"{s}초");
        int lengthIndex = Array.IndexOf(ClipLengths, _settings.ClipSeconds);
        ClipLengthBox.SelectedIndex = lengthIndex >= 0 ? lengthIndex : 1;

        for (int i = 0; i < 4; i++) MonitorBox.Items.Add((i + 1).ToString());
        MonitorBox.SelectedIndex = Math.Clamp(_settings.MonitorIndex, 0, 3);

        foreach (string name in new[] { "높음", "보통", "낮음" }) QualityBox.Items.Add(name);
        QualityBox.SelectedIndex = Math.Max(0, Array.IndexOf(QualityLevels, _settings.QualityLevel.ToLowerInvariant()) is var q and >= 0 ? q : 1);
        foreach (string name in new[] { "AV1 (가장 작음)", "HEVC", "H.264 (어디서나 재생)" }) CodecBox.Items.Add(name);
        CodecBox.SelectedIndex = Array.IndexOf(Codecs, _settings.VideoCodec.ToLowerInvariant()) is var c and >= 0 ? c : 0;

        foreach (string name in new[] { "게임 소리만", "PC 전체" }) AudioBox.Items.Add(name);
        AudioBox.SelectedIndex = _settings.AudioMode.Equals("system", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

        foreach (string name in new[] { "끔", "따로 녹화 (버튼으로 합성)", "따로 녹화 (자동 합성)", "녹화에 바로 합성 (CPU 사용)" }) OverlayModeBox.Items.Add(name);
        OverlayModeBox.SelectedIndex = Math.Max(0, Array.IndexOf(OverlayModes, _settings.OverlayMode.Trim().ToLowerInvariant()));
        ShowOverlaySummary();

        HotkeyBox.Text = _settings.Hotkey;
        UpdateHint();

        _recorder.StatusChanged += status => Dispatcher.BeginInvoke(() => ShowStatus(status));
        ShowStatus(_recorder.Status);

        Log.ProblemsChanged += () => Dispatcher.BeginInvoke(ShowProblems);
        ShowProblems();
        VersionText.Text = $"버전 {Installer.Version}{(Installer.RunningInstalled ? " (설치됨)" : "")}";
        InstallButton.Visibility = Installer.RunningInstalled ? Visibility.Collapsed : Visibility.Visible;
        if (Installer.IsInstalled && !Installer.RunningInstalled) InstallButton.Content = "설치된 것 업데이트…";

        CheckUpdatesBox.IsChecked = _settings.CheckUpdates;
        CheckUpdatesBox.Visibility = Updater.Repo(_settings).Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Updater.FoundChanged += () => Dispatcher.BeginInvoke(ShowUpdateBar);
        ShowUpdateBar();
        Activated += (_, _) => { RefreshClips(); ShowFfmpegBar(); };
        ShowFfmpegBar();
        RefreshClips();
        _loading = false;
    }

    private void ShowStatus(string status)
    {
        StatusText.Text = status;
        var color = status.StartsWith("녹화 중") || status.StartsWith("시작하는") ? Color.FromRgb(232, 64, 64)
            : status.StartsWith("오류") ? Color.FromRgb(240, 170, 60)
            : Color.FromRgb(122, 128, 140);
        StatusDot.Fill = new SolidColorBrush(color);
    }

    private void ShowProblems()
    {
        var problems = Log.Problems;
        ProblemBar.Visibility = problems.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (problems.Count == 0) return;
        var latest = problems[^1];
        ProblemText.Text = $"{(problems.Count > 1 ? $"문제 {problems.Count}건 · " : "")}{latest.At:HH:mm} {latest.Text}";
        ProblemText.ToolTip = latest.Text;
    }

    private void ProblemDetails_Click(object sender, RoutedEventArgs e)
    {
        var lines = Log.Problems.Reverse().Select(x => $"{x.At:MM-dd HH:mm:ss}  {x.Text}{(x.Times > 1 ? $"  (×{x.Times})" : "")}");
        MessageBox.Show(this, string.Join("\n\n", lines), "Clipper — 일어난 문제", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void ProblemLog_Click(object sender, RoutedEventArgs e) => App.OpenFolder(Settings.AppDataDir);

    private void ProblemClear_Click(object sender, RoutedEventArgs e) => Log.ClearProblems();

    /// <summary>Starts this same program as its installer; that copy closes this one, installs, and starts the installed copy.</summary>
    private void Install_Click(object sender, RoutedEventArgs e)
    {
        if (Environment.ProcessPath is not { } exe) return;
        try { Process.Start(new ProcessStartInfo(exe, "--install") { UseShellExecute = false }); }
        catch (Exception ex) { MessageBox.Show(this, $"설치를 시작하지 못했습니다: {ex.Message}", "Clipper"); }
    }

    // ---- a newer version ----

    private CancellationTokenSource? _updateFetch;
    private Version? _updateHidden; // the version whose notice was closed

    private void ShowUpdateBar()
    {
        if (_updateFetch != null) return;
        var found = Updater.Found;
        UpdateBar.Visibility = found != null && found.Version != _updateHidden ? Visibility.Visible : Visibility.Collapsed;
        if (found != null) UpdateText.Text = $"새 버전 {found.Version}이(가) 나왔습니다 (지금 {Installer.Version}, 설치 파일 {found.Size / 1048576.0:0} MB).";
    }

    private async void UpdateGet_Click(object sender, RoutedEventArgs e)
    {
        if (_updateFetch != null)
        {
            _updateFetch.Cancel();
            return;
        }
        if (Updater.Found is not { } found) return;
        var fetch = _updateFetch = new CancellationTokenSource();
        UpdateGetButton.Content = "취소";
        var progress = new Progress<(long Done, long Total)>(x => UpdateText.Text = $"새 버전 {found.Version}을(를) 받는 중… {x.Done / 1048576} / {x.Total / 1048576} MB");
        string? failed = null, setup = null;
        try
        {
            setup = await Task.Run(() => Updater.FetchAsync(found, progress, fetch.Token));
            Updater.Run(setup); // asks, then closes this Clipper and starts the new one
        }
        catch (OperationCanceledException)
        {
            failed = "받기를 취소했습니다.";
        }
        catch (Exception ex)
        {
            failed = ex is InvalidOperationException ? ex.Message : $"새 버전을 받지 못했습니다: {ex.Message}";
            Log.Write($"update: not fetched ({ex.GetType().Name}: {ex.Message})");
        }
        _updateFetch = null;
        fetch.Dispose();
        UpdateGetButton.Content = "받아서 설치";
        if (failed == null) ShowUpdateBar();
        else UpdateText.Text = failed;
    }

    private void UpdatePage_Click(object sender, RoutedEventArgs e)
    {
        if (Updater.Found is not { } found) return;
        try { Process.Start(new ProcessStartInfo(found.Page) { UseShellExecute = true }); } catch { /* no browser */ }
    }

    private void UpdateHide_Click(object sender, RoutedEventArgs e)
    {
        _updateHidden = Updater.Found?.Version;
        ShowUpdateBar();
    }

    private void CheckUpdates_Changed(object sender, RoutedEventArgs e)
    {
        _settings.CheckUpdates = CheckUpdatesBox.IsChecked == true;
        _settings.Save();
        if (_settings.CheckUpdates) _ = Task.Run(() => Updater.CheckAsync(_settings));
    }

    // ---- ffmpeg missing ----

    private CancellationTokenSource? _ffmpegFetch;

    private void ShowFfmpegBar()
    {
        if (_ffmpegFetch != null) return; // being fetched: the bar shows how far it is
        FfmpegBar.Visibility = FfmpegLocator.Find(_settings) == null ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void FfmpegGet_Click(object sender, RoutedEventArgs e)
    {
        if (_ffmpegFetch != null)
        {
            _ffmpegFetch.Cancel();
            return;
        }
        var fetch = _ffmpegFetch = new CancellationTokenSource();
        FfmpegGetButton.Content = "취소";
        FfmpegPickButton.IsEnabled = false;
        FfmpegText.Text = "ffmpeg를 받는 중…";
        var progress = new Progress<(long Done, long Total)>(x => FfmpegText.Text = x.Total > 0
            ? $"ffmpeg를 받는 중… {x.Done / 1048576} / {x.Total / 1048576} MB ({x.Done * 100 / x.Total}%)"
            : $"ffmpeg를 받는 중… {x.Done / 1048576} MB");
        string? failed = null;
        try
        {
            await Task.Run(() => FfmpegSetup.GetAsync(progress, fetch.Token));
        }
        catch (OperationCanceledException)
        {
            failed = "받기를 취소했습니다. ffmpeg가 없어 녹화와 클립 편집을 할 수 없습니다.";
        }
        catch (Exception ex)
        {
            failed = ex is InvalidOperationException ? ex.Message : $"ffmpeg를 받지 못했습니다: {ex.Message}";
            Log.Write($"ffmpeg setup failed: {ex.GetType().Name}: {ex.Message}");
        }
        _ffmpegFetch = null;
        fetch.Dispose();
        FfmpegGetButton.Content = "자동으로 받기 (약 115 MB)";
        FfmpegPickButton.IsEnabled = true;
        if (failed != null)
        {
            FfmpegText.Text = failed;
            return;
        }
        FfmpegText.Text = "ffmpeg가 없어 녹화와 클립 편집을 할 수 없습니다.";
        ShowFfmpegBar();
        Log.ClearProblems(); // what was reported so far was the missing ffmpeg
        _applySettings();    // recording can start now
        RefreshClips();
    }

    private void FfmpegPick_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "ffmpeg.exe 고르기", Filter = "ffmpeg.exe|ffmpeg.exe|프로그램|*.exe" };
        if (dialog.ShowDialog(this) != true) return;
        _settings.FfmpegPath = dialog.FileName;
        ShowFfmpegBar();
        _applySettings();
        RefreshClips();
    }

    private void UpdateHint() =>
        HintText.Text = $"{_settings.Hotkey} — 직전 {_settings.ClipSeconds}초 저장";

    public void RefreshClips()
    {
        var selected = ClipList.SelectedItems.Cast<ClipItem>().Select(c => c.Path).ToHashSet();
        ClipList.Items.Clear();
        CountText.Text = "";
        if (!Directory.Exists(_settings.OutputDir)) return;

        var files = new DirectoryInfo(_settings.OutputDir).GetFiles("*.mp4")
            .OrderByDescending(f => f.LastWriteTime).ToList();
        string? filter = Filters[Math.Clamp(FilterBox.SelectedIndex, 0, Filters.Length - 1)];
        foreach (var f in files)
        {
            var (kind, category) = ClipKinds.Describe(f.Name);
            if (filter != null && category != filter) continue;
            var item = new ClipItem(f.Name, f.FullName, f.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"),
                $"{f.Length / 1048576.0:0.0} MB", kind, category) { Thumbnail = ClipThumbnails.TryGet(f) };
            ClipList.Items.Add(item);
            if (selected.Contains(f.FullName)) ClipList.SelectedItems.Add(item);
            if (item.Thumbnail == null) _ = LoadThumbnailAsync(item, f);
        }
        CountText.Text = filter == null ? $"클립 {files.Count}개" : $"{ClipList.Items.Count}개 표시 (전체 {files.Count}개)";
        _ = Task.Run(() => ClipThumbnails.Prune(files));
    }

    private async Task LoadThumbnailAsync(ClipItem item, FileInfo file)
    {
        // A clip still being written would give a broken picture; it is picked up on the next refresh.
        if ((DateTime.Now - file.LastWriteTime).TotalSeconds < 2) await Task.Delay(2000);
        var picture = await Task.Run(() => ClipThumbnails.GetAsync(_settings, file));
        if (picture != null) item.Thumbnail = picture;
    }

    private void Filter_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!_loading) RefreshClips();
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        _settings.ClipSeconds = ClipLengths[Math.Max(0, ClipLengthBox.SelectedIndex)];
        _settings.MonitorIndex = Math.Max(0, MonitorBox.SelectedIndex);
        _settings.QualityLevel = QualityLevels[Math.Max(0, QualityBox.SelectedIndex)];
        _settings.VideoCodec = Codecs[Math.Max(0, CodecBox.SelectedIndex)];
        _settings.AudioMode = AudioBox.SelectedIndex == 1 ? "system" : "game";
        _settings.OverlayMode = OverlayModes[Math.Max(0, OverlayModeBox.SelectedIndex)];
        ShowOverlaySummary();
        UpdateHint();
        _applySettings();
    }

    // ---- hotkey box: click it, then press the combination you want ----

    private void HotkeyBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // Release the current hotkey while capturing, or pressing it again would save a clip
        // instead of reaching this box.
        (Application.Current as App)?.SuspendHotkey();
        HotkeyBox.Text = "키를 누르세요… (Esc 취소)";
    }

    private void HotkeyBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        bool ok = (Application.Current as App)?.ResumeHotkey() ?? true;
        HotkeyBox.Text = _settings.Hotkey;
        UpdateHint();
        if (!ok) HintText.Text = $"'{_settings.Hotkey}' 등록 실패 — 다른 프로그램이 쓰는 조합입니다";
    }

    private void HotkeyBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        e.Handled = true;

        // Alt combinations arrive as "System", and an active Korean IME hides the real key.
        Key key = e.Key switch
        {
            Key.System => e.SystemKey,
            Key.ImeProcessed => e.ImeProcessedKey,
            _ => e.Key
        };

        if (key == Key.Escape)
        {
            ClipList.Focus();
            return;
        }

        // Wait for the non-modifier key that completes the combination.
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift
            or Key.LWin or Key.RWin or Key.None or Key.HangulMode or Key.HanjaMode)
            return;

        var modifiers = Keyboard.Modifiers;
        bool isFunctionKey = key is >= Key.F1 and <= Key.F24;
        if (modifiers == ModifierKeys.None && !isFunctionKey)
        {
            // A bare letter as a global hotkey would swallow that key everywhere.
            HotkeyBox.Text = "Ctrl/Alt/Shift와 함께 누르세요";
            return;
        }

        var parts = new List<string>();
        if (modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(key.ToString());
        string gesture = string.Join("+", parts);

        if (!GlobalHotkey.TryParse(gesture, out _, out _)) return;

        _settings.Hotkey = gesture;
        _settings.Save();
        ClipList.Focus(); // leaving the box registers the new hotkey and shows the result
    }

    private void Valorant_Changed(object sender, RoutedEventArgs e)
    {
        _settings.ValorantEnabled = ValorantEnabledBox.IsChecked == true;
        _settings.RecordOnlyInGame = OnlyInGameBox.IsChecked == true;
        _settings.ValorantClipDeaths = ClipDeathsBox.IsChecked == true;
        _settings.ValorantAutoHighlights = AutoHighlightsBox.IsChecked == true;
        _applySettings();
    }

    // ---- browser overlay ----

    private void ShowOverlaySummary()
    {
        int all = _settings.OverlayLayers.Count, active = _settings.ActiveLayers.Count;
        OverlaySummaryText.Text = all == 0 ? "레이어 없음 — '레이어 편집'에서 주소를 넣으세요"
            : active == all ? $"레이어 {all}개"
            : $"레이어 {all}개 (사용 {active}개)";
    }

    /// <summary>Opens the drag-to-place window, over a frame of the selected clip if there is one, else over the screen as it is now.</summary>
    private async void OverlayLayout_Click(object sender, RoutedEventArgs e)
    {
        string? clip = ClipList.SelectedItems.Count == 1 && ClipList.SelectedItem is ClipItem item && File.Exists(item.Path) ? item.Path : null;
        await EditLayersAsync(this, clip);
    }

    /// <summary>The layer editor, over a frame of a clip if one is given, else over the screen as it is now. True when the layers were saved.</summary>
    private async Task<bool> EditLayersAsync(Window owner, string? clip)
    {
        BitmapSource? background = null;
        if (clip != null)
        {
            try { background = FromPng(await ClipTools.GrabFrameAsync(_settings, clip)); }
            catch { /* fall back to the screen */ }
        }
        var screens = WF.Screen.AllScreens;
        var bounds = screens[Math.Clamp(_settings.MonitorIndex, 0, screens.Length - 1)].Bounds;
        try { background ??= CaptureScreen(bounds); }
        catch { /* place against a blank picture */ }

        var window = new LayoutWindow(_settings, background?.PixelWidth ?? bounds.Width, background?.PixelHeight ?? bounds.Height, background) { Owner = owner };
        if (window.ShowDialog() != true) return false;

        // Saved straight away, with the rest of what is shown (as the 적용 button does).
        Apply_Click(this, new RoutedEventArgs());
        return true;
    }

    /// <summary>Plays the selected clip with its recorded layers drawn in as they are set now, before anything is saved.</summary>
    private void OverlayPreview_Click(object sender, RoutedEventArgs e)
    {
        if (ClipList.SelectedItems.Count != 1 || ClipList.SelectedItem is not ClipItem clip || !File.Exists(clip.Path))
        {
            MessageBox.Show(this, "미리 볼 클립을 하나만 선택해 주세요.", "Clipper");
            return;
        }
        if (!ClipTools.HasOverlay(clip.Path))
        {
            MessageBox.Show(this, "이 클립에는 오버레이 녹화가 없습니다. 오버레이를 \"따로 녹화\"로 켠 뒤에 저장된 클립만 미리 볼 수 있습니다.", "Clipper");
            return;
        }
        string path = clip.Path;
        new PreviewWindow(_settings, path, owner => EditLayersAsync(owner, path)) { Owner = this }.ShowDialog();
        RefreshClips();
    }

    private static BitmapSource FromPng(byte[] png)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = new MemoryStream(png);
        image.EndInit();
        image.Freeze();
        return image;
    }

    private static BitmapSource CaptureScreen(SD.Rectangle bounds)
    {
        using var bitmap = new SD.Bitmap(bounds.Width, bounds.Height);
        using (var g = SD.Graphics.FromImage(bitmap)) g.CopyFromScreen(bounds.Location, SD.Point.Empty, bounds.Size);
        using var stream = new MemoryStream();
        bitmap.Save(stream, SD.Imaging.ImageFormat.Png);
        return FromPng(stream.ToArray());
    }

    private void AutoStart_Changed(object sender, RoutedEventArgs e)
    {
        try
        {
            AutoStart.Set(AutoStartBox.IsChecked == true);
        }
        catch (Exception ex)
        {
            AutoStartBox.IsChecked = !AutoStartBox.IsChecked;
            MessageBox.Show(this, $"시작 프로그램 설정을 바꾸지 못했습니다: {ex.Message}", "Clipper");
        }
    }

    private void AutoDelete_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_loading) return;
        int days = AutoDeleteDays[Math.Max(0, AutoDeleteBox.SelectedIndex)];
        if (days > 0)
        {
            // Turning this on can remove existing clips right away, so say how many first.
            var cutoff = DateTime.Now.AddDays(-days);
            int affected = Directory.Exists(_settings.OutputDir)
                ? new DirectoryInfo(_settings.OutputDir).GetFiles("*.mp4").Count(f => f.LastWriteTime < cutoff)
                : 0;
            var answer = MessageBox.Show(this,
                $"{days}일이 지난 클립을 휴지통으로 옮깁니다.\n지금 해당하는 클립: 약 {affected}개\n\n계속할까요?",
                "Clipper", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (answer != MessageBoxResult.OK)
            {
                _loading = true;
                AutoDeleteBox.SelectedIndex = Math.Max(0, Array.IndexOf(AutoDeleteDays, _settings.AutoDeleteDays));
                _loading = false;
                return;
            }
        }
        _settings.AutoDeleteDays = days;
        _settings.Save();
        ClipTools.RemoveOldClips(_settings);
        RefreshClips();
    }

    private async void OverlayAdd_Click(object sender, RoutedEventArgs e)
    {
        if (ClipList.SelectedItems.Count != 1 || ClipList.SelectedItem is not ClipItem clip || !File.Exists(clip.Path))
        {
            MessageBox.Show(this, "오버레이를 넣을 클립을 하나만 선택해 주세요.", "Clipper");
            return;
        }
        try
        {
            HintText.Text = "오버레이를 합성하는 중…";
            string output = await ClipTools.AddOverlayAsync(_settings, clip.Path);
            RefreshClips();
            HintText.Text = $"저장됨: {Path.GetFileName(output)}";
        }
        catch (Exception ex)
        {
            UpdateHint();
            MessageBox.Show(this, ex.Message, "Clipper");
        }
    }

    /// <summary>Makes a 9:16 copy of the selected clip; a separately recorded overlay is placed first, over the vertical picture.</summary>
    private async void Vertical_Click(object sender, RoutedEventArgs e)
    {
        if (ClipList.SelectedItems.Count != 1 || ClipList.SelectedItem is not ClipItem clip || !File.Exists(clip.Path))
        {
            MessageBox.Show(this, "세로로 내보낼 클립을 하나만 선택해 주세요.", "Clipper");
            return;
        }
        try
        {
            var recorded = ClipTools.RecordedLayerIds(_settings, clip.Path);
            if (recorded.Count > 0)
            {
                // Place the recorded layers against the part of the picture that will be kept.
                BitmapSource? background = null;
                try
                {
                    var frame = FromPng(await ClipTools.GrabFrameAsync(_settings, clip.Path));
                    var (x, w) = ClipTools.VerticalColumn(frame.PixelWidth, frame.PixelHeight);
                    var column = new CroppedBitmap(frame, new Int32Rect(x, 0, w, frame.PixelHeight));
                    column.Freeze();
                    background = column;
                }
                catch { /* place against a blank picture */ }

                var window = new LayoutWindow(_settings, ClipTools.VerticalWidth, ClipTools.VerticalHeight, background, vertical: true, onlyIds: recorded)
                {
                    Owner = this, Title = "세로 영상의 오버레이 위치", MinWidth = 760, Width = 980, Height = 900
                };
                if (window.ShowDialog() != true) return;
                _settings.Save();
            }
            HintText.Text = "세로 영상을 만드는 중…";
            string output = await ClipTools.ExportVerticalAsync(_settings, clip.Path);
            RefreshClips();
            HintText.Text = $"저장됨: {Path.GetFileName(output)}";
        }
        catch (Exception ex)
        {
            UpdateHint();
            MessageBox.Show(this, ex.Message, "Clipper");
        }
    }

    private void Trim_Click(object sender, RoutedEventArgs e)
    {
        if (ClipList.SelectedItems.Count != 1 || ClipList.SelectedItem is not ClipItem clip || !File.Exists(clip.Path))
        {
            MessageBox.Show(this, "자를 클립을 하나만 선택해 주세요.", "Clipper");
            return;
        }
        new TrimWindow(_settings, clip.Path) { Owner = this }.ShowDialog();
        RefreshClips();
    }

    private async void Merge_Click(object sender, RoutedEventArgs e)
    {
        // Oldest first, so the result plays in the order things happened.
        var clips = ClipList.SelectedItems.Cast<ClipItem>().OrderBy(c => c.Created).Select(c => c.Path).ToList();
        if (clips.Count < 2)
        {
            MessageBox.Show(this, "Ctrl 또는 Shift를 누른 채 클립을 두 개 이상 선택한 뒤 눌러주세요.", "Clipper");
            return;
        }
        try
        {
            HintText.Text = $"{clips.Count}개 클립을 합치는 중…";
            string output = await ClipTools.MergeAsync(_settings, clips);
            RefreshClips();
            HintText.Text = $"저장됨: {Path.GetFileName(output)}";
        }
        catch (Exception ex)
        {
            UpdateHint();
            MessageBox.Show(this, ex.Message, "Clipper");
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e) => _saveClip();

    private void OpenFolder_Click(object sender, RoutedEventArgs e) => App.OpenFolder(_settings.OutputDir);

    private void Play_Click(object sender, RoutedEventArgs e) => PlaySelected();

    private void ClipList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => PlaySelected();

    private void ClipList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) PlaySelected();
        else if (e.Key == Key.Delete) DeleteSelected();
    }

    private void Delete_Click(object sender, RoutedEventArgs e) => DeleteSelected();

    private void PlaySelected()
    {
        if (ClipList.SelectedItem is not ClipItem clip || !File.Exists(clip.Path)) return;
        Process.Start(new ProcessStartInfo(clip.Path) { UseShellExecute = true });
    }

    private void DeleteSelected()
    {
        var clips = ClipList.SelectedItems.Cast<ClipItem>().ToList();
        if (clips.Count == 0) return;
        if (clips.Count > 1 && MessageBox.Show(this, $"선택한 클립 {clips.Count}개를 휴지통으로 옮길까요?", "Clipper",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        foreach (var clip in clips)
        {
            try
            {
                // Recycle bin rather than a hard delete, so a slip of the Delete key is recoverable.
                if (File.Exists(clip.Path))
                {
                    FileSystem.DeleteFile(clip.Path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                    ClipTools.DeleteOverlay(clip.Path);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"삭제하지 못했습니다: {ex.Message}", "Clipper");
                break;
            }
        }
        RefreshClips();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Closing the window only hides it; recording continues from the tray.
        if (Application.Current is App { IsExiting: false })
        {
            e.Cancel = true;
            Hide();
        }
        base.OnClosing(e);
    }
}
