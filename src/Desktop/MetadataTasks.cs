using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Muqi.Application;
using Muqi.Domain;
using Muqi.Infrastructure;
using Muqi.Ui;

namespace Muqi.Desktop;

public partial class MainWindow
{
    private enum MetadataResultKind { Updated, Review, Unmatched, Skipped, Deferred, Failed }

    private sealed record MetadataResult(string? AssetId, string File, MetadataResultKind Kind, string Reason,
        bool Pictures = false, bool Retry = false, AutomaticMatch? Match = null);

    private static string ResultLabel(MetadataResultKind kind) => kind switch
    {
        MetadataResultKind.Updated => "已更新",
        MetadataResultKind.Review => "待确认",
        MetadataResultKind.Unmatched => "未匹配",
        MetadataResultKind.Skipped => "已跳过",
        MetadataResultKind.Deferred => "待重试",
        _ => "失败"
    };

    private void IncludeScanDirectory(MediaSource source, string path)
    {
        if (Active(source.Id)) return;
        try
        {
            if (store.IncludeDirectory(source, path)) StartScan(source);
            else SetStatus("无法新增目录例外。可在媒体源中查看或调整默认规则。");
        }
        catch (IOException) { SetStatus("无法保存目录例外，请检查磁盘空间和权限。"); }
    }

