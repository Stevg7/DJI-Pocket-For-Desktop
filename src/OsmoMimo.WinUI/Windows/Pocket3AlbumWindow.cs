using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using OsmoMimo.Core.Hardware.Wifi;
using OsmoMimo.Core.Localization;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;
using Windows.UI;
using WinRT.Interop;

namespace OsmoMimo.WinUI.Windows;

/// <summary>
/// Standalone Fluent 2 window for browsing Pocket 3 microSD media in playback mode,
/// streaming .LRF/.MP4 previews over HTTP, viewing stills, and downloading originals with resume.
/// </summary>
public sealed class Pocket3AlbumWindow : Microsoft.UI.Xaml.Window
{
    public event Action? AlbumClosed;

    private readonly Pocket3WifiService _wifi;
    private readonly Pocket3HttpMediaClient _http = new();
    private readonly string _downloadDir;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _thumbGate = new(3);

    private readonly List<Pocket3MediaItem> _allItems = new();
    private readonly HashSet<string> _seenPaths = new(StringComparer.OrdinalIgnoreCase);
    private string _filter = "all"; // all | video | photo
    private uint? _nextCursor;
    private bool _hasMore;
    private bool _busy;
    private Pocket3MediaItem? _selected;
    private string? _downloadingItemPath;
    private bool _isDownloading;
    private CancellationTokenSource? _downloadCts;
    private CancellationTokenSource? _previewCts;
    private readonly MediaPlayer _player = new();

    private readonly TextBlock _statusText;
    private readonly ToggleButton _btnFilterAll;
    private readonly ToggleButton _btnFilterVideo;
    private readonly ToggleButton _btnFilterPhoto;
    private readonly Button _btnRefresh;
    private readonly Button _btnLoadMore;
    private readonly GridView _grid;
    private readonly ProgressRing _loadingRing;
    private readonly MediaPlayerElement _playerElement;
    private readonly Grid _photoHost;
    private readonly Image _photoPreview;
    private readonly CompositeTransform _photoTransform = new();
    private double _photoZoom = 1.0;
    private bool _photoDragging;
    private Point _photoDragStart;
    private double _photoDragStartTx;
    private double _photoDragStartTy;
    private readonly Border _photoZoomBar;
    private readonly TextBlock _photoZoomLabel;
    private readonly TextBlock _previewHint;
    private readonly CheckBox _chkProxy;
    private readonly TextBlock _selName;
    private readonly TextBlock _selMeta;
    private readonly ProgressBar _dlProgress;
    private readonly TextBlock _dlStatus;
    private readonly Button _btnDownload;
    private readonly Button _btnDelete;
    private readonly Button _btnCancelDl;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    public Pocket3AlbumWindow(Pocket3WifiService wifi, string downloadDir)
    {
        _wifi = wifi;
        _downloadDir = downloadDir;
        _http.Configure(wifi.CameraIp);

        Title = Loc.T("alb_title");
        SystemBackdrop = new MicaBackdrop();
        var ico = Path.Combine(AppContext.BaseDirectory, "Assets", "app_icon.ico");
        if (File.Exists(ico)) AppWindow.SetIcon(ico);
        try
        {
            var hwnd = WindowNative.GetWindowHandle(this);
            int dark = 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
            uint dpi = GetDpiForWindow(hwnd);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            int w = Math.Min((int)Math.Round(1120 * scale), area.Width - 40);
            int h = Math.Min((int)Math.Round(720 * scale), area.Height - 40);
            AppWindow.Resize(new SizeInt32(w, h));
        }
        catch
        {
            AppWindow.Resize(new SizeInt32(1120, 720));
        }

        // Top toolbar
        _statusText = new TextBlock
        {
            Text = Loc.T("alb_preparing"),
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 190, 200, 215)),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _btnFilterAll = new ToggleButton { Content = Loc.T("alb_all"), IsChecked = true, Padding = new Thickness(10, 4, 10, 4), FontSize = 12 };
        _btnFilterVideo = new ToggleButton { Content = Loc.T("alb_video"), Padding = new Thickness(10, 4, 10, 4), FontSize = 12 };
        _btnFilterPhoto = new ToggleButton { Content = Loc.T("alb_photo"), Padding = new Thickness(10, 4, 10, 4), FontSize = 12 };
        _btnFilterAll.Click += (_, _) => SetFilter("all");
        _btnFilterVideo.Click += (_, _) => SetFilter("video");
        _btnFilterPhoto.Click += (_, _) => SetFilter("photo");

