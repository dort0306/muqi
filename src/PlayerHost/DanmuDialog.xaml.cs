using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Xml;
using Microsoft.Win32;
using Muqi.Domain;
using Muqi.Infrastructure;
using Muqi.Ui;

namespace Muqi.PlayerHost;

internal partial class DanmuDialog : Window
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly DanmuService? service;
    private bool busy;
    public DanmuOverlay? Overlay { get; private set; }

    public DanmuDialog(string title, string? serverAddress)
    {
        InitializeComponent();
        FocusFeedback.Track(this);
        Query.Text = title;
        try
        {
            if (!string.IsNullOrWhiteSpace(serverAddress)) service = new DanmuService(serverAddress);
            if (service == null) Status.Text = "请在媒体库「设置 → 弹幕」中保存服务器地址，或打开本地 XML。";
        }
        catch (ArgumentException)
        {
            Status.Text = "无法使用已保存的服务地址，请在媒体库「设置 → 弹幕」中检查。";
        }
        SetBusy(false);
        Closed += (_, _) => { lifetime.Cancel(); lifetime.Dispose(); };
    }

    private void InvalidateSearch(object sender, TextChangedEventArgs args)
    {
        if (Episodes != null) Episodes.ItemsSource = null;
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs args) =>
        Load.IsEnabled = !busy && Episodes.SelectedItem is DanmuEpisode;

    private async void SearchClick(object sender, RoutedEventArgs args) => await RunAsync(async cancellation =>
    {
        Episodes.ItemsSource = null;
        string title = Query.Text.Trim();
        if (title.Length == 0) throw new ArgumentException("请填写要搜索的片名或剧名。");
        if (service == null) return;
        var results = await service.SearchAsync(title, cancellation);
        cancellation.ThrowIfCancellationRequested();
        Episodes.ItemsSource = results;
        Status.Text = results.Count == 0 ? "没有找到分集，请调整片名后重试。" : $"找到 {results.Count} 个分集，请选择要加载的一集。";
    });

    private async void LoadClick(object sender, RoutedEventArgs args)
    {
        if (service == null || Episodes.SelectedItem is not DanmuEpisode episode) return;
        await RunAsync(async cancellation =>
        {
            var comments = await service.LoadAsync(episode.Id, cancellation);
            await AcceptAsync(comments, cancellation);
        });
    }

    private async void LocalClick(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFileDialog { Title = "打开本地弹幕", Filter = "Bilibili XML 弹幕|*.xml" };
        if (picker.ShowDialog(this) != true) return;
        string path = picker.FileName;
        await RunAsync(async cancellation =>
        {
            var comments = await Task.Run(() =>
            {
                using var input = File.OpenRead(path);
                if (input.Length > DanmuXml.MaxBytes) throw new InvalidDataException("弹幕文件超过 8 MiB。");
                return DanmuXml.Read(input, cancellation);
            }, cancellation);
            await AcceptAsync(comments, cancellation);
        });
    }

    private async Task AcceptAsync(List<DanmuComment> comments, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (comments.Count == 0) throw new InvalidDataException("没有可显示的弹幕。");
        Overlay = await Task.Run(() => new DanmuOverlay(comments), cancellation);
        cancellation.ThrowIfCancellationRequested();
        DialogResult = true;
    }

    private async Task RunAsync(Func<CancellationToken, Task> operation)
    {
        if (busy) return;
        SetBusy(true);
        Status.Text = "正在读取…";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        try { await operation(deadline.Token); }
        catch (OperationCanceledException) { Status.Text = "读取已取消或超时，可重试。"; }
        catch (HttpRequestException error) { Status.Text = error.StatusCode is { } code ? $"服务返回 HTTP {(int)code}，请检查地址及访问权限。" : HttpTransport.Explain(error, "弹幕服务"); }
        catch (Exception error) when (error is XmlException or JsonException) { Status.Text = "弹幕服务或文件的格式无法识别。"; }
        catch (Exception error) when (error is ArgumentException or InvalidDataException) { Status.Text = error.Message; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Status.Text = "无法读取弹幕，请检查大小和读取权限。"; }
        finally { SetBusy(false); }
    }

    private void SetBusy(bool value)
    {
        busy = value;
        Query.IsEnabled = Search.IsEnabled = Episodes.IsEnabled = !busy && service != null;
        Local.IsEnabled = !busy;
        Load.IsEnabled = !busy && Episodes.SelectedItem is DanmuEpisode;
    }
}
