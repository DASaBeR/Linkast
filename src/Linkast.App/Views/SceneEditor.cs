// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Linkast.App.ViewModels;
using Linkast.Core.Camera;

namespace Linkast.App.Views;

/// <summary>
/// Layout editor for the gameplay area, the camera layers of the active layout and the overlays. Works
/// on a logical canvas the size of the output (1920×1080, or 1080×1920 for vertical) scaled by a Viewbox,
/// so editor coordinates are output pixels: what you place here is exactly what streams. Click an item
/// to select it, drag to move, drag a corner to resize (aspect kept), arrow keys nudge; snapping to a
/// grid, the edges and the centre with visible guides. Every item also has edge handles: a plain drag
/// resizes that side, an Alt-drag (on an edge or a corner) trims the picture there (a crop, as in OBS).
/// Cameras are drawn in stream order (later ones on top), overlays above them, the away screen on top.
/// In preview mode (the Stream page) only the selected or hovered item shows an outline and handles,
/// unless <see cref="ShowOverlayNames"/> asks for every overlay's outline and name. The selected item is
/// tinted and labelled with its name and size in output pixels; an overlay selected from outside (its
/// card in the list) briefly flashes so it can be found among the others.
/// </summary>
public sealed class SceneEditor : UserControl
{
    private const double Handle = 56;
    private const double SnapDistance = 18;
    private const double MinSize = 80;

    // Stacking, as the stream draws it: the scene's background at the back, then the scene's sources in
    // StackOrder (or, without one, the game, cameras, overlays), then the snap guides.
    private const int ZMedia = 1;
    private const int ZBase = 10;
    private const int ZCameras = 1000;
    private const int ZOverlays = 2000;
    private const int ZGuides = 100000;

    /// <summary>The scene's sources by ID, bottom first (see <see cref="Linkast.Core.Camera.SceneStacking"/>); null for the default grouping.</summary>
    public static readonly DependencyProperty StackOrderProperty = DependencyProperty.Register(
        nameof(StackOrder), typeof(IReadOnlyList<string>), typeof(SceneEditor), new PropertyMetadata(null, (d, _) => ((SceneEditor)d).RefreshAll()));

    public IReadOnlyList<string>? StackOrder
    {
        get => (IReadOnlyList<string>?)GetValue(StackOrderProperty);
        set => SetValue(StackOrderProperty, value);
    }

