using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FusePlayer.Models;
using FusePlayer.Services;

namespace FusePlayer.Controls;

/// <summary>One ordered, virtualized strip for movie/TV/season posters and backdrops.
/// Cache checks for the visible window are independent of its bounded downloads.</summary>
public partial class ArtworkOptionsGallery : UserControl
{
    private sealed class Choice(TmdbArtworkOption option, int index) : INotifyPropertyChanged
    {
        public TmdbArtworkOption Option { get; } = option;
        public int Index { get; } = index;
        public double CardWidth => Option.IsBackdrop ? 250 : 174;
        public double CardHeight => Option.IsBackdrop ? 150 : 250;
        public double PreviewWidth => Option.IsBackdrop ? 238 : 160;
        public double PreviewHeight => Option.IsBackdrop ? 138 : 238;
        public ImageSource? Image { get; private set; }
        public string Placeholder => Image is not null ? "" : LocalizationService.Get(Failed ? "Image indisponible — réessayer" : "Chargement de l’image…");
        public string Label => LocalizationService.Format(Failed ? "Réessayer l’image TMDB {0}" : "Utiliser l’image TMDB {0}", Index + 1);
        public bool CanActivate => Image is not null || Failed;
        public bool Failed;
        public bool Received;
        public bool WaitingDownload;
        public Request? Request;
        public int DecodedWidth;
        public void SetImage(ImageSource? image) { Image = image; Notify(); }
        public void Notify()
        {
            foreach (var name in new[] { nameof(Image), nameof(Placeholder), nameof(Label), nameof(CanActivate) })
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }
    private sealed class Request(CancellationToken lifetime, bool download = false, bool prefetch = false)
    {
        public CancellationTokenSource Cancellation { get; } = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        public bool IsDownload { get; } = download;
        public bool IsPrefetch { get; } = prefetch;
    }

    private Choice[] _items = [];
    private readonly HashSet<Choice> _wanted = [];
    private readonly HashSet<Choice> _visible = [];
    private ScrollViewer? _scroll;
    private ScrollViewer? _outerScroll;
    private TmdbMetadataService? _service;
    private CancellationToken _lifetime;
    private int _tmdbId;
    private string _mediaType = "movie";
    private int? _season;
    private int _downloads;
    private bool _refreshQueued;
    private bool _paused;
    private long _opened;
    private long _visibleStarted;
    private Choice[]? _firstViewport;
    private bool _firstImageReported;
    private bool _firstViewportReported;
    private int _cacheHits;
    private int _networkLoads;
    private int _memoryHits;
    private readonly string _traceId = Guid.NewGuid().ToString("N")[..12];

    internal event Action<TmdbArtworkOption>? ChoiceRequested;
    internal event Action<string>? StatusChanged;

    public ArtworkOptionsGallery()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += (_, _) =>
        {
            CancelAll();
            if (_outerScroll is not null) _outerScroll.ScrollChanged -= Outer_OnScrollChanged;
            var total = _cacheHits + _networkLoads;
            UiPerformanceTrace.Event("ARTWORK_GALLERY_SUMMARY", $"gallery={_traceId} cache_hits={_cacheHits} network_loads={_networkLoads} cache_ratio={(total == 0 ? 0 : (double)_cacheHits / total):F3} memory_hits={_memoryHits}");
        };
        SizeChanged += (_, _) => QueueRefresh();
        IsVisibleChanged += (_, _) => QueueRefresh();
    }

    internal void Configure(TmdbMetadataService service, int id, string type, int? season, CancellationToken lifetime, long opened)
    { _service = service; _tmdbId = id; _mediaType = type; _season = season; _lifetime = lifetime; _opened = opened; }

    internal void SetOptions(IEnumerable<TmdbArtworkOption> options)
    {
        CancelAll();
        _items = options.Select((option, index) => new Choice(option, index)).ToArray();
        Choices.ItemsSource = _items;
        _firstViewport = null; _firstImageReported = false; _firstViewportReported = false; _visibleStarted = 0;
        UpdateStatus(); QueueRefresh();
    }

    internal void RetryVisible()
    {
        foreach (var item in _wanted) { item.Failed = false; item.Notify(); }
        QueueRefresh();
    }

