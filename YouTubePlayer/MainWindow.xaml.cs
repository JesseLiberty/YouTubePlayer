using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using YouTubePlayer.Models;
using YouTubePlayer.Services;
using YouTube.Shared;

namespace YouTubePlayer;

public partial class MainWindow : Window
{
    public static readonly DependencyProperty AreCardsCollapsedProperty =
        DependencyProperty.Register(nameof(AreCardsCollapsed), typeof(bool), typeof(MainWindow));

    public bool AreCardsCollapsed
    {
        get => (bool)GetValue(AreCardsCollapsedProperty);
        set => SetValue(AreCardsCollapsedProperty, value);
    }

    private const string HiddenVideosFile = "hidden-videos.json";
    private const string ColumnOrderFile = "column-order.json";
    private const string VideoOrderFile = "video-order.json";
    private const string VideoDragDataFormat = "YouTubePlayer.VideoDrag";
    private const string ImportantColumnOrderKey = "__important__";
    private const string WatchedVideosFile = "watched-videos.json";
    private const string StartedVideosFile = "started-videos.json";
    private const string KnownVideosFile = "known-videos.json";
    private const string VideoPositionsFile = "video-positions.json";
    private const string ImportantVideosFile = "important-videos.json";
    private const string SettingsFile = "desktop-settings.json";

    private readonly YouTubeClient _client = new();
    private readonly ObservableCollection<SeriesColumn> _series = new();
    private readonly SeriesColumn _importantColumn = new()
    {
        SubscriptionId = "",
        ChannelId = "",
        Title = "Important",
        IsImportantColumn = true,
    };
    private HashSet<string> _hiddenVideoIds = LocalStore.Load<HashSet<string>>(HiddenVideosFile) ?? [];
    private HashSet<string> _watchedVideoIds = LocalStore.Load<HashSet<string>>(WatchedVideosFile) ?? [];
    private HashSet<string> _startedVideoIds = LocalStore.Load<HashSet<string>>(StartedVideosFile) ?? [];
    private HashSet<string> _knownVideoIds = LocalStore.Load<HashSet<string>>(KnownVideosFile) ?? [];
    private Dictionary<string, int> _videoPositions = LocalStore.Load<Dictionary<string, int>>(VideoPositionsFile) ?? [];
    private HashSet<string> _importantVideoIds = LocalStore.Load<HashSet<string>>(ImportantVideosFile) ?? [];
    private Dictionary<string, List<string>> _videoOrder = LocalStore.Load<Dictionary<string, List<string>>>(VideoOrderFile) ?? [];

    private Point _dragStart;
    private SeriesColumn? _dragCandidate;
    private Point _videoDragStart;
    private VideoDrag? _videoDragCandidate;
    private VideoDrag? _activeVideoDrag;
    private (VideoItem Video, SeriesColumn Column, int Index, int ImportantIndex)? _removedVideo;
    private string[] _searchTerms = [];
    private readonly HashSet<string> _semanticSearchMatches = [];
    private CancellationTokenSource? _semanticSearchCancellation;
    private readonly List<Task> _pendingSearches = [];
    private bool _closing;
    private bool _searchesDrained;
    private readonly CancellationTokenSource _lifetime = new();
    private Task _syncTask = Task.CompletedTask;
    private SyncSettings _settings = LocalStore.Load<SyncSettings>(SettingsFile) ?? new();
    private readonly SyncSchedule _syncSchedule = new();
    private readonly DispatcherTimer _syncTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private Brush? _idleSyncBackground;
    private readonly string _baseWindowTitle;