        _chkProxy = new CheckBox
        {
            Content = Loc.T("alb_proxy"),
            IsChecked = true,
            FontSize = 11.5,
            MinWidth = 0,
            Padding = new Thickness(4, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        _chkProxy.Click += async (_, _) => { if (_selected?.IsVideo == true) await PreviewItemAsync(_selected); };

        _btnRefresh = new Button { Content = Loc.T("alb_refresh"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        _btnRefresh.Click += async (_, _) => await LoadFirstPageAsync();

        var btnOpenDir = new Button { Content = Loc.T("alb_dl_dir"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        btnOpenDir.Click += (_, _) => OpenDownloadDir();

        var btnClose = new Button
        {
            Content = Loc.T("alb_back"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
        };
        btnClose.Click += (_, _) => Close();

        var topGrid = new Grid { Padding = new Thickness(14, 10, 14, 10), ColumnSpacing = 8 };
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topGrid.Children.Add(_statusText);
        var topRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        topRight.Children.Add(_chkProxy);
        topRight.Children.Add(_btnRefresh);
        topRight.Children.Add(btnOpenDir);
        topRight.Children.Add(btnClose);
        Grid.SetColumn(topRight, 1);
        topGrid.Children.Add(topRight);

        var topBar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(180, 28, 32, 40)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = topGrid,
        };

        // Left: media grid + load more
        _grid = new GridView
        {
            SelectionMode = ListViewSelectionMode.Single,
            Padding = new Thickness(10, 8, 10, 8),
        };
        _grid.SelectionChanged += OnGridSelectionChanged;

        _btnLoadMore = new Button
        {
            Content = Loc.T("alb_load_more"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(10, 4, 10, 10),
            Visibility = Visibility.Collapsed,
        };
        _btnLoadMore.Click += async (_, _) => await LoadMoreAsync();

        _loadingRing = new ProgressRing { IsActive = false, Width = 32, Height = 32, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

        var filterBar = new Grid { Padding = new Thickness(10, 8, 10, 4), ColumnSpacing = 5 };
        filterBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        filterBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        filterBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _btnFilterAll.HorizontalAlignment = HorizontalAlignment.Stretch;
        _btnFilterVideo.HorizontalAlignment = HorizontalAlignment.Stretch;
        _btnFilterPhoto.HorizontalAlignment = HorizontalAlignment.Stretch;
        Grid.SetColumn(_btnFilterAll, 0); filterBar.Children.Add(_btnFilterAll);
        Grid.SetColumn(_btnFilterVideo, 1); filterBar.Children.Add(_btnFilterVideo);
        Grid.SetColumn(_btnFilterPhoto, 2); filterBar.Children.Add(_btnFilterPhoto);

        var leftGrid = new Grid
        {
            Background = new SolidColorBrush(Color.FromArgb(120, 18, 20, 26)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(50, 255, 255, 255)),
            BorderThickness = new Thickness(0, 0, 1, 0),
        };
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        leftGrid.Children.Add(filterBar);
        Grid.SetRow(_grid, 1);
        leftGrid.Children.Add(_grid);
        Grid.SetRow(_loadingRing, 1);
        leftGrid.Children.Add(_loadingRing);
        Grid.SetRow(_btnLoadMore, 2);
        leftGrid.Children.Add(_btnLoadMore);

        // Right: preview viewport + bottom download bar
        _playerElement = new MediaPlayerElement
        {
            AreTransportControlsEnabled = true,
            AutoPlay = true,
            Stretch = Stretch.Uniform,
            Visibility = Visibility.Collapsed,
            TransportControls = new NoCastMediaTransportControls(),
        };
        _playerElement.SetMediaPlayer(_player);

        _photoPreview = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = _photoTransform,
        };
        _photoHost = new Grid
        {
            Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)), // hit-testable across whole viewport
            Visibility = Visibility.Collapsed,
            Children = { _photoPreview },
        };
        _photoHost.SizeChanged += (_, e) =>
        {
            _photoHost.Clip = new RectangleGeometry { Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
            ClampPhotoTranslation();
        };
        _photoZoomLabel = new TextBlock
        {
            Text = "100%",
            FontSize = 11,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 42,
            TextAlignment = TextAlignment.Center,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 220, 228, 240)),
        };
        var btnZoomOut = new Button { Content = "−", Padding = new Thickness(8, 2, 8, 2), FontSize = 12, MinWidth = 28 };
        var btnZoomIn = new Button { Content = "+", Padding = new Thickness(8, 2, 8, 2), FontSize = 12, MinWidth = 28 };
        var btnZoomReset = new Button { Content = Loc.T("alb_zoom_reset"), Padding = new Thickness(8, 2, 8, 2), FontSize = 11 };
        btnZoomOut.Click += (_, _) => SetPhotoZoom(_photoZoom - 0.5, null);
        btnZoomIn.Click += (_, _) => SetPhotoZoom(_photoZoom + 0.5, null);
        btnZoomReset.Click += (_, _) => ResetPhotoZoom();
        _photoZoomBar = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(12),
            Padding = new Thickness(6, 4, 6, 4),
            CornerRadius = new CornerRadius(14),
            Background = new SolidColorBrush(Color.FromArgb(200, 18, 22, 28)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Visibility = Visibility.Collapsed,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Children = { btnZoomOut, _photoZoomLabel, btnZoomIn, btnZoomReset },
            },
        };
        _photoHost.PointerWheelChanged += (_, e) =>
        {
            var pt = e.GetCurrentPoint(_photoHost);
            int delta = pt.Properties.MouseWheelDelta;
            if (delta != 0)
            {
                double factor = delta > 0 ? 1.2 : (1.0 / 1.2);
                SetPhotoZoom(_photoZoom * factor, pt.Position);
                e.Handled = true;
            }
        };
        _photoHost.DoubleTapped += (_, e) =>
        {
            if (_photoZoom > 1.05) ResetPhotoZoom();
            else SetPhotoZoom(2.5, e.GetPosition(_photoHost));
        };
        _photoHost.PointerPressed += (_, e) =>
        {
            var pt = e.GetCurrentPoint(_photoHost);
            if (!pt.Properties.IsLeftButtonPressed || _photoZoom <= 1.01) return;
            _photoDragging = true;
            _photoDragStart = pt.Position;
            _photoDragStartTx = _photoTransform.TranslateX;
            _photoDragStartTy = _photoTransform.TranslateY;
            _photoHost.CapturePointer(e.Pointer);
            e.Handled = true;
        };
        _photoHost.PointerMoved += (_, e) =>
        {
            if (!_photoDragging) return;
            var pos = e.GetCurrentPoint(_photoHost).Position;
            _photoTransform.TranslateX = _photoDragStartTx + (pos.X - _photoDragStart.X);
            _photoTransform.TranslateY = _photoDragStartTy + (pos.Y - _photoDragStart.Y);
            ClampPhotoTranslation();
            e.Handled = true;
        };
        void EndPhotoDrag(object s, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (!_photoDragging) return;
            _photoDragging = false;
            try { _photoHost.ReleasePointerCapture(e.Pointer); } catch { }
        }
        _photoHost.PointerReleased += EndPhotoDrag;
        _photoHost.PointerCanceled += EndPhotoDrag;
        _photoHost.PointerCaptureLost += EndPhotoDrag;

        _previewHint = new TextBlock
        {
            Text = Loc.T("alb_hint"),
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 140, 150, 170)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(24),
        };
        _player.MediaFailed += (_, args) => DispatcherQueue.TryEnqueue(() =>
        {
            if (_cts.IsCancellationRequested) return;
            _playerElement.Visibility = Visibility.Collapsed;
            _previewHint.Visibility = Visibility.Visible;
            _previewHint.Text = Loc.F("alb_play_fail", args.ErrorMessage);
        });

        var viewport = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 10, 11, 14)),
            CornerRadius = new CornerRadius(8),
            BorderBrush = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(12, 12, 12, 8),
            Child = new Grid { Children = { _previewHint, _photoHost, _playerElement, _photoZoomBar } },
        };

        _selName = new TextBlock { Text = Loc.T("alb_no_sel"), FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        _selMeta = new TextBlock { Text = "", FontSize = 11, Foreground = new SolidColorBrush(Color.FromArgb(255, 160, 170, 190)) };

        _dlProgress = new ProgressBar { Minimum = 0, Maximum = 100, Value = 0, Height = 5, Margin = new Thickness(0, 4, 0, 2), Visibility = Visibility.Collapsed };
        _dlStatus = new TextBlock { Text = "", FontSize = 11, Foreground = new SolidColorBrush(Color.FromArgb(255, 92, 225, 245)) };

        _btnDownload = new Button
        {
            Content = Loc.T("alb_dl_local"),
            IsEnabled = false,
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
        };
        _btnDownload.Click += async (_, _) => await DownloadSelectedAsync();

        _btnDelete = new Button
        {
            Content = Loc.T("alb_delete"),
            IsEnabled = false,
            Background = new SolidColorBrush(Color.FromArgb(48, 224, 74, 74)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(145, 224, 74, 74)),
            BorderThickness = new Thickness(1),
            Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 148, 148)),
        };
        _btnDelete.Click += async (_, _) => await DeleteSelectedAsync();

        _btnCancelDl = new Button
        {
            Content = Loc.T("btn_cancel"),
            Visibility = Visibility.Collapsed,
        };
        _btnCancelDl.Click += (_, _) => _downloadCts?.Cancel();

        var infoRow = new Grid { ColumnSpacing = 8 };
        infoRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        infoRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        infoRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        infoRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var infoText = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        infoText.Children.Add(_selName);
        infoText.Children.Add(_selMeta);
        infoRow.Children.Add(infoText);
        Grid.SetColumn(_btnCancelDl, 1); infoRow.Children.Add(_btnCancelDl);
        Grid.SetColumn(_btnDelete, 2); infoRow.Children.Add(_btnDelete);
        Grid.SetColumn(_btnDownload, 3); infoRow.Children.Add(_btnDownload);

        var bottomCard = new Border
        {
            Margin = new Thickness(12, 0, 12, 12),
            Padding = new Thickness(14, 10, 14, 10),
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromArgb(180, 28, 32, 40)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Child = new StackPanel { Children = { infoRow, _dlProgress, _dlStatus } },
        };

        var rightGrid = new Grid();
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rightGrid.Children.Add(viewport);
        Grid.SetRow(bottomCard, 1);
        rightGrid.Children.Add(bottomCard);

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(410) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        body.Children.Add(leftGrid);
        Grid.SetColumn(rightGrid, 1);
        body.Children.Add(rightGrid);

        var root = new Grid { RequestedTheme = ElementTheme.Dark };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(topBar);
        Grid.SetRow(body, 1);
        root.Children.Add(body);
        Content = root;

        Closed += OnAlbumWindowClosed;
        DispatcherQueue.TryEnqueue(async () => await LoadFirstPageAsync());
    }

    private void SetFilter(string filter)
    {
        _filter = filter;
        _btnFilterAll.IsChecked = filter == "all";
        _btnFilterVideo.IsChecked = filter == "video";
        _btnFilterPhoto.IsChecked = filter == "photo";
        RebuildGrid();
    }

    private async Task LoadFirstPageAsync()
    {
        if (_busy) return;
        _busy = true;
        _btnRefresh.IsEnabled = false;
        _loadingRing.IsActive = true;
        _statusText.Text = Loc.T("alb_loading_list");
        try
        {
            _http.Configure(_wifi.CameraIp);
            var page = await _wifi.EnterAlbumAndListAsync();
            if (_cts.IsCancellationRequested) return;

            _allItems.Clear();
            _seenPaths.Clear();
            _selected = null;
            _selName.Text = Loc.T("alb_no_sel");
            _selMeta.Text = "";
            _btnDownload.Content = Loc.T("alb_dl_local");
            _btnDownload.IsEnabled = false;
            _btnDelete.IsEnabled = false;
            foreach (var it in page.Items)
            {
                if (_seenPaths.Add(it.Path)) _allItems.Add(it);
            }
            _hasMore = page.HasMore;
            _nextCursor = page.NextSdCursor;
            _btnLoadMore.Visibility = _hasMore && _nextCursor.HasValue ? Visibility.Visible : Visibility.Collapsed;
            _wifi.WriteExternalLog($"[ALBUM] 首屏读取: {page.DiagnosticSummary}");
            _statusText.Text = page.Items.Count > 0
                ? Loc.F("alb_loaded_count", _allItems.Count)
                : Loc.T("alb_no_files");
            RebuildGrid();
        }
        finally
        {
            _busy = false;
            _btnRefresh.IsEnabled = true;
            _loadingRing.IsActive = false;
        }
    }

    private async Task LoadMoreAsync()
    {
        if (_busy || !_nextCursor.HasValue) return;
        _busy = true;
        _btnLoadMore.IsEnabled = false;
        _loadingRing.IsActive = true;
        _wifi.WriteExternalLog($"[ALBUM] 加载更多 cursor=0x{_nextCursor.Value:X8}");
        _statusText.Text = Loc.T("alb_loading_more");
        try
        {
            var page = await _wifi.FetchAlbumPageAsync(_nextCursor.Value);
            if (_cts.IsCancellationRequested) return;
            int added = 0;
            foreach (var it in page.Items)
            {
                if (_seenPaths.Add(it.Path)) { _allItems.Add(it); added++; }
            }
            _hasMore = page.HasMore && added > 0;
            _nextCursor = page.NextSdCursor;
            _btnLoadMore.Visibility = _hasMore && _nextCursor.HasValue ? Visibility.Visible : Visibility.Collapsed;
            _wifi.WriteExternalLog($"[ALBUM] 翻页读取: {page.DiagnosticSummary}");
            _statusText.Text = Loc.F("alb_loaded_more", _allItems.Count, added);
            RebuildGrid();
        }
        finally
        {
            _busy = false;
            _btnLoadMore.IsEnabled = true;
            _loadingRing.IsActive = false;
        }
    }

    private void RebuildGrid()
    {
        _grid.Items.Clear();
        IEnumerable<Pocket3MediaItem> list = _filter switch
        {
            "video" => _allItems.Where(x => x.IsVideo),
            "photo" => _allItems.Where(x => !x.IsVideo),
            _ => _allItems,
        };
        foreach (var item in list)
        {
            var card = BuildThumbCard(item, out var thumbImg);
            var gvi = new GridViewItem
            {
                Tag = item,
                Content = card,
                Margin = new Thickness(3),
                Padding = new Thickness(0),
            };
            _grid.Items.Add(gvi);
            _ = LoadThumbIntoAsync(item, thumbImg);
        }
    }

    private static Border BuildThumbCard(Pocket3MediaItem item, out Image thumbImg)
    {
        thumbImg = new Image { Stretch = Stretch.UniformToFill };
        var badge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(190, 0, 0, 0)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1, 5, 1),
            Margin = new Thickness(5),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Child = new TextBlock
            {
                Text = item.IsVideo ? (string.IsNullOrEmpty(item.DurationLabel) ? "视频" : $"▶ {item.DurationLabel}") : item.Extension,
                FontSize = 10,
                Foreground = new SolidColorBrush(item.IsVideo ? Color.FromArgb(255, 92, 225, 245) : Color.FromArgb(255, 255, 202, 98)),
            },
        };

        var thumbBox = new Border
        {
            Height = 96,
            Background = new SolidColorBrush(Color.FromArgb(255, 12, 14, 18)),
            CornerRadius = new CornerRadius(6, 6, 0, 0),
            Child = new Grid { Children = { thumbImg, badge } },
        };
        if (item.Starred)
        {
            ((Grid)thumbBox.Child).Children.Add(new TextBlock
            {
                Text = "★",
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 202, 98)),
                Margin = new Thickness(6, 3, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
            });
        }

        var meta = new StackPanel { Padding = new Thickness(7, 5, 7, 6), Spacing = 1 };
        meta.Children.Add(new TextBlock
        {
            Text = item.FileName,
            FontSize = 11,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        meta.Children.Add(new TextBlock
        {
            Text = item.MetaLabel,
            FontSize = 10,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 150, 160, 180)),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        return new Border
        {
            Width = 180,
            Background = new SolidColorBrush(Color.FromArgb(210, 32, 36, 44)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(65, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Child = new StackPanel { Children = { thumbBox, meta } },
        };
    }

    private async Task LoadThumbIntoAsync(Pocket3MediaItem item, Image target)
    {
        try
        {
            await _thumbGate.WaitAsync(_cts.Token);
            try
            {
                var bytes = await _http.FetchThumbnailAsync(item, _cts.Token);
                if (bytes == null || _cts.IsCancellationRequested) return;
                DispatcherQueue.TryEnqueue(async () =>
                {
                    if (_cts.IsCancellationRequested) return;
                    try
                    {
                        var bmp = new BitmapImage();
                        using var ms = new InMemoryRandomAccessStream();
                        await ms.WriteAsync(bytes.AsBuffer());
                        ms.Seek(0);
                        await bmp.SetSourceAsync(ms);
                        target.Source = bmp;
                    }
                    catch { }
                });
            }
            finally
            {
                _thumbGate.Release();
            }
        }
        catch { }
    }

    private async void OnGridSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_grid.SelectedItem is not GridViewItem gvi || gvi.Tag is not Pocket3MediaItem item) return;
        _selected = item;
        _selName.Text = item.FileName;
        _selMeta.Text = item.MetaLabel;
        _btnDownload.Content = item.IsVideo ? Loc.T("alb_dl_video") : Loc.T("alb_dl_photo");
        _btnDownload.IsEnabled = !_isDownloading;
        ToolTipService.SetToolTip(_btnDownload, _isDownloading ? Loc.T("alb_dl_busy") : null);
        _btnDelete.IsEnabled = item.Handle > 0;
        ToolTipService.SetToolTip(_btnDelete, item.Handle > 0
            ? Loc.T("alb_del_tip")
            : Loc.T("alb_del_tip_no_handle"));
        _chkProxy.IsEnabled = item.IsVideo;
        if (!_isDownloading)
        {
            _dlStatus.Text = "";
            _dlStatus.Foreground = new SolidColorBrush(Color.FromArgb(255, 92, 225, 245));
        }
        await PreviewItemAsync(item);
    }

    private async Task PreviewItemAsync(Pocket3MediaItem item)
    {
        _previewCts?.Cancel();
        _previewCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        var ct = _previewCts.Token;

        _player.Pause();
        _player.Source = null;
        _playerElement.Visibility = Visibility.Collapsed;
        _photoHost.Visibility = Visibility.Collapsed;
        _photoZoomBar.Visibility = Visibility.Collapsed;
        ResetPhotoZoom();
        _previewHint.Visibility = Visibility.Visible;
        _previewHint.Text = item.IsVideo ? Loc.T("alb_preview_video_loading") : Loc.T("alb_preview_photo_loading");

        try
        {
            if (item.IsVideo)
            {
                string url = await _http.ResolvePlaybackUrlAsync(item, preferProxy: _chkProxy.IsChecked == true, ct);
                if (ct.IsCancellationRequested) return;
                bool isProxy = url.EndsWith(".LRF", StringComparison.OrdinalIgnoreCase);
                _selMeta.Text = $"{item.MetaLabel} · {(isProxy ? Loc.T("alb_proxy_tag") : Loc.T("alb_orig_tag"))}";
                _player.Source = MediaSource.CreateFromUri(new Uri(url));
                _previewHint.Visibility = Visibility.Collapsed;
                _playerElement.Visibility = Visibility.Visible;
                _player.Play();
            }
            else
            {
                var bytes = await _http.FetchBytesAsync(item, timeoutSeconds: 20, ct)
                            ?? await _http.FetchThumbnailAsync(item, ct);
                if (bytes == null || ct.IsCancellationRequested)
                {
                    _previewHint.Text = Loc.T("alb_preview_photo_fail");
                    return;
                }
                var bmp = new BitmapImage();
                using var ms = new InMemoryRandomAccessStream();
                await ms.WriteAsync(bytes.AsBuffer());
                ms.Seek(0);
                await bmp.SetSourceAsync(ms);
                _photoPreview.Source = bmp;
                _previewHint.Visibility = Visibility.Collapsed;
                _photoHost.Visibility = Visibility.Visible;
                _photoZoomBar.Visibility = Visibility.Visible;
                ResetPhotoZoom();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                _previewHint.Text = Loc.F("alb_preview_fail", ex.Message);
        }
    }

    private static string SanitizeFileName(string name)
    {
        var file = Path.GetFileName(name ?? "").Trim();
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(file.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(clean) ? $"pocket_media_{DateTime.Now:yyyyMMdd_HHmmss}" : clean;
    }

    private async Task DownloadSelectedAsync()
    {
        if (_selected == null || _isDownloading) return;
        var item = _selected;
        string safeName = SanitizeFileName(item.FileName);
        string target = Path.Combine(_downloadDir, safeName);
        _downloadCts?.Cancel();
        _downloadCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);

        _isDownloading = true;
        _downloadingItemPath = item.Path;
        _btnDownload.IsEnabled = false;
        ToolTipService.SetToolTip(_btnDownload, Loc.T("alb_dl_busy"));
        _btnCancelDl.Visibility = Visibility.Visible;
        _dlProgress.Visibility = Visibility.Visible;
        _dlProgress.Value = 0;
        _dlStatus.Foreground = new SolidColorBrush(Color.FromArgb(255, 92, 225, 245));
        _dlStatus.Text = Loc.F("alb_downloading", target);

        var prog = new Progress<(long Done, long Total)>(p =>
        {
            double pct = p.Total > 0 ? p.Done * 100.0 / p.Total : 0;
            _dlProgress.Value = Math.Clamp(pct, 0, 100);
            _dlStatus.Text = p.Total > 0
                ? Loc.F("alb_dl_progress_total", p.Done / (1024.0 * 1024), p.Total / (1024.0 * 1024), pct)
                : Loc.F("alb_dl_progress", p.Done / (1024.0 * 1024));
        });

        try
        {
            await _http.DownloadToFileAsync(item, target, prog, _downloadCts.Token);
            _dlProgress.Value = 100;
            _dlStatus.Text = Loc.F("alb_dl_done", target);
        }
        catch (OperationCanceledException)
        {
            _dlStatus.Text = Loc.T("alb_dl_cancelled");
        }
        catch (Exception ex)
        {
            _dlStatus.Text = Loc.F("alb_dl_failed", ex.Message);
        }
        finally
        {
            _isDownloading = false;
            _downloadingItemPath = null;
            _btnDownload.IsEnabled = _selected != null;
            ToolTipService.SetToolTip(_btnDownload, null);
            _btnCancelDl.Visibility = Visibility.Collapsed;
        }
    }

    private async Task DeleteSelectedAsync()
    {
        if (_selected == null) return;
        var item = _selected;
        if (item.Handle == 0)
        {
            _dlStatus.Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 198, 108));
            _dlStatus.Text = Loc.T("alb_del_no_handle");
            return;
        }

        string kind = item.IsVideo ? Loc.T("alb_video") : Loc.T("alb_photo");
        var dlg = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            RequestedTheme = ElementTheme.Dark,
            Title = Loc.F("alb_del_confirm_title", kind),
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = item.FileName, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = item.MetaLabel, FontSize = 11.5, Foreground = new SolidColorBrush(Color.FromArgb(255, 175, 185, 200)) },
                    new TextBlock { Text = Loc.T("alb_del_warn"), FontSize = 12.5, Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 148, 148)), TextWrapping = TextWrapping.Wrap },
                },
            },
            PrimaryButtonText = Loc.T("btn_cancel"),
            SecondaryButtonText = Loc.T("alb_del_btn"),
            DefaultButton = ContentDialogButton.Primary,
        };

        var result = await DialogHelper.ShowSafeAsync(dlg);
        if (result != ContentDialogResult.Secondary || _cts.IsCancellationRequested) return;

        // Cancel active download for this file before deleting it from SD card
        if (_isDownloading && string.Equals(_downloadingItemPath, item.Path, StringComparison.OrdinalIgnoreCase))
        {
            _downloadCts?.Cancel();
        }

        // Stop active preview before issuing delete
        _previewCts?.Cancel();
        _player.Pause();
        _player.Source = null;
        _playerElement.Visibility = Visibility.Collapsed;
        _photoHost.Visibility = Visibility.Collapsed;
        _photoZoomBar.Visibility = Visibility.Collapsed;
        _previewHint.Visibility = Visibility.Visible;
        _previewHint.Text = Loc.F("alb_deleting", item.FileName);

        _btnDelete.IsEnabled = false;
        _btnDownload.IsEnabled = false;
        _dlStatus.Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 198, 108));
        _dlStatus.Text = Loc.F("alb_del_sending", item.Handle);

        var (ok, needsVerify, msg) = await _wifi.DeleteMediaAsync(item);
        if (_cts.IsCancellationRequested) return;

        if (ok || needsVerify)
        {
            _dlStatus.Foreground = new SolidColorBrush(ok
                ? Color.FromArgb(255, 92, 225, 245)
                : Color.FromArgb(255, 255, 198, 108));
            _dlStatus.Text = msg;
            _previewHint.Text = Loc.T("alb_hint");
            await LoadFirstPageAsync();
        }
        else
        {
            _dlStatus.Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 148, 148));
            _dlStatus.Text = msg;
            _previewHint.Text = Loc.T("alb_del_unfinished");
            _btnDownload.IsEnabled = _selected != null && !_isDownloading;
            _btnDelete.IsEnabled = _selected?.Handle > 0;
        }
    }

    private void SetPhotoZoom(double targetZoom, Point? anchorInHost)
    {
        double prev = _photoZoom;
        double next = Math.Clamp(targetZoom, 1.0, 6.0);
        if (Math.Abs(next - 1.0) < 0.01) next = 1.0;

        if (anchorInHost.HasValue && prev > 0 && _photoHost.ActualWidth > 0 && _photoHost.ActualHeight > 0)
        {
            double dx = anchorInHost.Value.X - _photoHost.ActualWidth * 0.5;
            double dy = anchorInHost.Value.Y - _photoHost.ActualHeight * 0.5;
            double ratio = next / prev;
            _photoTransform.TranslateX = dx - (dx - _photoTransform.TranslateX) * ratio;
            _photoTransform.TranslateY = dy - (dy - _photoTransform.TranslateY) * ratio;
        }

        _photoZoom = next;
        _photoTransform.ScaleX = next;
        _photoTransform.ScaleY = next;
        ClampPhotoTranslation();
        _photoZoomLabel.Text = $"{Math.Round(_photoZoom * 100)}%";
    }

    private void ClampPhotoTranslation()
    {
        if (_photoZoom <= 1.001)
        {
            _photoTransform.TranslateX = 0;
            _photoTransform.TranslateY = 0;
            return;
        }
        double hostW = _photoHost.ActualWidth;
        double hostH = _photoHost.ActualHeight;
        double imgW = _photoPreview.ActualWidth > 0 ? _photoPreview.ActualWidth : hostW;
        double imgH = _photoPreview.ActualHeight > 0 ? _photoPreview.ActualHeight : hostH;
        double maxTx = Math.Max(0, (imgW * _photoZoom - hostW) * 0.5);
        double maxTy = Math.Max(0, (imgH * _photoZoom - hostH) * 0.5);
        _photoTransform.TranslateX = Math.Clamp(_photoTransform.TranslateX, -maxTx, maxTx);
        _photoTransform.TranslateY = Math.Clamp(_photoTransform.TranslateY, -maxTy, maxTy);
    }

    private void ResetPhotoZoom()
    {
        _photoDragging = false;
        _photoZoom = 1.0;
        _photoTransform.ScaleX = 1.0;
        _photoTransform.ScaleY = 1.0;
        _photoTransform.TranslateX = 0;
        _photoTransform.TranslateY = 0;
        _photoZoomLabel.Text = "100%";
    }

    private void OpenDownloadDir()
    {
        try
        {
            Directory.CreateDirectory(_downloadDir);
            Process.Start(new ProcessStartInfo { FileName = _downloadDir, UseShellExecute = true });
        }
        catch { }
    }

    private void OnAlbumWindowClosed(object sender, WindowEventArgs args)
    {
        _cts.Cancel();
        _previewCts?.Cancel();
        _downloadCts?.Cancel();
        try
        {
            _player.Pause();
            _player.Source = null;
            _playerElement.SetMediaPlayer(null);
            _player.Dispose();
        }
        catch { }
        _http.Dispose();
        AlbumClosed?.Invoke();
    }

    private sealed class NoCastMediaTransportControls : MediaTransportControls
    {
        public NoCastMediaTransportControls()
        {
            DefaultStyleKey = typeof(MediaTransportControls);
        }

        protected override void OnApplyTemplate()
        {
            base.OnApplyTemplate();
            if (GetTemplateChild("CastButton") is AppBarButton castButton)
            {
                castButton.Visibility = Visibility.Collapsed;
                if (GetTemplateChild("MediaControlsCommandBar") is CommandBar bar)
                {
                    bar.PrimaryCommands.Remove(castButton);
                    bar.SecondaryCommands.Remove(castButton);
                }
            }
        }
    }
}
