using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using Muqi.Application;
using Muqi.Domain;
using Muqi.Infrastructure;

namespace Muqi.Desktop;

internal sealed class MetadataDialog : Window
{
    private readonly TextBox title;
    private readonly TextBox overview;
    private readonly TextBox? season;
    private readonly TextBox? episodes;
    private readonly ListBox candidates;
    private readonly TextBlock status;
    private readonly TmdbClient client;
    private readonly Asset asset;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Button save;
    private int? provider;
    private bool coordinatesEdited;
    public MediaDetails? Details { get; private set; }
    public string SelectedTitle => title.Text.Trim();
    public string? SelectedOverview => string.IsNullOrWhiteSpace(overview.Text) ? null : overview.Text.Trim();
    public int? Provider => provider;
    public EpisodeCoordinates? Coordinates { get; private set; }
    public bool CoordinatesOnly { get; private set; }

    public MetadataDialog(Window owner, Asset asset, TmdbClient client, bool online)
    {
        this.asset = asset;
        this.client = client;
        provider = asset.ProviderId;
        Owner = owner;
        Title = "纠正资料";
        Width = 530; Height = 575;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Style = (Style)FindResource(typeof(Window));
        var stack = new StackPanel { Margin = new Thickness(20) };
        Content = new ScrollViewer { Content = stack };
        title = new TextBox { Text = asset.Title, MaxLength = 256 };
        overview = new TextBox { Text = asset.Overview ?? "", MaxLength = 8192, Height = 100,
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        SourceDialog.Field(stack, "标题", title);
        SourceDialog.Field(stack, "简介", overview);
        if (asset.Parsed.Kind == LibraryKind.Tv && asset.ProviderId == null)
        {
            season = new TextBox { Text = asset.Parsed.Season?.ToString() ?? "", MaxLength = 3 };
            episodes = new TextBox { Text = string.Join(", ", asset.Parsed.Episodes), MaxLength = 60 };
            SourceDialog.Field(stack, "季号（0 为特别篇）", season);
            SourceDialog.Field(stack, "集号（可用逗号分隔）", episodes);
            season.TextChanged += CoordinatesChanged;
            episodes.TextChanged += CoordinatesChanged;
            var confirm = new Button { Content = "只确认季集", HorizontalAlignment = HorizontalAlignment.Left };
            confirm.Click += (_, _) =>
            {
                if (!ReadCoordinates(out var coordinates)) return;
                Coordinates = coordinates;
                CoordinatesOnly = true;
                DialogResult = true;
            };
            stack.Children.Add(confirm);
        }
        var lookup = new Button { Content = "用当前标题搜索 TMDB", Margin = new Thickness(0,8,0,6), IsEnabled = online };
        lookup.Click += SearchAsync;
        stack.Children.Add(lookup);
        candidates = new ListBox { MinHeight = 105, MaxHeight = 150, DisplayMemberPath = nameof(CandidateRow.Label) };
        stack.Children.Add(candidates);
        var choose = new Button { Content = "使用选中候选", Margin = new Thickness(0,6,0,0), IsEnabled = false };
        choose.Click += ChooseAsync;
        candidates.SelectionChanged += (_, _) => choose.IsEnabled = candidates.SelectedItem != null;
        stack.Children.Add(choose);
        status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,8,0,8),
            Text = online ? "资料保存后，后台扫描会保留你的修改。" : "该媒体源的联网元数据已关闭。可直接编辑并保存。" };
        stack.Children.Add(status);
        save = new Button { Content = "保存并锁定", Style = (Style)FindResource("Primary"), IsDefault = true };
        save.Click += (_, _) =>
        {
            if (SelectedTitle.Length == 0) return;
            if (coordinatesEdited)
            {
                if (!ReadCoordinates(out var coordinates)) return;
                Coordinates = coordinates;
            }
            DialogResult = true;
        };
        stack.Children.Add(save);
        title.TextChanged += (_, _) => save.IsEnabled = SelectedTitle.Length > 0;
        Closed += (_, _) => { lifetime.Cancel(); lifetime.Dispose(); };
    }

    private void CoordinatesChanged(object sender, TextChangedEventArgs e)
    {
        coordinatesEdited = true;
        Coordinates = null;
        if (Details == null) return;
        provider = asset.ProviderId;
        Details = null;
        status.Text = "季集已修改，请重新核对 TMDB 候选。";
    }

    private bool ReadCoordinates(out EpisodeCoordinates? coordinates)
    {
        coordinates = null;
        if (season == null || episodes == null) return true;
        var fields = episodes.Text.Split([',', '，', '、'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        int[] numbers = new int[fields.Length];
        if (int.TryParse(season.Text.Trim(), out int number) && number is >= 0 and <= 999 &&
            fields.Length is >= 1 and <= 10)
        {
            for (int i = 0; i < fields.Length; i++)
                if (!int.TryParse(fields[i], out numbers[i]) || numbers[i] is < 0 or > 9999)
                {
                    status.Text = "请填写有效的集号。可用逗号分隔至多 10 集。";
                    return false;
                }
            coordinates = new(number, numbers);
            return true;
        }
        status.Text = "请填写季号和一至十个集号。";
        return false;
    }

    private async void SearchAsync(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        button.IsEnabled = false;
        status.Text = "正在查询 TMDB…";
        try
        {
            string query = SelectedTitle;
            if (query.Length == 0) { status.Text = "请输入标题。"; return; }
            var list = await client.SearchAsync(asset.Parsed, query, lifetime.Token);
            candidates.ItemsSource = list.Select(x => new CandidateRow(x)).ToArray();
            status.Text = list.Count == 0 ? "没有找到候选。" : "核对标题和年份，然后选择候选。";
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            status.Text = ex is IOException ? ex.Message : "TMDB 暂不可用。";
        }
        finally { button.IsEnabled = true; }
    }

    private async void ChooseAsync(object sender, RoutedEventArgs e)
    {
        if (candidates.SelectedItem is not CandidateRow row) return;
        var button = (Button)sender;
        if (!ReadCoordinates(out var coordinates)) return;
        button.IsEnabled = save.IsEnabled = false;
        if (season != null) season.IsEnabled = false;
        if (episodes != null) episodes.IsEnabled = false;
        try
        {
            var parsed = coordinates?.Apply(asset.Parsed) ?? asset.Parsed;
            var selected = await client.DetailAsync(parsed, row.Value.Id, lifetime.Token);
            if (selected == null) { status.Text = "候选类别或剧集坐标与当前文件不符。"; return; }
            title.Text = selected.Title;
            overview.Text = selected.Overview ?? "";
            provider = selected.Id;
            Details = selected.Details;
            Coordinates = coordinates;
            status.Text = $"已选 {selected.Title}（{selected.Year?.ToString() ?? "年份未知"}）。";
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            status.Text = ex is IOException ? ex.Message : "TMDB 暂不可用。";
        }
        finally
        {
            if (season != null) season.IsEnabled = true;
            if (episodes != null) episodes.IsEnabled = true;
            button.IsEnabled = true;
            save.IsEnabled = SelectedTitle.Length > 0;
        }
    }

    private sealed record CandidateRow(MetadataCandidate Value)
    {
        public string Label => $"{Value.Title} · {Value.Year?.ToString() ?? "年份未知"} · {Value.Original}";
    }
}