    public MainWindow()
    {
        InitializeComponent();
        _baseWindowTitle = $"{Title} | Build #: {BuildInfo.Number}";
        SeriesItems.ItemsSource = new CompositeCollection
        {
            _importantColumn,
            new CollectionContainer { Collection = _series },
        };
        StatusText.Text = "Click Sync to load your subscriptions.";
        _syncSchedule.SetFrequency(_settings.Frequency, DateTime.Now);
        UpdateSyncCountdown(DateTime.Now);
        _syncTimer.Tick += SyncTimer_Tick;
        _syncTimer.Start();
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _searchesDrained) return;
        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        _syncTimer.Stop();
        IsEnabled = false;
        _lifetime.Cancel();
        CancelSemanticSearch();
        try
        {
            await Task.Yield();
            await Task.WhenAll(_pendingSearches);
            await _syncTask;
            _searchesDrained = true;
            Close();
        }
        catch (Exception ex)
        {
            _closing = false;
            IsEnabled = true;
            MessageBox.Show(this, ex.Message, "Could not finish saving search results",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void HelpButton_Click(object sender, RoutedEventArgs e)
    {
        var instructions =
             "\u00A9 Copyright 2026 Jesse Liberty\n\n" +
            "\u2022 Double click on a card (or the details page) to go to the video at last offset viewed\n" +
            "\u2022 Single click on a card to open its details and copy its URL to the clipboard\n" +
            "\u2022 Drag a card to reorder videos within its column\n" +
            "\u2022 Click Collapse or Expand to switch between titles and full cards.\n" +
            "\u2022 Drag a column header to reorder the columns (except first column)\n" +
            "\u2022 Right click on the card to toggle important ( ! ) and add to the important (first) column\n" +
            "\u2022 If chapters are listed, clicking on one will bring you to the video at that offset.\n" +
            "\u2022 If there are new cards in a column they will be marked with an asterisk\n" +
            "\u2022 Clicking unsubscribe eliminates that column and unsubscribes from the channel.\n" +
            "\u2022 Search video titles and summaries using keywords and semantic matching.\n" +
            "\u2022 Click gear for settings\n" +
            "\u2022 Use the gear to set automatic Sync frequency; 1 hour currently runs every 2 minutes for testing.\n" +
            "\u2022 Time To Sync in the title bar counts down to the next automatic Sync.\n" +
            "\u2022 Daily Sync runs at 5 AM while the app is open. Sync flashes red and green until finished.\n" +
            "\u2022 Clicking the X on a card hides it from that column.\n" +
            "\u2022 You can undo the last hide by clicking the undo button.\n" +
            "\u2022 An asterisk indicates a new entry.\n" +
            "\u2022 One check indicates partially read while two checks indicate finished.\n" +
            "\u2022 AI indicates a video having to do with artificial intelligence.\n" +
            "\u2022 Click collapse button to see just the titles\n";
        MessageBox.Show(this, instructions, "YouTube Player", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SettingsWindow(_settings.Frequency, frequency =>
        {
            var settings = new SyncSettings { Frequency = frequency };
            LocalStore.Save(SettingsFile, settings);
            _settings = settings;
            _syncSchedule.SetFrequency(frequency, DateTime.Now);
            UpdateSyncCountdown(DateTime.Now);
        })
        { Owner = this };
        dialog.ShowDialog();
    }

    private async void SyncButton_Click(object sender, RoutedEventArgs e) => await StartSyncAsync();

    private void CollapseButton_Click(object sender, RoutedEventArgs e)
    {
        AreCardsCollapsed = !AreCardsCollapsed;
        CollapseButton.Content = AreCardsCollapsed ? "Expand" : "Collapse";
    }

    private async void SyncTimer_Tick(object? sender, EventArgs e)
    {
        if (_closing) return;
        var now = DateTime.Now;
        if (OwnedWindows.OfType<PlayerWindow>().Any())
        {
            UpdateSyncCountdown(now);
            return;
        }
        var due = _syncSchedule.TryTakeDue(now);
        UpdateSyncCountdown(now);
        if (due)
            await StartSyncAsync();
    }

    private void UpdateSyncCountdown(DateTime now)
    {
        if (_syncSchedule.NextSync is not { } next)
        {
            Title = _baseWindowTitle;
            return;
        }
        var remaining = TimeSpan.FromSeconds(Math.Max(0, Math.Ceiling((next - now).TotalSeconds)));
        Title = $"{_baseWindowTitle} - Time To Sync: {(int)remaining.TotalHours:00}:{remaining.Minutes:00}:{remaining.Seconds:00}";
    }

    private async Task StartSyncAsync()
    {
        if (_closing || !_syncTask.IsCompleted || !SyncButton.IsEnabled) return;
        _syncTask = SyncAsync();
        await _syncTask;
    }

    private void StartSyncIndicator()
    {
        _idleSyncBackground = SyncButton.Background;
        var brush = new SolidColorBrush();
        SyncButton.Background = brush;
        brush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromSeconds(1),
            RepeatBehavior = RepeatBehavior.Forever,
            KeyFrames =
            {
                new DiscreteColorKeyFrame(Colors.Red, KeyTime.FromTimeSpan(TimeSpan.Zero)),
                new DiscreteColorKeyFrame(Colors.Green, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(500)))
            }
        });
    }

