using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace Clipper;

/// <summary>
/// The overlay layers, edited by hand as in OBS: add pages, pick one, drag it to move, drag a
/// grip to resize (it keeps its shape), and open the crop view to mark the part of the page to
/// keep. Position and size are stored as fractions of the picture, the crop as fractions of
/// the page, so both hold at any resolution. Nothing reaches the settings until Save.
/// </summary>
public partial class LayoutWindow : Window
{
    private const double MinWidthFraction = 0.04;
    private const int TrimPadding = 6;      // pixels kept around the page's content by the automatic trim
    private const int TrimAlpha = 12;       // fainter than this counts as empty
    private const double SnapPixels = 8;    // how close (on screen) a moved box must come to an edge or the middle to stick
    private const double MinCropPixels = 16;
    private const string HiddenUrl = "●●●●●●●● (저장됨)";

    /// <summary>One layer being edited: a copy of its settings, its live page and its box on the stage.</summary>
    private sealed class LayerView
    {
        public required OverlayLayer Layer;
        public bool Vertical;               // edit the placement for vertical exports
        public int PageWidth, PageHeight;
        public OverlayHost? Host;
        public Action<byte[]>? Handler;
        public WriteableBitmap? Bitmap;
        public byte[]? Frame;               // newest whole-page frame (BGRA)
        public volatile bool FrameQueued;
        public long LastDrawn;
        public readonly ImageBrush Brush = new() { Stretch = Stretch.Fill, ViewboxUnits = BrushMappingMode.RelativeToBoundingBox };
        public readonly Border Box = new() { Cursor = Cursors.SizeAll };
        public readonly Rectangle Picture = new() { IsHitTestVisible = false };
        // The outline and shadow, drawn under the picture and reaching past the box.
        public readonly ImageBrush UnderBrush = new() { Stretch = Stretch.Fill };
        public readonly Rectangle Under = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        public WriteableBitmap? UnderBitmap;
        public double UnderRoom;            // how far it reaches past the kept part of the page, in page pixels
        public long UnderDrawn;
        public readonly Grid Content = new();
        public readonly TextBlock Label = new()
        {
            IsHitTestVisible = false, Foreground = Brushes.White, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };

        // The box, as fractions of the picture: left and width of its width, top of its height.
        public double Left
        {
            get => Vertical ? Layer.VerticalLeft : Layer.Left;
            set { if (Vertical) Layer.VerticalLeft = value; else Layer.Left = value; }
        }
        public double Top
        {
            get => Vertical ? Layer.VerticalTop : Layer.Top;
            set { if (Vertical) Layer.VerticalTop = value; else Layer.Top = value; }
        }
        public double Width
        {
            get => Vertical ? Layer.VerticalWidth : Layer.WidthFraction;
            set { if (Vertical) Layer.VerticalWidth = value; else Layer.WidthFraction = value; }
        }

        public double KeptWidth => 1 - Layer.CropLeft - Layer.CropRight;    // of the page's width
        public double KeptHeight => 1 - Layer.CropTop - Layer.CropBottom;   // of the page's height

        /// <summary>Height / width of the kept part of the page.</summary>
        public double Aspect => Quarter
            ? KeptWidth * PageWidth / (KeptHeight * PageHeight)
            : KeptHeight * PageHeight / (KeptWidth * PageWidth);

        /// <summary>Turned on its side (90 or 270 degrees), so its box is as wide as the kept part is tall.</summary>
        public bool Quarter => OverlayLayout.Turned(Layer) is 90 or 270;

        /// <summary>Turned or mirrored: the page's left is no longer the box's left.</summary>
        public bool Reoriented => OverlayLayout.Turned(Layer) != 0 || Layer.Flip;

        /// <summary>Page pixels along the box's width.</summary>
        public double AcrossPixels => Quarter ? KeptHeight * PageHeight : KeptWidth * PageWidth;

        public string Title(int number) => string.IsNullOrWhiteSpace(Layer.Name) ? $"레이어 {number}" : Layer.Name.Trim();
    }

    private readonly Settings _settings;
    private readonly int _pictureWidth, _pictureHeight;
    private readonly bool _vertical;
    private readonly List<LayerView> _views = [];   // bottom layer first
    private LayerView? _selected;
    private bool _filling;      // the controls are being filled in, not changed by the user
    private bool _urlEditing;   // the address box shows the real address

    // Drag in progress (on the selected layer).
    private string? _drag;        // "move", or the grip being dragged: tl / tr / bl / br / t / b / l / r
    private bool _dragCrops;      // the grip drag cuts instead of resizing
    private double? _guideX, _guideY; // where the move is stuck, as fractions of the picture; null when it is not
    private Point _dragStart;     // mouse position on the stage when the drag began
    private double _startHeight;  // the box's height when the drag began, as a fraction of the picture's
    private double _startLeft, _startTop, _startWidth, _startCropLeft, _startCropTop, _startCropRight, _startCropBottom;

    // The crop view: the edges of the part to keep, as fractions of the page.
    private LayerView? _cropping;
    private double _keepLeft, _keepTop, _keepRight = 1, _keepBottom = 1;
    private string? _cropDrag;    // "new", "move", or a grip
    private bool _cropDragBegun;  // a "new" drag has moved far enough to count
    private Point _cropAnchor;
    private double _startKeepLeft, _startKeepTop, _startKeepRight, _startKeepBottom;

    /// <param name="background">A frame of the game or screen to place the layers against; may be null.</param>
    /// <param name="vertical">Place the layers for a vertical (9:16) export: only moving, resizing and opacity.</param>
    /// <param name="onlyIds">Show just these layers (used for a clip whose overlays are already recorded); null for all.</param>
    public LayoutWindow(Settings settings, int pictureWidth, int pictureHeight, ImageSource? background, bool vertical = false, IReadOnlyCollection<string>? onlyIds = null)
    {
        InitializeComponent();
        _settings = settings;
        _vertical = vertical;
        _pictureWidth = Math.Max(16, pictureWidth);
        _pictureHeight = Math.Max(16, pictureHeight);
        BackgroundImage.Source = background;
        foreach (var grip in CropGrips()) Panel.SetZIndex(grip, 2);

        if (vertical)
        {
            LayerButtons.Visibility = EditOnly.Visibility = CropButtons.Visibility = PresetPanel.Visibility = Visibility.Collapsed;
            HelpText.Text = "세로 영상에서 각 레이어가 놓일 자리입니다. 레이어를 눌러 고르고, 끌어서 옮기고, 손잡이로 크기를 바꾸세요. 옮길 때 가장자리와 가운데에 달라붙으며, Ctrl을 누르면 붙지 않습니다.";
        }

        foreach (string name in new[] { "항상", "킬 직후에만", "데스 직후에만", "킬·데스 직후에만", "2연속 킬에만", "3연속 킬에만", "4연속 킬에만", "5연속 킬 이상에만" }) ShowWhenBox.Items.Add(name);
        foreach (string name in new[] { "없음", "서서히", "왼쪽에서", "오른쪽에서", "아래에서", "위에서", "튀어나오기", "확대에서 줄어들기" }) EntranceBox.Items.Add(name);
        foreach (string name in new[] { "없음", "서서히", "왼쪽으로", "오른쪽으로", "위로", "아래로", "작아지며", "커지며" }) ExitBox.Items.Add(name);
        foreach (string font in Fonts.SystemFontFamilies.Select(f => f.Source).Where(f => !f.Contains('#')).Distinct().OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase)) TextFontBox.Items.Add(font);
        foreach (double speed in Speeds) MediaSpeedBox.Items.Add($"{speed:0.##}배");
        ShowPresets(null);

