using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Muqi.Application;
using Muqi.Domain;
using Muqi.Infrastructure;
using Muqi.Ui;

namespace Muqi.Desktop;

public partial class MainWindow : Window
{
    private const int PageSize = 48;
    private readonly LibraryStore store;
    private readonly TmdbClient tmdb;
    private readonly ArtworkCache artwork = new();
    private readonly RottenRatingsClient rottenRatings;
    private readonly CancellationTokenSource lifetime = new();
    private readonly EpisodePreviews episodePreviews;
    private readonly SemaphoreSlim scanWorkers = new(4);
    private readonly Dictionary<string, ScanTask> tasks = [];
    private readonly DispatcherTimer queryTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private readonly DispatcherTimer scanTimer = new() { Interval = TimeSpan.FromHours(6) };
    private UserSettings settings;
    private readonly Appearance appearance;
    private ChildHost? playerHost;
    private Task playbackTask = Task.CompletedTask;
    private CancellationTokenSource? playbackPreparation;
    private CancellationTokenSource? detailStop;
    private CancellationTokenSource? seasonStop;
    private (int Provider, int Season)? seasonTarget;
    private Task seasonLoad = Task.CompletedTask;
    private CancellationTokenSource? ratingsLookup;
    private CancellationTokenSource? downloadStop;
    private Task downloadTask = Task.CompletedTask;
    private bool switching, previewPlayback, exiting, closed;
    private bool? usePosters;
    private int galleryPage, pageCount = 1;
    private string? seriesAnchor;
    private string? seriesKey;
    private int? selectedSeason;
    private int seriesGalleryPage;
    private bool changingSeasons;
    private bool? detailCompact;

    public MainWindow(LibraryStore store)
    {
        this.store = store;
        tmdb = new TmdbClient(
            () => Dispatcher.Invoke(store.TmdbRetryAfter),
            until => Dispatcher.Invoke(() => store.DeferTmdb(until)));
        rottenRatings = new RottenRatingsClient(store.DatabaseDirectory);
        episodePreviews = new EpisodePreviews(store.DatabaseDirectory, lifetime.Token);
        settings = UserSettings.Read(out bool recovered);
        appearance = new Appearance(System.Windows.Application.Current.Resources, Dispatcher, settings.Theme);
        InitializeComponent();
        WindowFrame.Install(this, (UIElement)Content);
        Closed += (_, _) => appearance.Dispose();
        if (recovered) SetStatus("设置文件无法读取，已使用默认值。");
        queryTimer.Tick += (_, _) => { queryTimer.Stop(); galleryPage = 0; Refresh(); };
        scanTimer.Tick += (_, _) => ScanAll();
        Navigation.SelectedIndex = 0;
        SizeChanged += (_, _) => ApplyDetailLayout();
        Loaded += (_, _) => { ApplyDetailLayout(); scanTimer.Start(); ScanAll(); };
    }

    private string Page => (Navigation.SelectedItem as ListBoxItem)?.Tag as string ?? "首页";
    private MediaRow? Selected => MediaList.SelectedItem as MediaRow;
    private static bool IsManagementPage(string page) => page is "媒体源" or "任务" or "设置" or "已排除";