    private void StopSyncIndicator()
    {
        if (SyncButton.Background is SolidColorBrush brush)
            brush.BeginAnimation(SolidColorBrush.ColorProperty, null);
        SyncButton.Background = _idleSyncBackground;
    }

    private async Task SyncAsync()
    {
        var token = _lifetime.Token;
        CancelSemanticSearch();
        _semanticSearchMatches.Clear();
        ApplySearchMatches();
        ClearUndo();
        SyncButton.IsEnabled = false;
        StartSyncIndicator();
        var restartSearch = true;
        var classifying = false;
        try
        {
            StatusText.Text = "Signing in and loading subscriptions...";
            _hiddenVideoIds = LocalStore.Load<HashSet<string>>(HiddenVideosFile) ?? [];
            _watchedVideoIds = LocalStore.Load<HashSet<string>>(WatchedVideosFile) ?? [];
            _startedVideoIds = LocalStore.Load<HashSet<string>>(StartedVideosFile) ?? [];
            _knownVideoIds = LocalStore.Load<HashSet<string>>(KnownVideosFile) ?? [];
            _videoPositions = LocalStore.Load<Dictionary<string, int>>(VideoPositionsFile) ?? [];
            _importantVideoIds = LocalStore.Load<HashSet<string>>(ImportantVideosFile) ?? [];
            _videoOrder = LocalStore.Load<Dictionary<string, List<string>>>(VideoOrderFile) ?? [];
            var subscriptions = await _client.GetSubscriptionsAsync(token);
            token.ThrowIfCancellationRequested();

            _series.Clear();
            _importantColumn.Videos.Clear();
            DetailsPane.DataContext = null;
            var savedOrder = (LocalStore.Load<List<string>>(ColumnOrderFile) ?? [])
                .Distinct()
                .Select((channelId, index) => (channelId, index))
                .ToDictionary(x => x.channelId, x => x.index);
            // New subscriptions (not in the saved order) go at the end, still alphabetical.
            foreach (var s in subscriptions.OrderBy(s => savedOrder.GetValueOrDefault(s.ChannelId, int.MaxValue)))
                _series.Add(new SeriesColumn { SubscriptionId = s.SubscriptionId, ChannelId = s.ChannelId, Title = s.Title });

            StatusText.Text = $"Loading videos for {_series.Count} series...";
            var uploads = await _client.GetUploadsPlaylistIdsAsync(_series.Select(c => c.ChannelId), token);

            using var throttle = new SemaphoreSlim(6);
            var loaded = 0;
            await Task.WhenAll(_series.ToList().Select(async column =>
            {
                if (!uploads.TryGetValue(column.ChannelId, out var playlistId)) return;
                await throttle.WaitAsync(token);
                try
                {
                    var loadedVideos = await _client.GetVideosAsync(playlistId, token);
                    token.ThrowIfCancellationRequested();
                    ApplyLoadedVideos(column, loadedVideos);
                }
                finally
                {
                    throttle.Release();
                    StatusText.Text = $"Loaded {++loaded} of {_series.Count} series...";
                }
            }));

            foreach (var column in _series.Append(_importantColumn))
                RestoreVideoOrder(column);

            _knownVideoIds = LocalStore.Union(KnownVideosFile,
                _series.SelectMany(column => column.Videos).Select(video => video.VideoId));
            classifying = true;
            StatusText.Text = "Connecting to the local AI model...";
            var videos = _series.SelectMany(column => column.Videos).DistinctBy(v => v.VideoId).ToArray();
            var completed = await AiVideoClassifier.ClassifyPreferLocalAsync(
                videos.Select(v => new VideoClassificationInput(v.VideoId, v.Title, v.Description)),
                file => LocalStore.Load<Dictionary<string, AiClassification>>(file) ?? [],
                (file, cache) => LocalStore.Save(file, cache),
                (model, results) =>
                {
                    foreach (var video in videos)
                        video.AiProbability = results.TryGetValue(video.VideoId, out var probability) ? probability : null;
                    StatusText.Text = $"{model}: classified {results.Count} of {videos.Length} videos for AI.";
                },
                error =>
                {
                    token.ThrowIfCancellationRequested();
                    var answer = MessageBox.Show(this,
                        $"{error}\n\nUse gpt-5-mini through OpenAI instead? This sends video titles and descriptions " +
                        "to OpenAI and may incur API charges.\n\nYes: use gpt-5-mini for this Sync.\nNo: exit the application.",
                        "Local AI model unavailable", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
                    return Task.FromResult(answer == MessageBoxResult.Yes);
                }, token);
            if (!completed)
            {
                restartSearch = false;
                Close();
                return;
            }
            StatusText.Text = $"Synced {_series.Count} series at {DateTime.Now:t}.";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (_closing) return;
            StatusText.Text = classifying ? "Videos loaded; AI classification failed." : "Sync failed.";
            MessageBox.Show(this, ex.Message, classifying ? "AI classification failed" : "Sync failed",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            StopSyncIndicator();
            SyncButton.IsEnabled = true;
            if (restartSearch) StartSemanticSearch();
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => StartSemanticSearch();

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void ApplyLoadedVideos(SeriesColumn column, IEnumerable<VideoItem> videos)
    {
        if (!_series.Contains(column)) return;
        foreach (var video in videos)
        {
            if (_hiddenVideoIds.Contains(video.VideoId)) continue;
            video.IsSearchMatch = MatchesSearch(video);
            video.WatchLevel = GetWatchLevel(video.VideoId);
            video.IsImportant = _importantVideoIds.Contains(video.VideoId);
            video.IsNew = !_knownVideoIds.Contains(video.VideoId);
            video.PositionSeconds = _videoPositions.GetValueOrDefault(video.VideoId);
            column.Videos.Add(video);
            if (video.IsImportant) _importantColumn.Videos.Add(video);
        }
    }

    private void StartSemanticSearch()
    {
        _searchTerms = SearchBox.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        CancelSemanticSearch();
        _semanticSearchMatches.Clear();
        ApplySearchMatches();
        var query = SearchBox.Text.Trim();
        if (query.Length == 0 || !SyncButton.IsEnabled || _closing) return;

        var cancellation = new CancellationTokenSource();
        _semanticSearchCancellation = cancellation;
        _pendingSearches.RemoveAll(task => task.IsCompletedSuccessfully);
        _pendingSearches.Add(SearchSemanticallyAsync(query, cancellation));
    }

    private bool MatchesSearch(VideoItem video) =>
        _searchTerms.Length == 0 || _semanticSearchMatches.Contains(video.VideoId) ||
        _searchTerms.All(term =>
            video.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            video.Description.Contains(term, StringComparison.OrdinalIgnoreCase));

    private void ApplySearchMatches()
    {
        foreach (var video in _series.SelectMany(column => column.Videos)
                     .Concat(_importantColumn.Videos).Distinct())
            video.IsSearchMatch = MatchesSearch(video);
    }

    private async Task SearchSemanticallyAsync(string query, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        try
        {
            await Task.Delay(350, token);
            var videos = _series.SelectMany(column => column.Videos)
                .DistinctBy(video => video.VideoId)
                .Select(video => new VideoClassificationInput(video.VideoId, video.Title, video.Description))
                .ToArray();
            if (videos.Length == 0) return;
            SearchStatusText.Text = "Semantic search: scoring videos...";
            var completed = await AiVideoClassifier.SearchPreferLocalAsync(
                query, videos,
                file => LocalStore.Load<Dictionary<string, AiClassification>>(file) ?? [],
                (file, cache) => LocalStore.Save(file, cache),
                (model, results) =>
                {
                    if (token.IsCancellationRequested || query != SearchBox.Text.Trim()) return Task.CompletedTask;
                    _semanticSearchMatches.Clear();
                    foreach (var (videoId, probability) in results)
                        if (probability >= AiVideoClassifier.SemanticSearchThreshold)
                            _semanticSearchMatches.Add(videoId);
                    ApplySearchMatches();
                    SearchStatusText.Text = $"{model}: semantic results updated.";
                    return Task.CompletedTask;
                },
                error =>
                {
                    token.ThrowIfCancellationRequested();
                    var answer = MessageBox.Show(this,
                        $"{error}\n\nUse gpt-5-mini through OpenAI for semantic search instead? This sends the search query, " +
                        "video titles, and descriptions to OpenAI and may incur API charges.",
                        "Local AI model unavailable", MessageBoxButton.YesNo, MessageBoxImage.Question);
                    return Task.FromResult(answer == MessageBoxResult.Yes);
                },
                token);
            if (!token.IsCancellationRequested && query == SearchBox.Text.Trim() && !completed)
            {
                _semanticSearchMatches.Clear();
                ApplySearchMatches();
                SearchStatusText.Text = "Semantic search skipped; keyword matches remain.";
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && query == SearchBox.Text.Trim())
            {
                _semanticSearchMatches.Clear();
                ApplySearchMatches();
                SearchStatusText.Text = "Semantic search failed; keyword matches remain.";
            }
            MessageBox.Show(this, ex.Message, "Semantic search failed",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (ReferenceEquals(_semanticSearchCancellation, cancellation))
            {
                _semanticSearchCancellation = null;
            }
            cancellation.Dispose();
        }
    }

    private void CancelSemanticSearch()
    {
        _semanticSearchCancellation?.Cancel();
        _semanticSearchCancellation = null;
        SearchStatusText.Text = "";
    }

    private async void Unsubscribe_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SeriesColumn { IsImportantColumn: false } column } button) return;

        ClearUndo();
        var answer = MessageBox.Show(this, $"Unsubscribe from \"{column.Title}\"?", "Unsubscribe",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        button.IsEnabled = false;
        try
        {
            await _client.UnsubscribeAsync(column.SubscriptionId);
            _series.Remove(column);
            foreach (var video in column.Videos)
                _importantColumn.Videos.Remove(video);
            if (DetailsPane.DataContext is VideoItem selected && column.Videos.Contains(selected))
                DetailsPane.DataContext = null;
            StatusText.Text = $"Unsubscribed from {column.Title}.";
        }
        catch (Exception ex)
        {
            button.IsEnabled = true;
            MessageBox.Show(this, ex.Message, "Unsubscribe failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RemoveVideo_Click(object sender, RoutedEventArgs e)
    {
        // Stop the click from bubbling to the card and starting playback.
        e.Handled = true;
        if (sender is not Button { Tag: VideoItem video }) return;

        ClearUndo();
        var column = _series.FirstOrDefault(c => c.Videos.Contains(video));
        if (column is null) return;

        var index = column.Videos.IndexOf(video);
        var importantIndex = _importantColumn.Videos.IndexOf(video);
        if (!TrySaveState(() => _hiddenVideoIds = LocalStore.SetMembership(HiddenVideosFile, video.VideoId, true))) return;
        column.Videos.RemoveAt(index);
        _importantColumn.Videos.Remove(video);
        if (ReferenceEquals(DetailsPane.DataContext, video))
            DetailsPane.DataContext = null;
        _removedVideo = (video, column, index, importantIndex);
        UndoButton.Visibility = Visibility.Visible;
        StatusText.Text = $"Removed \"{video.Title}\".";
    }

    private void UndoButton_Click(object sender, RoutedEventArgs e)
    {
        if (_removedVideo is not { } removed) return;

        if (!TrySaveState(() => _hiddenVideoIds = LocalStore.SetMembership(HiddenVideosFile, removed.Video.VideoId, false))) return;
        removed.Column.Videos.Insert(Math.Min(removed.Index, removed.Column.Videos.Count), removed.Video);
        if (removed.ImportantIndex >= 0)
            _importantColumn.Videos.Insert(
                Math.Min(removed.ImportantIndex, _importantColumn.Videos.Count), removed.Video);
        ClearUndo();
        StatusText.Text = $"Restored \"{removed.Video.Title}\".";
    }

    private void ClearUndo()
    {
        _removedVideo = null;
        UndoButton.Visibility = Visibility.Collapsed;
    }

    private void ColumnHeader_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Don't start a drag when the press is on the Unsubscribe button.
        _dragCandidate = IsInsideButton(e.OriginalSource as DependencyObject)
            ? null
            : (sender as FrameworkElement)?.DataContext as SeriesColumn;
        if (_dragCandidate?.IsImportantColumn == true)
            _dragCandidate = null;
        _dragStart = e.GetPosition(this);
    }

    private void ColumnHeader_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragCandidate is null || e.LeftButton != MouseButtonState.Pressed) return;

        var delta = e.GetPosition(this) - _dragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        var column = _dragCandidate;
        _dragCandidate = null;
        ClearUndo();
        DragDrop.DoDragDrop((DependencyObject)sender, column, DragDropEffects.Move);
    }

    private void Column_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(VideoDragDataFormat, false))
        {
            e.Effects = _activeVideoDrag is { } videoDrag &&
                (sender as FrameworkElement)?.DataContext is SeriesColumn target && target == videoDrag.Column
                ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
            return;
        }

        e.Effects = e.Data.GetDataPresent(typeof(SeriesColumn)) &&
            (sender as FrameworkElement)?.DataContext is SeriesColumn { IsImportantColumn: false }
            ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void Column_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(typeof(SeriesColumn)) is not SeriesColumn source ||
            (sender as FrameworkElement)?.DataContext is not SeriesColumn target ||
            source == target || source.IsImportantColumn || target.IsImportantColumn) return;

        var oldIndex = _series.IndexOf(source);
        var newIndex = _series.IndexOf(target);
        _series.Move(oldIndex, newIndex);
        if (!TrySaveState(() => LocalStore.Save(ColumnOrderFile, _series.Select(c => c.ChannelId).ToList())))
        {
            _series.Move(newIndex, oldIndex);
            return;
        }
        StatusText.Text = $"Moved {source.Title}.";
    }