        foreach (var layer in settings.OverlayLayers)
        {
            if (onlyIds != null && !onlyIds.Contains(layer.Id)) continue;
            AddView(layer.Clone());
        }
        RebuildStage();
        Select(_views.LastOrDefault());
    }

    // ---------------------------------------------------------------- layers

    private LayerView AddView(OverlayLayer layer, int? at = null, bool normalise = true)
    {
        var view = new LayerView { Layer = layer, Vertical = _vertical };
        view.Picture.Fill = view.Brush;
        view.Under.Fill = view.UnderBrush;
        view.Content.Children.Add(view.Under);
        view.Content.Children.Add(view.Picture);
        view.Content.Children.Add(view.Label);
        view.Box.Child = view.Content;
        view.Box.RenderTransformOrigin = new Point(0.5, 0.5);
        view.Box.MouseLeftButtonDown += (_, e) =>
        {
            Select(view);
            if (e.ClickCount == 2 && !_vertical)
            {
                EnterCrop();
                e.Handled = true;
                return;
            }
            BeginDrag("move", e);
        };
        if (normalise) Normalise(view);
        StartHost(view);
        _views.Insert(at ?? _views.Count, view);
        return view;
    }

    /// <summary>Brings a layer's stored numbers to what is actually used: a valid crop, and a box that is inside the picture.</summary>
    private void Normalise(LayerView v)
    {
        (v.PageWidth, v.PageHeight) = OverlayLayout.Page(v.Layer);
        var source = OverlayLayout.Source(v.Layer);
        v.Layer.CropLeft = source.X / (double)v.PageWidth;
        v.Layer.CropTop = source.Y / (double)v.PageHeight;
        v.Layer.CropRight = (v.PageWidth - source.X - source.W) / (double)v.PageWidth;
        v.Layer.CropBottom = (v.PageHeight - source.Y - source.H) / (double)v.PageHeight;

        var output = OverlayLayout.Output(v.Layer);
        var (x, y, w, _) = OverlayLayout.Place(v.Layer, _pictureWidth, _pictureHeight, output.W, output.H, _vertical);
        v.Left = x / (double)_pictureWidth;
        v.Top = y / (double)_pictureHeight;
        v.Width = w / (double)_pictureWidth;
    }

    /// <summary>Opens the layer's page, live and whole (the crop is applied in the drawing here), so what is placed is what will be recorded.</summary>
    private void StartHost(LayerView v)
    {
        StopHost(v);
        (v.PageWidth, v.PageHeight) = OverlayLayout.Page(v.Layer);
        if (!v.Layer.HasSource) return;
        var host = new OverlayHost(OverlayMedia.Address(v.Layer, preview: true), v.Layer.Width, v.Layer.Height);
        v.Host = host;
        v.Handler = frame => OnOverlayFrame(v, host, frame);
        host.Frame += v.Handler;
    }

    private void StopHost(LayerView v)
    {
        if (v.Host != null)
        {
            v.Host.Frame -= v.Handler;
            v.Host.Dispose();
        }
        v.Host = null;
        v.Handler = null;
        v.Bitmap = null;
        v.UnderBitmap = null;
        v.UnderBrush.ImageSource = null;
        v.Under.Visibility = Visibility.Collapsed;
        v.Frame = null;
        v.Brush.ImageSource = null;
        if (_cropping == v) CropImage.Source = null;
    }

    private void RebuildStage()
    {
        LayerStage.Children.Clear();
        foreach (var view in _views) LayerStage.Children.Add(view.Box);
        RebuildList();
    }

    /// <summary>The list shows the front layer at the top, the reverse of the drawing order.</summary>
    private void RebuildList()
    {
        _filling = true;
        LayerList.Items.Clear();
        for (int i = _views.Count - 1; i >= 0; i--)
            LayerList.Items.Add(_views[i].Title(i + 1) + (_views[i].Layer.Enabled ? "" : "  (꺼짐)") + (_views[i].Layer.HasSource ? "" : "  (비어 있음)"));
        LayerList.SelectedIndex = _selected == null ? -1 : _views.Count - 1 - _views.IndexOf(_selected);
        _filling = false;
    }

    private void Select(LayerView? view)
    {
        if (!ReferenceEquals(view, _selected)) CommitBoxes();
        _selected = view;
        FillProps();
        RebuildList();
        Arrange();
    }

    private void FillProps()
    {
        _filling = true;
        var layer = _selected?.Layer;
        LayerProps.IsEnabled = layer != null;
        NameBox.Text = layer?.Name ?? "";
        _urlEditing = false;
        UrlBox.Text = string.IsNullOrWhiteSpace(layer?.Url) ? "" : HiddenUrl;
        bool hasFile = !string.IsNullOrWhiteSpace(layer?.File);
        FileText.Text = hasFile ? System.IO.Path.GetFileName(layer!.File) + (File.Exists(layer.File) ? "" : "  (파일을 찾을 수 없음)") : "";
        FileText.ToolTip = hasFile ? layer!.File : null;
        FileText.Visibility = ClearFileButton.Visibility = hasFile ? Visibility.Visible : Visibility.Collapsed;
        PageWidthBox.Text = layer?.Width.ToString() ?? "";
        PageHeightBox.Text = layer?.Height.ToString() ?? "";
        EnabledBox.IsChecked = layer?.Enabled ?? false;
        ShowWhenBox.SelectedIndex = Math.Max(0, Array.IndexOf(ShowWhens, layer?.ShowWhen.Trim().ToLowerInvariant() ?? "always"));
        ShowSecondsBox.Text = (layer?.ShowSeconds ?? 4).ToString("0.#");
        ShowSecondsBox.Visibility = ShowSecondsLabel.Visibility = layer?.Conditional == true ? Visibility.Visible : Visibility.Collapsed;
        MediaProps.Visibility = hasFileVideo(layer) ? Visibility.Visible : Visibility.Collapsed;
        MediaLoopBox.IsChecked = layer?.MediaLoop ?? true;
        MediaSoundBox.IsChecked = layer?.MediaSound ?? false;
        MediaSpeedBox.SelectedIndex = NearestSpeed(layer?.MediaSpeed ?? 1);
        TurnText.Text = layer == null ? "" : $"{((layer.Rotation % 360) + 360) % 360}°{(layer.Flip ? " · 반전" : "")}";
        TiltSlider.Value = layer == null ? 0 : Math.Round(OverlayLayout.Tilt(layer));
        TiltText.Text = $"{TiltSlider.Value:0}°";
        CornerSlider.Value = Math.Clamp(layer?.Corner ?? 0, 0, 50);
        OutlineSlider.Value = Math.Clamp(layer?.Outline ?? 0, 0, 30);
        ShadowSlider.Value = Math.Clamp(layer?.Shadow ?? 0, 0, 100);
        CornerText.Text = $"{CornerSlider.Value:0}";
        OutlineText.Text = $"{OutlineSlider.Value:0}";
        ShadowText.Text = $"{ShadowSlider.Value:0}";
        OutlineColorSwatch.Fill = Swatch(layer?.OutlineColor, "#FFFFFF");

        LayerTextBox.Text = layer?.Text ?? "";
        TextProps.Visibility = layer?.IsText == true ? Visibility.Visible : Visibility.Collapsed;
        string font = layer?.TextFont ?? "";
        if (font.Length > 0 && !TextFontBox.Items.Contains(font)) TextFontBox.Items.Add(font);
        TextFontBox.SelectedItem = font.Length > 0 ? font : null;
        TextSizeBox.Text = (layer?.TextSize ?? 72).ToString();
        TextOutlineBox.Text = (layer?.TextOutline ?? 4).ToString();
        TextBoldBox.IsChecked = layer?.TextBold ?? true;
        TextColorSwatch.Fill = Swatch(layer?.TextColor, "#FFFFFF");
        TextOutlineColorSwatch.Fill = Swatch(layer?.TextOutlineColor, "#000000");
        EntranceRow.Visibility = layer is { Conditional: true } ? Visibility.Visible : Visibility.Collapsed;
        EntranceBox.SelectedIndex = Math.Max(0, Array.IndexOf(OverlayMedia.Entrances, layer?.Entrance.Trim().ToLowerInvariant() ?? "none"));
        ExitBox.SelectedIndex = Math.Max(0, Array.IndexOf(OverlayMedia.Entrances, layer?.Exit.Trim().ToLowerInvariant() ?? "none"));

        static bool hasFileVideo(OverlayLayer? l) => l != null && !string.IsNullOrWhiteSpace(l.File) && OverlayMedia.IsVideo(l.File);
        OpacitySlider.Value = Math.Clamp(layer?.Opacity ?? 100, 10, 100);
        OpacityText.Text = $"{OpacitySlider.Value:0}%";
        _filling = false;
    }

    /// <summary>Takes what is typed in the boxes into the selected layer; a box does this itself when it loses focus, but a click on the stage does not move focus.</summary>
    private void CommitBoxes()
    {
        if (_filling || _selected == null || _vertical) return;
        var v = _selected;
        v.Layer.Name = NameBox.Text.Trim();
        bool reload = false;
        if (_urlEditing)
        {
            string url = UrlBox.Text.Trim();
            reload = url != v.Layer.Url;
            v.Layer.Url = url;
            if (reload && url.Length > 0) v.Layer.File = v.Layer.Text = ""; // an address typed in replaces the file or the words
            if (reload) ShowFile(v.Layer);
        }
        // Words typed in, and their size: the page is made to fit them.
        bool wasText = v.Layer.IsText;
        string words = LayerTextBox.Text.Trim(), sizes = TextSizes(v.Layer);
        bool wordsChanged = words != v.Layer.Text.Trim();
        if (wordsChanged)
        {
            v.Layer.Text = words;
            if (words.Length > 0) v.Layer.File = ""; // words typed in replace the file
            ShowFile(v.Layer);
        }
        if (int.TryParse(TextSizeBox.Text.Trim(), out int letters) && letters is >= 8 and <= 600) v.Layer.TextSize = letters;
        if (int.TryParse(TextOutlineBox.Text.Trim(), out int around) && around is >= 0 and <= 60) v.Layer.TextOutline = around;
        if (v.Layer.IsText && (wordsChanged || sizes != TextSizes(v.Layer)))
        {
            FitText(v, wasText);
            // The page size boxes follow at once: they are read again the next time the boxes are taken in.
            _filling = true;
            PageWidthBox.Text = v.Layer.Width.ToString();
            PageHeightBox.Text = v.Layer.Height.ToString();
            _filling = false;
            return;
        }
        if (wordsChanged) reload = true;
        if (int.TryParse(PageWidthBox.Text.Trim(), out int w) && w is >= 16 and <= 3840 && int.TryParse(PageHeightBox.Text.Trim(), out int h) && h is >= 16 and <= 2160
            && (w != v.Layer.Width || h != v.Layer.Height))
        {
            v.Layer.Width = w;
            v.Layer.Height = h;
            reload = true;
        }
        if (reload)
        {
            StartHost(v);
            Normalise(v);
        }
    }

    private static string TextSizes(OverlayLayer l) => $"{l.TextFont}|{l.TextSize}|{l.TextBold}|{l.TextOutline}";

    /// <summary>
    /// Gives a text layer the page that just holds its words and opens it again. The letters keep
    /// their size on the picture and the layer stays around the same middle; a layer that was not
    /// text before is shown at the letters' own size on a 1920-wide picture.
    /// </summary>
    private void FitText(LayerView v, bool wasText)
    {
        double perPixel = wasText ? v.Width / v.AcrossPixels : 1.0 / 1920;
        double middleX = v.Left + v.Width / 2, middleY = v.Top + BoxHeight(v) / 2;
        (v.Layer.Width, v.Layer.Height) = OverlayMedia.TextPageSize(v.Layer);
        v.Layer.CropLeft = v.Layer.CropTop = v.Layer.CropRight = v.Layer.CropBottom = 0;
        StartHost(v);
        v.Width = Math.Min(0.95, v.AcrossPixels * perPixel);
        v.Left = middleX - v.Width / 2;
        v.Top = middleY - BoxHeight(v) / 2;
    }

    /// <summary>Changes the selected layer and brings everything that shows it up to date.</summary>
    public void EditSelected(Action<OverlayLayer> edit)
    {
        if (_selected is not { } v) return;
        CommitBoxes();
        string page = OverlayMedia.PageKey(v.Layer), sizes = TextSizes(v.Layer);
        bool wasText = v.Layer.IsText;
        edit(v.Layer);
        if (v.Layer.IsText && (!wasText || sizes != TextSizes(v.Layer) || page.Split('|')[1] != v.Layer.Text)) FitText(v, wasText);
        else if (OverlayMedia.PageKey(v.Layer) != page) StartHost(v);
        FillProps();
        RebuildList();
        Arrange();
    }

    private static Brush Swatch(string? colour, string fallback) =>
        new SolidColorBrush((Color)ColorConverter.ConvertFromString(OverlayLayout.Colour(colour, fallback)));

    /// <summary>The Windows colour picker; null when it was cancelled.</summary>
    private static string? PickColour(string current, string fallback)
    {
        var now = System.Drawing.ColorTranslator.FromHtml(OverlayLayout.Colour(current, fallback));
        using var dialog = new System.Windows.Forms.ColorDialog { Color = now, FullOpen = true, AnyColor = true };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return null;
        return $"#{dialog.Color.R:X2}{dialog.Color.G:X2}{dialog.Color.B:X2}";
    }

    private void LayerText_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_filling || _selected == null) return;
        CommitBoxes();
        FillProps();
        RebuildList();
        Arrange();
    }

    private void TextNumbers_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => LayerText_LostKeyboardFocus(sender, e);

    private void TextFont_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_filling || TextFontBox.SelectedItem is not string font) return;
        EditSelected(l => l.TextFont = font);
    }

    private void TextBold_Click(object sender, RoutedEventArgs e) => EditSelected(l => l.TextBold = TextBoldBox.IsChecked == true);

    private void TextColor_Click(object sender, RoutedEventArgs e)
    {
        if (_selected != null && PickColour(_selected.Layer.TextColor, "#FFFFFF") is { } colour) EditSelected(l => l.TextColor = colour);
    }

    private void TextOutlineColor_Click(object sender, RoutedEventArgs e)
    {
        if (_selected != null && PickColour(_selected.Layer.TextOutlineColor, "#000000") is { } colour) EditSelected(l => l.TextOutlineColor = colour);
    }

    private void OutlineColor_Click(object sender, RoutedEventArgs e)
    {
        if (_selected != null && PickColour(_selected.Layer.OutlineColor, "#FFFFFF") is { } colour) EditSelected(l => l.OutlineColor = colour);
    }

    private void Effect_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ShadowText == null || _filling || _selected == null) return; // still loading, or being filled in
        var layer = _selected.Layer;
        layer.Corner = (int)Math.Round(CornerSlider.Value);
        layer.Outline = (int)Math.Round(OutlineSlider.Value);
        layer.Shadow = (int)Math.Round(ShadowSlider.Value);
        CornerText.Text = $"{layer.Corner}";
        OutlineText.Text = $"{layer.Outline}";
        ShadowText.Text = $"{layer.Shadow}";
        Arrange();
    }

    private void TiltSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TiltText == null || _filling || _selected == null) return;
        var layer = _selected.Layer;
        layer.Rotation = OverlayLayout.Turned(layer) + (int)Math.Round(e.NewValue);
        TiltText.Text = $"{e.NewValue:0}°";
        TurnText.Text = $"{((layer.Rotation % 360) + 360) % 360}°{(layer.Flip ? " · 반전" : "")}";
        Arrange();
    }

    private void Entrance_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_filling || _selected == null || EntranceBox.SelectedIndex < 0) return;
        EditSelected(l => l.Entrance = OverlayMedia.Entrances[EntranceBox.SelectedIndex]);
        PlayMotion();
    }

    private void Exit_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_filling || _selected == null || ExitBox.SelectedIndex < 0) return;
        EditSelected(l => l.Exit = OverlayMedia.Entrances[ExitBox.SelectedIndex]);
        PlayMotion();
    }

    private void EntranceReplay_Click(object sender, RoutedEventArgs e) => PlayMotion();

    /// <summary>Plays the chosen layer's coming in and going out once, here in the window.</summary>
    private void PlayMotion()
    {
        if (_selected?.Host is not { } host) return;
        host.SetMotion(_selected.Layer, wholePage: true);
        host.TryMotion();
    }

    private void LayerList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_filling || LayerList.SelectedIndex < 0) return;
        Select(_views[_views.Count - 1 - LayerList.SelectedIndex]);
    }

    private void AddLayer_Click(object sender, RoutedEventArgs e)
    {
        if (_views.Count >= OverlayLayer.Max)
        {
            InfoText.Text = $"레이어는 {OverlayLayer.Max}개까지 올릴 수 있습니다.";
            return;
        }
        CommitBoxes();
        var view = AddView(new OverlayLayer { Name = $"레이어 {_views.Count + 1}", Left = 0.35, Top = 0.3, WidthFraction = 0.3 });
        RebuildStage();
        Select(view);
        UrlBox.Focus(); // the address is what a new layer needs first
    }

    private void DuplicateLayer_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        if (_views.Count >= OverlayLayer.Max)
        {
            InfoText.Text = $"레이어는 {OverlayLayer.Max}개까지 올릴 수 있습니다.";
            return;
        }
        CommitBoxes();
        var copy = _selected.Layer.Clone();
        copy.Id = new OverlayLayer().Id;
        copy.Name = _selected.Title(_views.IndexOf(_selected) + 1) + " 복사";
        copy.Left += 0.03;
        copy.Top += 0.03;
        var view = AddView(copy, _views.IndexOf(_selected) + 1);
        RebuildStage();
        Select(view);
    }

    private void DeleteLayer_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        var view = _selected;
        int index = _views.IndexOf(view);
        _selected = null; // nothing of the deleted layer is to be committed
        StopHost(view);
        _views.Remove(view);
        RebuildStage();
        Select(_views.Count == 0 ? null : _views[Math.Min(index, _views.Count - 1)]);
    }

    private void Forward_Click(object sender, RoutedEventArgs e) => MoveSelected(1);

    private void Backward_Click(object sender, RoutedEventArgs e) => MoveSelected(-1);

    private void MoveSelected(int by)
    {
        if (_selected == null) return;
        int from = _views.IndexOf(_selected), to = from + by;
        if (to < 0 || to >= _views.Count) return;
        (_views[from], _views[to]) = (_views[to], _views[from]);
        RebuildStage();
        Arrange();
    }

    private void NameBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        CommitBoxes();
        RebuildList();
        Arrange();
    }

    // The address carries a secret token, so it is shown only while the box is being edited.
    private void UrlBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_selected == null || _urlEditing) return;
        _urlEditing = true;
        UrlBox.Text = _selected.Layer.Url;
        UrlBox.SelectAll();
    }

    private void UrlBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_selected == null || !_urlEditing) return;
        CommitBoxes();
        _urlEditing = false;
        UrlBox.Text = string.IsNullOrWhiteSpace(_selected.Layer.Url) ? "" : HiddenUrl;
        RebuildList();
        Arrange();
    }

    /// <summary>Puts a picture, GIF or video from the PC on the selected layer, at the file's own size.</summary>
    private async void PickFile_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "레이어에 올릴 파일", Filter = OverlayMedia.DialogFilter, CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        await UseFileAsync(dialog.FileName);
    }

    private async Task UseFileAsync(string path)
    {
        CommitBoxes();
        if (_selected is not { } v) return;
        var size = await OverlayMedia.PageSizeAsync(_settings, path);
        if (!ReferenceEquals(v, _selected) || !_views.Contains(v)) return; // another layer was picked while the file was being read
        v.Layer.File = path;
        v.Layer.Url = v.Layer.Text = "";
        if (size is { } s) (v.Layer.Width, v.Layer.Height) = s;
        // The crop belonged to what was shown before.
        v.Layer.CropLeft = v.Layer.CropTop = v.Layer.CropRight = v.Layer.CropBottom = 0;
        StartHost(v);
        Normalise(v);
        FillProps();
        RebuildList();
        Arrange();
        if (size == null) InfoText.Text = "파일의 크기를 읽지 못했습니다. 페이지 크기를 직접 맞춰 주세요.";
    }

    private void ClearFile_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not { } v) return;
        CommitBoxes();
        v.Layer.File = "";
        StartHost(v);
        FillProps();
        RebuildList();
        Arrange();
    }

    private void ShowFile(OverlayLayer layer)
    {
        bool hasFile = !string.IsNullOrWhiteSpace(layer.File);
        FileText.Text = hasFile ? System.IO.Path.GetFileName(layer.File) : "";
        FileText.Visibility = ClearFileButton.Visibility = hasFile ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PageSize_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_selected == null) return;
        CommitBoxes();
        _filling = true;
        PageWidthBox.Text = _selected.Layer.Width.ToString();   // back to the value in use if what was typed is not a sensible size
        PageHeightBox.Text = _selected.Layer.Height.ToString();
        _filling = false;
        Arrange();
    }

    private static readonly string[] ShowWhens = ["always", "kill", "death", "both", "kill2", "kill3", "kill4", "kill5"];
    private static readonly double[] Speeds = [0.5, 0.75, 1, 1.25, 1.5, 2];

    private static int NearestSpeed(double speed)
    {
        int best = 2;
        for (int i = 0; i < Speeds.Length; i++)
            if (Math.Abs(Speeds[i] - speed) < Math.Abs(Speeds[best] - speed)) best = i;
        return best;
    }

    private void ShowWhen_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_filling || _selected == null || ShowWhenBox.SelectedIndex < 0) return;
        _selected.Layer.ShowWhen = ShowWhens[ShowWhenBox.SelectedIndex];
        ShowSecondsBox.Visibility = ShowSecondsLabel.Visibility = _selected.Layer.Conditional ? Visibility.Visible : Visibility.Collapsed;
        EntranceRow.Visibility = _selected.Layer is { Conditional: true } ? Visibility.Visible : Visibility.Collapsed;
        RebuildList();
        Arrange();
    }

    private void ShowSeconds_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_filling || _selected == null) return;
        if (double.TryParse(ShowSecondsBox.Text.Trim(), out double seconds) && seconds is >= 0.5 and <= 60) _selected.Layer.ShowSeconds = seconds;
        ShowSecondsBox.Text = _selected.Layer.ShowSeconds.ToString("0.#"); // back to the value in use if what was typed is not a sensible time
        Arrange();
    }

    private void Media_Changed(object sender, RoutedEventArgs e)
    {
        if (_filling || _selected == null) return;
        _selected.Layer.MediaLoop = MediaLoopBox.IsChecked == true;
        _selected.Layer.MediaSound = MediaSoundBox.IsChecked == true;
        StartHost(_selected); // the page here is written for these settings
        Arrange();
    }

    private void MediaSpeed_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_filling || _selected == null || MediaSpeedBox.SelectedIndex < 0) return;
        _selected.Layer.MediaSpeed = Speeds[MediaSpeedBox.SelectedIndex];
        StartHost(_selected);
        Arrange();
    }

    /// <summary>A quarter turn clockwise; the layer stays the same size on the picture, around the same middle.</summary>
    private void Rotate_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not { } v) return;
        double middleX = v.Left + v.Width / 2, middleY = v.Top + BoxHeight(v) / 2;
        double heightAsWidth = BoxHeight(v) * _pictureHeight / _pictureWidth; // the box's height, in picture widths
        v.Layer.Rotation = ((v.Layer.Rotation + 90) % 360 + 360) % 360; // the tilt, if any, stays
        v.Width = heightAsWidth;
        v.Left = middleX - v.Width / 2;
        v.Top = middleY - BoxHeight(v) / 2;
        FillProps();
        Arrange();
    }

    private void Flip_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        _selected.Layer.Flip = !_selected.Layer.Flip;
        FillProps();
        Arrange();
    }

    // ---------------------------------------------------------------- presets

    private void ShowPresets(string? chosen)
    {
        PresetBox.Items.Clear();
        foreach (var preset in _settings.OverlayPresets) PresetBox.Items.Add(preset.Name);
        PresetBox.Text = chosen ?? "";
    }

    private OverlayPreset? PresetNamed(string name) =>
        _settings.OverlayPresets.FirstOrDefault(p => p.Name.Equals(name.Trim(), StringComparison.CurrentCultureIgnoreCase));

    private void PresetSave_Click(object sender, RoutedEventArgs e) => InfoText.Text = SavePreset(PresetBox.Text);

    private void PresetLoad_Click(object sender, RoutedEventArgs e) => InfoText.Text = LoadPreset(PresetBox.Text);

    private void PresetDelete_Click(object sender, RoutedEventArgs e)
    {
        if (PresetNamed(PresetBox.Text) is not { } preset)
        {
            InfoText.Text = "그 이름의 묶음이 없습니다.";
            return;
        }
        _settings.OverlayPresets.Remove(preset);
        _settings.Save();
        ShowPresets(null);
        InfoText.Text = $"묶음 '{preset.Name}'을(를) 지웠습니다.";
    }

    /// <summary>Keeps the layers as they are now under a name (replacing a set of that name). Sets are stored at once, whether or not the window is saved.</summary>
    private string SavePreset(string name)
    {
        name = name.Trim();
        if (name.Length == 0) return "묶음의 이름을 먼저 적어 주세요.";
        CommitBoxes();
        foreach (var v in _views) Clamp(v);
        var layers = _views.Select(v => v.Layer.Clone()).ToList();
        if (PresetNamed(name) is { } existing) existing.Layers = layers;
        else _settings.OverlayPresets.Add(new OverlayPreset { Name = name, Layers = layers });
        _settings.Save();
        ShowPresets(name);
        return $"묶음 '{name}' 저장됨 (레이어 {layers.Count}개)";
    }

    /// <summary>Replaces the layers being edited with a set's. They reach the settings only when the window is saved.</summary>
    private string LoadPreset(string name)
    {
        if (PresetNamed(name) is not { } preset) return "그 이름의 묶음이 없습니다. 목록에서 골라 주세요.";
        CommitBoxes();
        ReplaceLayers(preset.Layers.Select(l => l.Clone()).ToList(), null);
        return $"묶음 '{preset.Name}' 불러옴 (레이어 {preset.Layers.Count}개). 되돌리기로 이전 구성으로 돌아갈 수 있습니다.";
    }

    /// <summary>Makes the views match a list of layers, keeping the live page of a layer that is in both and still shows the same thing.</summary>
    private void ReplaceLayers(List<OverlayLayer> layers, string? select)
    {
        select ??= _selected?.Layer.Id;
        var old = _views.ToDictionary(v => v.Layer.Id);
        _selected = null; // what is in the boxes belongs to the layers being replaced
        _views.Clear();
        foreach (var layer in layers.Take(OverlayLayer.Max))
        {
            if (old.Remove(layer.Id, out var view))
            {
                var was = view.Layer;
                view.Layer = layer;
                if (OverlayMedia.PageKey(was) != OverlayMedia.PageKey(layer)) StartHost(view);
                _views.Add(view);
            }
            else
            {
                // Taken as it is (not rounded to pixels again): going back must give exactly the earlier state.
                AddView(layer, normalise: false);
            }
        }
        foreach (var gone in old.Values) StopHost(gone);
        RebuildStage();
        Select(_views.FirstOrDefault(v => v.Layer.Id == select) ?? _views.LastOrDefault());
    }

    // ---------------------------------------------------------------- undo

    // Every state the layers have been in, oldest first, and which of them is showing.
    private readonly List<string> _history = [];
    private int _historyAt = -1;
    private long _recordedAt;

    /// <summary>Changes made in quick succession (a slider being dragged) count as one step; off for the automated check.</summary>
    public bool MergeQuickEdits { get; set; } = true;

    private string State() => System.Text.Json.JsonSerializer.Serialize(_views.Select(v => v.Layer).ToList());

    /// <summary>Notes the layers' state if it has changed. Called after anything that may have changed them.</summary>
    private void Record()
    {
        if (_drag != null) return; // a drag is one step, noted when it ends
        string state = State();
        if (_historyAt >= 0 && _history[_historyAt] == state) return;
        long now = Environment.TickCount64;
        _history.RemoveRange(_historyAt + 1, _history.Count - _historyAt - 1); // a new change drops what could be redone
        if (MergeQuickEdits && _historyAt > 0 && now - _recordedAt < 300) _history[_historyAt] = state;
        else
        {
            _history.Add(state);
            if (_history.Count > 200) _history.RemoveAt(0);
            _historyAt = _history.Count - 1;
        }
        _recordedAt = now;
        ShowUndo();
    }

    private void ShowUndo()
    {
        UndoButton.IsEnabled = _historyAt > 0;
        RedoButton.IsEnabled = _historyAt < _history.Count - 1;
    }

    private void Undo_Click(object sender, RoutedEventArgs e) => StepHistory(-1);

    private void Redo_Click(object sender, RoutedEventArgs e) => StepHistory(1);

    private void StepHistory(int by)
    {
        if (_cropping != null || _drag != null) return;
        CommitBoxes();
        _recordedAt = 0;
        Record(); // what was typed but not yet noted is a step of its own
        int to = _historyAt + by;
        if (to < 0 || to >= _history.Count) return;
        _historyAt = to;
        var layers = System.Text.Json.JsonSerializer.Deserialize<List<OverlayLayer>>(_history[to]) ?? [];
        ReplaceLayers(layers, null);
        _recordedAt = 0;
        ShowUndo();
    }

    private void EnabledBox_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        _selected.Layer.Enabled = EnabledBox.IsChecked == true;
        RebuildList();
        Arrange();
    }

    private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (OpacityText == null || _filling || _selected == null) return; // still loading, or being filled in
        _selected.Layer.Opacity = (int)Math.Round(e.NewValue);
        OpacityText.Text = $"{e.NewValue:0}%";
        Arrange();
    }

    // ---------------------------------------------------------------- geometry

    private double BoxHeight(LayerView v) => v.Width * _pictureWidth * v.Aspect / _pictureHeight;

    private void StageHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // The largest stage of the picture's shape that fits.
        double scale = Math.Min(StageHost.ActualWidth / _pictureWidth, StageHost.ActualHeight / _pictureHeight);
        if (scale <= 0 || double.IsNaN(scale) || double.IsInfinity(scale)) return;
        Stage.Width = _pictureWidth * scale;
        Stage.Height = _pictureHeight * scale;
        BackgroundImage.Width = Stage.Width;
        BackgroundImage.Height = Stage.Height;
        Arrange();
    }

    /// <summary>Keeps the box inside the picture and no smaller than the minimum.</summary>
    private void Clamp(LayerView v)
    {
        double maxWidth = Math.Min(1.0, _pictureHeight / (_pictureWidth * v.Aspect)); // widest that is still not taller than the picture
        v.Width = Math.Clamp(v.Width, Math.Min(MinWidthFraction, maxWidth), maxWidth);
        v.Left = Math.Clamp(v.Left, 0, 1 - v.Width);
        v.Top = Math.Clamp(v.Top, 0, Math.Max(0, 1 - BoxHeight(v)));
    }

    private void Arrange()
    {
        foreach (var v in _views) Clamp(v);
        Record();
        var s = _selected;
        if (s == null) InfoText.Text = _views.Count == 0 ? "레이어가 없습니다. '추가'를 누르고 주소, 파일 또는 텍스트를 넣으세요." : "";
        else
        {
            var (px, py, pw, ph) = InPixels(s);
            var source = OverlayLayout.Source(s.Layer);
            string cropped = source.W == s.PageWidth && source.H == s.PageHeight ? "" : $"  ·  페이지 {s.PageWidth}×{s.PageHeight} 중 {source.W}×{source.H} 사용";
            InfoText.Text = $"{s.Title(_views.IndexOf(s) + 1)}:  위치 {px}, {py}  ·  크기 {pw}×{ph}{cropped}";
        }
        if (double.IsNaN(Stage.Width) || Stage.Width <= 0) return;

        for (int i = 0; i < _views.Count; i++)
        {
            var v = _views[i];
            bool chosen = ReferenceEquals(v, s);
            Canvas.SetLeft(v.Box, v.Left * Stage.Width);
            Canvas.SetTop(v.Box, v.Top * Stage.Height);
            v.Box.Width = v.Width * Stage.Width;
            v.Box.Height = BoxHeight(v) * Stage.Height;
            v.Box.BorderBrush = chosen ? GripTopLeft.Fill : new SolidColorBrush(Color.FromArgb(0x90, 0xFF, 0xFF, 0xFF));
            v.Box.BorderThickness = new Thickness(chosen ? 2 : 1);
            v.Box.Background = new SolidColorBrush(Color.FromArgb((byte)(v.Host == null ? 0x70 : chosen ? 0x33 : 0x01), 0, 0, 0));
            v.Brush.Viewbox = new Rect(v.Layer.CropLeft, v.Layer.CropTop, v.KeptWidth, v.KeptHeight);
            // Mirrored, then turned, about the middle of the box: the same order recording uses.
            var orientation = new TransformGroup();
            if (v.Layer.Flip) orientation.Children.Add(new ScaleTransform(-1, 1, 0.5, 0.5));
            if (OverlayLayout.Turned(v.Layer) != 0) orientation.Children.Add(new RotateTransform(OverlayLayout.Turned(v.Layer), 0.5, 0.5));
            v.Brush.RelativeTransform = orientation;
            v.UnderBrush.RelativeTransform = orientation;
            v.Picture.Opacity = OverlayLayout.Opacity(v.Layer) * (v.Layer.Enabled ? 1 : 0.35);
            v.Under.Opacity = v.Layer.Enabled ? 1 : 0.35; // the layer's own opacity is already in its outline and shadow, as in the blend
            // Tilt and rounded corners as they will be blended in; the outline and shadow are drawn from the page's frames (UpdateUnderlay).
            double tilt = OverlayLayout.Tilt(v.Layer), shorter = Math.Min(v.Box.Width, v.Box.Height);
            v.Box.RenderTransform = Math.Abs(tilt) >= 0.5 ? new RotateTransform(tilt) : Transform.Identity;
            v.Picture.RadiusX = v.Picture.RadiusY = Math.Clamp(v.Layer.Corner, 0, 50) / 100.0 * shorter;
            v.Under.Margin = new Thickness(-v.UnderRoom * v.Box.Width / v.AcrossPixels);
            v.UnderDrawn = 0; // worked out again with the next frame
            if (v.Layer.Outline <= 0 && v.Layer.Shadow <= 0) v.Under.Visibility = Visibility.Collapsed;
            v.Label.Text = v.Host == null ? $"{v.Title(i + 1)}\n(비어 있음)" : v.Layer.Enabled ? "" : "꺼짐";
        }

        var grips = new[] { GripTopLeft, GripTopRight, GripBottomLeft, GripBottomRight, GripTop, GripBottom, GripLeft, GripRight };
        foreach (var grip in grips) grip.Visibility = s == null ? Visibility.Collapsed : Visibility.Visible;
        if (s != null)
        {
            double x = s.Left * Stage.Width, y = s.Top * Stage.Height, w = s.Width * Stage.Width, h = BoxHeight(s) * Stage.Height;
            // On a tilted layer the grips sit on its tilted corners and sides.
            double tilt = OverlayLayout.Tilt(s.Layer);
            Transform around = Math.Abs(tilt) >= 0.5 ? new RotateTransform(tilt, x + w / 2, y + h / 2) : Transform.Identity;
            Transform own = Math.Abs(tilt) >= 0.5 ? new RotateTransform(tilt) : Transform.Identity;
            void Place(Rectangle grip, double gx, double gy)
            {
                var at = around.Transform(new Point(gx, gy));
                Put(grip, at.X, at.Y);
                grip.RenderTransformOrigin = new Point(0.5, 0.5);
                grip.RenderTransform = own;
            }
            Place(GripTopLeft, x, y);
            Place(GripTopRight, x + w, y);
            Place(GripBottomLeft, x, y + h);
            Place(GripBottomRight, x + w, y + h);
            Place(GripTop, x + w / 2, y);
            Place(GripBottom, x + w / 2, y + h);
            Place(GripLeft, x, y + h / 2);
            Place(GripRight, x + w, y + h / 2);
        }

        GuideVertical.Visibility = _guideX.HasValue ? Visibility.Visible : Visibility.Collapsed;
        if (_guideX is double guideX)
        {
            GuideVertical.X1 = GuideVertical.X2 = guideX * Stage.Width;
            GuideVertical.Y1 = 0;
            GuideVertical.Y2 = Stage.Height;
        }
        GuideHorizontal.Visibility = _guideY.HasValue ? Visibility.Visible : Visibility.Collapsed;
        if (_guideY is double guideY)
        {
            GuideHorizontal.Y1 = GuideHorizontal.Y2 = guideY * Stage.Height;
            GuideHorizontal.X1 = 0;
            GuideHorizontal.X2 = Stage.Width;
        }
    }

    private static void Put(Rectangle grip, double x, double y)
    {
        Canvas.SetLeft(grip, x - grip.Width / 2);
        Canvas.SetTop(grip, y - grip.Height / 2);
    }

    private (int X, int Y, int W, int H) InPixels(LayerView v)
    {
        var output = OverlayLayout.Output(v.Layer);
        return OverlayLayout.Place(v.Layer, _pictureWidth, _pictureHeight, output.W, output.H, _vertical);
    }

    // ---------------------------------------------------------------- dragging

    private void Grip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => BeginDrag((string)((FrameworkElement)sender).Tag, e);

    private void BeginDrag(string kind, MouseButtonEventArgs e)
    {
        if (_selected == null) return;
        Focus(); // takes the keyboard from a text box (which then stores what was typed), and lets the arrow keys nudge
        _drag = kind;
        // Alt + grip cuts the page's edge under the grip; on a turned or mirrored layer that edge is elsewhere, so there the crop view is the way.
        _dragCrops = !_vertical && !_selected.Reoriented && Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        _dragStart = e.GetPosition(Stage);
        RememberStart();
        Stage.CaptureMouse();
        e.Handled = true;
    }

    private void RememberStart()
    {
        var s = _selected!;
        _startLeft = s.Left;
        _startTop = s.Top;
        _startWidth = s.Width;
        _startHeight = BoxHeight(s);
        _startCropLeft = s.Layer.CropLeft;
        _startCropTop = s.Layer.CropTop;
        _startCropRight = s.Layer.CropRight;
        _startCropBottom = s.Layer.CropBottom;
    }

    private void Stage_MouseMove(object sender, MouseEventArgs e)
    {
        if (_drag == null || _selected == null || !(Stage.Width > 0)) return;
        var p = e.GetPosition(Stage);
        bool snaps = !Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        ApplyDrag(_drag, (p.X - _dragStart.X) / Stage.Width, (p.Y - _dragStart.Y) / Stage.Height, _dragCrops, snaps ? SnapPixels / Stage.Width : 0);
        Arrange();
    }

    /// <summary>
    /// Updates the selected box for a drag of (dx, dy), given as fractions of the picture's
    /// width and height, measured from where the drag began. <paramref name="snap"/> is how
    /// close a moved box must come to stick, as a fraction of the picture's width (0: never).
    /// </summary>
    private void ApplyDrag(string kind, double dx, double dy, bool crop, double snap = 0)
    {
        var s = _selected!;
        double tilt = kind == "move" ? 0 : OverlayLayout.Tilt(s.Layer) * Math.PI / 180;
        if (Math.Abs(tilt) < 0.008)
        {
            ApplyUprightDrag(kind, dx, dy, crop, snap);
            return;
        }

        // A grip of a tilted layer: the mouse's way is turned back into the layer's own directions, the box is changed as
        // if it stood upright, and then moved so that the side opposite the grip stays where it is on the screen (the
        // box is drawn turned about its middle, and its middle has just moved).
        double cos = Math.Cos(tilt), sin = Math.Sin(tilt), px = dx * _pictureWidth, py = dy * _pictureHeight;
        double beforeX = (_startLeft + _startWidth / 2) * _pictureWidth, beforeY = (_startTop + _startHeight / 2) * _pictureHeight;
        ApplyUprightDrag(kind, (px * cos + py * sin) / _pictureWidth, (-px * sin + py * cos) / _pictureHeight, crop);
        double ex = beforeX - (s.Left + s.Width / 2) * _pictureWidth, ey = beforeY - (s.Top + BoxHeight(s) / 2) * _pictureHeight;
        s.Left += (ex - (ex * cos - ey * sin)) / _pictureWidth;
        s.Top += (ey - (ex * sin + ey * cos)) / _pictureHeight;
    }

    private void ApplyUprightDrag(string kind, double dx, double dy, bool crop, double snap = 0)
    {
        var s = _selected!;
        _guideX = _guideY = null;
        if (kind == "move")
        {
            double height = BoxHeight(s);
            s.Left = Math.Clamp(_startLeft + dx, 0, Math.Max(0, 1 - s.Width));
            s.Top = Math.Clamp(_startTop + dy, 0, Math.Max(0, 1 - height));
            if (snap > 0)
            {
                // The same distance on screen in both directions.
                (s.Left, _guideX) = Snap(s.Left, s.Width, snap);
                (s.Top, _guideY) = Snap(s.Top, height, snap * _pictureWidth / _pictureHeight);
            }
            return;
        }

        // A corner ("tl") moves two sides, a side grip ("t") one.
        int horizontal = kind.Contains('l') ? -1 : kind.Contains('r') ? 1 : 0;
        int vertical = kind.Contains('t') ? -1 : kind.Contains('b') ? 1 : 0;
        if (crop)
        {
            ApplyCrop(horizontal, vertical, dx, dy);
            return;
        }

        double widthPerHeight = _pictureHeight / (_pictureWidth * s.Aspect); // box width for a given box height, both as fractions
        double startHeight = _startWidth / widthPerHeight;
        double right = _startLeft + _startWidth, bottom = _startTop + startHeight;
        double byX = _startWidth + horizontal * dx;
        double byY = (startHeight + vertical * dy) * widthPerHeight;

        if (horizontal != 0 && vertical != 0)
        {
            // Resize from the dragged corner; the opposite corner stays put and the shape is kept.
            // Follow whichever direction the mouse moved further, measured in widths.
            double width = Math.Abs(byX - _startWidth) >= Math.Abs(byY - _startWidth) ? byX : byY;

            // Not past the picture's edges on the growing side, and not below the minimum.
            double roomX = horizontal < 0 ? right : 1 - _startLeft;
            double roomY = (vertical < 0 ? bottom : 1 - _startTop) * widthPerHeight;
            s.Width = Math.Clamp(width, MinWidthFraction, Math.Max(MinWidthFraction, Math.Min(roomX, roomY)));
            s.Left = horizontal < 0 ? right - s.Width : _startLeft;
            s.Top = vertical < 0 ? bottom - s.Width / widthPerHeight : _startTop;
        }
        else if (horizontal != 0)
        {
            // A side grip: the opposite side stays put, and since the shape is kept the box
            // grows evenly up and down around its middle.
            double middle = _startTop + startHeight / 2;
            double roomX = horizontal < 0 ? right : 1 - _startLeft;
            double roomY = 2 * Math.Min(middle, 1 - middle) * widthPerHeight;
            s.Width = Math.Clamp(byX, MinWidthFraction, Math.Max(MinWidthFraction, Math.Min(roomX, roomY)));
            s.Left = horizontal < 0 ? right - s.Width : _startLeft;
            s.Top = middle - s.Width / widthPerHeight / 2;
        }
        else
        {
            double middle = _startLeft + _startWidth / 2;
            double roomY = (vertical < 0 ? bottom : 1 - _startTop) * widthPerHeight;
            double roomX = 2 * Math.Min(middle, 1 - middle);
            s.Width = Math.Clamp(byY, MinWidthFraction, Math.Max(MinWidthFraction, Math.Min(roomX, roomY)));
            s.Top = vertical < 0 ? bottom - s.Width / widthPerHeight : _startTop;
            s.Left = middle - s.Width / 2;
        }
    }

    /// <summary>
    /// Sticks a span (start and length, as fractions) to the picture's near edge, far edge or
    /// middle when it is within <paramref name="reach"/> of one; the closest wins. Returns the
    /// start to use and where the guide line goes (null when nothing was close).
    /// </summary>
    private static (double Start, double? Guide) Snap(double start, double length, double reach)
    {
        (double Start, double Guide)[] targets = [(0, 0), (1 - length, 1), (0.5 - length / 2, 0.5)];
        double best = reach;
        (double Start, double? Guide) result = (start, null);
        foreach (var target in targets)
        {
            double distance = Math.Abs(start - target.Start);
            if (distance > best) continue;
            best = distance;
            result = (target.Start, target.Guide);
        }
        return result;
    }

    /// <summary>
    /// Alt + grip: cuts (or gives back) the page edges at the dragged grip. The page keeps its
    /// size on the picture and the opposite side stays where it is, so the edge simply follows
    /// the mouse over the page.
    /// </summary>
    private void ApplyCrop(int horizontal, int vertical, double dx, double dy)
    {
        var s = _selected!;
        double keptWidth = 1 - _startCropLeft - _startCropRight, keptHeight = 1 - _startCropTop - _startCropBottom;
        double startAspect = keptHeight * s.PageHeight / (keptWidth * s.PageWidth);
        double startBoxHeight = _startWidth * _pictureWidth * startAspect / _pictureHeight;
        // Picture fractions covered by the whole page's width / height at the current size.
        double perPageWidth = _startWidth / keptWidth, perPageHeight = startBoxHeight / keptHeight;
        double minWidth = Math.Max(0.02, MinCropPixels / s.PageWidth), minHeight = Math.Max(0.02, MinCropPixels / s.PageHeight);

        s.Layer.CropLeft = _startCropLeft;
        s.Layer.CropRight = _startCropRight;
        s.Layer.CropTop = _startCropTop;
        s.Layer.CropBottom = _startCropBottom;
        s.Left = _startLeft;
        s.Top = _startTop;
        s.Width = _startWidth;

        if (horizontal < 0)
        {
            double kept = Math.Clamp(keptWidth - dx / perPageWidth, Math.Min(minWidth, keptWidth), keptWidth + _startCropLeft);
            s.Layer.CropLeft = _startCropLeft + keptWidth - kept;
            s.Left = _startLeft + (keptWidth - kept) * perPageWidth;
            s.Width = kept * perPageWidth;
        }
        else if (horizontal > 0)
        {
            double kept = Math.Clamp(keptWidth + dx / perPageWidth, Math.Min(minWidth, keptWidth), keptWidth + _startCropRight);
            s.Layer.CropRight = _startCropRight + keptWidth - kept;
            s.Width = kept * perPageWidth;
        }

        if (vertical < 0)
        {
            double kept = Math.Clamp(keptHeight - dy / perPageHeight, Math.Min(minHeight, keptHeight), keptHeight + _startCropTop);
            s.Layer.CropTop = _startCropTop + keptHeight - kept;
            s.Top = _startTop + (keptHeight - kept) * perPageHeight;
        }
        else if (vertical > 0)
        {
            double kept = Math.Clamp(keptHeight + dy / perPageHeight, Math.Min(minHeight, keptHeight), keptHeight + _startCropBottom);
            s.Layer.CropBottom = _startCropBottom + keptHeight - kept;
        }
    }

    private void Stage_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_drag == null) return;
        _drag = null;
        _guideX = _guideY = null;
        Stage.ReleaseMouseCapture();
        Arrange();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_cropping != null)
        {
            // Enter and Esc belong to the crop view while it is open, not to Save / Cancel.
            if (e.Key is Key.Enter or Key.Escape)
            {
                if (e.Key == Key.Enter) ApplyCropView();
                else ExitCrop();
                e.Handled = true;
            }
            return;
        }
        // The arrow keys nudge the selected layer, unless a box or the list is using them.
        if (_drag != null || Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase) return;
        if (e.Key is Key.Z or Key.Y && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            StepHistory(e.Key == Key.Z && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
            e.Handled = true;
            return;
        }
        if (_selected == null || Keyboard.FocusedElement is not (null or Window)) return;
        double step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 10 : 1;
        double dx = e.Key == Key.Left ? -step : e.Key == Key.Right ? step : 0;
        double dy = e.Key == Key.Up ? -step : e.Key == Key.Down ? step : 0;
        if (dx == 0 && dy == 0) return;
        _selected.Left += dx / _pictureWidth;
        _selected.Top += dy / _pictureHeight;
        Arrange();
        e.Handled = true;
    }

    // ---------------------------------------------------------------- cropping

    /// <summary>
    /// Changes the crop while the page keeps its size and place on the picture: whatever part
    /// of the page stays visible does not move.
    /// </summary>
    private void SetCrop(LayerView v, double left, double top, double right, double bottom)
    {
        if (v.Reoriented)
        {
            // Turned or mirrored: the page keeps its size on the picture, and the box stays around the same middle.
            double perPixel = v.Width / v.AcrossPixels;
            double middleX = v.Left + v.Width / 2, middleY = v.Top + BoxHeight(v) / 2;
            (v.Layer.CropLeft, v.Layer.CropTop, v.Layer.CropRight, v.Layer.CropBottom) = (left, top, right, bottom);
            v.Width = v.AcrossPixels * perPixel;
            v.Left = middleX - v.Width / 2;
            v.Top = middleY - BoxHeight(v) / 2;
            return;
        }
        double perPageWidth = v.Width / v.KeptWidth;
        double perPageHeight = BoxHeight(v) / v.KeptHeight;
        v.Left += (left - v.Layer.CropLeft) * perPageWidth;
        v.Top += (top - v.Layer.CropTop) * perPageHeight;
        v.Layer.CropLeft = left;
        v.Layer.CropTop = top;
        v.Layer.CropRight = right;
        v.Layer.CropBottom = bottom;
        v.Width = v.KeptWidth * perPageWidth;
    }

    /// <summary>
    /// The part of a whole-page frame (BGRA) that has something drawn on it, with a little room
    /// around, as the edges of the part to keep in fractions of the page. Null when the frame is empty.
    /// </summary>
    private static (double Left, double Top, double Right, double Bottom)? ContentBounds(byte[] frame, int width, int height)
    {
        int minX = width, minY = height, maxX = -1, maxY = -1;
        for (int y = 0; y < height; y++)
        {
            int row = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                if (frame[row + x * 4 + 3] < TrimAlpha) continue;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }
        if (maxX < 0) return null;
        minX = Math.Max(0, minX - TrimPadding);
        minY = Math.Max(0, minY - TrimPadding);
        maxX = Math.Min(width - 1, maxX + TrimPadding);
        maxY = Math.Min(height - 1, maxY + TrimPadding);
        return (minX / (double)width, minY / (double)height, (maxX + 1) / (double)width, (maxY + 1) / (double)height);
    }

    private (double Left, double Top, double Right, double Bottom)? ContentOf(LayerView v, out string? why)
    {
        why = null;
        if (v.Frame == null || v.Frame.Length != v.PageWidth * v.PageHeight * 4)
        {
            why = v.Host == null ? "이 레이어에는 주소나 파일이 없습니다." : "아직 페이지가 그려지지 않았습니다. 잠시 뒤에 다시 눌러주세요.";
            return null;
        }
        var bounds = ContentBounds(v.Frame, v.PageWidth, v.PageHeight);
        if (bounds == null) why = "페이지에 보이는 내용이 없어서 자를 기준이 없습니다. 키를 누르는 등 내용이 보일 때 다시 눌러주세요.";
        return bounds;
    }

    private void AutoTrim_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        var bounds = ContentOf(_selected, out string? why);
        if (bounds is { } b) SetCrop(_selected, b.Left, b.Top, 1 - b.Right, 1 - b.Bottom);
        Arrange();
        if (why != null) InfoText.Text = why;
    }

    private void ResetCrop_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        SetCrop(_selected, 0, 0, 0, 0);
        Arrange();
    }

    private void Crop_Click(object sender, RoutedEventArgs e) => EnterCrop();

    /// <summary>Opens the crop view on the selected layer: its whole page, as large as fits, with the kept part marked.</summary>
    private void EnterCrop()
    {
        if (_vertical || _selected == null) return;
        CommitBoxes();
        var v = _cropping = _selected;
        (_keepLeft, _keepTop, _keepRight, _keepBottom) = (v.Layer.CropLeft, v.Layer.CropTop, 1 - v.Layer.CropRight, 1 - v.Layer.CropBottom);
        CropImage.Source = v.Bitmap;
        CropView.Visibility = Visibility.Visible;
        SizeCropStage();
    }

    private void ExitCrop()
    {
        _cropping = null;
        _cropDrag = null;
        CropStage.ReleaseMouseCapture();
        CropView.Visibility = Visibility.Collapsed;
        CropImage.Source = null;
        Arrange();
    }

    private void ApplyCropView()
    {
        if (_cropping is not { } v) return;
        SetCrop(v, _keepLeft, _keepTop, 1 - _keepRight, 1 - _keepBottom);
        ExitCrop();
    }

    private void CropApply_Click(object sender, RoutedEventArgs e) => ApplyCropView();

    private void CropCancel_Click(object sender, RoutedEventArgs e) => ExitCrop();

    private void CropAll_Click(object sender, RoutedEventArgs e)
    {
        (_keepLeft, _keepTop, _keepRight, _keepBottom) = (0, 0, 1, 1);
        ArrangeCrop();
    }

    private void CropAuto_Click(object sender, RoutedEventArgs e)
    {
        if (_cropping == null) return;
        var bounds = ContentOf(_cropping, out string? why);
        if (bounds is { } b) (_keepLeft, _keepTop, _keepRight, _keepBottom) = b;
        ArrangeCrop();
        if (why != null) CropInfoText.Text = why;
    }

    private void CropHost_SizeChanged(object sender, SizeChangedEventArgs e) => SizeCropStage();

    private void SizeCropStage()
    {
        if (_cropping is not { } v || CropHost.ActualWidth <= 0 || CropHost.ActualHeight <= 0) return;
        // As large as fits (room is left for the grips), but a small page is not blown up beyond four times.
        double scale = Math.Min(4, Math.Min((CropHost.ActualWidth - 16) / v.PageWidth, (CropHost.ActualHeight - 16) / v.PageHeight));
        if (!(scale > 0)) return;
        CropStage.Width = CropImage.Width = v.PageWidth * scale;
        CropStage.Height = CropImage.Height = v.PageHeight * scale;
        ArrangeCrop();
    }

    private Rectangle[] CropGrips() => [CropGripTopLeft, CropGripTopRight, CropGripBottomLeft, CropGripBottomRight, CropGripTop, CropGripBottom, CropGripLeft, CropGripRight];

    private void ArrangeCrop()
    {
        if (_cropping is not { } v || !(CropStage.Width > 0)) return;
        double width = CropStage.Width, height = CropStage.Height;
        double x0 = _keepLeft * width, y0 = _keepTop * height, x1 = _keepRight * width, y1 = _keepBottom * height;
        var kept = new Rect(x0, y0, Math.Max(0, x1 - x0), Math.Max(0, y1 - y0));
        Canvas.SetLeft(CropRect, kept.X);
        Canvas.SetTop(CropRect, kept.Y);
        CropRect.Width = kept.Width;
        CropRect.Height = kept.Height;
        CropDim.Data = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(new Rect(0, 0, width, height)), new RectangleGeometry(kept));
        Put(CropGripTopLeft, x0, y0);
        Put(CropGripTopRight, x1, y0);
        Put(CropGripBottomLeft, x0, y1);
        Put(CropGripBottomRight, x1, y1);
        Put(CropGripTop, (x0 + x1) / 2, y0);
        Put(CropGripBottom, (x0 + x1) / 2, y1);
        Put(CropGripLeft, x0, (y0 + y1) / 2);
        Put(CropGripRight, x1, (y0 + y1) / 2);

        int w = (int)Math.Round((_keepRight - _keepLeft) * v.PageWidth), h = (int)Math.Round((_keepBottom - _keepTop) * v.PageHeight);
        CropInfoText.Text = $"남길 부분 {w}×{h}  ·  페이지 {v.PageWidth}×{v.PageHeight}";
    }

    private void CropStage_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_cropping == null) return;
        // A grip resizes, the marked part itself moves, anywhere else starts a new mark.
        _cropDrag = (e.OriginalSource as FrameworkElement)?.Tag as string ?? "new";
        _cropDragBegun = _cropDrag != "new";
        _cropAnchor = e.GetPosition(CropStage);
        (_startKeepLeft, _startKeepTop, _startKeepRight, _startKeepBottom) = (_keepLeft, _keepTop, _keepRight, _keepBottom);
        CropStage.CaptureMouse();
        e.Handled = true;
    }

    private void CropStage_MouseMove(object sender, MouseEventArgs e)
    {
        if (_cropDrag == null || _cropping == null || !(CropStage.Width > 0)) return;
        var p = e.GetPosition(CropStage);
        // A plain click must not wipe the mark: a new one begins only once the mouse has really moved.
        if (!_cropDragBegun && Math.Abs(p.X - _cropAnchor.X) < 4 && Math.Abs(p.Y - _cropAnchor.Y) < 4) return;
        _cropDragBegun = true;
        CropDragTo(_cropDrag, _cropAnchor.X / CropStage.Width, _cropAnchor.Y / CropStage.Height, p.X / CropStage.Width, p.Y / CropStage.Height);
        ArrangeCrop();
    }

    /// <summary>Updates the marked part for a drag from (ax, ay) to (x, y), all as fractions of the page.</summary>
    private void CropDragTo(string kind, double ax, double ay, double x, double y)
    {
        var v = _cropping!;
        double minWidth = MinCropPixels / v.PageWidth, minHeight = MinCropPixels / v.PageHeight;
        double dx = x - ax, dy = y - ay;
        (_keepLeft, _keepTop, _keepRight, _keepBottom) = (_startKeepLeft, _startKeepTop, _startKeepRight, _startKeepBottom);
        if (kind == "new")
        {
            ax = Math.Clamp(ax, 0, 1);
            ay = Math.Clamp(ay, 0, 1);
            x = Math.Clamp(x, 0, 1);
            y = Math.Clamp(y, 0, 1);
            (_keepLeft, _keepRight) = (Math.Min(ax, x), Math.Max(ax, x));
            (_keepTop, _keepBottom) = (Math.Min(ay, y), Math.Max(ay, y));
            return;
        }
        if (kind == "move")
        {
            double width = _startKeepRight - _startKeepLeft, height = _startKeepBottom - _startKeepTop;
            _keepLeft = Math.Clamp(_startKeepLeft + dx, 0, 1 - width);
            _keepTop = Math.Clamp(_startKeepTop + dy, 0, 1 - height);
            _keepRight = _keepLeft + width;
            _keepBottom = _keepTop + height;
            return;
        }
        if (kind.Contains('l')) _keepLeft = Math.Clamp(_startKeepLeft + dx, 0, Math.Max(0, _startKeepRight - minWidth));
        if (kind.Contains('r')) _keepRight = Math.Clamp(_startKeepRight + dx, Math.Min(1, _startKeepLeft + minWidth), 1);
        if (kind.Contains('t')) _keepTop = Math.Clamp(_startKeepTop + dy, 0, Math.Max(0, _startKeepBottom - minHeight));
        if (kind.Contains('b')) _keepBottom = Math.Clamp(_startKeepBottom + dy, Math.Min(1, _startKeepTop + minHeight), 1);
    }

    private void CropStage_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_cropDrag == null) return;
        _cropDrag = null;
        CropStage.ReleaseMouseCapture();
        FinishCropDrag();
        ArrangeCrop();
    }

    /// <summary>A mark too small to be a page region (a slip of the mouse) is dropped for the one before it.</summary>
    private void FinishCropDrag()
    {
        if (_cropping is not { } v) return;
        if ((_keepRight - _keepLeft) * v.PageWidth < MinCropPixels || (_keepBottom - _keepTop) * v.PageHeight < MinCropPixels)
            (_keepLeft, _keepTop, _keepRight, _keepBottom) = (_startKeepLeft, _startKeepTop, _startKeepRight, _startKeepBottom);
    }

    // ---------------------------------------------------------------- live overlay pictures

    private void OnOverlayFrame(LayerView v, OverlayHost host, byte[] frame)
    {
        // Called 60 times a second from the page's own thread; draw about 30 a second, one at a time.
        if (v.FrameQueued) return;
        long now = Environment.TickCount64;
        if (now - v.LastDrawn < 30) return;
        v.LastDrawn = now;
        // One buffer is enough: it is written here only while no drawing is queued, and read only by the queued drawing.
        var copy = v.Frame is { } buffer && buffer.Length == frame.Length ? buffer : new byte[frame.Length];
        Buffer.BlockCopy(frame, 0, copy, 0, frame.Length);
        v.FrameQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                if (!ReferenceEquals(v.Host, host)) return; // the page was reloaded or closed meanwhile
                v.Frame = copy;
                if (v.Bitmap == null)
                {
                    v.Bitmap = new WriteableBitmap(host.Width, host.Height, 96, 96, PixelFormats.Bgra32, null);
                    v.Brush.ImageSource = v.Bitmap;
                    if (_cropping == v) CropImage.Source = v.Bitmap;
                }
                v.Bitmap.WritePixels(new Int32Rect(0, 0, host.Width, host.Height), copy, host.Width * 4, 0);
                UpdateUnderlay(v, copy, host.Width, host.Height);
            }
            finally
            {
                v.FrameQueued = false;
            }
        });
    }

    /// <summary>Draws the layer's outline and shadow from a frame of its page, the way the blend into a clip makes them (a few times a second is enough).</summary>
    private void UpdateUnderlay(LayerView v, byte[] frame, int pageWidth, int pageHeight)
    {
        long now = Environment.TickCount64;
        if (now - v.UnderDrawn < 120) return;
        v.UnderDrawn = now;
        OverlayUnderlay.Result? made = null;
        if ((v.Layer.Outline > 0 || v.Layer.Shadow > 0) && v.Box.Width > 0 && v.AcrossPixels > 0)
        {
            try { made = OverlayUnderlay.Make(v.Layer, frame, pageWidth, pageHeight, v.Width * _pictureWidth / v.AcrossPixels); }
            catch (Exception ex) { Log.Write($"layout: outline and shadow not drawn: {ex.GetType().Name}"); }
        }
        if (made == null)
        {
            v.Under.Visibility = Visibility.Collapsed;
            return;
        }
        if (v.UnderBitmap == null || v.UnderBitmap.PixelWidth != made.Width || v.UnderBitmap.PixelHeight != made.Height)
        {
            v.UnderBitmap = new WriteableBitmap(made.Width, made.Height, 96, 96, PixelFormats.Pbgra32, null);
            v.UnderBrush.ImageSource = v.UnderBitmap;
        }
        v.UnderBitmap.WritePixels(new Int32Rect(0, 0, made.Width, made.Height), made.Pixels, made.Width * 4, 0);
        v.UnderRoom = made.Room;
        v.Under.Margin = new Thickness(-made.Room * v.Box.Width / v.AcrossPixels);
        v.Under.Visibility = Visibility.Visible;
    }

    // ---------------------------------------------------------------- result

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        Commit();
        DialogResult = true;
    }

    /// <summary>Writes the layers as edited into the settings.</summary>
    private void Commit()
    {
        if (_cropping != null) ApplyCropView();
        CommitBoxes();
        foreach (var v in _views) Clamp(v);
        if (!_vertical)
        {
            _settings.OverlayLayers = _views.Select(v => v.Layer.Clone()).ToList();
            return;
        }
        // Vertical placement: only that (and the opacity) goes back, to the layers it belongs to.
        foreach (var v in _views)
        {
            if (_settings.OverlayLayers.FirstOrDefault(l => l.Id == v.Layer.Id) is not { } target) continue;
            target.VerticalLeft = v.Layer.VerticalLeft;
            target.VerticalTop = v.Layer.VerticalTop;
            target.VerticalWidth = v.Layer.VerticalWidth;
            target.Opacity = v.Layer.Opacity;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        foreach (var v in _views) StopHost(v);
        base.OnClosing(e);
    }

    // ---------------------------------------------------------------- for the automated check

    public int LayerCount => _views.Count;

    /// <summary>The selected layer's place in pixels, as it would be saved now.</summary>
    public (int X, int Y, int W, int H) PlaceNow() => InPixels(_selected!);

    /// <summary>The preset buttons, without the mouse; returns the message shown.</summary>
    public string Preset(string action, string name) => action == "save" ? SavePreset(name) : LoadPreset(name);

    public string Names() => string.Join(" < ", _views.Select((v, i) => v.Title(i + 1)));

    /// <summary>Puts a file on the selected layer, as picking it in the dialog does.</summary>
    public Task UseFileForTestAsync(string path) => UseFileAsync(path);

    /// <summary>Opens the crop view on the selected layer, as the 자르기 button does.</summary>
    public void ShowCropView() => EnterCrop();

    /// <summary>Selects a layer by its place in the drawing order (0 = bottom).</summary>
    public void SelectLayer(int index) => Select(_views[index]);

    /// <summary>What the buttons do, without the mouse: "add", "duplicate", "delete", "forward", "backward".</summary>
    public void Press(string button)
    {
        switch (button)
        {
            case "add": AddLayer_Click(this, new RoutedEventArgs()); break;
            case "duplicate": DuplicateLayer_Click(this, new RoutedEventArgs()); break;
            case "delete": DeleteLayer_Click(this, new RoutedEventArgs()); break;
            case "forward": MoveSelected(1); break;
            case "backward": MoveSelected(-1); break;
            case "rotate": Rotate_Click(this, new RoutedEventArgs()); break;
            case "flip": Flip_Click(this, new RoutedEventArgs()); break;
            case "undo": StepHistory(-1); break;
            case "redo": StepHistory(1); break;
        }
    }

    /// <summary>Saves as the Save button would and returns the layers now in the settings.</summary>
    public List<OverlayLayer> SaveNow()
    {
        Commit();
        return _settings.OverlayLayers;
    }

    /// <summary>Applies one drag to the selected layer as the mouse would (dx, dy as fractions of the picture) and returns the pixel layout that would be saved.</summary>
    public (int X, int Y, int W, int H) SimulateDrag(string kind, double dx, double dy, bool crop = false, double snap = 0)
    {
        RememberStart();
        ApplyDrag(kind, dx, dy, crop, snap);
        Clamp(_selected!);
        Record();
        return InPixels(_selected!);
    }

    /// <summary>Runs the automatic trim on a made-up page frame with one opaque rectangle; returns the layout and the kept part of the page.</summary>
    public ((int X, int Y, int W, int H) Place, (int X, int Y, int W, int H) Source) SimulateTrim(int x, int y, int w, int h)
    {
        var v = _selected!;
        var frame = new byte[v.PageWidth * v.PageHeight * 4];
        for (int row = y; row < y + h; row++)
            for (int column = x; column < x + w; column++)
                frame[(row * v.PageWidth + column) * 4 + 3] = 255;
        if (ContentBounds(frame, v.PageWidth, v.PageHeight) is { } b) SetCrop(v, b.Left, b.Top, 1 - b.Right, 1 - b.Bottom);
        Clamp(v);
        return (InPixels(v), OverlayLayout.Source(v.Layer));
    }

    /// <summary>
    /// The crop view, without the mouse: opens it on the selected layer, performs one drag
    /// ("new", "move" or a grip) between two points given in page pixels, and applies it.
    /// Returns the layout and the kept part of the page.
    /// </summary>
    public ((int X, int Y, int W, int H) Place, (int X, int Y, int W, int H) Source) SimulateCropView(string kind, double fromX, double fromY, double toX, double toY)
    {
        var v = _selected!;
        EnterCrop();
        (_startKeepLeft, _startKeepTop, _startKeepRight, _startKeepBottom) = (_keepLeft, _keepTop, _keepRight, _keepBottom);
        CropDragTo(kind, fromX / v.PageWidth, fromY / v.PageHeight, toX / v.PageWidth, toY / v.PageHeight);
        FinishCropDrag();
        ApplyCropView();
        Clamp(v);
        return (InPixels(v), OverlayLayout.Source(v.Layer));
    }

    /// <summary>The kept part of the selected layer's page as it would be saved now.</summary>
    public (int X, int Y, int W, int H) SourceNow() => OverlayLayout.Source(_selected!.Layer);
}
