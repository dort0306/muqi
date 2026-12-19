using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Muqi.Domain;
using Muqi.Ui;

namespace Muqi.Desktop;

public partial class MainWindow
{
    private (string Page, string Query, string? Series, int? Season, int Index)? gallerySelectionScope;
    private bool rebuildingGallery;
    private bool marqueeActive;
    private bool selectionDeferred;
    private Point? marqueeStart;
    private Rect marqueeViewport;
    private ModifierKeys marqueeModifiers;
    private HashSet<MediaRow> marqueeOriginal = [];
    private bool marqueeBlank;

    private static bool SupportsBatch(string page) => page is "电影" or "剧集" or "待确认";
    private static string MediaSelectionKey(MediaRow row) => row.Series?.Key ?? row.Asset.Id;

    private void UpdateBatchCommands()
    {
        int count = MediaList.SelectedItems.Count;
        BatchButton.Visibility = SupportsBatch(Page) ? Visibility.Visible : Visibility.Collapsed;
        BatchButton.IsEnabled = count > 0;
        BatchButton.Content = count > 1 ? $"批量编辑（{count} 项）" : "批量编辑";
        DetailCommands.IsEnabled = count < 2;
    }

    private void BeginMediaMarquee(object sender, MouseButtonEventArgs e)
    {
        if (!SupportsBatch(Page) || e.ClickCount != 1 || e.OriginalSource is not DependencyObject source) return;
        for (DependencyObject? node = source; node is Visual; node = VisualTreeHelper.GetParent(node))
        {
            if (node is ScrollBar) return;
            if (node == MediaList) break;
        }
        if (FindMediaViewport(MediaList) is not { } viewport) return;
        marqueeViewport = new Rect(viewport.TranslatePoint(new Point(), MediaList), viewport.RenderSize);
        var point = e.GetPosition(MediaList);
        if (!marqueeViewport.Contains(point)) return;
        marqueeStart = point;
        marqueeModifiers = Keyboard.Modifiers;
        marqueeOriginal = MediaList.SelectedItems.OfType<MediaRow>().ToHashSet();
        marqueeBlank = ItemsControl.ContainerFromElement(MediaList, source) == null;
    }

    private static ScrollContentPresenter? FindMediaViewport(DependencyObject element)
    {
        if (element is ScrollContentPresenter presenter) return presenter;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            if (FindMediaViewport(VisualTreeHelper.GetChild(element, i)) is { } viewport) return viewport;
        return null;
    }