    private static bool IsInsideButton(DependencyObject? element, ButtonBase? boundary = null)
    {
        while (element is not null && element != boundary)
        {
            if (element is ButtonBase) return true;
            element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
        }
        return false;
    }

    private void Video_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Button { Tag: VideoItem video }) return;

        e.Handled = true;
        ToggleImportance(video);
    }

    private void ToggleImportance(VideoItem video)
    {
        ClearUndo();
        if (!TrySaveState(() => _importantVideoIds =
                LocalStore.SetMembership(ImportantVideosFile, video.VideoId, !video.IsImportant))) return;
        video.IsImportant = !video.IsImportant;
        if (video.IsImportant)
        {
            _importantVideoIds.Add(video.VideoId);
            _importantColumn.Videos.Add(video);
        }
        else
        {
            _importantVideoIds.Remove(video.VideoId);
            _importantColumn.Videos.Remove(video);
        }
    }

    private void Video_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: VideoItem video }) return;

        ClearUndo();
        DetailsPane.DataContext = video;
        CopyVideoUrl(video.VideoUrl);
    }

    private void VideoUrl_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }

    private void CardVideoUrl_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        CopyVideoUrl(e.Uri.AbsoluteUri);
        e.Handled = true;
    }

    private void CopyVideoUrl(string url)
    {
        try
        {
            Clipboard.SetText(url);
            StatusText.Text = "Copied video URL to clipboard.";
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            StatusText.Text = $"Could not copy video URL: {ex.Message}";
        }
    }

    private void Video_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Button { Tag: VideoItem video } card) return;

        var column = FindColumn(card);
        _videoDragCandidate = column is null || IsInsideButton(e.OriginalSource as DependencyObject, card)
            ? null
            : new VideoDrag(column, video);
        _videoDragStart = e.GetPosition(this);
    }

    private void Video_MouseMove(object sender, MouseEventArgs e)
    {
        if (_videoDragCandidate is not { } candidate || e.LeftButton != MouseButtonState.Pressed ||
            sender is not Button { IsMouseCaptured: true } card || card.Tag != candidate.Video) return;

        var delta = e.GetPosition(this) - _videoDragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        _videoDragCandidate = null;
        ClearUndo();
        _activeVideoDrag = candidate;
        var dragData = new DataObject(VideoDragDataFormat, candidate.Video.VideoId, false);
        try
        {
            DragDrop.DoDragDrop((DependencyObject)sender, dragData, DragDropEffects.Move);
        }
        finally
        {
            _activeVideoDrag = null;
        }
    }

    private void Video_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(VideoDragDataFormat, false)) return;

        var targetColumn = sender is Button card ? FindColumn(card) : null;
        e.Effects = _activeVideoDrag is { } source && targetColumn == source.Column
            ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void Video_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(VideoDragDataFormat, false) is not string videoId ||
            _activeVideoDrag is not { } source || source.Video.VideoId != videoId ||
            sender is not Button { Tag: VideoItem targetVideo } targetCard ||
            FindColumn(targetCard) is not { } column || column != source.Column) return;

        var oldIndex = column.Videos.IndexOf(source.Video);
        var newIndex = column.Videos.IndexOf(targetVideo);
        if (oldIndex < 0 || newIndex < 0 || oldIndex == newIndex) return;

        column.Videos.Move(oldIndex, newIndex);
        if (!TrySaveState(() => SaveVideoOrder(column)))
        {
            column.Videos.Move(newIndex, oldIndex);
            return;
        }
        StatusText.Text = $"Moved \"{source.Video.Title}\".";
        e.Handled = true;
    }

    private static SeriesColumn? FindColumn(DependencyObject element)
    {
        while (element is not null)
        {
            if (element is ItemsControl { DataContext: SeriesColumn column })
                return column;
            element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
        }
        return null;
    }

    private void RestoreVideoOrder(SeriesColumn column)
    {
        var order = _videoOrder.GetValueOrDefault(GetVideoOrderKey(column)) ?? [];
        var positions = order.Distinct()
            .Select((videoId, index) => (videoId, index))
            .ToDictionary(item => item.videoId, item => item.index);
        var orderedVideos = column.Videos
            .OrderBy(video => positions.GetValueOrDefault(video.VideoId, int.MaxValue))
            .ToList();

        column.Videos.Clear();
        foreach (var video in orderedVideos)
            column.Videos.Add(video);
    }

    private void SaveVideoOrder(SeriesColumn column)
    {
        _videoOrder = LocalStore.SetValue(VideoOrderFile, GetVideoOrderKey(column),
            column.Videos.Select(video => video.VideoId).ToList());
    }

    private static string GetVideoOrderKey(SeriesColumn column) =>
        column.IsImportantColumn ? ImportantColumnOrderKey : column.ChannelId;

    private sealed record VideoDrag(SeriesColumn Column, VideoItem Video);

    private void Video_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left ||
            sender is not Button { Tag: VideoItem video } button ||
            IsInsideButton(e.OriginalSource as DependencyObject, button)) return;

        e.Handled = true;
        DetailsPane.DataContext = video;
        PlayVideo(video, video.PositionSeconds);
    }

    private void Details_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (DetailsPane.DataContext is not VideoItem video) return;

        e.Handled = true;
        ToggleImportance(video);
    }

    private void Details_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (DetailsPane.DataContext is not VideoItem video ||
            IsInsideButton(e.OriginalSource as DependencyObject)) return;

        ClearUndo();
        if (e.ClickCount != 2) return;

        e.Handled = true;
        PlayVideo(video, video.PositionSeconds);
    }

    private void Chapter_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { DataContext: VideoChapter chapter } ||
            DetailsPane.DataContext is not VideoItem video) return;

        PlayVideo(video, chapter.OffsetSeconds);
    }

    private void PlayVideo(VideoItem video, int startPositionSeconds)
    {
        ClearUndo();
        video.IsNew = false;

        // Modal: control returns here when the video ends or the player is closed.
        var player = new PlayerWindow(video.VideoId, video.Title, startPositionSeconds) { Owner = this };
        player.ShowDialog();

        TrySaveState(() =>
        {
            if (player.WatchLevel >= WatchLevel.Started)
                _startedVideoIds = LocalStore.SetMembership(StartedVideosFile, video.VideoId, true);
            if (player.WatchLevel == WatchLevel.Watched)
                _watchedVideoIds = LocalStore.SetMembership(WatchedVideosFile, video.VideoId, true);
            if (player.PositionSeconds is int positionSeconds)
            {
                _videoPositions = LocalStore.SetValue(VideoPositionsFile, video.VideoId, positionSeconds);
                video.PositionSeconds = positionSeconds;
            }
        });
        video.WatchLevel = GetWatchLevel(video.VideoId);
        Activate();
    }

    private bool TrySaveState(Action save)
    {
        try
        {
            save();
            return true;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException or TimeoutException)
        {
            StatusText.Text = $"Could not save changes: {ex.Message}";
            MessageBox.Show(this, StatusText.Text, "Save failed", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private WatchLevel GetWatchLevel(string videoId) =>
        _watchedVideoIds.Contains(videoId) ? WatchLevel.Watched
        : _startedVideoIds.Contains(videoId) ? WatchLevel.Started
        : WatchLevel.None;
}