    /// <summary>Where a source is drawn: by its place in <see cref="StackOrder"/>, else at its group's level.</summary>
    private int ZOf(string id, int group)
    {
        var at = StackOrder is { } order ? IndexOf(order, id) : -1;
        return at >= 0 ? ZBase + (10 * at) : group;

        static int IndexOf(IReadOnlyList<string> list, string id)
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i] == id)
                {
                    return i;
                }
            }

            return -1;
        }
    }

    private static readonly Brush Accent = new SolidColorBrush(Color.FromRgb(0x91, 0x46, 0xFF));
    private static readonly Brush Faint = new SolidColorBrush(Color.FromArgb(200, 0xFF, 0xFF, 0xFF));

    /// <summary>Fills the selected item so even a transparent alert box shows where it is.</summary>
    private static readonly Brush Tint = new SolidColorBrush(Color.FromArgb(0x48, 0x91, 0x46, 0xFF));

    /// <summary>Shows every overlay's outline and name in preview mode (while the Overlays tab is open).</summary>
    public static readonly DependencyProperty ShowOverlayNamesProperty = DependencyProperty.Register(
        nameof(ShowOverlayNames), typeof(bool), typeof(SceneEditor), new PropertyMetadata(false, (d, _) => ((SceneEditor)d).RefreshAll()));

    public static readonly DependencyProperty LayersProperty = DependencyProperty.Register(
        nameof(Layers), typeof(IEnumerable), typeof(SceneEditor), new PropertyMetadata(null, (d, e) => ((SceneEditor)d).OnLayersChanged(e.NewValue as IEnumerable)));

    public static readonly DependencyProperty SelectedLayerProperty = DependencyProperty.Register(
        nameof(SelectedLayer), typeof(ISceneItem), typeof(SceneEditor),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, e) => ((SceneEditor)d).OnSelectedLayerChanged(e.NewValue)));

    /// <summary>The overlays (editable): moved and resized like cameras, drawn above them.</summary>
    public static readonly DependencyProperty OverlaysProperty = DependencyProperty.Register(
        nameof(Overlays), typeof(IEnumerable), typeof(SceneEditor), new PropertyMetadata(null, (d, e) => ((SceneEditor)d).OnOverlaysChanged(e.NewValue as IEnumerable)));

    public static readonly DependencyProperty SelectedOverlayProperty = DependencyProperty.Register(
        nameof(SelectedOverlay), typeof(ISceneItem), typeof(SceneEditor),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, e) => ((SceneEditor)d).OnSelectedOverlayChanged(e.NewValue)));

    public static readonly DependencyProperty CanvasWidthProperty = DependencyProperty.Register(
        nameof(CanvasWidth), typeof(double), typeof(SceneEditor), new PropertyMetadata(1920.0, (d, _) => ((SceneEditor)d).OnCanvasSize()));

    public static readonly DependencyProperty CanvasHeightProperty = DependencyProperty.Register(
        nameof(CanvasHeight), typeof(double), typeof(SceneEditor), new PropertyMetadata(1080.0, (d, _) => ((SceneEditor)d).OnCanvasSize()));

    public static readonly DependencyProperty BasePlacementProperty = DependencyProperty.Register(
        nameof(BasePlacement), typeof(NormalizedRect), typeof(SceneEditor),
        new FrameworkPropertyMetadata(new NormalizedRect(0, 0, 1, 1), FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, _) => ((SceneEditor)d)._base.Refresh()));

    public static readonly DependencyProperty BaseFitProperty = DependencyProperty.Register(
        nameof(BaseFit), typeof(BaseFit), typeof(SceneEditor), new PropertyMetadata(BaseFit.Fit, (d, _) => ((SceneEditor)d)._base.Refresh()));

    /// <summary>The part of the captured picture that is shown (fractions of it); Alt-drag on an edge of the gameplay area changes it.</summary>
    public static readonly DependencyProperty BaseCropProperty = DependencyProperty.Register(
        nameof(BaseCrop), typeof(NormalizedRect), typeof(SceneEditor),
        new FrameworkPropertyMetadata(new NormalizedRect(0, 0, 1, 1), FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, _) => ((SceneEditor)d)._base.Refresh()));

    /// <summary>False when the scene shows no game or screen: the gameplay area is then not drawn at all.</summary>
    public static readonly DependencyProperty ShowBaseProperty = DependencyProperty.Register(
        nameof(ShowBase), typeof(bool), typeof(SceneEditor), new PropertyMetadata(true, (d, _) => ((SceneEditor)d)._base.Refresh()));

    public static readonly DependencyProperty BackgroundSourceProperty = DependencyProperty.Register(
        nameof(BackgroundSource), typeof(ImageSource), typeof(SceneEditor), new PropertyMetadata(null, (d, e) => ((SceneEditor)d)._base.SetPicture((ImageSource?)e.NewValue)));

    public static readonly DependencyProperty SnapProperty = DependencyProperty.Register(
        nameof(Snap), typeof(bool), typeof(SceneEditor), new PropertyMetadata(true));

    /// <summary>The scene's background picture (a card or a picture), covering the canvas above the game; read-only.</summary>
    public static readonly DependencyProperty SceneBackgroundProperty = DependencyProperty.Register(
        nameof(SceneBackground), typeof(ImageSource), typeof(SceneEditor), new PropertyMetadata(null, (d, _) => ((SceneEditor)d).RefreshSceneMedia()));

    /// <summary>The scene's background video, played muted on a loop in its place; read-only.</summary>
    public static readonly DependencyProperty SceneVideoProperty = DependencyProperty.Register(
        nameof(SceneVideo), typeof(string), typeof(SceneEditor), new PropertyMetadata(null, (d, _) => ((SceneEditor)d).RefreshSceneMedia()));

    /// <summary>Draws the scene as the stream will: no outlines, labels or placeholders except on the selected or hovered item.</summary>
    public static readonly DependencyProperty IsPreviewOnlyProperty = DependencyProperty.Register(
        nameof(IsPreviewOnly), typeof(bool), typeof(SceneEditor), new PropertyMetadata(false, (d, _) => ((SceneEditor)d).RefreshAll()));

    /// <summary>Caps portrait canvases at 520 px high when used in a standalone layout editor; turn off when matching a sibling preview height.</summary>
    public static readonly DependencyProperty LimitPortraitHeightProperty = DependencyProperty.Register(
        nameof(LimitPortraitHeight), typeof(bool), typeof(SceneEditor), new PropertyMetadata(true, (d, _) => ((SceneEditor)d).OnCanvasSize()));

    /// <summary>Optional text drawn inside the game/capture frame when <see cref="BackgroundSource"/> is null.</summary>
    public static readonly DependencyProperty BasePlaceholderTextProperty = DependencyProperty.Register(
        nameof(BasePlaceholderText), typeof(string), typeof(SceneEditor), new PropertyMetadata(null, (d, _) => ((SceneEditor)d)._base.Refresh()));

    /// <summary>When true, dragging inside the game picture pans its crop (<see cref="BaseCrop"/>) instead of moving its box; scrolling the wheel zooms.</summary>
    public static readonly DependencyProperty IsPanningBaseProperty = DependencyProperty.Register(
        nameof(IsPanningBase), typeof(bool), typeof(SceneEditor), new PropertyMetadata(false, (d, _) => ((SceneEditor)d)._base.Refresh()));

    /// <summary>Shows a draggable secondary crop frame (for example, the vertical recording slice) over the main capture.</summary>
    public static readonly DependencyProperty ShowCropFrameProperty = DependencyProperty.Register(
        nameof(ShowCropFrame), typeof(bool), typeof(SceneEditor), new PropertyMetadata(false, (d, _) => ((SceneEditor)d)._cropGuide.Refresh()));

    public static readonly DependencyProperty CropFrameProperty = DependencyProperty.Register(
        nameof(CropFrame), typeof(NormalizedRect), typeof(SceneEditor),
        new FrameworkPropertyMetadata(NormalizedRect.Full, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, _) => ((SceneEditor)d)._cropGuide.Refresh()));

    public static readonly DependencyProperty CropFrameAspectProperty = DependencyProperty.Register(
        nameof(CropFrameAspect), typeof(double), typeof(SceneEditor), new PropertyMetadata(9.0 / 16.0, (d, _) => ((SceneEditor)d)._cropGuide.Refresh()));

    /// <summary>Raised when the user interacts with or focuses this editor.</summary>
    public event EventHandler? Interaction;

    private readonly Canvas _canvas = new() { ClipToBounds = true, Background = new SolidColorBrush(Color.FromRgb(24, 24, 28)) };
    private readonly Line _vGuide = Guide();
    private readonly Line _hGuide = Guide();
    private readonly Image _sceneImage = new() { Stretch = Stretch.UniformToFill, IsHitTestVisible = false };
    private readonly MediaElement _sceneVideo = new() { Stretch = Stretch.UniformToFill, IsMuted = true, IsHitTestVisible = false, LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Close };
    private readonly Border _sceneMedia = new() { ClipToBounds = true, IsHitTestVisible = false };
    private string? _playing;
    private readonly List<LayerVisual> _cameras = [];
    private readonly List<LayerVisual> _overlays = [];
    private readonly BaseVisual _base;
    private readonly CropGuideVisual _cropGuide;
    private readonly Viewbox _viewbox;
    private INotifyCollectionChanged? _observedLayers;
    private INotifyCollectionChanged? _observedOverlays;
    private bool _baseSelected;

    // True while a click on the canvas selects an overlay, so it does not flash under the pointer.
    private bool _selectingOnCanvas;

    public SceneEditor()
    {
        _base = new BaseVisual(this);
        _canvas.Children.Add(_base.Root);
        _cropGuide = new CropGuideVisual(this);
        _canvas.Children.Add(_cropGuide.Root);
        Panel.SetZIndex(_cropGuide.Root, ZGuides - 10);
        var media = new Grid();
        media.Children.Add(_sceneImage);
        media.Children.Add(_sceneVideo);
        _sceneMedia.Child = media;
        _sceneVideo.MediaEnded += (_, _) =>
        {
            // Loops like the stream's copy does.
            _sceneVideo.Position = TimeSpan.Zero;
            _sceneVideo.Play();
        };
        _sceneVideo.MediaFailed += (_, _) => _sceneVideo.Visibility = Visibility.Collapsed; // its first picture stays (the stream plays it with FFmpeg)
        _canvas.Children.Add(_sceneMedia);
        _canvas.Children.Add(_vGuide);
        _canvas.Children.Add(_hGuide);
        Panel.SetZIndex(_sceneMedia, ZMedia);
        Unloaded += (_, _) => StopVideo();
        Loaded += (_, _) => RefreshSceneMedia();
        Panel.SetZIndex(_vGuide, ZGuides);
        Panel.SetZIndex(_hGuide, ZGuides);
        _viewbox = new Viewbox { Stretch = Stretch.Uniform, Child = _canvas };
        Content = _viewbox;
        OnCanvasSize();
        Loaded += (_, _) => RefreshAll();
        GotKeyboardFocus += (_, _) =>
        {
            if (!_cropGuide.Root.IsMouseOver)
            {
                Interaction?.Invoke(this, EventArgs.Empty);
            }
        };
        PreviewMouseDown += (_, _) =>
        {
            if (!_cropGuide.Root.IsMouseOver)
            {
                Interaction?.Invoke(this, EventArgs.Empty);
            }
        };
    }

    public IEnumerable? Layers
    {
        get => (IEnumerable?)GetValue(LayersProperty);
        set => SetValue(LayersProperty, value);
    }

    public ISceneItem? SelectedLayer
    {
        get => (ISceneItem?)GetValue(SelectedLayerProperty);
        set => SetValue(SelectedLayerProperty, value);
    }

    public IEnumerable? Overlays
    {
        get => (IEnumerable?)GetValue(OverlaysProperty);
        set => SetValue(OverlaysProperty, value);
    }

    public ISceneItem? SelectedOverlay
    {
        get => (ISceneItem?)GetValue(SelectedOverlayProperty);
        set => SetValue(SelectedOverlayProperty, value);
    }

    public double CanvasWidth
    {
        get => (double)GetValue(CanvasWidthProperty);
        set => SetValue(CanvasWidthProperty, value);
    }

    public double CanvasHeight
    {
        get => (double)GetValue(CanvasHeightProperty);
        set => SetValue(CanvasHeightProperty, value);
    }

    public NormalizedRect BasePlacement
    {
        get => (NormalizedRect)GetValue(BasePlacementProperty);
        set => SetValue(BasePlacementProperty, value);
    }

    public BaseFit BaseFit
    {
        get => (BaseFit)GetValue(BaseFitProperty);
        set => SetValue(BaseFitProperty, value);
    }

    public NormalizedRect BaseCrop
    {
        get => (NormalizedRect)GetValue(BaseCropProperty);
        set => SetValue(BaseCropProperty, value);
    }

    public bool ShowBase
    {
        get => (bool)GetValue(ShowBaseProperty);
        set => SetValue(ShowBaseProperty, value);
    }

    public ImageSource? BackgroundSource
    {
        get => (ImageSource?)GetValue(BackgroundSourceProperty);
        set => SetValue(BackgroundSourceProperty, value);
    }

    public bool Snap
    {
        get => (bool)GetValue(SnapProperty);
        set => SetValue(SnapProperty, value);
    }

    public bool IsPreviewOnly
    {
        get => (bool)GetValue(IsPreviewOnlyProperty);
        set => SetValue(IsPreviewOnlyProperty, value);
    }

    public ImageSource? SceneBackground
    {
        get => (ImageSource?)GetValue(SceneBackgroundProperty);
        set => SetValue(SceneBackgroundProperty, value);
    }

    public string? SceneVideo
    {
        get => (string?)GetValue(SceneVideoProperty);
        set => SetValue(SceneVideoProperty, value);
    }

    public bool ShowOverlayNames
    {
        get => (bool)GetValue(ShowOverlayNamesProperty);
        set => SetValue(ShowOverlayNamesProperty, value);
    }

    public bool LimitPortraitHeight
    {
        get => (bool)GetValue(LimitPortraitHeightProperty);
        set => SetValue(LimitPortraitHeightProperty, value);
    }

    public string? BasePlaceholderText
    {
        get => (string?)GetValue(BasePlaceholderTextProperty);
        set => SetValue(BasePlaceholderTextProperty, value);
    }

    public bool IsPanningBase
    {
        get => (bool)GetValue(IsPanningBaseProperty);
        set => SetValue(IsPanningBaseProperty, value);
    }

    public bool ShowCropFrame
    {
        get => (bool)GetValue(ShowCropFrameProperty);
        set => SetValue(ShowCropFrameProperty, value);
    }

    public NormalizedRect CropFrame
    {
        get => (NormalizedRect)GetValue(CropFrameProperty);
        set => SetValue(CropFrameProperty, value);
    }

    public double CropFrameAspect
    {
        get => (double)GetValue(CropFrameAspectProperty);
        set => SetValue(CropFrameAspectProperty, value);
    }

    /// <summary>Flashes <paramref name="item"/> so it stands out among the others, for example after picking it in a list.</summary>
    public void Locate(ISceneItem item) => _overlays.Concat(_cameras).FirstOrDefault(v => v.Is(item))?.Flash();

    private double GridStep => Math.Max(CanvasWidth, CanvasHeight) / 48;

    /// <summary>True while the gameplay area is the selected thing (its handles show, cameras hide theirs).</summary>
    internal bool IsBaseSelected => _baseSelected;

    /// <summary>Cameras show handles only while neither an overlay nor the gameplay area is selected.</summary>
    internal bool CameraHandlesAllowed => SelectedOverlay is null && !_baseSelected;

    private static Line Guide() => new()
    {
        Stroke = new SolidColorBrush(Color.FromRgb(0x30, 0xD1, 0x58)),
        StrokeThickness = 4,
        Visibility = Visibility.Collapsed,
        IsHitTestVisible = false,
    };

    private void OnCanvasSize()
    {
        _canvas.Width = CanvasWidth;
        _canvas.Height = CanvasHeight;

        // A vertical canvas in a standalone editor is capped in height; side-by-side previews match heights directly.
        _viewbox.MaxHeight = CanvasHeight > CanvasWidth && LimitPortraitHeight ? 520 : double.PositiveInfinity;
        RefreshAll();
    }

    private void OnLayersChanged(IEnumerable? value)
    {
        Observe(ref _observedLayers, value, OnLayersCollectionChanged);
        Rebuild(_cameras, value, ZCameras);
    }

    private void OnOverlaysChanged(IEnumerable? value)
    {
        Observe(ref _observedOverlays, value, OnOverlaysCollectionChanged);
        Rebuild(_overlays, value, ZOverlays);
    }

    private void Observe(ref INotifyCollectionChanged? observed, IEnumerable? value, NotifyCollectionChangedEventHandler handler)
    {
        if (observed is not null)
        {
            observed.CollectionChanged -= handler;
        }

        observed = value as INotifyCollectionChanged;
        if (observed is not null)
        {
            observed.CollectionChanged += handler;
        }
    }

    private void OnLayersCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => Rebuild(_cameras, Layers, ZCameras);

    private void OnOverlaysCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => Rebuild(_overlays, Overlays, ZOverlays);

    private void OnSelectedLayerChanged(object? value)
    {
        // Picked from the layer list: the camera takes over from whatever else was selected.
        if (value is not null)
        {
            _baseSelected = false;
            SelectedOverlay = null;
        }

        RefreshAll();
    }

    private void OnSelectedOverlayChanged(object? value)
    {
        if (value is not null)
        {
            _baseSelected = false;
        }

        RefreshAll();
        if (value is ISceneItem item && !_selectingOnCanvas)
        {
            Locate(item);
        }
    }

    /// <summary>Recreates one group of visuals (cameras or overlays) in the collection's order, which is the stacking order.</summary>
    private void Rebuild(List<LayerVisual> visuals, IEnumerable? source, int zBase)
    {
        foreach (var v in visuals)
        {
            v.Detach();
            _canvas.Children.Remove(v.Root);
        }

        visuals.Clear();
        if (source is not null)
        {
            foreach (var item in source.OfType<ISceneItem>())
            {
                var visual = new LayerVisual(this, item, zBase);
                visuals.Add(visual);
                _canvas.Children.Add(visual.Root);
            }
        }

        RefreshAll();
    }

    private void RefreshAll()
    {
        Panel.SetZIndex(_base.Root, ZOf(Linkast.Core.Camera.SceneStacking.CaptureId, ZBase));
        _base.Refresh();
        _cropGuide.Refresh();
        foreach (var v in _cameras)
        {
            v.Refresh();
        }

        foreach (var v in _overlays)
        {
            v.Refresh();
        }

        RefreshSceneMedia();
    }

    /// <summary>
    /// The scene's background over the whole canvas, cropped to fill it as the stream does: a picture, or
    /// a video playing muted on a loop (only while the editor is on screen).
    /// </summary>
    private void RefreshSceneMedia()
    {
        _sceneMedia.Width = CanvasWidth;
        _sceneMedia.Height = CanvasHeight;
        _sceneImage.Source = SceneBackground; // for a video: its first picture, under it
        _sceneMedia.Visibility = SceneVideo is not null || SceneBackground is not null ? Visibility.Visible : Visibility.Collapsed;

        var wanted = IsLoaded ? SceneVideo : null;
        if (wanted == _playing)
        {
            return;
        }

        StopVideo();
        if (wanted is not null && Uri.TryCreate(wanted, UriKind.Absolute, out var uri))
        {
            _sceneVideo.Visibility = Visibility.Visible;
            _sceneVideo.Source = uri;
            _sceneVideo.Play();
            _playing = wanted;
        }
    }

    private void StopVideo()
    {
        _sceneVideo.Stop();
        _sceneVideo.Source = null;
        _playing = null;
    }

    internal void Select(ISceneItem item)
    {
        _baseSelected = false;
        if (item.IsOverlay)
        {
            if (!ReferenceEquals(SelectedOverlay, item))
            {
                _selectingOnCanvas = true;
                try
                {
                    SelectedOverlay = item;
                }
                finally
                {
                    _selectingOnCanvas = false;
                }
            }
        }
        else
        {
            SelectedOverlay = null;
            if (!ReferenceEquals(SelectedLayer, item))
            {
                SelectedLayer = item;
            }
        }

        Interaction?.Invoke(this, EventArgs.Empty);
        RefreshAll();
    }

    internal void SelectBase()
    {
        _baseSelected = true;
        SelectedOverlay = null;
        Interaction?.Invoke(this, EventArgs.Empty);
        RefreshAll();
    }

    internal void ShowGuides(double? x, double? y)
    {
        _vGuide.Visibility = x is null ? Visibility.Collapsed : Visibility.Visible;
        _hGuide.Visibility = y is null ? Visibility.Collapsed : Visibility.Visible;
        if (x is { } gx)
        {
            _vGuide.X1 = _vGuide.X2 = gx;
            _vGuide.Y1 = 0;
            _vGuide.Y2 = CanvasHeight;
        }

        if (y is { } gy)
        {
            _hGuide.Y1 = _hGuide.Y2 = gy;
            _hGuide.X1 = 0;
            _hGuide.X2 = CanvasWidth;
        }
    }

    internal double SnapAxis(double pos, double size, double extent, out double? guide)
    {
        guide = null;
        if (!Snap)
        {
            return pos;
        }

        var margin = 0.025 * Math.Max(CanvasWidth, CanvasHeight);
        (double Target, double Line)[] candidates =
        [
            (0, 0),
            (margin, margin),
            (extent - size, extent),
            (extent - size - margin, extent - margin),
            ((extent - size) / 2, extent / 2),
        ];
        foreach (var (target, line) in candidates)
        {
            if (Math.Abs(pos - target) <= SnapDistance)
            {
                guide = line;
                return target;
            }
        }

        return Math.Round(pos / GridStep) * GridStep;
    }

    /// <summary>Moves a rectangle by a drag delta with snapping, showing the guides.</summary>
    private Rect Moved(Rect r, double dx, double dy)
    {
        r.X += dx;
        r.Y += dy;
        r.X = SnapAxis(r.X, r.Width, CanvasWidth, out var gx);
        r.Y = SnapAxis(r.Y, r.Height, CanvasHeight, out var gy);
        ShowGuides(gx, gy);
        return r;
    }

    /// <summary>
    /// Resizes a rectangle from one corner, keeping its aspect ratio and the opposite corner in place.
    /// Thumb deltas are incremental because the handle moves with the corner.
    /// </summary>
    private Rect ResizedFromCorner(Rect r, bool left, bool top, double dx)
    {
        var (cw, ch) = (CanvasWidth, CanvasHeight);
        var aspect = r.Height > 0 ? r.Width / r.Height : 16.0 / 9;
        var width = Math.Clamp(r.Width + (left ? -dx : dx), MinSize, cw);
        var height = width / aspect;
        if (height > ch)
        {
            height = ch;
            width = height * aspect;
        }

        var anchorX = left ? r.Right : r.X;
        var anchorY = top ? r.Bottom : r.Y;
        return new Rect(left ? anchorX - width : anchorX, top ? anchorY - height : anchorY, width, height);
    }

    private Rect Nudged(Rect r, Key key)
    {
        var step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? GridStep : 4;
        switch (key)
        {
            case Key.Left: r.X -= step; break;
            case Key.Right: r.X += step; break;
            case Key.Up: r.Y -= step; break;
            case Key.Down: r.Y += step; break;
        }

        return r;
    }

    /// <summary>Moves one side of a rectangle; the other three stay.</summary>
    private Rect ResizedEdge(Rect r, Side side, double delta)
    {
        var (cw, ch) = (CanvasWidth, CanvasHeight);
        switch (side)
        {
            case Side.Left:
                var x = Math.Clamp(r.X + delta, 0, r.Right - MinSize);
                return new Rect(x, r.Y, r.Right - x, r.Height);
            case Side.Right:
                r.Width = Math.Clamp(r.Width + delta, MinSize, cw - r.X);
                return r;
            case Side.Top:
                var y = Math.Clamp(r.Y + delta, 0, r.Bottom - MinSize);
                return new Rect(r.X, y, r.Width, r.Bottom - y);
            default:
                r.Height = Math.Clamp(r.Height + delta, MinSize, ch - r.Y);
                return r;
        }
    }

    /// <summary>
    /// Alt-drag: one side of <paramref name="drawn"/> (where the picture part <paramref name="c"/> is
    /// drawn) moves, and the picture under it is trimmed away instead of squeezed, so what stays keeps its
    /// scale and place, as in OBS. Dragging back restores what was trimmed. Returns the new drawn area.
    /// </summary>
    private Rect Trimmed(Rect drawn, ref NormalizedRect c, Side side, double delta)
    {
        var (cw, ch) = (CanvasWidth, CanvasHeight);
        switch (side)
        {
            case Side.Left:
            {
                // Fraction of the picture removed on this side, limited by what is left, what was
                // trimmed before (when dragging back out) and the canvas edge.
                var f = Math.Clamp(delta / drawn.Width * c.Width, Math.Max(-c.X, -drawn.X / drawn.Width * c.Width), c.Width - SceneLayout.MinCrop);
                var px = f * drawn.Width / c.Width;
                c = new NormalizedRect(c.X + f, c.Y, c.Width - f, c.Height);
                return new Rect(drawn.X + px, drawn.Y, drawn.Width - px, drawn.Height);
            }

            case Side.Right:
            {
                var f = Math.Clamp(-delta / drawn.Width * c.Width, Math.Max(-(1 - c.Right), (drawn.Right - cw) / drawn.Width * c.Width), c.Width - SceneLayout.MinCrop);
                var px = f * drawn.Width / c.Width;
                c = c with { Width = c.Width - f };
                return new Rect(drawn.X, drawn.Y, drawn.Width - px, drawn.Height);
            }

            case Side.Top:
            {
                var f = Math.Clamp(delta / drawn.Height * c.Height, Math.Max(-c.Y, -drawn.Y / drawn.Height * c.Height), c.Height - SceneLayout.MinCrop);
                var px = f * drawn.Height / c.Height;
                c = new NormalizedRect(c.X, c.Y + f, c.Width, c.Height - f);
                return new Rect(drawn.X, drawn.Y + px, drawn.Width, drawn.Height - px);
            }

            default:
            {
                var f = Math.Clamp(-delta / drawn.Height * c.Height, Math.Max(-(1 - c.Bottom), (drawn.Bottom - ch) / drawn.Height * c.Height), c.Height - SceneLayout.MinCrop);
                var px = f * drawn.Height / c.Height;
                c = c with { Height = c.Height - f };
                return new Rect(drawn.X, drawn.Y, drawn.Width, drawn.Height - px);
            }
        }
    }

    private NormalizedRect Normalized(Rect r) =>
        new NormalizedRect(r.X / CanvasWidth, r.Y / CanvasHeight, r.Width / CanvasWidth, r.Height / CanvasHeight).Clamped();

    private static Thumb RoundThumb(HorizontalAlignment h, VerticalAlignment v, Cursor cursor) => new()
    {
        Width = Handle,
        Height = Handle,
        HorizontalAlignment = h,
        VerticalAlignment = v,
        Margin = new Thickness(-Handle / 2),
        Cursor = cursor,
        Background = Brushes.White,
        BorderBrush = Accent,
        BorderThickness = new Thickness(6),
        Template = ThumbTemplate(Handle / 2),
    };

    /// <summary>A bar along one side of the gameplay area, between the corner handles.</summary>
    private static Thumb EdgeThumb(Side side)
    {
        var vertical = side is Side.Left or Side.Right;
        var thickness = Handle / 3;
        return new Thumb
        {
            Width = vertical ? thickness : double.NaN,
            Height = vertical ? double.NaN : thickness,
            HorizontalAlignment = side switch { Side.Left => HorizontalAlignment.Left, Side.Right => HorizontalAlignment.Right, _ => HorizontalAlignment.Stretch },
            VerticalAlignment = side switch { Side.Top => VerticalAlignment.Top, Side.Bottom => VerticalAlignment.Bottom, _ => VerticalAlignment.Stretch },
            Margin = vertical ? new Thickness(-thickness / 2, Handle / 2, -thickness / 2, Handle / 2) : new Thickness(Handle / 2, -thickness / 2, Handle / 2, -thickness / 2),
            Cursor = vertical ? Cursors.SizeWE : Cursors.SizeNS,
            Background = new SolidColorBrush(Color.FromArgb(150, 0xFF, 0xFF, 0xFF)),
            BorderBrush = Accent,
            BorderThickness = new Thickness(3),
            Template = ThumbTemplate(thickness / 2),
        };
    }

    private static ControlTemplate ThumbTemplate(double radius)
    {
        var f = new FrameworkElementFactory(typeof(Border));
        f.SetValue(Border.CornerRadiusProperty, new CornerRadius(radius));
        f.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        f.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(BorderBrushProperty));
        f.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(BorderThicknessProperty));
        return new ControlTemplate(typeof(Thumb)) { VisualTree = f };
    }

    private static Rectangle Outline() => new() { StrokeThickness = 6, StrokeDashArray = [3, 2], IsHitTestVisible = false };

    private static IEnumerable<(HorizontalAlignment H, VerticalAlignment V)> Corners =>
    [
        (HorizontalAlignment.Left, VerticalAlignment.Top),
        (HorizontalAlignment.Right, VerticalAlignment.Top),
        (HorizontalAlignment.Left, VerticalAlignment.Bottom),
        (HorizontalAlignment.Right, VerticalAlignment.Bottom),
    ];

    private enum Side
    {
        Left,
        Top,
        Right,
        Bottom,
    }

    /// <summary>One camera or overlay on the canvas, bound to its view model.</summary>
    private sealed class LayerVisual
    {
        private readonly SceneEditor _owner;
        private readonly ISceneItem _item;
        private readonly int _zBase;
        private readonly Image _image = new() { Stretch = Stretch.Fill };
        private readonly Canvas _picture = new();
        private readonly Border _clip = new() { ClipToBounds = true, IsHitTestVisible = false };
        private readonly Border _placeholder = new() { Background = new SolidColorBrush(Color.FromArgb(160, 0x91, 0x46, 0xFF)) };
        private readonly TextBlock _placeholderText = new() { Foreground = Brushes.White, FontSize = 56, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
        private readonly Rectangle _tint = new() { Fill = Tint, IsHitTestVisible = false };
        private readonly Rectangle _outline = Outline();
        private readonly Border _label = new() { Background = new SolidColorBrush(Color.FromArgb(200, 0, 0, 0)), Padding = new Thickness(14, 4, 14, 4), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false };
        private readonly TextBlock _labelText = new() { Foreground = Brushes.White, FontSize = 36 };
        private readonly List<Thumb> _corners = [];
        private readonly List<Thumb> _edges = [];
        private Rect _dragRect;
        private NormalizedRect _dragCrop;
        private bool _trimming;
        private bool _hover;

        public LayerVisual(SceneEditor owner, ISceneItem item, int zBase)
        {
            _owner = owner;
            _item = item;
            _zBase = zBase;
            Root = new Grid { Focusable = true, FocusVisualStyle = null };
            _placeholder.Child = _placeholderText;
            _label.Child = _labelText;
            var body = new Thumb { Cursor = Cursors.SizeAll, Opacity = 0 };
            body.DragStarted += (_, _) => BeginDrag();
            body.DragDelta += (_, e) => Commit(_dragRect = _owner.Moved(_dragRect, e.HorizontalChange, e.VerticalChange), _dragCrop);
            body.DragCompleted += (_, _) => _owner.ShowGuides(null, null);
            _picture.Children.Add(_image);
            _clip.Child = _picture;
            Root.Children.Add(_placeholder);
            Root.Children.Add(_clip);
            Root.Children.Add(_tint);
            Root.Children.Add(_outline);
            Root.Children.Add(_label);
            Root.Children.Add(body);
            foreach (var (h, v) in Corners)
            {
                var left = h == HorizontalAlignment.Left;
                var top = v == VerticalAlignment.Top;
                var t = RoundThumb(h, v, left == top ? Cursors.SizeNWSE : Cursors.SizeNESW);
                t.DragStarted += (_, _) => BeginDrag();
                t.DragDelta += (_, e) =>
                {
                    if (_trimming)
                    {
                        // Alt on a corner trims both of its sides.
                        Trim(left ? Side.Left : Side.Right, e.HorizontalChange);
                        Trim(top ? Side.Top : Side.Bottom, e.VerticalChange);
                    }
                    else
                    {
                        Commit(_dragRect = _owner.ResizedFromCorner(_dragRect, left, top, e.HorizontalChange), _dragCrop);
                    }
                };
                t.DragCompleted += (_, _) => _owner.ShowGuides(null, null);
                _corners.Add(t);
                Root.Children.Add(t);
            }

            // Edges: a drag moves that side (the picture stretches), an Alt-drag trims the picture there.
            foreach (var side in Enum.GetValues<Side>())
            {
                var t = EdgeThumb(side);
                t.DragStarted += (_, _) => BeginDrag();
                t.DragDelta += (_, e) =>
                {
                    var delta = side is Side.Left or Side.Right ? e.HorizontalChange : e.VerticalChange;
                    if (_trimming)
                    {
                        Trim(side, delta);
                    }
                    else
                    {
                        Commit(_dragRect = _owner.ResizedEdge(_dragRect, side, delta), _dragCrop);
                    }
                };
                _edges.Add(t);
                Root.Children.Add(t);
            }

            Root.KeyDown += OnKeyDown;
            Root.PreviewMouseDown += (_, _) =>
            {
                _owner.Select(_item);
                Root.Focus();
            };
            Root.MouseEnter += (_, _) => SetHover(true);
            Root.MouseLeave += (_, _) => SetHover(false);
            _item.PropertyChanged += OnItemChanged;
        }

        public Grid Root { get; }

        public void Detach() => _item.PropertyChanged -= OnItemChanged;

        public bool Is(ISceneItem item) => ReferenceEquals(_item, item);

        /// <summary>Three quick pulses of the tint, then it settles. The item is brought to the front of its group first.</summary>
        public void Flash()
        {
            if (Root.Visibility != Visibility.Visible)
            {
                return;
            }

            _tint.Visibility = Visibility.Visible;
            var pulse = new DoubleAnimation(0.1, 1, TimeSpan.FromMilliseconds(220))
            {
                AutoReverse = true,
                RepeatBehavior = new RepeatBehavior(3),
                FillBehavior = FillBehavior.Stop,
            };
            pulse.Completed += (_, _) => Refresh();
            _tint.BeginAnimation(UIElement.OpacityProperty, pulse);
        }

        private void SetHover(bool value)
        {
            _hover = value;
            Refresh();
        }

        private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(ISceneItem.Placement) or nameof(ISceneItem.Crop) or nameof(ISceneItem.IsShown)
                or nameof(ISceneItem.IsSelected) or nameof(ISceneItem.Name) or nameof(ISceneItem.Preview))
            {
                Refresh();
            }
        }

        public void Refresh()
        {
            var clean = _owner.IsPreviewOnly;
            var overlay = _item.IsOverlay;
            var selected = _item.IsSelected && (overlay || _owner.CameraHandlesAllowed);
            var named = overlay && _owner.ShowOverlayNames;
            var preview = _item.Preview;
            // Anything the scene shows stays on the canvas, even without a picture (a camera that is off, a
            // page still loading, a missing file), so selecting something else never makes it vanish.
            var missing = preview is null;
            Root.Visibility = _item.IsShown ? Visibility.Visible : Visibility.Collapsed;
            _image.Source = preview;
            _clip.Visibility = missing ? Visibility.Collapsed : Visibility.Visible;

            // A camera without a picture is a box with its name, dimmed in the preview while not selected.
            // An overlay without one is marked by its tint and name tag; a solid box would hide everything
            // under a full-screen alert.
            _placeholder.Visibility = missing && !overlay ? Visibility.Visible : Visibility.Collapsed;
            _placeholder.Opacity = clean && !selected ? 0.55 : 1;
            _placeholderText.Text = _item.Name;
            _tint.Visibility = selected || (named && clean) || (overlay && missing) ? Visibility.Visible : Visibility.Collapsed;
            _tint.Opacity = selected ? 1 : 0.35;
            _label.Visibility = (clean ? selected || _hover || named || (overlay && missing) : !missing || selected || overlay) ? Visibility.Visible : Visibility.Collapsed;
            _outline.Visibility = !clean || selected || _hover || named || missing ? Visibility.Visible : Visibility.Collapsed;
            _outline.Stroke = selected ? Accent : Faint;
            _outline.StrokeThickness = selected ? 6 : 3;
            foreach (var c in _corners.Concat(_edges))
            {
                c.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            }

            // The selected one a little higher, still under the next source.
            Panel.SetZIndex(Root, _owner.ZOf(_item.LayerId, _zBase) + (selected ? 5 : 0));
            AutomationProperties.SetName(Root, $"{_item.Name} position. Drag to move, drag a corner or an edge to resize, hold Alt and drag an edge or a corner to trim, or use the arrow keys.");
            var r = CurrentRect();
            Canvas.SetLeft(Root, r.X);
            Canvas.SetTop(Root, r.Y);
            Root.Width = r.Width;
            Root.Height = r.Height;
            ArrangePicture(r);
            UpdateLabel();
        }

        /// <summary>The whole picture, scaled so its kept part fills the item; the trimmed parts fall outside the clip.</summary>
        private void ArrangePicture(Rect r)
        {
            var c = _item.Crop.Clamped(SceneLayout.MinCrop);
            _clip.Width = r.Width;
            _clip.Height = r.Height;
            _image.Width = r.Width / c.Width;
            _image.Height = r.Height / c.Height;
            Canvas.SetLeft(_image, -c.X * _image.Width);
            Canvas.SetTop(_image, -c.Y * _image.Height);
        }

        /// <summary>The name, and while selected the size it has on the stream in output pixels.</summary>
        private void UpdateLabel()
        {
            var r = CurrentRect();
            _labelText.Text = _item.IsSelected
                ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{_item.Name}  ·  {r.Width:0} × {r.Height:0}")
                : _item.Name;
        }

        private Rect CurrentRect()
        {
            var p = _item.Placement.Clamped();
            var (w, h) = (_owner.CanvasWidth, _owner.CanvasHeight);
            return new Rect(p.X * w, p.Y * h, p.Width * w, p.Height * h);
        }

        private void BeginDrag()
        {
            _owner.Select(_item);
            _dragRect = CurrentRect();
            _dragCrop = _item.Crop.Clamped(SceneLayout.MinCrop);
            _trimming = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
            Root.Focus();
        }

        private void Trim(Side side, double delta)
        {
            if (delta == 0)
            {
                return;
            }

            _dragRect = _owner.Trimmed(_dragRect, ref _dragCrop, side, delta);
            Commit(_dragRect, _dragCrop);
        }

        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down))
            {
                return;
            }

            e.Handled = true;
            Commit(_owner.Nudged(CurrentRect(), e.Key), _item.Crop);
        }

        private void Commit(Rect r, NormalizedRect crop)
        {
            var c = crop.Clamped(SceneLayout.MinCrop);
            if (c != _item.Crop)
            {
                _item.Crop = c;
            }

            var n = _owner.Normalized(r);
            if (n != _item.Placement)
            {
                _item.Placement = n;
            }
        }
    }

    /// <summary>
    /// The gameplay area: the capture's picture trimmed and fitted as the stream will draw it, with handles
    /// to move it, resize it from a corner (shape kept) or an edge (free), and Alt-drag an edge to trim.
    /// </summary>
    private sealed class BaseVisual
    {
        private readonly SceneEditor _owner;
        private readonly Border _clip = new() { ClipToBounds = true, Background = new SolidColorBrush(Color.FromRgb(36, 36, 42)) };
        private readonly Canvas _picture = new();
        private readonly Image _image = new() { Stretch = Stretch.Fill };
        private readonly TextBlock _placeholderText = new()
        {
            Foreground = new SolidColorBrush(Color.FromArgb(200, 0xFF, 0xFF, 0xFF)),
            FontSize = 42,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(24),
            IsHitTestVisible = false,
        };
        private readonly Rectangle _outline = Outline();
        private readonly List<Thumb> _handles = [];
        private readonly Thumb _body = new() { Cursor = Cursors.SizeAll, Opacity = 0 };
        private Rect _dragRect;
        private NormalizedRect _dragCrop;
        private bool _trimming;
        private bool _panning;
        private bool _hover;

        public BaseVisual(SceneEditor owner)
        {
            _owner = owner;
            Root = new Grid { Focusable = true, FocusVisualStyle = null };
            _picture.Children.Add(_image);
            _clip.Child = _picture;
            _body.DragStarted += (_, _) => BeginDrag();
            _body.DragDelta += (_, e) =>
            {
                if (_panning)
                {
                    Pan(e.HorizontalChange, e.VerticalChange);
                }
                else
                {
                    Commit(_dragRect = _owner.Moved(_dragRect, e.HorizontalChange, e.VerticalChange), _dragCrop);
                }
            };
            _body.DragCompleted += (_, _) => _owner.ShowGuides(null, null);
            Root.Children.Add(_clip);
            Root.Children.Add(_placeholderText);
            Root.Children.Add(_outline);
            Root.Children.Add(_body);
            foreach (var side in Enum.GetValues<Side>())
            {
                var t = EdgeThumb(side);
                t.DragStarted += (_, _) => BeginDrag();
                t.DragDelta += (_, e) => DragEdge(side, side is Side.Left or Side.Right ? e.HorizontalChange : e.VerticalChange);
                _handles.Add(t);
                Root.Children.Add(t);
            }

            foreach (var (h, v) in Corners)
            {
                var left = h == HorizontalAlignment.Left;
                var top = v == VerticalAlignment.Top;
                var t = RoundThumb(h, v, left == top ? Cursors.SizeNWSE : Cursors.SizeNESW);
                t.DragStarted += (_, _) => BeginDrag();
                t.DragDelta += (_, e) => Commit(_dragRect = _owner.ResizedFromCorner(_dragRect, left, top, e.HorizontalChange), _dragCrop);
                _handles.Add(t);
                Root.Children.Add(t);
            }

            Root.KeyDown += OnKeyDown;
            Root.MouseWheel += OnMouseWheel;
            Root.PreviewMouseDown += (_, _) =>
            {
                _owner.SelectBase();
                Root.Focus();
            };
            Root.MouseEnter += (_, _) => SetHover(true);
            Root.MouseLeave += (_, _) => SetHover(false);
        }

        public Grid Root { get; }

        public void SetPicture(ImageSource? source)
        {
            _image.Source = source;
            Refresh();
        }

        private void SetHover(bool value)
        {
            _hover = value;
            Refresh();
        }

        public void Refresh()
        {
            Root.Visibility = _owner.ShowBase ? Visibility.Visible : Visibility.Collapsed;
            var b = Bounds();
            Canvas.SetLeft(Root, b.X);
            Canvas.SetTop(Root, b.Y);
            Root.Width = b.Width;
            Root.Height = b.Height;
            ArrangePicture(b);

            var selected = _owner.IsBaseSelected;
            _body.Cursor = _owner.IsPanningBase ? Cursors.Hand : Cursors.SizeAll;
            _outline.Visibility = selected || _hover || _owner.IsPanningBase ? Visibility.Visible : Visibility.Collapsed;
            _outline.Stroke = selected || _owner.IsPanningBase ? Accent : Faint;
            _outline.StrokeThickness = selected || _owner.IsPanningBase ? 6 : 3;
            _placeholderText.Text = _owner.BasePlaceholderText ?? string.Empty;
            _placeholderText.Visibility = _image.Source is null && !string.IsNullOrEmpty(_owner.BasePlaceholderText)
                ? Visibility.Visible
                : Visibility.Collapsed;
            foreach (var h in _handles)
            {
                h.Visibility = selected && !_owner.IsPanningBase ? Visibility.Visible : Visibility.Collapsed;
            }

            _owner._cropGuide.Refresh();
            AutomationProperties.SetName(Root, "Game picture. Drag to move, drag a corner or an edge to resize, hold Alt and drag an edge to trim, or use the arrow keys.");
        }

        internal Rect SourceCanvasRect()
        {
            var bounds = Bounds();
            var crop = _owner.BaseCrop.Clamped(SceneLayout.MinCrop);
            var region = Region(bounds, crop);
            var drawnX = bounds.X + region.X;
            var drawnY = bounds.Y + region.Y;
            var fullW = region.Width / crop.Width;
            var fullH = region.Height / crop.Height;
            return new Rect(drawnX - (crop.X * fullW), drawnY - (crop.Y * fullH), fullW, fullH);
        }

        internal (double Width, double Height) CaptureSourceSize() => SourceSize();

        private Rect Bounds()
        {
            var p = _owner.BasePlacement.Clamped();
            var (w, h) = (_owner.CanvasWidth, _owner.CanvasHeight);
            return new Rect(p.X * w, p.Y * h, p.Width * w, p.Height * h);
        }

        /// <summary>The captured picture's size. Without a snapshot the capture is assumed to have the canvas's shape.</summary>
        private (double Width, double Height) SourceSize() =>
            _image.Source is BitmapSource { PixelWidth: > 0, PixelHeight: > 0 } s ? (s.PixelWidth, s.PixelHeight) : (_owner.CanvasWidth, _owner.CanvasHeight);

        /// <summary>
        /// Where the trimmed picture is drawn, relative to the area: letterboxed inside it (Fit) or
        /// covering it (Fill), centred either way, which is what the stream's filter graph does.
        /// </summary>
        private Rect Region(Rect bounds, NormalizedRect crop)
        {
            var (sw, sh) = SourceSize();
            var rw = sw * crop.Width;
            var rh = sh * crop.Height;
            var scale = _owner.BaseFit == BaseFit.Fill ? Math.Max(bounds.Width / rw, bounds.Height / rh) : Math.Min(bounds.Width / rw, bounds.Height / rh);
            var w = rw * scale;
            var h = rh * scale;
            return new Rect((bounds.Width - w) / 2, (bounds.Height - h) / 2, w, h);
        }

        private void ArrangePicture(Rect bounds)
        {
            _clip.Width = bounds.Width;
            _clip.Height = bounds.Height;
            var crop = _owner.BaseCrop.Clamped(SceneLayout.MinCrop);
            var region = Region(bounds, crop);
            var (sw, sh) = SourceSize();
            var scale = region.Width / (sw * crop.Width);
            _image.Width = sw * scale;
            _image.Height = sh * scale;
            Canvas.SetLeft(_image, region.X - (crop.X * sw * scale));
            Canvas.SetTop(_image, region.Y - (crop.Y * sh * scale));
        }

        private void BeginDrag()
        {
            _owner.SelectBase();
            _dragRect = Bounds();
            _panning = _owner.IsPanningBase;
            _dragCrop = _panning ? VisibleCropForPan() : _owner.BaseCrop.Clamped(SceneLayout.MinCrop);
            _trimming = !_panning && Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
            Root.Focus();
        }

        private NormalizedRect VisibleCropForPan()
        {
            var (sw, sh) = SourceSize();
            return SceneLayout.VisibleSourceCrop(
                _owner.BasePlacement, _owner.BaseCrop, _owner.BaseFit, sw, sh, _owner.CanvasWidth, _owner.CanvasHeight);
        }

        private void Pan(double dx, double dy)
        {
            var b = _dragRect;
            if (b.Width <= 0 || b.Height <= 0)
            {
                return;
            }

            var dcx = -(dx / b.Width) * _dragCrop.Width;
            var dcy = -(dy / b.Height) * _dragCrop.Height;
            var nx = Math.Clamp(_dragCrop.X + dcx, 0, Math.Max(0, 1 - _dragCrop.Width));
            var ny = Math.Clamp(_dragCrop.Y + dcy, 0, Math.Max(0, 1 - _dragCrop.Height));
            _dragCrop = new NormalizedRect(nx, ny, _dragCrop.Width, _dragCrop.Height).Clamped(SceneLayout.MinCrop);
            if (_dragCrop != _owner.BaseCrop)
            {
                _owner.BaseCrop = _dragCrop;
            }
        }

        private void OnMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (!_owner.IsPanningBase || e.Delta == 0)
            {
                return;
            }

            e.Handled = true;
            _owner.SelectBase();
            var c = VisibleCropForPan();
            var zoomed = ZoomCrop(c, e.Delta > 0 ? 0.90 : 1.0 / 0.90).Clamped(SceneLayout.MinCrop);
            if (zoomed != _owner.BaseCrop)
            {
                _owner.BaseCrop = zoomed;
            }
        }

        internal static NormalizedRect ZoomCrop(NormalizedRect c, double factor)
        {
            var maxScale = Math.Min(1.0 / Math.Max(SceneLayout.MinCrop, c.Width), 1.0 / Math.Max(SceneLayout.MinCrop, c.Height));
            var minScale = Math.Max(SceneLayout.MinCrop / Math.Max(SceneLayout.MinCrop, c.Width), SceneLayout.MinCrop / Math.Max(SceneLayout.MinCrop, c.Height));
            var scale = Math.Clamp(factor, minScale, maxScale);
            var nw = c.Width * scale;
            var nh = c.Height * scale;
            var cx = c.X + (c.Width / 2.0);
            var cy = c.Y + (c.Height / 2.0);
            var nx = Math.Clamp(cx - (nw / 2.0), 0, Math.Max(0, 1 - nw));
            var ny = Math.Clamp(cy - (nh / 2.0), 0, Math.Max(0, 1 - nh));
            return new NormalizedRect(nx, ny, nw, nh);
        }

        private void DragEdge(Side side, double delta)
        {
            if (_trimming)
            {
                Trim(side, delta);
            }
            else
            {
                ResizeEdge(side, delta);
            }
        }

        /// <summary>Moves one side; the other three stay. The picture is refitted inside the new shape.</summary>
        private void ResizeEdge(Side side, double delta)
        {
            _dragRect = _owner.ResizedEdge(_dragRect, side, delta);
            Commit(_dragRect, _dragCrop);
        }

        /// <summary>
        /// Alt-drag: the side moves and the picture under it is trimmed away instead of squeezed, so what
        /// stays keeps its scale and place, as in OBS. Dragging back restores what was trimmed. The area
        /// becomes exactly the drawn picture, so no bars appear where the trim was.
        /// </summary>
        private void Trim(Side side, double delta)
        {
            var region = Region(_dragRect, _dragCrop);
            var drawn = new Rect(_dragRect.X + region.X, _dragRect.Y + region.Y, region.Width, region.Height);
            _dragRect = _owner.Trimmed(drawn, ref _dragCrop, side, delta);
            Commit(_dragRect, _dragCrop);
        }

        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down))
            {
                return;
            }

            e.Handled = true;
            Commit(_owner.Nudged(Bounds(), e.Key), _owner.BaseCrop);
        }

        private void Commit(Rect r, NormalizedRect crop)
        {
            var c = crop.Clamped(SceneLayout.MinCrop);
            if (c != _owner.BaseCrop)
            {
                _owner.BaseCrop = c;
            }

            var n = _owner.Normalized(r);
            if (n != _owner.BasePlacement)
            {
                _owner.BasePlacement = n;
            }
        }
    }

    /// <summary>
    /// Interactive draggable/resizable guide over the main stream's game picture that controls the
    /// vertical recording's crop window (<see cref="SceneEditor.CropFrame"/>) without moving the vertical box itself.
    /// </summary>
    private sealed class CropGuideVisual
    {
        private readonly SceneEditor _owner;
        private readonly Border _dimTop = DimBar();
        private readonly Border _dimBottom = DimBar();
        private readonly Border _dimLeft = DimBar();
        private readonly Border _dimRight = DimBar();
        private readonly Grid _frame = new();
        private readonly Border _tag = new()
        {
            Background = new SolidColorBrush(Color.FromArgb(220, 0x91, 0x46, 0xFF)),
            Padding = new Thickness(12, 4, 12, 4),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Child = new TextBlock { Text = "Vertical frame", Foreground = Brushes.White, FontSize = 30, FontWeight = FontWeights.SemiBold },
        };
        private Rect _srcRect;
        private NormalizedRect _dragFrame;

        public CropGuideVisual(SceneEditor owner)
        {
            _owner = owner;
            Root = new Canvas { Visibility = Visibility.Collapsed };
            var outline = new Rectangle
            {
                Stroke = Accent,
                StrokeThickness = 6,
                StrokeDashArray = [4, 2],
                Fill = new SolidColorBrush(Color.FromArgb(0x18, 0x91, 0x46, 0xFF)),
                IsHitTestVisible = false,
            };
            var body = new Thumb { Cursor = Cursors.SizeAll, Opacity = 0 };
            body.DragStarted += (_, _) => BeginDrag();
            body.DragDelta += (_, e) => Move(e.HorizontalChange, e.VerticalChange);
            _frame.MouseWheel += (_, e) =>
            {
                if (e.Delta == 0)
                {
                    return;
                }

                e.Handled = true;
                var current = _owner.CropFrame.Clamped(SceneLayout.MinCrop);
                _owner.CropFrame = BaseVisual.ZoomCrop(current, e.Delta > 0 ? 0.90 : 1.0 / 0.90);
                _owner.Interaction?.Invoke(_owner, EventArgs.Empty);
            };
            _frame.Children.Add(outline);
            _frame.Children.Add(body);
            _frame.Children.Add(_tag);

            foreach (var (h, v) in Corners)
            {
                var left = h == HorizontalAlignment.Left;
                var top = v == VerticalAlignment.Top;
                var t = RoundThumb(h, v, left == top ? Cursors.SizeNWSE : Cursors.SizeNESW);
                t.DragStarted += (_, _) => BeginDrag();
                t.DragDelta += (_, e) => ResizeCorner(left, top, e.HorizontalChange);
                _frame.Children.Add(t);
            }

            Root.Children.Add(_dimTop);
            Root.Children.Add(_dimBottom);
            Root.Children.Add(_dimLeft);
            Root.Children.Add(_dimRight);
            Root.Children.Add(_frame);
            AutomationProperties.SetName(body, "Vertical recording frame on stream preview. Drag to move FOV, drag corners or scroll wheel to zoom.");
        }

        public Canvas Root { get; }

        private static Border DimBar() => new() { Background = new SolidColorBrush(Color.FromArgb(115, 0, 0, 0)), IsHitTestVisible = false };

        public void Refresh()
        {
            if (!_owner.ShowCropFrame || !_owner.ShowBase)
            {
                Root.Visibility = Visibility.Collapsed;
                return;
            }

            _srcRect = _owner._base.SourceCanvasRect();
            if (_srcRect.Width <= 0 || _srcRect.Height <= 0)
            {
                Root.Visibility = Visibility.Collapsed;
                return;
            }

            Root.Visibility = Visibility.Visible;
            Root.Width = _owner.CanvasWidth;
            Root.Height = _owner.CanvasHeight;

            var f = _owner.CropFrame.Clamped(SceneLayout.MinCrop);
            var rx = _srcRect.X + (f.X * _srcRect.Width);
            var ry = _srcRect.Y + (f.Y * _srcRect.Height);
            var rw = f.Width * _srcRect.Width;
            var rh = f.Height * _srcRect.Height;

            Canvas.SetLeft(_frame, rx);
            Canvas.SetTop(_frame, ry);
            _frame.Width = rw;
            _frame.Height = rh;

            // Four translucent dimmers around the selected slice inside the capture rectangle.
            ArrangeBar(_dimTop, _srcRect.X, _srcRect.Y, _srcRect.Width, Math.Max(0, ry - _srcRect.Y));
            ArrangeBar(_dimBottom, _srcRect.X, ry + rh, _srcRect.Width, Math.Max(0, _srcRect.Bottom - (ry + rh)));
            ArrangeBar(_dimLeft, _srcRect.X, ry, Math.Max(0, rx - _srcRect.X), rh);
            ArrangeBar(_dimRight, rx + rw, ry, Math.Max(0, _srcRect.Right - (rx + rw)), rh);
        }

        private static void ArrangeBar(Border bar, double x, double y, double w, double h)
        {
            bar.Visibility = w > 0.5 && h > 0.5 ? Visibility.Visible : Visibility.Collapsed;
            Canvas.SetLeft(bar, x);
            Canvas.SetTop(bar, y);
            bar.Width = Math.Max(0, w);
            bar.Height = Math.Max(0, h);
        }

        private void BeginDrag()
        {
            _srcRect = _owner._base.SourceCanvasRect();
            _dragFrame = _owner.CropFrame.Clamped(SceneLayout.MinCrop);
            _owner.Interaction?.Invoke(_owner, EventArgs.Empty);
        }

        private void Move(double dx, double dy)
        {
            if (_srcRect.Width <= 0 || _srcRect.Height <= 0)
            {
                return;
            }

            var nx = Math.Clamp(_dragFrame.X + (dx / _srcRect.Width), 0, Math.Max(0, 1 - _dragFrame.Width));
            var ny = Math.Clamp(_dragFrame.Y + (dy / _srcRect.Height), 0, Math.Max(0, 1 - _dragFrame.Height));
            _dragFrame = new NormalizedRect(nx, ny, _dragFrame.Width, _dragFrame.Height);
            _owner.CropFrame = _dragFrame;
        }

        private void ResizeCorner(bool left, bool top, double dx)
        {
            if (_srcRect.Width <= 0 || _srcRect.Height <= 0)
            {
                return;
            }

            var (sw, sh) = _owner._base.CaptureSourceSize();
            var normRatio = Math.Clamp(_owner.CropFrameAspect * sh / Math.Max(1, sw), 0.05, 20.0);
            var anchorX = left ? _dragFrame.Right : _dragFrame.X;
            var anchorY = top ? _dragFrame.Bottom : _dragFrame.Y;
            var maxW = Math.Min(left ? anchorX : 1.0 - anchorX, (top ? anchorY : 1.0 - anchorY) * normRatio);
            var minW = Math.Min(maxW, Math.Max(SceneLayout.MinCrop, SceneLayout.MinCrop * normRatio));
            var newW = Math.Clamp(_dragFrame.Width + ((left ? -dx : dx) / _srcRect.Width), minW, maxW);
            var newH = newW / normRatio;
            _dragFrame = new NormalizedRect(
                left ? anchorX - newW : anchorX,
                top ? anchorY - newH : anchorY,
                newW,
                newH);
            _owner.CropFrame = _dragFrame;
        }
    }
}