    private void NavigationChanged(object sender, SelectionChangedEventArgs e)
    {
        seriesAnchor = null;
        seriesKey = null;
        selectedSeason = null;
        galleryPage = 0;
        Refresh();
        RefreshRottenRatings(Selected);
    }
    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (ClearSearch != null)
            ClearSearch.Visibility = string.IsNullOrEmpty(Search.Text) ? Visibility.Collapsed : Visibility.Visible;
        queryTimer.Stop();
        queryTimer.Start();
    }

    private void ClearSearchClicked(object sender, RoutedEventArgs e)
    {
        Search.Clear();
        Search.Focus();
    }

    private void RefreshClicked(object sender, RoutedEventArgs e)
    {
        galleryPage = 0;
        Refresh();
        RefreshSeasonDetails(Selected, force: true);
    }

    private void WindowKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && marqueeActive)
        {
            CancelMediaMarquee();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && seriesAnchor != null)
        {
            ShowSeriesGallery();
            e.Handled = true;
            return;
        }
        if (e.Key != Key.F || Keyboard.Modifiers != ModifierKeys.Control) return;
        if (seriesAnchor != null) ShowSeriesGallery();
        if (!Search.IsVisible) Navigation.SelectedIndex = 0;
        Search.Focus();
        Search.SelectAll();
        e.Handled = true;
    }

    private void Refresh()
    {
        if (exiting || Caption == null) return;
        string page = Page;
        Heading.Text = page;
        bool manage = IsManagementPage(page);
        Search.IsEnabled = !manage;
        SearchPanel.Visibility = manage ? Visibility.Collapsed : Visibility.Visible;
        LibraryPane.Visibility = manage ? Visibility.Collapsed : Visibility.Visible;
        ManagementPane.Visibility = manage ? Visibility.Visible : Visibility.Collapsed;
        EmptyHome.Visibility = Visibility.Collapsed;
        SourceShortcuts.Visibility = Visibility.Visible;
        if (manage)
        {
            gallerySelectionScope = null;
            RefreshSeasonDetails(null);
            episodePreviews.Suspend(true);
            LayoutButton.Visibility = Visibility.Collapsed;
            ShowManagement(page);
            return;
        }
        RefreshLibrary();
    }

    private void RefreshLibrary()
    {
        string page = Page;
        string? previous = Selected?.Asset.Id;
        string? previousSeries = Selected?.Series?.Key;
        string query = Search.Text.Trim();
        var sources = store.Sources().ToDictionary(x => x.Id);
        bool home = page == "首页" && query.Length == 0;
        bool seriesPage = page == "剧集";
        var key = seriesPage && seriesAnchor != null ? store.SeriesKey(seriesAnchor) ?? seriesKey : null;
        var seasons = key == null ? [] : store.Seasons(key);
        bool episodePage = seasons.Count > 0;
        seriesKey = episodePage ? key : null;
        if (!episodePage) seriesAnchor = null;
        episodePreviews.Suspend(!seriesPage || previewPlayback);
        int count, current;
        List<MediaRow> displayed;
        if (episodePage && key != null)
        {
            if (!selectedSeason.HasValue || !seasons.Contains(selectedSeason.Value)) selectedSeason = seasons[0];
            SetSeasons(seasons);
            var (assets, total, index) = store.BrowseEpisodes(key, selectedSeason.Value, galleryPage, PageSize);
            (count, current) = (total, index);
            displayed = assets.Select(asset =>
            {
                var source = sources[asset.SourceId];
                return new MediaRow(asset, source, Preview: new EpisodePreview(episodePreviews, source, asset, settings.NativeLibrary));
            }).ToList();
        }
        else if (seriesPage)
        {
            var (covers, total, index) = store.BrowseSeries(query, galleryPage, PageSize);
            (count, current) = (total, index);
            displayed = covers.Select(cover =>
            {
                var source = sources[cover.Asset.SourceId];
                var fallback = new EpisodePreview(episodePreviews, source, cover.Asset, settings.NativeLibrary);
                return new MediaRow(cover.Asset, source, Series: cover, Preview: fallback);
            }).ToList();
        }
        else
        {
            var (assets, total, index) = store.Browse(query, home ? "首页推荐" : page, galleryPage, PageSize);
            (count, current) = (total, index);
            displayed = assets.Select(asset => new MediaRow(asset, sources[asset.SourceId],
                page == "继续观看" || home && asset.ResumeSuggested)).ToList();
        }
        if (!episodePage) SetSeasons([]);
        SearchPanel.Visibility = episodePage ? Visibility.Collapsed : Visibility.Visible;
        bool posters = seriesPage || (usePosters ?? page is not ("文件" or "待确认"));
        var itemTemplate = (DataTemplate)FindResource(episodePage ? "EpisodeTile" : posters ? "PosterTile" : "FileRow");
        var layout = (ItemsPanelTemplate)FindResource(posters ? "PosterLayout" : "FileLayout");
        MediaList.ItemTemplate = itemTemplate;
        MediaList.ItemsPanel = layout;
        ScrollViewer.SetCanContentScroll(MediaList, !posters);
        pageCount = Math.Max(1, (count + PageSize - 1) / PageSize);
        galleryPage = current;
        var view = new ListCollectionView(displayed);
        if (query.Length == 0 && page == "首页")
            view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(MediaRow.HomeSection)));
        var scope = (page, query, seriesKey, selectedSeason, current);
        var selectedKeys = gallerySelectionScope == scope
            ? MediaList.SelectedItems.OfType<MediaRow>().Select(MediaSelectionKey).ToHashSet() : [];
        gallerySelectionScope = scope;
        ResetMediaMarquee(refreshSelection: false);
        rebuildingGallery = true;
        MediaList.SelectionMode = SupportsBatch(page) ? SelectionMode.Extended : SelectionMode.Single;
        MediaList.ItemsSource = view;
        MediaList.SelectedItem = displayed.FirstOrDefault(row => previousSeries != null && row.Series?.Key == previousSeries)
            ?? displayed.FirstOrDefault(row => row.Asset.Id == previous) ?? displayed.FirstOrDefault();
        if (selectedKeys.Count > 0 && SupportsBatch(page))
        {
            var restored = displayed.Where(row => selectedKeys.Contains(MediaSelectionKey(row))).ToArray();
            if (restored.Length > 0) ApplyMediaSelection(restored);
        }
        rebuildingGallery = false;
        RefreshAssetSelection();
        bool emptyHome = home && count == 0;
        EmptyHome.Visibility = emptyHome ? Visibility.Visible : Visibility.Collapsed;
        LibraryPane.Visibility = emptyHome ? Visibility.Collapsed : Visibility.Visible;
        GalleryToolbar.Visibility = count == 0 && !episodePage ? Visibility.Collapsed : Visibility.Visible;
        SourceShortcuts.Visibility = emptyHome ? Visibility.Collapsed : Visibility.Visible;
        LayoutButton.Content = posters ? "列表视图" : "海报视图";
        LayoutButton.Visibility = seriesPage ? Visibility.Collapsed : Visibility.Visible;
        SeriesNavigation.Visibility = episodePage ? Visibility.Visible : Visibility.Collapsed;
        Icons.SetName(LayoutButton, posters ? "list" : "layout-grid");
        GalleryTitle.Text = episodePage ? "分集" : query.Length > 0 ? "搜索结果" : "";
        PageSummary.Text = pageCount > 1 ? $"{galleryPage + 1} / {pageCount}" : "";
        PrevButton.Visibility = NextButton.Visibility = pageCount > 1 ? Visibility.Visible : Visibility.Collapsed;
        PrevButton.IsEnabled = galleryPage > 0;
        NextButton.IsEnabled = galleryPage + 1 < pageCount;
        Caption.Text = count == 0 ? emptyHome ? "媒体库为空" : "没有符合条件的视频。"
            : seriesPage && !episodePage ? $"{count:N0} 部剧集" : $"{count:N0} 个{(home ? "条目" : "视频")}";
    }

    private void ToggleLayout(object sender, RoutedEventArgs e)
    {
        usePosters = !(usePosters ?? Page is not ("文件" or "待确认"));
        RefreshLibrary();
    }

    private void PreviousPage(object sender, RoutedEventArgs e) { if (galleryPage > 0) { galleryPage--; RefreshLibrary(); } }
    private void NextPage(object sender, RoutedEventArgs e) { if (galleryPage + 1 < pageCount) { galleryPage++; RefreshLibrary(); } }

    private void ShowEpisodes(object sender, RoutedEventArgs e)
    {
        if (Selected is { } row) OpenSeries(row);
    }

    private void OpenSeries(MediaRow row)
    {
        if (row.Asset.Parsed.Kind != LibraryKind.Tv || row.Asset.ProviderId == null ||
            store.SeriesKey(row.Asset.Id) is not { } key) return;
        seriesGalleryPage = Page == "剧集" ? galleryPage : 0;
        Navigation.SelectedItem = Navigation.Items.OfType<ListBoxItem>().First(item => Equals(item.Tag, "剧集"));
        seriesAnchor = row.Asset.Id;
        seriesKey = key;
        selectedSeason = row.Series != null ? store.Seasons(key).FirstOrDefault() : row.Asset.Parsed.Season ?? -1;
        galleryPage = 0;
        Refresh();
    }

    private void BackToSeries(object sender, RoutedEventArgs e) => ShowSeriesGallery();

    private void ShowSeriesGallery()
    {
        var key = seriesKey;
        seriesAnchor = null;
        seriesKey = null;
        selectedSeason = null;
        galleryPage = seriesGalleryPage;
        Refresh();
        if (key != null && MediaList.ItemsSource is ListCollectionView view)
            MediaList.SelectedItem = view.Cast<MediaRow>().FirstOrDefault(row => row.Series?.Key == key) ?? Selected;
    }

    private void SetSeasons(List<int> values)
    {
        changingSeasons = true;
        try
        {
            if (SeasonPicker.ItemsSource is not SeasonOption[] entries || !entries.Select(x => x.Number).SequenceEqual(values))
                SeasonPicker.ItemsSource = values.Select(number => new SeasonOption(number)).ToArray();
            SeasonPicker.SelectedValue = selectedSeason;
        }
        finally { changingSeasons = false; }
    }

    private void SeasonChanged(object sender, SelectionChangedEventArgs e)
    {
        if (changingSeasons || seriesAnchor == null || SeasonPicker.SelectedItem is not SeasonOption option) return;
        selectedSeason = option.Number;
        galleryPage = 0;
        RefreshLibrary();
    }

    private sealed record SeasonOption(int Number)
    {
        public string Label => Number switch { 0 => "特别篇", < 0 => "未分季", _ => $"第 {Number} 季" };
        public override string ToString() => Label;
    }

    private void AssetSelection(object sender, SelectionChangedEventArgs e)
    {
        if (rebuildingGallery) return;
        if (marqueeStart.HasValue) selectionDeferred = true;
        else RefreshAssetSelection();
    }

    private async void RefreshAssetSelection()
    {
        detailStop?.Cancel();
        UpdateBatchCommands();
        var row = Selected;
        Describe(row);
        RefreshSeasonDetails(row);
        RefreshRottenRatings(row);
        if (exiting || row == null || row.Asset.Missing || row.Asset.Placeholder ||
            row.Source.Kind == SourceKind.WebDav || store.SidecarChecked(row.Asset)) return;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        detailStop = stop;
        stop.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await Task.Delay(350, stop.Token);
            await using var host = await ChildHost.StartAsync("SourceHost", stop.Token);
            await host.Channel.SendAsync("source", new SourceRequest(row.Source, "sidecar", row.Asset), stop.Token);
            var frame = await host.Channel.ReadAsync(stop.Token);
            if (frame.Type != "sidecar" || exiting || stop.IsCancellationRequested) return;
            var fields = HostChannel.Payload<Dictionary<string, string>>(frame);
            store.AttachSidecar(row.Asset, fields.GetValueOrDefault("title"), fields.GetValueOrDefault("plot"));
            if (fields.Count > 0 && Selected?.Asset.Id == row.Asset.Id) RefreshLibrary();
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or Win32Exception) { }
        finally { if (ReferenceEquals(detailStop, stop)) detailStop = null; }
    }

    private (int Provider, int Season)? SeasonIdentity(MediaRow? row) =>
        Page == "剧集" && seriesAnchor != null && row != null && selectedSeason is int season && season >= 0 &&
        row.Asset.Parsed.Season == season && seriesKey is { } key && key.StartsWith("tv:", StringComparison.Ordinal) &&
        int.TryParse(key.AsSpan(3), out int provider) && provider > 0 ? (provider, season) : null;

    private void RefreshSeasonDetails(MediaRow? row, bool force = false)
    {
        var target = row?.Source.MetadataEnabled == true ? SeasonIdentity(row) : null;
        if (!force && target == seasonTarget) return;
        seasonTarget = target;
        seasonStop?.Cancel();
        if (exiting || target is not { } key) return;
        seasonStop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        seasonLoad = LoadSeasonAsync(seasonLoad, key, force, seasonStop);
    }

    private async Task LoadSeasonAsync(Task previous, (int Provider, int Season) key, bool force, CancellationTokenSource stop)
    {
        using (stop)
        {
            var ct = stop.Token;
            try
            {
                await previous;
                await Task.Delay(250, ct);
                var cached = store.GetSeason(key.Provider, key.Season);
                var details = cached?.Details;
                if (force || cached == null || DateTimeOffset.UtcNow - cached.Fetched >= TimeSpan.FromDays(details == null ? 1 : 30))
                {
                    var updated = await tmdb.SeasonDetailAsync(key.Provider, key.Season, ct, force);
                    ct.ThrowIfCancellationRequested();
                    if (updated != null && updated.PosterPath == details?.PosterPath)
                        updated = updated with { PosterKey = details?.PosterKey };
                    details = updated;
                    store.SaveSeason(key.Provider, key.Season, details);
                    ShowIfCurrent();
                }
                if (details?.PosterPath is { } path && !HasCachedPoster(details))
                {
                    var poster = await tmdb.FetchSeasonPosterAsync(path, artwork, ct);
                    ct.ThrowIfCancellationRequested();
                    if (poster == null) return;
                    store.SaveSeasonPoster(key.Provider, key.Season, path, poster);
                    details = details with { PosterKey = poster };
                    ShowIfCurrent();
                }

                void ShowIfCurrent()
                {
                    if (!exiting && Selected is { } current && SeasonIdentity(current) == key)
                        RenderOverview(current, details);
                }
            }
            catch (Exception error) when (error is IOException or System.Text.Json.JsonException or OperationCanceledException) { }
            finally { if (ReferenceEquals(seasonStop, stop)) seasonStop = null; }
        }
    }

    private void RefreshRottenRatings(MediaRow? row)
    {
        ratingsLookup?.Cancel();
        _ = LoadRottenRatingsAsync(row);
    }

    private async Task LoadRottenRatingsAsync(MediaRow? row)
    {
        ShowRottenRatings(null, false);
        if (exiting || !settings.ShowRottenRatings || row is not { Source.MetadataEnabled: true } ||
            IsManagementPage(Page) ||
            (row.Asset.Details?.Year ?? row.Asset.Parsed.Year) is not int year) return;
        var asset = row.Asset;
        string title = asset.Details?.OriginalTitle is { Length: > 0 } original ? original : asset.Parsed.Title;
        bool series = asset.Parsed.Kind == LibraryKind.Tv;
        ShowRottenRatings(rottenRatings.Cached(title, year, asset.Parsed.Kind), series);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        ratingsLookup = stop;
        try
        {
            await Task.Delay(400, stop.Token);
            var ratings = await rottenRatings.FetchAsync(title, year, asset.Parsed.Kind, stop.Token);
            if (!stop.IsCancellationRequested && Selected?.Asset.Id == asset.Id) ShowRottenRatings(ratings, series);
        }
        catch (OperationCanceledException) { }
        finally { if (ReferenceEquals(ratingsLookup, stop)) ratingsLookup = null; }
    }

    private void ShowRottenRatings(RottenRatings? ratings, bool series)
    {
        CriticsChip.Visibility = ratings?.Critics != null ? Visibility.Visible : Visibility.Collapsed;
        AudienceChip.Visibility = ratings?.Audience != null ? Visibility.Visible : Visibility.Collapsed;
        CriticsRating.Text = ratings?.Critics is int critics ? $"新鲜度 {critics}%" : "";
        AudienceRating.Text = ratings?.Audience is int audience ? $"爆米花 {audience}%" : "";
        string scope = series ? "烂番茄 · 整部剧集" : "烂番茄 · 电影";
        CriticsChip.ToolTip = $"{scope} · Tomatometer 影评人评分";
        AudienceChip.ToolTip = $"{scope} · Popcornmeter 观众评分";
        System.Windows.Automation.AutomationProperties.SetName(CriticsRating, $"{scope} · {CriticsRating.Text}");
        System.Windows.Automation.AutomationProperties.SetName(AudienceRating, $"{scope} · {AudienceRating.Text}");
    }
    private void ApplyDetailLayout()
    {
        // Below roughly 1200 DIP the hero folds the secondary commands into icon buttons so the
        // overview keeps three readable lines instead of pushing them into a second row.
        bool compact = ActualWidth < 1200;
        if (compact == detailCompact) return;
        detailCompact = compact;
        foreach (var button in new[] { RestartButton, EpisodesButton, DownloadButton, CorrectButton, WatchButton })
        {
            if (button is null) continue;
            if (button.Content is string label) button.ToolTip = label;
            Icons.SetOnly(button, compact);
        }
    }

    private void Describe(MediaRow? row)
    {
        DetailPanel.Visibility = row == null ? Visibility.Collapsed : Visibility.Visible;
        var details = row?.Asset.Details;
        HeroBackdrop.CacheKey = details?.BackdropKey;
        HeroBackdrop.Episode = row?.Preview;
        if (row == null) return;

        DetailTitle.Text = row.Title;
        var seasonDetails = SeasonIdentity(row) is { } key ? store.GetSeason(key.Provider, key.Season)?.Details : null;
        RenderOverview(row, seasonDetails);
        bool seriesCover = row.Series != null;
        bool numberedEpisode = !seriesCover && row.Asset.Parsed.Kind == LibraryKind.Tv && row.Asset.Parsed.Episodes.Length > 0;
        DetailEpisode.Visibility = numberedEpisode ? Visibility.Visible : Visibility.Collapsed;
        if (numberedEpisode)
        {
            var heading = row.Asset.Parsed.Season is int season ? $"{new SeasonOption(season).Label} · {row.EpisodeNumber}" : row.EpisodeNumber;
            DetailEpisode.Text = row.EpisodeTitle == row.EpisodeNumber ? heading : $"{heading} · {row.EpisodeTitle}";
        }
        RestartButton.Visibility = WatchButton.Visibility = seriesCover ? Visibility.Collapsed : Visibility.Visible;
        EpisodesButton.Visibility = row.Asset.Parsed.Kind == LibraryKind.Tv && row.Asset.ProviderId != null && Page != "剧集"
            ? Visibility.Visible : Visibility.Collapsed;
        bool hasRating = details?.Rating is >= 0 and <= 10 && details.Votes is > 0;
        DetailRatingChip.Visibility = hasRating ? Visibility.Visible : Visibility.Collapsed;
        DetailRating.Text = hasRating ? $"TMDB {details!.Rating:0.0} / 10" : "";
        DetailRatingChip.ToolTip = row.Asset.Parsed.Kind == LibraryKind.Tv ? "TMDB 剧集评分" : "TMDB 电影评分";
        var facts = new List<string>();
        if (!numberedEpisode && DateOnly.TryParseExact(details?.ReleaseDate, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var release)) facts.Add($"{release:yyyy年M月d日}");
        else if ((details?.Year ?? row.Asset.Parsed.Year) is int year)
            facts.Add(numberedEpisode && details?.Year != null ? $"{year} 年首播" : year.ToString());
        if (details?.RuntimeMinutes is > 0)
            facts.Add(row.Asset.Parsed.Kind == LibraryKind.Tv ? $"每集约 {details.RuntimeMinutes} 分钟" : $"{details.RuntimeMinutes} 分钟");
        if (row.Series is { } series) facts.Add($"{series.FileCount} 个视频");
        else if (row.Asset.Parsed.Quality is { } quality) facts.Add(quality);
        if (details?.Genres is { Length: > 0 } genres) facts.Add(string.Join(" / ", genres));
        if (row.Asset.Missing || row.Source.Health == "Offline") facts.Add("不可用");
        else if (row.Asset.Placeholder) facts.Add("云盘占位");
        if (!seriesCover && row.Asset.ProviderId == null) facts.Add("待确认");
        DetailMeta.Text = string.Join("  ·  ", facts);
        var credits = new List<string>();
        if (details?.OriginalTitle is { Length: > 0 } original && original != row.Title) credits.Add(original);
        if (details?.Director is { Length: > 0 } director) credits.Add($"导演 / 创作者  {director}");
        if (details?.Cast is { Length: > 0 } cast) credits.Add($"主演  {string.Join("、", cast.Take(5))}");
        DetailCredits.Text = string.Join("   ·   ", credits);
        DetailCredits.Visibility = credits.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        DetailDescription.ScrollToTop();
        DownloadButton.Visibility = !seriesCover && row.Source.Kind == SourceKind.WebDav ? Visibility.Visible : Visibility.Collapsed;
        if (seriesCover)
        {
            PlayButton.Content = "查看分集";
            Icons.SetName(PlayButton, "list-video");
            return;
        }
        Icons.SetName(PlayButton, "play");
        var progress = store.GetProgress(row.Asset);
        PlayButton.Content = progress is { Resume: > 0 }
            ? $"继续 {TimeSpan.FromMilliseconds(progress.Position):hh\\:mm\\:ss}" : "播放";
        WatchButton.Content = progress?.Watched == true ? "标为未看" : "标为已看";
        WatchButton.ToolTip = WatchButton.Content;
        Icons.SetName(WatchButton, progress?.Watched == true ? "eye-off" : "eye");
    }

    private static bool HasCachedPoster(SeasonDetails? details) => File.Exists(ArtworkCache.LocalPath(details?.PosterKey));

    private void RenderOverview(MediaRow row, SeasonDetails? season)
    {
        string? overview = row.Asset.Overview;
        if (season?.Overview is { } summary)
            overview = row.Asset.HasLocalOverview && !string.IsNullOrWhiteSpace(overview) && overview != summary
                ? $"{overview}\n\n本季简介\n{summary}" : summary;
        DetailOverview.Text = string.IsNullOrWhiteSpace(overview) ? row.Asset.Name : overview;
        HeroPoster.CacheKey = HasCachedPoster(season) ? season!.PosterKey : row.Asset.Details?.PosterKey;
        HeroPosterFrame.Visibility = HeroPoster.CacheKey == null ? Visibility.Collapsed : Visibility.Visible;
        DetailPanel.Height = row.Asset.Details == null && HeroPoster.CacheKey == null && string.IsNullOrWhiteSpace(overview) ? 232 : 288;
    }

    private void ShowManagement(string page)
    {
        Management.Children.Clear();
        if (page == "设置") { ShowSettings(); return; }
        if (page == "已排除")
        {
            Caption.Text = "查看手动排除和扫描规则，以及对应的恢复方法。";
            var files = store.ExcludedFiles();
            var rules = store.ScanExclusions();
            if (files.Count == 0 && rules.Count == 0) Management.Children.Add(Note("还没有排除的视频。"));
            foreach (var file in files)
            {
                string path = DisplayPath(file.Kind, file.Path);
                var card = Card(Path.GetFileName(path), $"{(file.SourceName == "@direct" ? "本地文件" : file.SourceName)} · {path}", "eye-off");
                ActionButton(card, "恢复到媒体库", () => RestoreFile(file), "rotate-ccw");
            }
            var sources = store.Sources().ToDictionary(source => source.Id);
            foreach (var rule in rules)
            {
                string path = rule.Path.Length == 0 ? "媒体源根目录" : DisplayPath(rule.Kind, rule.Path);
                var card = Card(path, $"{rule.SourceName} · {rule.Reason}", "eye-off");
                if (rule.Reason == ".nomedia")
                    card.Children.Add(Note("移除媒体目录里的 .nomedia 文件后重新扫描。"));
                else if (rule.Directory && sources.TryGetValue(rule.SourceId, out var source))
                    ActionButton(card, "纳入此目录并重扫", () => IncludeScanDirectory(source, rule.Path), "rotate-ccw").IsEnabled = !Active(source.Id);
                else if (sources.TryGetValue(rule.SourceId, out source))
                    ActionButton(card, "调整媒体源扫描设置", () => ConfigureSource(source), "settings-2").IsEnabled = !Active(source.Id);
            }
            return;
        }
        if (page == "媒体源")
        {
            Caption.Text = "管理读取目录与连接凭据。";
            var sources = store.Sources().Where(x => x.Name != "@direct").ToArray();
            if (sources.Length == 0) Management.Children.Add(Note("还没有添加媒体源。"));
            foreach (var source in sources)
            {
                var card = Card(source.Name, $"{Kind(source.Kind)} · {HealthLabel(source.Health)} · 联网资料{(source.MetadataEnabled ? "已开启" : "已关闭")}\n{source.Root}", "hard-drive");
                var buttons = new WrapPanel();
                card.Children.Add(buttons);
                ActionButton(buttons, "扫描", () => StartScan(source), "refresh-cw").IsEnabled = !Active(source.Id);
                if (source.MetadataEnabled)
                    ActionButton(buttons, "更新资料", () => StartMetadata(source), "download").IsEnabled = !Active(source.Id);
                if (source.MetadataEnabled && store.PendingMetadataFor(source.Id).Count > 0)
                    ActionButton(buttons, "重试待处理资料", () => RetryMetadata(source), "rotate-ccw").IsEnabled = !Active(source.Id);
                if (store.IncludedDirectories(source.Id).Length > 0)
                    ActionButton(buttons, "重置目录纳入例外", () =>
                    {
                        store.ResetIncludedDirectories(source);
                        StartScan(source);
                    }, "rotate-ccw").IsEnabled = !Active(source.Id);
                ActionButton(buttons, "编辑与重试", () => ConfigureSource(source), "square-pen").IsEnabled = !Active(source.Id);
                ActionButton(buttons, "移除连接", () =>
                {
                    if (MessageBox.Show(this, $"移除“{source.Name}”的连接？观看历史和原视频会保留。", "移除连接",
                        MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                    store.Disable(source);
                    WindowsCredentials.Delete(source.CredentialRef);
                    Refresh();
                }, "trash-2").IsEnabled = !Active(source.Id);
            }
            return;
        }
        Caption.Text = "查看扫描、资料更新和可重试的条目。";
        if (tasks.Count == 0) Management.Children.Add(Note("当前没有扫描任务。"));
        foreach (var task in tasks.Values.Reverse())
        {
            var card = Card(task.Source.Name, TaskSummary(task), "activity");
            task.Summary = card.Children.OfType<TextBlock>().Last();
            if (task.Error != null) card.Children.Add(Note(task.Error));
            var actions = new WrapPanel();
            card.Children.Add(actions);
            if (!task.Done) ActionButton(actions, "取消", task.Cancel.Cancel, "x");
            else
            {
                ActionButton(actions, "查看任务明细", () => ShowTaskDetails(task), "list");
                if (task.Results.Any(x => x.Retry))
                    ActionButton(actions, "重试失败项", () => RetryMetadata(task.Source, task.Results.Where(x => x.Retry)
                        .Select(x => x.AssetId!).ToHashSet()), "rotate-ccw");
                ActionButton(actions, "重新扫描", () => StartScan(task.Source), "refresh-cw");
            }
        }
    }

    private void ShowSettings()
    {
        Caption.Text = "外观、播放、元数据和本地资料维护。";
        var look = Card("外观", "主题同时应用于媒体库和播放器。", "palette");
        var theme = new ComboBox { Width = 190, HorizontalAlignment = HorizontalAlignment.Left,
            SelectedValuePath = nameof(ComboBoxItem.Tag) };
        theme.Items.Add(new ComboBoxItem { Content = "深色", Tag = ThemePreference.Dark });
        theme.Items.Add(new ComboBoxItem { Content = "浅色", Tag = ThemePreference.Light });
        theme.Items.Add(new ComboBoxItem { Content = "跟随系统", Tag = ThemePreference.System });
        theme.SelectedValue = settings.Theme;
        SourceDialog.Field(look, "主题", theme);
        theme.SelectionChanged += async (_, _) =>
        {
            if (theme.SelectedValue is not ThemePreference selected || selected == settings.Theme) return;
            SaveSettings(settings with { Theme = selected });
            if (settings.Theme != selected) { theme.SelectedValue = settings.Theme; return; }
            appearance.Set(selected);
            if (playerHost is not { } host) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await host.Channel.SendAsync("theme", selected, timeout.Token); }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
        };
        var player = Card("播放引擎", settings.NativeLibrary ?? "默认在程序目录加载 libmpv-2.dll", "monitor-play");
        var actions = new WrapPanel();
        player.Children.Add(actions);
        ActionButton(actions, "选择 libmpv DLL", () =>
        {
            var picker = new OpenFileDialog { Filter = "libmpv x64 DLL|libmpv*.dll|DLL|*.dll" };
            if (picker.ShowDialog(this) == true) { SaveSettings(settings with { NativeLibrary = picker.FileName }); Refresh(); }
        }, "folder-open");
        ActionButton(actions, "使用默认路径", () => { SaveSettings(settings with { NativeLibrary = null }); Refresh(); }, "rotate-ccw");
        var preferences = Card("播放与扫描", "片段默认以按钮提示。自动跳过只适用于已确认的片段。", "settings-2");
        Check(preferences, "显示片头片尾跳过按钮", settings.ShowSkipButton, async value => await SetSkipButtonAsync(value));
        Check(preferences, "自动跳过片头", settings.AutoIntro, value => SaveSettings(settings with { AutoIntro = value }));
        Check(preferences, "自动跳过片尾", settings.AutoCredits, value => SaveSettings(settings with { AutoCredits = value }));
        Check(preferences, "自然播放结束后倒计时进入下一集", settings.AutoNext, value => SaveSettings(settings with { AutoNext = value }));
        Check(preferences, "启动时扫描，此后每 6 小时扫描", settings.AutoScan, value => SaveSettings(settings with { AutoScan = value }));
        ShowDanmuSettings();
        var metadata = Card("TMDB", "This product uses the TMDB API but is not endorsed or certified by TMDB.", "key-round");
        var password = new PasswordBox { MaxLength = 1200 };
        SourceDialog.Field(metadata, "TMDB Read Access Token", password);
        var tokenButtons = new WrapPanel();
        metadata.Children.Add(tokenButtons);
        ActionButton(tokenButtons, "保存令牌", () =>
        {
            try
            {
                if (string.IsNullOrWhiteSpace(password.Password)) { SetStatus("请输入 TMDB Read Access Token。"); return; }
                WindowsCredentials.Write(TmdbClient.Credential, new Secret("TMDB", password.Password.Trim()));
                password.Clear();
                foreach (var source in store.Sources().Where(x => x.MetadataEnabled)) StartMetadata(source);
                SetStatus("令牌已保存，正在为已授权的媒体源更新资料。");
            }
            catch (Exception error) when (error is Win32Exception or ArgumentException) { SetStatus(error.Message); }
        }, "key-round");
        ActionButton(tokenButtons, "删除令牌", () => { WindowsCredentials.Delete(TmdbClient.Credential); SetStatus("已删除保存的 TMDB 令牌。"); }, "trash-2");
        var ratings = Card("烂番茄评分", "仅在允许联网资料的媒体源中查询。会向搜索服务发送作品标题和类型。剧集显示全剧评分。", "chart-line");
        Check(ratings, "显示烂番茄新鲜度与爆米花评分", settings.ShowRottenRatings, value =>
        {
            SaveSettings(settings with { ShowRottenRatings = value });
            if (!settings.ShowRottenRatings) ratingsLookup?.Cancel();
        });
        var data = Card("本地数据库", "备份包含媒体目录和观看记录。源密码和 TMDB 令牌保存在 Windows 凭据管理器中。", "database");
        ActionButton(data, "备份数据库", () =>
        {
            var picker = new SaveFileDialog { Filter = "SQLite 数据库|*.db", FileName = "muqi-backup.db" };
            if (picker.ShowDialog(this) != true) return;
            try
            {
                string active = Path.GetFullPath(Path.Combine(LibraryStore.DataDirectory, "library.db"));
                if (Path.GetFullPath(picker.FileName).Equals(active, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("请选择不同于当前数据库的备份位置。");
                store.Backup(picker.FileName);
                SetStatus("数据库备份已保存。");
            }
            catch (IOException) { SetStatus("无法写入备份，请确认选择了新位置且有写入权限。"); }
        }, "save");
    }

    private void ShowDanmuSettings()
    {
        var card = Card("弹幕", "填写弹幕服务的部署根地址，可包含令牌路径。启用自动匹配后，播放时会向该服务发送片名、年份和季集信息。", "captions");
        var address = new TextBox { MaxLength = 1200 };
        var status = Note("");
        try { address.Text = WindowsCredentials.Read(DanmuService.Credential)?.Password ?? ""; }
        catch (Win32Exception) { status.Text = "无法读取已保存的弹幕服务地址。"; }
        SourceDialog.Field(card, "弹幕服务器 API 地址", address);
        Check(card, "自动匹配并加载弹幕", settings.AutoDanmu, value => SaveSettings(settings with { AutoDanmu = value }));
        ActionButton(card, "保存地址", () =>
        {
            try
            {
                string value = address.Text.Trim();
                if (value.Length == 0)
                {
                    WindowsCredentials.Delete(DanmuService.Credential);
                    status.Text = "已清除弹幕服务器地址。";
                }
                else
                {
                    _ = new DanmuService(value);
                    WindowsCredentials.Write(DanmuService.Credential, new Secret("Muqi", value));
                    status.Text = "已保存弹幕服务器地址。";
                }
            }
            catch (Exception error) when (error is Win32Exception or ArgumentException) { status.Text = error.Message; }
        }, "save");
        card.Children.Add(status);
    }

    private DanmuPlayback DanmuFor(Asset asset)
    {
        string? address = null;
        try { address = WindowsCredentials.Read(DanmuService.Credential)?.Password; }
        catch (Win32Exception) { }
        return new(asset.Title, settings.AutoDanmu && !string.IsNullOrWhiteSpace(address) ? DanmuMatch.For(asset) : null, address);
    }

    private StackPanel Card(string title, string info, string? icon = null)
    {
        var head = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 4) };
        if (icon != null)
        {
            var glyph = new IconGlyph { Glyph = icon, Width = 18, Height = 18, Margin = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center };
            glyph.SetResourceReference(IconGlyph.ForegroundProperty, "Accent");
            DockPanel.SetDock(glyph, Dock.Left);
            head.Children.Add(glyph);
        }
        head.Children.Add(new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        var stack = new StackPanel { Margin = new Thickness(20, 17, 20, 16) };
        stack.Children.Add(head);
        stack.Children.Add(Note(info));
        var card = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14),
            Margin = new Thickness(0, 0, 0, 12), Child = stack };
        card.SetResourceReference(Border.BackgroundProperty, "Panel");
        card.SetResourceReference(Border.BorderBrushProperty, "Line");
        Management.Children.Add(card);
        return stack;
    }

    private static TextBlock Note(string text)
    {
        var note = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 8),
            FontSize = 13 };
        note.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        return note;
    }

    private static Button ActionButton(Panel panel, string title, Action action, string? icon = null)
    {
        var button = new Button { Content = title, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0,4,8,2) };
        if (icon != null) Icons.SetName(button, icon);
        button.Click += (_, _) => action();
        panel.Children.Add(button);
        return button;
    }

    private static void Check(Panel panel, string title, bool value, Action<bool> changed)
    {
        var check = new CheckBox { Content = title, IsChecked = value, HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 0, 0, 2) };
        check.Checked += (_, _) => changed(true);
        check.Unchecked += (_, _) => changed(false);
        panel.Children.Add(check);
    }

    private void SaveSettings(UserSettings value)
    {
        try { value.Write(); settings = value; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SetStatus("无法保存设置，请检查磁盘空间和权限。");
        }
    }

    private async Task SetSkipButtonAsync(bool value)
    {
        SaveSettings(settings with { ShowSkipButton = value });
        if (settings.ShowSkipButton != value || playerHost is not { } host) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await host.Channel.SendAsync("show-skip", value, timeout.Token); }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    private void AddSource(object sender, RoutedEventArgs e) => ConfigureSource();

    private void ConfigureSource(MediaSource? existing = null)
    {
        var dialog = new SourceDialog(this, source => store.FindSource(source.Kind, source.Library, source.Root), existing);
        if (dialog.ShowDialog() != true || dialog.Result is not { } source) return;
        try
        {
            store.SaveSource(source);
            if (dialog.ReplacedCredential != null) WindowsCredentials.Delete(dialog.ReplacedCredential);
            var saved = store.FindSource(source.Kind, source.Library, source.Root) ?? source;
            StartScan(saved);
            Refresh();
        }
        catch (IOException) { SetStatus("无法保存媒体源，请检查磁盘空间和权限。"); }
    }

    private void ScanAll()
    {
        if (!settings.AutoScan || exiting) return;
        foreach (var source in store.Sources().Where(x => x.Name != "@direct")) StartScan(source);
    }

    private bool Active(string source) => tasks.TryGetValue(source, out var task) && !task.Done;

    private void StartScan(MediaSource source)
    {
        if (exiting || Active(source.Id)) return;
        var task = new ScanTask(source, CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token));
        tasks[source.Id] = task;
        task.Execution = RunScanAsync(task);
    }

    private async Task RunScanAsync(ScanTask task)
    {
        string generation = Guid.NewGuid().ToString();
        bool entered = false, started = false;
        var covered = new HashSet<string>(StringComparer.Ordinal);
        var excluded = new List<ScanExclusion>();
        var ct = task.Cancel.Token;
        var source = task.Source;
        var last = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            ScanChanged(task);
            await scanWorkers.WaitAsync(ct);
            entered = true;
            store.BeginScan(source.Id, generation);
            started = true;
            task.State = "正在扫描";
            await using (var child = await ChildHost.StartAsync("SourceHost", ct))
            {
                await child.Channel.SendAsync("source", new SourceRequest(source, "scan",
                    IncludedDirectories: store.IncludedDirectories(source.Id)), ct);
                while (true)
                {
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    wait.CancelAfter(TimeSpan.FromSeconds(45));
                    var frame = await child.Channel.ReadAsync(wait.Token);
                    if (frame.Type == "done") break;
                    if (frame.Type == "error") throw new IOException(HostChannel.Payload<string>(frame));
                    if (frame.Type != "batch") throw new IOException("媒体源宿主返回了未知消息。");
                    var batch = HostChannel.Payload<DirectoryBatch>(frame);
                    ct.ThrowIfCancellationRequested();
                    string directory = batch.Directory.Length == 0 ? "媒体源根目录" : DisplayPath(source.Kind, batch.Directory);
                    if (batch.IgnoreReason is { } reason)
                    {
                        excluded.Add(new(batch.Directory, true, reason, ""));
                        task.Notices.Add($"{directory} · 已排除 · {reason}");
                        task.ExcludedDirectories++;
                    }
                    if (batch.Entries.Length > 0)
                    {
                        foreach (var entry in batch.Entries)
                            if (entry.IgnoreReason is { } fileReason)
                                excluded.Add(new(entry.Path, false, fileReason, batch.Directory));
                        int indexed = store.Index(source, generation, batch);
                        task.Found += batch.Entries.Length;
                        task.Files += indexed;
                        task.ExcludedFiles += batch.Entries.Length - indexed;
                    }
                    if (batch.Complete) covered.Add(batch.Directory);
                    if (batch.Error != null)
                    {
                        task.Failures++;
                        task.Notices.Add($"{directory} · 读取失败 · {batch.Error}");
                        task.Error = batch.Error;
                    }
                    if (last.ElapsedMilliseconds >= 700)
                    {
                        ScanChanged(task);
                        await Dispatcher.Yield(DispatcherPriority.Background);
                        last.Restart();
                    }
                }
            }

            store.EndScan(source.Id, generation, task.Failures == 0 ? "Completed" : "PartialFailed", covered, excluded);
            started = false;
            store.Health(source.Id, task.Failures == 0 ? "Online" : covered.Count > 0 ? "Degraded" : "Offline");
            scanWorkers.Release();
            entered = false;
            if (source.MetadataEnabled && (task.Files > 0 || store.PendingMetadataFor(source.Id).Count > 0))
                await ScrapeAsync(task, false, null, ct);
            task.State = task.Failures == 0 ? MetadataState(task, "扫描已完成") : "部分目录扫描失败";
        }
        catch (OperationCanceledException)
        {
            task.State = ct.IsCancellationRequested ? "已取消" : "超时";
            if (started) EndFailedScan(source, generation, task.State, task);
        }
        catch (TmdbAuthException error)
        {
            task.State = "资料授权需要处理";
            task.Error = error.Message;
        }
        catch (Exception error) when (error is IOException or HttpRequestException or System.Text.Json.JsonException or Win32Exception)
        {
            task.State = started ? "扫描失败" : "无法保存资料";
            task.Error = error is EndOfStreamException ? "媒体源宿主已退出。" : error is IOException ? error.Message : "服务暂时不可用。";
            if (started)
            {
                EndFailedScan(source, generation, "Failed", task);
                try { store.Health(source.Id, "Offline"); } catch (IOException) { }
            }
        }
        finally
        {
            if (entered) scanWorkers.Release();
            CompleteTask(task);
        }
    }

    private void CompleteTask(ScanTask task)
    {
        task.Done = true;
        task.Cancel.Dispose();
        ScanChanged(task);
    }

    private void EndFailedScan(MediaSource source, string generation, string state, ScanTask task)
    {
        try { store.EndScan(source.Id, generation, state, []); }
        catch (IOException) { task.Error = "无法记录扫描状态，请检查数据库和磁盘空间。"; }
    }

    private void ScanChanged(ScanTask task)
    {
        if (exiting) return;
        SetStatus($"{task.Source.Name} · {TaskSummary(task)}");
        TaskDetailsButton.Visibility = task.Done ? Visibility.Visible : Visibility.Collapsed;
        TaskDetailsButton.Tag = task;
        if (task.Summary != null) task.Summary.Text = TaskSummary(task);
        if (Page == "设置") return;
        if (Page == "剧集" && !task.Done) return;
        if (Page == "任务" && !task.Done && Management.Children.Count > 0)
        {
            // Keep the task controls in place while users navigate with the keyboard.
            return;
        }
        Refresh();
    }

    private static string TaskSummary(ScanTask task)
    {
        string scan = task.IsScan ? $" · 发现 {task.Found:N0} · 入库 {task.Files:N0} · 排除 {task.ExcludedDirectories:N0} 个目录、{task.ExcludedFiles:N0} 个文件 · 目录失败 {task.Failures:N0}" : "";
        if (task.Total == null) return task.State + scan;
        string counts = string.Join(" · ", Enum.GetValues<MetadataResultKind>()
            .Select(kind => $"{ResultLabel(kind)} {task.Counts[(int)kind]:N0}"));
        return $"{task.State}{scan}\n{counts} · 图片警告 {task.PictureWarnings:N0} · 未处理 {task.Total - task.Results.Count:N0}";
    }

    private async void OpenFile(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Filter = "视频|*.mkv;*.mp4;*.m4v;*.avi;*.mov;*.ts;*.m2ts;*.webm;*.wmv" };
        if (picker.ShowDialog(this) != true) return;
        await OpenLocalAsync(picker.FileName);
    }

    private async Task OpenLocalAsync(string path)
    {
        try
        {
            if (!Names.IsVideo(Path.GetFileName(path)))
            {
                SetStatus("请选择受支持扩展名的视频。");
                return;
            }
            var file = await Task.Run(() =>
            {
                var info = new FileInfo(path);
                return (info.DirectoryName!, info.Name, info.Length,
                    new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds(), info.Attributes);
            });
            string root = SourcePaths.FileRoot(file.Item1, false);
            var source = store.FindSource(SourceKind.Local, LibraryKind.Mixed, root);
            if (source == null)
            {
                source = new MediaSource(Guid.NewGuid().ToString(), SourceKind.Local, LibraryKind.Mixed, "@direct", root, Health: "Online");
                store.SaveSource(source);
                source = store.FindSource(source.Kind, source.Library, source.Root) ?? source;
            }
            bool placeholder = (file.Attributes & (FileAttributes.Offline | (FileAttributes)0x400000 | (FileAttributes)0x40000)) != 0;
            if (store.IsExcluded(source, file.Name))
            {
                SetStatus("该文件已排除，可在「已排除」中恢复后播放。");
                return;
            }
            var entry = new MediaEntry(file.Name, file.Name, file.Length, file.Item4, null, null, Placeholder: placeholder);
            store.Index(source, "direct", new DirectoryBatch("", [entry], false));
            var asset = store.Assets(file.Name, "文件", source.Id).First(x => x.Path.Equals(file.Name, StringComparison.OrdinalIgnoreCase));
            await StartPlaybackAsync(new MediaRow(asset, source), false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            SetStatus("无法读取所选本地文件。");
        }
    }

    private void DownloadSelected(object sender, RoutedEventArgs e)
    {
        if (downloadStop != null) { downloadStop.Cancel(); return; }
        if (Selected is { Source.Kind: SourceKind.WebDav } row) DownloadFile(row);
    }

    private void DownloadFile(MediaRow row)
    {
        if (downloadStop != null || store.IsExcluded(row.Source, row.Asset.Path)) return;
        var picker = new SaveFileDialog { FileName = row.Asset.Name, Filter = "视频文件|*" + Path.GetExtension(row.Asset.Name),
            OverwritePrompt = false };
        if (picker.ShowDialog(this) != true) return;
        downloadTask = DownloadAsync(row, picker.FileName);
    }

    private async Task DownloadAsync(MediaRow row, string destination)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        downloadStop = stop;
        DownloadButton.Content = "取消下载";
        SetStatus($"正在下载 · {row.Asset.Name}");
        try
        {
            await using var host = await ChildHost.StartAsync("SourceHost", stop.Token);
            await host.Channel.SendAsync("source", new SourceRequest(row.Source, "download", row.Asset, destination), stop.Token);
            // A cancel message gives the host a chance to delete its incomplete file.
            await using var cancel = stop.Token.Register(() => _ = CancelDownloadAsync(host.Channel));
            var result = await host.Channel.ReadAsync(CancellationToken.None);
            if (result.Type == "error") throw new IOException(HostChannel.Payload<string>(result));
            if (result.Type != "downloaded") throw new IOException("媒体源未确认下载完成。");
            if (!exiting && !stop.IsCancellationRequested) await OpenLocalAsync(destination);
        }
        catch (OperationCanceledException) { SetStatus("下载已取消。"); }
        catch (EndOfStreamException)
        {
            SetStatus(stop.IsCancellationRequested ? "下载已取消。" : "下载宿主已退出。");
        }
        catch (Exception error) when (error is IOException or Win32Exception) { SetStatus(error.Message); }
        finally { downloadStop = null; DownloadButton.Content = "下载到本地后播放"; }
    }

    private static async Task CancelDownloadAsync(HostChannel channel)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await channel.SendAsync("cancel", true, timeout.Token); }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    private async void PlaySelected(object sender, RoutedEventArgs e) { if (Selected is { } row) await OpenSelectedAsync(row); }
    private async void RestartSelected(object sender, RoutedEventArgs e) { if (Selected is { } row) await StartPlaybackAsync(row, true); }
    private async void DoublePlay(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left ||
            ItemsControl.ContainerFromElement(MediaList, e.OriginalSource as DependencyObject) is not ListBoxItem { DataContext: MediaRow row }) return;
        e.Handled = true;
        await OpenSelectedAsync(row);
    }
    private async void MediaKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && MediaList.SelectedItems.Count == 1 && Selected is { } row)
        { e.Handled = true; await OpenSelectedAsync(row); }
    }

    private void OpenMediaMenu(object sender, ContextMenuEventArgs e)
    {
        if (sender is not ListBoxItem { DataContext: MediaRow row, ContextMenu: { } menu }) return;
        menu.Items.Clear();
        if (SupportsBatch(Page) && MediaList.SelectedItems.Contains(row) && MediaList.SelectedItems.Count > 1)
        {
            PopulateBatchMenu(menu);
            return;
        }
        if (row.Series != null)
        {
            Add("查看分集", () => OpenSeries(row));
            Add("复制剧名", () => CopyText(row.Title, "已复制剧名。"));
            return;
        }

        var progress = store.GetProgress(row.Asset);
        Add(progress is { Resume: > 0 } ? "继续播放" : "播放", async () => await OpenSelectedAsync(row), !row.Unavailable);
        if (progress is { Resume: > 0 })
            Add("从头播放", async () => await StartPlaybackAsync(row, true), !row.Unavailable);
        Add(progress?.Watched == true ? "标记为未看" : "标记为已看", () => ToggleWatched(row));
        Add("纠正资料", () => CorrectFile(row));
        if (row.Source.Kind == SourceKind.WebDav)
            Add("下载到本地后播放", () => DownloadFile(row), !row.Unavailable && downloadStop == null);
        Add("复制相对路径", () => CopyText(DisplayPath(row.Source.Kind, row.Asset.Path), "已复制文件相对路径。"));
        menu.Items.Add(new Separator());
        Add("从媒体库排除", () => ExcludeFile(row));

        void Add(string title, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = title, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
    }

    private static string DisplayPath(SourceKind kind, string path) => kind == SourceKind.WebDav
        ? Uri.UnescapeDataString(path) : path;

    private void CopyText(string text, string status)
    {
        try { Clipboard.SetText(text); SetStatus(status); }
        catch (System.Runtime.InteropServices.ExternalException) { SetStatus("无法访问剪贴板，请重试。"); }
    }

    private void ExcludeFile(MediaRow row)
    {
        try
        {
            if (!store.ExcludeFile(row.Asset))
            {
                RefreshLibrary();
                SetStatus("文件路径已更新，请重新选择要排除的文件。");
                return;
            }
            RefreshLibrary();
            SetStatus($"已排除 {row.Asset.Name}。可在「已排除」中恢复。");
        }
        catch (IOException) { SetStatus("无法保存排除规则，请检查磁盘空间。"); }
    }

    private void RestoreFile(LibraryStore.ExcludedFile file)
    {
        try
        {
            store.RestoreFile(file);
            Refresh();
            SetStatus("已移除排除规则。");
        }
        catch (IOException) { SetStatus("无法移除排除规则，请检查磁盘空间。"); }
    }

    private Task OpenSelectedAsync(MediaRow row)
    {
        if (row.Series == null) return StartPlaybackAsync(row, false);
        OpenSeries(row);
        return Task.CompletedTask;
    }

    private void CorrectSelected(object sender, RoutedEventArgs e)
    {
        if (Selected is { } row) CorrectFile(row);
    }

    private void CorrectFile(MediaRow row)
    {
        var dialog = new MetadataDialog(this, row.Asset, tmdb, row.Source.MetadataEnabled);
        if (dialog.ShowDialog() != true) return;
        try
        {
            if (dialog.CoordinatesOnly && dialog.Coordinates is { } confirmed)
                store.ConfirmCoordinates(row.Asset, confirmed);
            else
                store.Correct(row.Asset, dialog.SelectedTitle, dialog.SelectedOverview, dialog.Provider, dialog.Details, dialog.Coordinates);
            if (dialog.Details != null) StartMetadata(row.Source);
            Refresh();
        }
        catch (IOException) { SetStatus("无法保存修改，请检查磁盘空间。"); }
    }

    private void ToggleWatched(object sender, RoutedEventArgs e)
    {
        if (Selected is { } row) ToggleWatched(row);
    }

    private void ToggleWatched(MediaRow row)
    {
        try { store.SetWatched(row.Asset, store.GetProgress(row.Asset)?.Watched != true); Refresh(); }
        catch (IOException) { SetStatus("无法保存观看状态，请检查磁盘空间。"); }
    }

    private async Task StartPlaybackAsync(MediaRow row, bool restart)
    {
        if (switching || exiting) return;
        if (row.Asset.Missing) { SetStatus("文件已标为缺失。重新扫描以更新可用状态。"); return; }
        if (row.Asset.Placeholder && MessageBox.Show(this, "此文件是云盘占位文件，播放可能触发下载。继续？",
            "打开云盘文件", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        switching = true;
        episodePreviews.Suspend(true);
        try
        {
            await StopPlaybackAsync();
            if (exiting) return;
            previewPlayback = true;
            episodePreviews.Suspend(true);
            playbackPreparation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            playbackTask = PlaybackAsync(row, restart, playbackPreparation.Token);
        }
        finally { switching = false; }
    }

    private async Task StopPlaybackAsync()
    {
        playbackPreparation?.Cancel();
        if (playerHost != null)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try { await playerHost.Channel.SendAsync("stop", true, deadline.Token); }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
        try { await playbackTask.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (TimeoutException) { if (playerHost != null) await playerHost.DisposeAsync(); await playbackTask; }
        playbackPreparation?.Dispose();
        playbackPreparation = null;
    }

    private async Task PlaybackAsync(MediaRow row, bool restart, CancellationToken prepare)
    {
        try
        {
            while (!prepare.IsCancellationRequested)
            {
                var adjacent = AdjacentEpisodes(row);
                var (ended, direction) = await PlayEpisodeAsync(row, restart, adjacent, prepare);
                if (prepare.IsCancellationRequested) return;

                Asset? target;
                if (direction is EpisodeDirection.Previous or EpisodeDirection.Next)
                {
                    var selected = direction == EpisodeDirection.Previous ? adjacent.Previous : adjacent.Next;
                    var available = AdjacentEpisodes(row);
                    target = direction == EpisodeDirection.Previous ? available.Previous : available.Next;
                    if (target == null || target.Id != selected?.Id)
                    {
                        SetStatus(direction == EpisodeDirection.Previous ? "上一集当前不可用。" : "下一集当前不可用。");
                        return;
                    }
                }
                else if (ended)
                {
                    SetStatus("播放已结束。");
                    if (!settings.AutoNext) return;
                    target = AdjacentEpisodes(row).Next;
                    if (target == null || playerHost is not { } player ||
                        !await ConfirmNextEpisodeAsync(target, player, prepare)) return;
                }
                else return;

                row = new MediaRow(target, row.Source);
                restart = false;
            }
        }
        catch (IOException error) { if (!prepare.IsCancellationRequested) SetStatus(error.Message); }
        finally
        {
            var player = playerHost;
            playerHost = null;
            if (player != null) await player.DisposeAsync();
            previewPlayback = false;
            if (!exiting)
            {
                if (!IsVisible)
                {
                    ShowInTaskbar = true;
                    Show();
                    Activate();
                }
                if (!IsManagementPage(Page)) Refresh();
            }
        }
    }

    private (Asset? Previous, Asset? Next) AdjacentEpisodes(MediaRow row) => EpisodeOrder.IsRegularEpisode(row.Asset)
        ? EpisodeOrder.Adjacent(row.Asset, store.SeriesEpisodes(row.Asset)) : (null, null);

    private async Task<(bool Ended, EpisodeDirection? Direction)> PlayEpisodeAsync(MediaRow row, bool restart,
        (Asset? Previous, Asset? Next) adjacent, CancellationToken prepare)
    {
        bool expectedClose = false;
        var asset = row.Asset;
        if (store.IsExcluded(row.Source, asset.Path))
        {
            SetStatus("该文件已排除，可在「已排除」中恢复后播放。");
            return (false, null);
        }
        SetStatus("正在解析播放地址…");
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(prepare);
            deadline.CancelAfter(TimeSpan.FromSeconds(35));
            await using var sourceHost = await ChildHost.StartAsync("SourceHost", deadline.Token);
            await sourceHost.Channel.SendAsync("source", new SourceRequest(row.Source, "open", asset), deadline.Token);
            var response = await sourceHost.Channel.ReadAsync(deadline.Token);
            if (response.Type == "error") throw new IOException(HostChannel.Payload<string>(response));
            if (response.Type != "lease") throw new IOException("媒体源宿主没有提供可用媒体。");
            var lease = HostChannel.Payload<MediaLease>(response);
            if (lease.Version != asset.Version)
            {
                if (row.Source.Kind == SourceKind.WebDav) throw new IOException("媒体版本已更改，请重新扫描。");
                asset = store.ConfirmVersion(asset, lease.Version);
            }
            var player = playerHost ??= await ChildHost.StartAsync("PlayerHost", deadline.Token);
            string session = Guid.NewGuid().ToString();
            store.BeginPlayback(asset, session);
            long start = restart ? 0 : store.GetProgress(asset)?.Resume ?? 0;
            string title = asset.Parsed.Season is int season && asset.Parsed.Episodes.Length > 0
                ? $"{asset.Title} · 第 {season} 季 {row.EpisodeNumber}" : asset.Title;
            var request = new PlayerRequest(session, lease, title, start,
                store.Segments(asset).ToArray(), settings.AutoIntro, settings.AutoCredits, settings.NativeLibrary,
                settings.ShowSkipButton, settings.Volume, settings.Theme, adjacent.Previous != null, adjacent.Next != null,
                Environment.ProcessId, DanmuFor(asset), KeepWindowOnEnd: settings.AutoNext && adjacent.Next != null);
            deadline.Token.ThrowIfCancellationRequested();
            WindowFrame.AllowForeground(player.ProcessId);
            if (IsVisible)
            {
                Hide();
                ShowInTaskbar = false;
            }
            await player.Channel.SendAsync("play", request, deadline.Token);

            while (true)
            {
                var frame = await player.Channel.ReadAsync(CancellationToken.None);
                if (frame.Type != "player") continue;
                var update = HostChannel.Payload<PlayerUpdate>(frame);
                if (update.Session != session) continue;
                try { if (!store.SavePlayback(asset, update)) continue; }
                catch (IOException) { SetStatus("无法写入观看进度，请检查磁盘空间。"); }
                var updatedSettings = settings;
                if (update.Volume is int savedVolume && savedVolume is >= 0 and <= 100 && savedVolume != settings.Volume)
                    updatedSettings = updatedSettings with { Volume = savedVolume };
                if (!exiting && update.ShowSkipButton is bool show)
                    updatedSettings = updatedSettings with { ShowSkipButton = show };
                if (updatedSettings != settings)
                {
                    bool refreshSkip = updatedSettings.ShowSkipButton != settings.ShowSkipButton;
                    SaveSettings(updatedSettings);
                    if (refreshSkip && Page == "设置") ShowManagement(Page);
                }
                expectedClose = update.State is "Ended" or "Stopped" or "Error";
                if (update.State == "Error") SetStatus(update.Detail ?? "播放失败，请检查播放器窗口。");
                if (update.State == "Playing" && !exiting) SetStatus($"正在播放 · {title}");
                if (update.State == "Ended") return (true, null);
                if (update.State == "Stopped") return (false, update.EpisodeChange);
            }
        }
        catch (EndOfStreamException) { if (!expectedClose && !prepare.IsCancellationRequested) SetStatus("播放宿主已退出，可以重试播放。"); }
        catch (OperationCanceledException) { if (!prepare.IsCancellationRequested) SetStatus("打开播放超时。"); }
        catch (Exception error) when (error is IOException or Win32Exception or ObjectDisposedException)
        {
            if (!prepare.IsCancellationRequested) SetStatus(error is IOException ? error.Message : "无法启动播放宿主。");
        }
        return (false, null);
    }

    private async Task<bool> ConfirmNextEpisodeAsync(Asset next, ChildHost player, CancellationToken prepare)
    {
        using var countdown = CancellationTokenSource.CreateLinkedTokenSource(prepare);
        var playerExit = player.WaitForExitAsync(countdown.Token);
        var confirmation = CountDownAsync(next, countdown.Token);
        if (await Task.WhenAny(playerExit, confirmation) == playerExit) await countdown.CancelAsync();
        bool confirmed = await confirmation;
        await countdown.CancelAsync();
        return confirmed && !playerExit.IsCompletedSuccessfully;
    }

    private async Task<bool> CountDownAsync(Asset next, CancellationToken prepare)
    {
        using var countdown = CancellationTokenSource.CreateLinkedTokenSource(prepare);
        var choice = new Window
        {
            Title = "下一集", Width = 390, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Style = (Style)FindResource(typeof(Window)),
            Topmost = true
        };
        var panel = new StackPanel { Margin = new Thickness(18) };
        choice.ResizeMode = ResizeMode.NoResize;
        WindowFrame.Install(choice, panel, fullControls: false);
        var text = Note(next.Title);
        panel.Children.Add(text);
        var row = new WrapPanel();
        panel.Children.Add(row);
        bool play = false;
        ActionButton(row, "立即播放", () => { play = true; choice.Close(); });
        bool paused = false;
        Button? pause = null;
        pause = ActionButton(row, "暂停倒计时", () => { paused = !paused; pause!.Content = paused ? "继续倒计时" : "暂停倒计时"; });
        ActionButton(row, "取消", choice.Close);
        choice.Closed += (_, _) => countdown.Cancel();
        choice.Show();
        choice.Activate();
        try
        {
            int left = 10;
            while (left > 0)
            {
                text.Text = $"第 {next.Parsed.Episodes.Min()} 集 · {next.Title}\n{(paused ? "倒计时已暂停" : $"{left} 秒后播放")}";
                await Task.Delay(1000, countdown.Token);
                if (!paused) left--;
            }
            play = true;
            choice.Close();
        }
        catch (OperationCanceledException) { if (choice.IsVisible) choice.Close(); }
        return play && !prepare.IsCancellationRequested;
    }

    private async void CloseWindow(object? sender, CancelEventArgs e)
    {
        if (closed) return;
        e.Cancel = true;
        if (exiting) return;
        exiting = true;
        queryTimer.Stop();
        scanTimer.Stop();
        await lifetime.CancelAsync();
        await StopPlaybackAsync();
        await downloadTask;
        await seasonLoad;
        await Task.WhenAll(tasks.Values.Select(task => task.Execution));
        tmdb.Dispose();
        rottenRatings.Dispose();
        artwork.Dispose();
        scanWorkers.Dispose();
        lifetime.Dispose();
        store.Dispose();
        closed = true;
        await Dispatcher.InvokeAsync(Close);
    }

    private void SetStatus(string text) { if (!exiting) Status.Text = text; }
    private static string Kind(SourceKind kind) => kind switch { SourceKind.Smb => "SMB", SourceKind.WebDav => "WebDAV", _ => "本地" };
    private static string HealthLabel(string health) => health switch
    {
        "Online" => "在线", "Offline" => "离线", "Degraded" => "部分可访问", _ => "未检测"
    };

    private sealed class ScanTask(MediaSource source, CancellationTokenSource cancel, bool isScan = true)
    {
        public MediaSource Source { get; } = source;
        public CancellationTokenSource Cancel { get; } = cancel;
        public Task Execution { get; set; } = Task.CompletedTask;
        public string State { get; set; } = "等待扫描";
        public string? Error { get; set; }
        public bool IsScan { get; } = isScan;
        public int Found { get; set; }
        public int Files { get; set; }
        public int ExcludedDirectories { get; set; }
        public int ExcludedFiles { get; set; }
        public int Failures { get; set; }
        public int? Total { get; set; }
        public int PictureWarnings { get; set; }
        public List<string> Notices { get; } = [];
        public List<MetadataResult> Results { get; } = [];
        public int[] Counts { get; } = new int[Enum.GetValues<MetadataResultKind>().Length];
        public TextBlock? Summary { get; set; }
        public bool Done { get; set; }
    }

    private sealed record MediaRow(Asset Asset, MediaSource Source, bool Continuing = false,
        LibraryStore.SeriesCover? Series = null, EpisodePreview? Preview = null)
    {
        public string Title => Asset.Title;
        public string Badge => Asset.Parsed.Kind == LibraryKind.Tv ? "剧集" : "影片";
        public bool Unavailable => Asset.Missing || Source.Health == "Offline";
        public Visibility UnavailableVisibility => Unavailable ? Visibility.Visible : Visibility.Collapsed;
        public Visibility WatchedVisibility => !Unavailable && Series == null && Asset.WatchPercent == 100
            ? Visibility.Visible : Visibility.Collapsed;
        public Visibility ProgressVisibility => Series == null && Asset.WatchPercent is > 0 and < 100
            ? Visibility.Visible : Visibility.Collapsed;
        public string? TileArtwork => Continuing ? Asset.Details?.BackdropKey ?? Asset.Details?.PosterKey : Asset.Details?.PosterKey;
        public EpisodePreview? CoverPreview => Series == null ? null : Preview;
        public string TileCaption => Series is { } series ? $"{series.FileCount} 个视频" : string.Join(" · ", new[]
        {
            (Asset.Details?.Year ?? Asset.Parsed.Year)?.ToString(),
            Asset.Parsed.Season is int season && Asset.Parsed.Episodes.Length > 0
                ? $"S{season:00} E{string.Join("+", Asset.Parsed.Episodes.Select(x => x.ToString("00")))}" : Badge,
            Asset.Missing || Source.Health == "Offline" ? "不可用" : Asset.WatchPercent == 100 ? "已看" : null
        }.Where(x => x != null));
        public string HomeSection => Continuing ? "继续观看" : "最近添加";
        public string EpisodeNumber => Asset.Parsed.Episodes.Length > 0
            ? $"第 {string.Join("、", Asset.Parsed.Episodes)} 集" : "集号未知";
        public string EpisodeTitle => string.IsNullOrWhiteSpace(Asset.Details?.EpisodeTitle)
            ? EpisodeNumber : Asset.Details.EpisodeTitle;
        public Visibility EpisodeBadgeVisibility => EpisodeTitle == EpisodeNumber ? Visibility.Collapsed : Visibility.Visible;
        public string EpisodeState => Asset.Missing || Source.Health == "Offline" ? "不可用"
            : Asset.WatchPercent == 100 ? "已看完" : Asset.ResumeSuggested ? "继续观看"
            : Asset.Parsed.Episodes.Length > 1 ? "合并文件" : Source.Name;
        public override string ToString() => Preview == null || Series != null
            ? $"{Title} · {TileCaption}" : EpisodeTitle == EpisodeNumber ? EpisodeNumber : $"{EpisodeNumber} · {EpisodeTitle}";
        public string Info
        {
            get
            {
                var items = new List<string>();
                if ((Asset.Details?.Year ?? Asset.Parsed.Year) is int year) items.Add(year.ToString());
                if (Series != null) { items.Add(TileCaption); return string.Join(" · ", items); }
                if (Asset.Parsed.Season is int season)
                    items.Add(season == 0 ? "特别篇" : $"第 {season} 季");
                if (Asset.Parsed.Episodes.Length > 0)
                    items.Add($"第 {string.Join("、", Asset.Parsed.Episodes)} 集" + (Asset.Parsed.Episodes.Length > 1 ? "（合并文件）" : ""));
                if (Asset.Parsed.Edition is { } edition) items.Add(edition);
                if (Asset.Parsed.Quality is { } quality) items.Add(quality);
                if (Continuing) items.Add("继续观看");
                if (Asset.ProviderId == null) items.Add("待确认");
                if (Asset.Missing || Source.Health == "Offline") items.Add("不可用");
                if (Asset.Placeholder) items.Add("云盘占位");
                items.Add(Source.Name == "@direct" ? "本地文件" : Source.Name);
                return string.Join(" · ", items);
            }
        }
    }
}

