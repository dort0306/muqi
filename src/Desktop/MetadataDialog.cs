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
    private readonly ListBox candidates;
    private readonly TextBlock status;
    private readonly TmdbClient client;
    private readonly Asset asset;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Button save;
    private int? provider;
    public MediaDetails? Details { get; private set; }
    public string SelectedTitle => title.Text.Trim();
    public string? SelectedOverview => string.IsNullOrWhiteSpace(overview.Text) ? null : overview.Text.Trim();
    public int? Provider => provider;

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
        save.Click += (_, _) => { if (SelectedTitle.Length > 0) DialogResult = true; };
        stack.Children.Add(save);
        title.TextChanged += (_, _) => save.IsEnabled = SelectedTitle.Length > 0;
        Closed += (_, _) => { lifetime.Cancel(); lifetime.Dispose(); };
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
        button.IsEnabled = save.IsEnabled = false;
        try
        {
            var selected = await client.DetailAsync(asset.Parsed, row.Value.Id, lifetime.Token);
            if (selected == null) { status.Text = "候选类别或剧集坐标与当前文件不符。"; return; }
            title.Text = selected.Title;
            overview.Text = selected.Overview ?? "";
            provider = selected.Id;
            Details = selected.Details;
            status.Text = $"已选 {selected.Title}（{selected.Year?.ToString() ?? "年份未知"}）。";
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            status.Text = ex is IOException ? ex.Message : "TMDB 暂不可用。";
        }
        finally { button.IsEnabled = true; save.IsEnabled = SelectedTitle.Length > 0; }
    }

    private sealed record CandidateRow(MetadataCandidate Value)
    {
        public string Label => $"{Value.Title} · {Value.Year?.ToString() ?? "年份未知"} · {Value.Original}";
    }
}