    private void MoveMediaMarquee(object sender, MouseEventArgs e)
    {
        if (marqueeStart is not { } start) return;
        if (e.LeftButton != MouseButtonState.Pressed) { ResetMediaMarquee(); return; }
        Point pointer = e.GetPosition(MediaList);
        if (!marqueeActive)
        {
            if (Math.Abs(pointer.X - start.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(pointer.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            if (!MediaList.CaptureMouse()) return;
            marqueeActive = true;
        }
        UpdateMediaMarquee(start, pointer);
        e.Handled = true;
    }

    private void UpdateMediaMarquee(Point start, Point pointer)
    {
        var end = new Point(Math.Clamp(pointer.X, marqueeViewport.Left, marqueeViewport.Right),
            Math.Clamp(pointer.Y, marqueeViewport.Top, marqueeViewport.Bottom));
        var box = new Rect(start, end);
        Canvas.SetLeft(MediaMarquee, box.X);
        Canvas.SetTop(MediaMarquee, box.Y);
        MediaMarquee.Width = box.Width;
        MediaMarquee.Height = box.Height;
        MediaMarquee.Visibility = Visibility.Visible;

        var hit = MediaList.Items.OfType<MediaRow>().Where(row =>
            MediaList.ItemContainerGenerator.ContainerFromItem(row) is ListBoxItem item &&
            box.IntersectsWith(new Rect(item.TranslatePoint(new Point(), MediaList), item.RenderSize)));
        var selection = hit.ToHashSet();
        if (marqueeModifiers.HasFlag(ModifierKeys.Control)) selection.SymmetricExceptWith(marqueeOriginal);
        else if (marqueeModifiers.HasFlag(ModifierKeys.Shift)) selection.UnionWith(marqueeOriginal);
        ApplyMediaSelection(selection);
    }

    private void EndMediaMarquee(object sender, MouseButtonEventArgs e)
    {
        if (marqueeStart == null) return;
        if (marqueeActive) e.Handled = true;
        else if (marqueeBlank && marqueeModifiers == ModifierKeys.None) MediaList.UnselectAll();
        ResetMediaMarquee();
    }

    private void MediaMarqueeCaptureLost(object sender, MouseEventArgs e)
    {
        if (marqueeActive && Mouse.Captured != MediaList) ResetMediaMarquee();
    }

    private void CancelMediaMarquee()
    {
        ApplyMediaSelection(marqueeOriginal);
        ResetMediaMarquee();
    }

    private void ResetMediaMarquee(bool refreshSelection = true)
    {
        bool wasActive = marqueeActive;
        bool updateSelection = selectionDeferred;
        marqueeStart = null;
        marqueeActive = selectionDeferred = false;
        marqueeOriginal.Clear();
        MediaMarquee.Visibility = Visibility.Collapsed;
        if (wasActive && Mouse.Captured == MediaList) MediaList.ReleaseMouseCapture();
        if (refreshSelection && (wasActive || updateSelection)) RefreshAssetSelection();
    }

    private void ApplyMediaSelection(IEnumerable<MediaRow> rows)
    {
        var selected = MediaList.SelectedItems.OfType<MediaRow>().ToHashSet();
        var desired = rows.ToHashSet();
        foreach (var row in desired.Except(selected)) MediaList.SelectedItems.Add(row);
        foreach (var row in selected.Except(desired)) MediaList.SelectedItems.Remove(row);
    }

    private void OpenBatchMenu(object sender, RoutedEventArgs e)
    {
        var menu = (ContextMenu)FindResource("MediaMenu");
        PopulateBatchMenu(menu);
        menu.PlacementTarget = BatchButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void PopulateBatchMenu(ContextMenu menu)
    {
        var rows = MediaList.SelectedItems.OfType<MediaRow>().ToArray();
        Add("批量修改标题或简介…", EditBatchMetadata);
        Add("标记为已看", assets => SaveBatchWatched(assets, true));
        Add("标记为未看", assets => SaveBatchWatched(assets, false));

        void Add(string title, Action<Asset[]> edit)
        {
            var item = new MenuItem { Header = title };
            item.Click += (_, _) =>
            {
                try
                {
                    var assets = rows.SelectMany(row => row.Series is { } series ? store.SeriesFiles(series.Key) : [row.Asset])
                        .DistinctBy(asset => asset.Id).ToArray();
                    if (assets.Length > 0) edit(assets);
                }
                catch (IOException error) { SetStatus($"无法读取所选视频。{error.Message}"); }
            };
            menu.Items.Add(item);
        }
    }

    private void EditBatchMetadata(Asset[] assets)
    {
        var dialog = new Window
        {
            Owner = this, Title = "批量修改资料", Width = 480, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Style = (Style)FindResource(typeof(Window))
        };
        var panel = new StackPanel { Margin = new Thickness(18) };
        WindowFrame.Install(dialog, panel, fullControls: false);
        panel.Children.Add(Note($"将修改 {assets.Length} 个视频，并锁定这些视频的标题和简介。"));
        var title = new TextBox { MaxLength = 256 };
        SourceDialog.Field(panel, "新标题（留空保留各自的标题）", title);
        var changeOverview = new CheckBox { Content = "修改简介（留空可清除简介）" };
        panel.Children.Add(changeOverview);
        var overview = new TextBox { MaxLength = 8192, Height = 96, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            IsEnabled = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        System.Windows.Automation.AutomationProperties.SetName(overview, "新简介");
        panel.Children.Add(overview);
        var save = ActionButton(panel, "保存批量修改", () => dialog.DialogResult = true);
        save.IsDefault = true;
        save.IsEnabled = false;
        void UpdateFields()
        {
            overview.IsEnabled = changeOverview.IsChecked == true;
            save.IsEnabled = overview.IsEnabled || !string.IsNullOrWhiteSpace(title.Text);
        }
        title.TextChanged += (_, _) => UpdateFields();
        changeOverview.Checked += (_, _) => UpdateFields();
        changeOverview.Unchecked += (_, _) => UpdateFields();
        if (dialog.ShowDialog() != true) return;

        try
        {
            store.EditMetadata(assets, string.IsNullOrWhiteSpace(title.Text) ? null : title.Text.Trim(),
                changeOverview.IsChecked == true, string.IsNullOrWhiteSpace(overview.Text) ? null : overview.Text.Trim());
            RefreshLibrary();
            SetStatus($"已修改 {assets.Length} 个视频的资料。");
        }
        catch (IOException error) { SetStatus($"无法保存批量修改。{error.Message}"); }
    }

    private void SaveBatchWatched(Asset[] assets, bool watched)
    {
        try
        {
            store.SetWatched(assets, watched);
            RefreshLibrary();
            SetStatus($"已将 {assets.Length} 个视频标记为{(watched ? "已看" : "未看")}。");
        }
        catch (IOException error) { SetStatus($"无法保存观看状态。{error.Message}"); }
    }
}