    private void StartMetadata(MediaSource source, IReadOnlySet<string>? assets = null)
    {
        if (exiting || !source.MetadataEnabled || Active(source.Id)) return;
        var task = new ScanTask(source, CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token), isScan: false);
        tasks[source.Id] = task;
        task.Execution = RunMetadataAsync(task, assets);
    }

    private void RetryMetadata(MediaSource source, IReadOnlySet<string>? selected = null)
    {
        try
        {
            var current = store.Sources().FirstOrDefault(x => x.Id == source.Id);
            if (current?.MetadataEnabled != true || Active(current.Id)) return;
            var targets = store.PendingMetadataFor(current.Id).Where(x => selected == null || selected.Contains(x.AssetId)).ToArray();
            if (targets.Length == 0) { SetStatus("所选条目已更新或已移出资料队列。"); return; }
            var earliest = targets.Min(x => x.Until);
            if (earliest > DateTimeOffset.UtcNow)
            {
                SetStatus($"资料将在 {earliest.ToLocalTime():g} 后可重试。");
                return;
            }
            StartMetadata(current, targets.Select(x => x.AssetId).ToHashSet());
        }
        catch (IOException) { SetStatus("无法读取待处理资料，请检查数据库和磁盘空间。"); }
    }

    private async Task RunMetadataAsync(ScanTask task, IReadOnlySet<string>? assets)
    {
        try
        {
            await ScrapeAsync(task, true, assets, task.Cancel.Token);
            task.State = MetadataState(task, "资料已更新");
        }
        catch (OperationCanceledException) when (task.Cancel.IsCancellationRequested) { task.State = "已取消"; }
        catch (TmdbAuthException error) { task.State = "资料授权需要处理"; task.Error = error.Message; }
        catch (System.ComponentModel.Win32Exception) { task.State = "无法读取 TMDB 令牌"; }
        catch (IOException) { task.State = "无法保存资料"; task.Error = "请检查数据库和磁盘空间。"; }
        finally { CompleteTask(task); }
    }

    private static string MetadataState(ScanTask task, string completed)
    {
        if (task.Total is null) return completed;
        if (task.Total == 0) return task.IsScan ? completed : "没有待更新的资料";
        return task.Counts[(int)MetadataResultKind.Updated] == task.Total && task.PictureWarnings == 0
            ? completed : task.IsScan ? "扫描已完成，部分资料待处理" : "资料更新完成，有条目待处理";
    }

    private async Task ScrapeAsync(ScanTask task, bool force, IReadOnlySet<string>? selected, CancellationToken ct)
    {
        task.State = "正在获取海报与资料";
        if (force && selected == null) store.RefreshParsedNames(task.Source);
        var pending = store.PendingMetadataFor(task.Source.Id).ToDictionary(x => x.AssetId);
        List<(string Id, string Path)> queue = selected != null
            ? pending.Values.Where(item => selected.Contains(item.AssetId)).Select(item => (item.AssetId, item.Path)).ToList()
            : store.MetadataQueue(task.Source.Id, force);
        if (selected == null)
        {
            var queued = queue.Select(item => item.Id).ToHashSet();
            queue.AddRange(pending.Values.Where(item => !queued.Contains(item.AssetId)).Select(item => (item.AssetId, item.Path)));
        }
        task.Total = queue.Count;
        ScanChanged(task);
        if (queue.Count == 0) return;
        tmdb.CheckCredentials();
        long refresh = force ? tmdb.BeginRefresh() : -1;
        var last = System.Diagnostics.Stopwatch.StartNew();
        foreach (var (id, path) in queue)
        {
            ct.ThrowIfCancellationRequested();
            var asset = store.VisibleFile(task.Source.Id, id);
            var retry = pending.GetValueOrDefault(id);
            if (asset == null || asset.Missing || (asset.Matched && asset.ProviderId == null))
                RecordResult(task, new(id, DisplayPath(task.Source.Kind, path), MetadataResultKind.Skipped,
                    "文件已被排除、缺失或资料身份已被锁定。"));
            else if (retry != null && retry.Until > DateTimeOffset.UtcNow)
                RecordResult(task, new(id, DisplayPath(task.Source.Kind, asset.Path), MetadataResultKind.Deferred,
                    $"{retry.Reason} · {retry.Until.ToLocalTime():g} 后可重试。", Retry: true));
            else
                await UpdateAssetAsync(task, asset, retry?.ArtworkOnly == true, refresh, ct);

            if (last.ElapsedMilliseconds < 350) continue;
            ScanChanged(task);
            await Dispatcher.Yield(DispatcherPriority.Background);
            last.Restart();
        }
    }

    private async Task UpdateAssetAsync(ScanTask task, Asset asset, bool artworkOnly, long refresh, CancellationToken ct)
    {
        string path = DisplayPath(task.Source.Kind, asset.Path);
        int? provider = asset.ProviderId;
        var details = asset.Details;
        AutomaticMatch? match = null;
        if (!artworkOnly || details == null || provider == null)
        {
            MetadataCandidate? candidate;
            int? seriesProvider = null;
            try
            {
                if (provider is int id) candidate = await tmdb.DetailAsync(asset.Parsed, id, ct, refresh);
                else if ((seriesProvider = store.FindSeriesProvider(asset)) is int seriesId)
                {
                    candidate = await tmdb.DetailAsync(asset.Parsed, seriesId, ct, refresh);
                    match = candidate == null ? new(null, true, "同目录已绑定作品中无法确认本集的季集。") :
                        new(candidate, false, "已沿用同目录剧集绑定并核对季集。");
                }
                else
                {
                    match = await tmdb.MatchAutomaticAsync(asset, ct, refresh);
                    candidate = match.Candidate;
                }
            }
            catch (Exception error) when (error is TmdbDeferredException or TmdbRequestException or JsonException)
            {
                var (reason, until, retryable) = RequestFailure(error);
                store.DeferMetadata(asset, reason, until, false);
                RecordResult(task, new(asset.Id, path, retryable ? MetadataResultKind.Deferred : MetadataResultKind.Failed,
                    reason + RetryTime(until), Retry: true));
                return;
            }
            ct.ThrowIfCancellationRequested();
            if (candidate?.Details == null)
            {
                store.ClearMetadataRetry(asset);
                RecordResult(task, new(asset.Id, path, match?.NeedsReview == true || provider != null ?
                    MetadataResultKind.Review : MetadataResultKind.Unmatched,
                    match?.Reason ?? "TMDB 中的已绑定作品或季集无法确认。", Match: match));
                return;
            }
            if (!store.SaveScrapedMetadata(asset, candidate, reuseSeriesBinding: seriesProvider != null))
            {
                RecordResult(task, new(asset.Id, path, MetadataResultKind.Skipped, "文件或资料绑定已变化。"));
                return;
            }
            provider = candidate.Id;
            details = store.VisibleFile(task.Source.Id, asset.Id)?.Details ?? candidate.Details;
        }

        MediaDetails? pictures = null;
        string? warning = null;
        var next = DateTimeOffset.UtcNow;
        try
        {
            pictures = await tmdb.FetchArtworkAsync(details, artwork, ct, refresh);
            if (pictures.PosterPath != null && pictures.PosterKey == null || pictures.BackdropPath != null && pictures.BackdropKey == null)
                warning = "文字资料可用，部分图片未下载。";
        }
        catch (Exception error) when (error is TmdbDeferredException or TmdbRequestException or JsonException)
        {
            var failure = RequestFailure(error);
            warning = failure.Reason;
            next = failure.Until;
        }
        catch (TmdbAuthException)
        {
            RecordArtworkWarning("文字资料可用，图片请求需要 TMDB 授权。");
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!artworkOnly) RecordArtworkWarning("文字资料已保存，图片处理已取消。");
            throw;
        }
        if (pictures != null) store.SaveArtwork(asset, provider.Value, pictures);
        if (warning != null)
        {
            RecordArtworkWarning(warning);
            return;
        }
        store.ClearMetadataRetry(asset);
        RecordResult(task, new(asset.Id, path, MetadataResultKind.Updated,
            artworkOnly ? "已补齐图片。" : match?.Reason ?? "已更新已绑定作品。", Match: match));

        void RecordArtworkWarning(string reason)
        {
            store.DeferMetadata(asset, reason, next, true);
            RecordResult(task, new(asset.Id, path, MetadataResultKind.Updated, reason + RetryTime(next),
                Pictures: true, Retry: true, Match: match));
        }
    }

    private static (string Reason, DateTimeOffset Until, bool Retryable) RequestFailure(Exception error) => error switch
    {
        TmdbDeferredException deferred => (deferred.Message, deferred.Until, true),
        TmdbRequestException { Retryable: true } transient => (transient.Message, DateTimeOffset.UtcNow.AddMinutes(1), true),
        TmdbRequestException invalid => (invalid.Message, DateTimeOffset.UtcNow, false),
        _ => ("TMDB 返回了无法解析的响应。", DateTimeOffset.UtcNow, false)
    };

    private static string RetryTime(DateTimeOffset until) =>
        until > DateTimeOffset.UtcNow ? $" {until.ToLocalTime():g} 后可重试。" : "";

    private static void RecordResult(ScanTask task, MetadataResult result)
    {
        task.Results.Add(result);
        task.Counts[(int)result.Kind]++;
        if (result.Pictures) task.PictureWarnings++;
    }

    private void OpenLatestTask(object sender, RoutedEventArgs e)
    {
        if (TaskDetailsButton.Tag is ScanTask task) ShowTaskDetails(task);
    }

    private void ShowTaskDetails(ScanTask task)
    {
        var window = new Window { Owner = this, Title = $"{task.Source.Name} · 任务明细", Width = 820, Height = 620,
            MinWidth = 520, MinHeight = 400, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Style = (Style)FindResource(typeof(Window)) };
        var panel = new DockPanel { Margin = new Thickness(18) };
        WindowFrame.Install(window, panel, fullControls: false);
        var header = Note(TaskSummary(task) + (task.Error == null ? "" : "\n" + task.Error));
        DockPanel.SetDock(header, Dock.Top);
        panel.Children.Add(header);
        var actions = new WrapPanel();
        DockPanel.SetDock(actions, Dock.Bottom);
        panel.Children.Add(actions);
        var rows = task.Results.Select(result => (Text: $"{result.File} · {ResultLabel(result.Kind)} · {result.Reason}",
            Result: (MetadataResult?)result)).Concat(task.Notices.Select(note => (Text: note, Result: (MetadataResult?)null))).ToArray();
        var list = new ListBox { ItemsSource = rows.Select(x => x.Text).ToArray() };
        AutomationProperties.SetName(list, "资料结果与目录明细");
        var detail = Note("");
        detail.MaxHeight = 160;
        var evidencePane = new ScrollViewer { Content = detail, MaxHeight = 160, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        DockPanel.SetDock(evidencePane, Dock.Bottom);
        panel.Children.Add(evidencePane);
        panel.Children.Add(list);
        var correct = ActionButton(actions, "纠正所选资料", () =>
        {
            if (list.SelectedIndex < 0 || rows[list.SelectedIndex].Result?.AssetId is not { } id) return;
            var source = store.Sources().FirstOrDefault(x => x.Id == task.Source.Id);
            if (source != null && store.VisibleFile(source.Id, id) is { } asset)
            {
                window.Close();
                CorrectFile(new MediaRow(asset, source));
            }
        }, "square-pen");
        var retry = ActionButton(actions, "重试所选项", () =>
        {
            if (list.SelectedIndex >= 0 && rows[list.SelectedIndex].Result is { Retry: true, AssetId: { } id })
            {
                window.Close();
                RetryMetadata(task.Source, new HashSet<string> { id });
            }
        }, "rotate-ccw");
        if (task.Results.Any(x => x.Retry))
            ActionButton(actions, "重试所有待处理项", () =>
            {
                window.Close();
                RetryMetadata(task.Source, task.Results.Where(x => x.Retry).Select(x => x.AssetId!).ToHashSet());
            }, "rotate-ccw");
        ActionButton(actions, "关闭", window.Close);
        correct.IsEnabled = retry.IsEnabled = false;
        list.SelectionChanged += (_, _) =>
        {
            var result = list.SelectedIndex < 0 ? null : rows[list.SelectedIndex].Result;
            correct.IsEnabled = result?.Kind is MetadataResultKind.Review or MetadataResultKind.Unmatched;
            retry.IsEnabled = result?.Retry == true;
            if (result?.Match is { Query: { } query, Evidence: { } evidence })
                detail.Text = "查询 " + query + "\n" + string.Join("\n", evidence.Select(x =>
                    $"#{x.Id} {x.Title} ({x.Year?.ToString() ?? "年份未知"}) · 总分 {x.Score:F2} · 标题 {x.TitleScore:F2} · 目录 {x.ContextScore:F2} {x.Rejection}"));
            else detail.Text = list.SelectedIndex < 0 ? "" : rows[list.SelectedIndex].Text;
        };
        window.Show();
        list.Focus();
    }
}