    internal void PauseLoading(bool pause)
    { _paused = pause; if (pause) CancelAll(); else QueueRefresh(); }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Choices.ApplyTemplate();
        _scroll = Choices.Template.FindName("PART_ScrollViewer", Choices) as ScrollViewer;
        _outerScroll = ParentScroll(this);
        if (_outerScroll is not null) { _outerScroll.ScrollChanged -= Outer_OnScrollChanged; _outerScroll.ScrollChanged += Outer_OnScrollChanged; }
        QueueRefresh();
    }

    private static ScrollViewer? ParentScroll(DependencyObject source)
    {
        for (var parent = VisualTreeHelper.GetParent(source); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is ScrollViewer viewer) return viewer;
        return null;
    }

    private void Outer_OnScrollChanged(object sender, ScrollChangedEventArgs e) => QueueRefresh();
    private void Choices_OnScrollChanged(object sender, ScrollChangedEventArgs e) => QueueRefresh();
    private void Choices_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Choices.SelectedItem is { } selected) Choices.ScrollIntoView(selected);
        QueueRefresh();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    { base.OnDpiChanged(oldDpi, newDpi); QueueRefresh(); }

    private void Choices_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space) || Keyboard.FocusedElement is not ListBoxItem { DataContext: Choice item } || !item.CanActivate) return;
        Activate(item); e.Handled = true;
    }

    private void Choices_OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_outerScroll is null) return;
        _outerScroll.ScrollToVerticalOffset(_outerScroll.VerticalOffset - e.Delta);
        e.Handled = true;
    }

    private void QueueRefresh()
    {
        if (_refreshQueued || _lifetime.IsCancellationRequested) return;
        _refreshQueued = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => { _refreshQueued = false; RefreshViewport(); }));
    }

    private bool IsInOuterViewport()
    {
        if (!IsLoaded || !IsVisible || ActualWidth <= 0 || ActualHeight <= 0) return false;
        if (_outerScroll is null) return true;
        var bounds = TransformToAncestor(_outerScroll).TransformBounds(new Rect(RenderSize));
        return bounds.IntersectsWith(new Rect(0, 0, _outerScroll.ViewportWidth, _outerScroll.ViewportHeight));
    }

    private int PixelWidth(Choice item) => (int)Math.Ceiling(item.PreviewWidth * VisualTreeHelper.GetDpi(this).DpiScaleX);
    private BackgroundWorkPriority Priority(Choice item) => _visible.Contains(item) ? BackgroundWorkPriority.Visible : BackgroundWorkPriority.ProbableNavigation;

    private void RefreshViewport()
    {
        if (_paused || _lifetime.IsCancellationRequested || _service is null || _scroll is null || !IsInOuterViewport())
        { CancelAll(); return; }
        var step = _items.FirstOrDefault()?.CardWidth + 7 ?? 181;
        var width = _scroll.ViewportWidth;
        if (width <= 0) return;
        var first = Math.Max(0, (int)Math.Floor(_scroll.HorizontalOffset / step));
        var last = Math.Min(_items.Length - 1, (int)Math.Ceiling((_scroll.HorizontalOffset + width) / step) - 1);
        _visible.Clear();
        foreach (var item in _items.Skip(first).Take(Math.Max(0, last - first + 1))) _visible.Add(item);
        var wanted = _items.Skip(first).Take(Math.Max(0, last - first + 1) * 2).ToHashSet();
        foreach (var old in _wanted.Except(wanted).ToArray()) Cancel(old, releaseImage: true);
        _wanted.Clear(); foreach (var item in wanted) _wanted.Add(item);
        // A newly visible range displaces speculative downloads at the next
        // cancellation checkpoint; it never waits for the entire old page.
        if (_visible.Any(item => item.Image is null && !item.Failed))
            foreach (var item in _wanted.Where(item => !_visible.Contains(item) &&
                item.Request is { IsDownload: true, IsPrefetch: true }).ToArray())
                Cancel(item, releaseImage: false);
        if (_firstViewport is null && _visible.Count > 0)
        { _firstViewport = _visible.ToArray(); _visibleStarted = Stopwatch.GetTimestamp(); }
        // Check all nearby cache entries first. A slow miss must not hold a
        // cached third/fourth card behind a network worker.
        foreach (var item in _wanted.OrderBy(item => _visible.Contains(item) ? 0 : 1).ThenBy(item => item.Index))
            if (item.Request is null && !item.Failed && !item.WaitingDownload &&
                (item.Image is null || item.DecodedWidth != PixelWidth(item)))
                _ = CheckCacheAsync(item);
        PumpDownloads(); ReportVisible();
    }

    private async Task CheckCacheAsync(Choice item)
    {
        var request = new Request(_lifetime); item.Request = request;
        var ct = request.Cancellation.Token;
        try
        {
            var file = await _service!.TryLoadCachedArtworkChoiceAsync(item.Option, _tmdbId, _mediaType, _season,
                PixelWidth(item), Priority(item), ct);
            if (!IsCurrent(item, request)) return;
            if (file is null) item.WaitingDownload = true;
            else await DecodeAsync(item, request, file);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) { if (IsCurrent(item, request)) Fail(item, error); }
        finally
        {
            if (ReferenceEquals(item.Request, request)) item.Request = null;
            request.Cancellation.Dispose(); PumpDownloads();
        }
    }

    private bool IsCurrent(Choice item, Request request) => !_lifetime.IsCancellationRequested &&
        !request.Cancellation.IsCancellationRequested && ReferenceEquals(item.Request, request) && _wanted.Contains(item);

    private void PumpDownloads()
    {
        if (_paused || _lifetime.IsCancellationRequested || !IsLoaded) return;
        while (_downloads < 2)
        {
            var next = _wanted.Where(item => item.WaitingDownload && item.Request is null && !item.Failed)
                .Where(item => _visible.Contains(item) || _visible.All(visible => visible.Image is not null || visible.Failed))
                .OrderBy(item => _visible.Contains(item) ? 0 : 1).ThenBy(item => item.Index).FirstOrDefault();
            if (next is null) break;
            _ = DownloadAsync(next);
        }
    }

    private async Task DownloadAsync(Choice item)
    {
        var request = new Request(_lifetime, download: true, prefetch: !_visible.Contains(item)); item.Request = request; item.WaitingDownload = false; _downloads++;
        var ct = request.Cancellation.Token;
        try
        {
            var file = await _service!.LoadArtworkChoiceFileAsync(item.Option, _tmdbId, _mediaType, _season,
                PixelWidth(item), false, Priority(item), ct);
            if (IsCurrent(item, request)) await DecodeAsync(item, request, file);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) { if (IsCurrent(item, request)) Fail(item, error); }
        finally
        {
            _downloads--;
            if (ReferenceEquals(item.Request, request)) item.Request = null;
            request.Cancellation.Dispose(); PumpDownloads();
        }
    }

    private async Task DecodeAsync(Choice item, Request request, ArtworkChoiceFile file)
    {
        var width = PixelWidth(item);
        var started = Stopwatch.GetTimestamp();
        var memoryHit = ArtworkCacheService.Shared.TryGet(file.Path, width, out var image);
        image ??= await ArtworkCacheService.Shared.LoadThumbnailAsync(file.Path, width, Priority(item), request.Cancellation.Token);
        if (!IsCurrent(item, request)) return;
        if (image is null) throw new IOException("Undecodable gallery thumbnail.");
        if (file.CacheHit) _cacheHits++; else _networkLoads++;
        if (memoryHit) _memoryHits++;
        item.DecodedWidth = width; item.Received = true; item.SetImage(image);
        UiPerformanceTrace.Event("ARTWORK_GALLERY_IMAGE", $"gallery={_traceId} index={item.Index} cache={file.CacheHit} memory={memoryHit} lookup_ms={file.LookupMs:F1} download_ms={file.DownloadMs:F1} decode_ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} width={width}");
        UpdateStatus(); ReportVisible();
    }

    private void Fail(Choice item, Exception error)
    {
        item.Failed = true; item.Notify(); UpdateStatus(); ReportVisible();
        UiPerformanceTrace.Event("ARTWORK_GALLERY_IMAGE_FAILED", $"gallery={_traceId} index={item.Index} cause={error.GetType().Name}");
    }

    private void ReportVisible()
    {
        if (!IsInOuterViewport()) return;
        if (!_firstImageReported && _visible.Any(item => item.Image is not null))
        {
            _firstImageReported = true;
            ReportAfterRender("ARTWORK_GALLERY_FIRST_IMAGE");
        }
        if (!_firstViewportReported && _firstViewport is { Length: > 0 } row && row.All(item => item.Received || item.Failed))
        { _firstViewportReported = true; ReportAfterRender("ARTWORK_GALLERY_FIRST_VIEWPORT"); }
    }

    private void ReportAfterRender(string name) => _ = Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
    {
        if (_lifetime.IsCancellationRequested || !IsInOuterViewport()) return;
        UiPerformanceTrace.Event(name, $"gallery={_traceId} since_open_ms={Stopwatch.GetElapsedTime(_opened).TotalMilliseconds:F1} since_visible_ms={Stopwatch.GetElapsedTime(_visibleStarted).TotalMilliseconds:F1} received={_items.Count(item => item.Received)} failures={_items.Count(item => item.Failed)}");
    }));

    private void UpdateStatus() => StatusChanged?.Invoke(_items.Length == 0 ? LocalizationService.Get("Aucune image TMDB disponible.") :
        LocalizationService.Format("{0} image(s) disponible(s) — {1} chargée(s), {2} indisponible(s).", _items.Length, _items.Count(item => item.Received), _items.Count(item => item.Failed)));

    private void Choice_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Choice item }) return;
        Activate(item);
    }

    private void Activate(Choice item)
    {
        if (item.Failed) { item.Failed = false; item.Notify(); QueueRefresh(); }
        else if (item.Image is not null) ChoiceRequested?.Invoke(item.Option);
    }

    private static void Cancel(Choice item, bool releaseImage)
    {
        var request = item.Request; item.Request = null; request?.Cancellation.Cancel();
        item.WaitingDownload = false;
        if (releaseImage) item.SetImage(null);
    }

    private void CancelAll()
    {
        foreach (var item in _wanted) Cancel(item, releaseImage: true);
        _wanted.Clear(); _visible.Clear();
    }
}
