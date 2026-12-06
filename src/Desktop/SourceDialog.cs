using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using Muqi.Application;
using Muqi.Domain;
using Muqi.Infrastructure;
using Muqi.Ui;

namespace Muqi.Desktop;

internal sealed class SourceDialog : Window
{
    private readonly ComboBox type = new() { ItemsSource = new[] { "本地目录", "SMB 共享", "HTTPS WebDAV" }, MinHeight = 34 };
    private readonly ComboBox library = new() { ItemsSource = new[] { "电影", "剧集", "混合" }, MinHeight = 34 };
    private readonly TextBox location = new() { MaxLength = 32_000 };
    private readonly TextBox name = new() { MaxLength = 100 };
    private readonly TextBox username = new() { MaxLength = 256 };
    private readonly PasswordBox password = new() { MaxLength = 1200 };
    private readonly TextBox sample = new() { MaxLength = 32_000 };
    private readonly CheckBox metadata = new() { Content = "允许向 TMDB 发送清理后的片名、年份和外部 ID" };
    private readonly (ScanIncludes Flag, CheckBox Control)[] scanOptions =
    [
        (ScanIncludes.Extras, new() { Content = "扫描 Extras 目录" }),
        (ScanIncludes.Specials, new() { Content = "扫描 Specials 目录" }),
        (ScanIncludes.BonusFiles, new() { Content = "扫描 NCOP、NCED 和 Menu 等附加视频" })
    ];
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 8) };
    private readonly StackPanel form = new() { Margin = new Thickness(22) };
    private readonly Button pick;
    private readonly Button test;
    private readonly Button save;
    private readonly Func<MediaSource, MediaSource?> find;
    private readonly MediaSource? existing;
    private readonly CancellationTokenSource lifetime = new();
    private readonly string credential = Guid.NewGuid().ToString();
    private string temporaryCredential = "";
    public MediaSource? Result { get; private set; }
    public string? ReplacedCredential { get; private set; }

    public SourceDialog(Window owner, Func<MediaSource, MediaSource?> find, MediaSource? existing = null)
    {
        Owner = owner;
        this.find = find;
        this.existing = existing;
        Title = existing == null ? "添加媒体源" : "更新媒体源";
        Width = 545; SizeToContent = SizeToContent.Height; MaxHeight = SystemParameters.WorkArea.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Style = (Style)FindResource(typeof(Window));
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        scroll.Content = form;
        ResizeMode = ResizeMode.CanResize;
        WindowFrame.Install(this, scroll, fullControls: false);
        Field(form, "连接类型", type);
        Field(form, "显示名称", name);
        Field(form, "媒体目录", location);
        pick = new Button { Content = "浏览本地目录", Margin = new Thickness(0,4,0,0), HorizontalAlignment = HorizontalAlignment.Left };
        pick.Click += (_, _) =>
        {
            var dialog = new OpenFolderDialog { Title = "选择媒体目录" };
            if (dialog.ShowDialog(this) == true) location.Text = dialog.FolderName;
        };
        form.Children.Add(pick);
        Field(form, "用户名（可选）", username);
        Field(form, "密码或应用专用密码（可选）", password);
        Field(form, "用于读取测试的相对视频路径（可选）", sample);
        Field(form, "库类型", library);
        library.SelectionChanged += (_, _) => InvalidateTest();
        form.Children.Add(metadata);
        foreach (var (flag, control) in scanOptions)
        {
            control.IsChecked = existing?.Include.HasFlag(flag) == true;
            control.Checked += (_, _) => InvalidateTest();
            control.Unchecked += (_, _) => InvalidateTest();
            form.Children.Add(control);
        }
        form.Children.Add(status);
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        form.Children.Add(actions);
        test = new Button { Content = "测试连接", Margin = new Thickness(0,0,8,0), IsDefault = true };
        save = new Button { Content = "保存并扫描", IsEnabled = false, Style = (Style)FindResource("Primary") };
        test.Click += TestAsync;
        save.Click += (_, _) => { DialogResult = true; };
        actions.Children.Add(test);
        actions.Children.Add(save);
        type.SelectionChanged += (_, _) => { UpdateFields(); InvalidateTest(); };
        location.TextChanged += (_, _) => InvalidateTest();
        name.TextChanged += (_, _) => InvalidateTest();
        username.TextChanged += (_, _) => InvalidateTest();
        password.PasswordChanged += (_, _) => InvalidateTest();
        sample.TextChanged += (_, _) => InvalidateTest();
        metadata.Checked += (_, _) => InvalidateTest();
        metadata.Unchecked += (_, _) => InvalidateTest();
        type.SelectedIndex = existing == null ? 0 : (int)existing.Kind;
        library.SelectedIndex = existing == null ? 0 : (int)existing.Library;
        name.Text = existing?.Name ?? "";
        location.Text = existing?.Root ?? "";
        metadata.IsChecked = existing?.MetadataEnabled ?? false;
        if (existing != null) { type.IsEnabled = false; location.IsReadOnly = true; pick.IsEnabled = false; }
        UpdateFields();
        Closed += (_, _) =>
        {
            lifetime.Cancel();
            if (DialogResult != true) WindowsCredentials.Delete(temporaryCredential);
            lifetime.Dispose();
        };
    }

    private void UpdateFields()
    {
        bool local = type.SelectedIndex == 0;
        username.IsEnabled = password.IsEnabled = !local;
        pick.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
    }

    private void InvalidateTest()
    {
        if (save == null) return;
        save.IsEnabled = false;
        Result = null;
        if (test.IsEnabled) status.Text = library.SelectedIndex == 2
            ? "仅以只读方式访问视频。混合库的自动匹配更容易出现歧义。"
            : "仅以只读方式访问视频。";
    }

    private async void TestAsync(object sender, RoutedEventArgs e)
    {
        form.IsEnabled = false;
        InvalidateTest();
        status.Text = "正在启动媒体源宿主…";
        var token = lifetime.Token;
        try
        {
            var kind = (SourceKind)type.SelectedIndex;
            string root = kind == SourceKind.WebDav ? SourcePaths.DavRoot(location.Text).AbsoluteUri
                : SourcePaths.FileRoot(location.Text, kind == SourceKind.Smb);
            string display = name.Text.Trim();
            if (display.Length == 0) display = kind == SourceKind.WebDav ? new Uri(root).Host : Path.GetFileName(root.TrimEnd('\\'));
            if (display.Length == 0) display = root;
            if (display == "@direct") throw new ArgumentException("请选择其他显示名称。");
            var source = new MediaSource(Guid.NewGuid().ToString(), kind, (LibraryKind)library.SelectedIndex, display, root);
            var matchingSource = find(source);
            if (existing != null && matchingSource != null && matchingSource.Id != existing.Id)
                throw new ArgumentException("此目录已登记为所选库类型。");
            var previous = existing ?? matchingSource;
            string reference = previous?.CredentialRef ?? "";
            WindowsCredentials.Delete(temporaryCredential);
            temporaryCredential = "";
            if (kind != SourceKind.Local && (username.Text.Length > 0 || password.Password.Length > 0))
            {
                if (username.Text.Trim().Length == 0 || (kind == SourceKind.WebDav && username.Text.Contains(':')))
                    throw new ArgumentException("请输入有效的用户名。");
                WindowsCredentials.Write(credential, new Secret(username.Text.Trim(), password.Password));
                reference = temporaryCredential = credential;
            }
            else if (kind != SourceKind.Local && existing != null && reference.Length > 0 && MessageBox.Show(this,
                "是否继续使用已保存的凭据？选择“否”将以当前 Windows 身份或匿名方式测试。", Title,
                MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.No) reference = "";

            string relative = sample.Text.Trim();
            Asset? probe = null;
            source = source with { Id = previous?.Id ?? source.Id, Root = previous?.Root ?? root, CredentialRef = reference,
                Health = "Online", MetadataEnabled = metadata.IsChecked == true,
                Include = scanOptions.Where(x => x.Control.IsChecked == true)
                    .Aggregate(ScanIncludes.None, (current, option) => current | option.Flag) };
            if (relative.Length > 0)
            {
                string fileName;
                if (kind == SourceKind.WebDav)
                {
                    var uri = SourcePaths.DavChild(new Uri(root), new Uri(root), relative);
                    relative = uri.AbsolutePath[new Uri(root).AbsolutePath.Length..];
                    fileName = Uri.UnescapeDataString(uri.Segments[^1]);
                }
                else fileName = Path.GetFileName(SourcePaths.FileChild(root, relative));
                if (!Names.IsVideo(fileName)) throw new ArgumentException("请选择可识别的视频文件用于测试。");
                probe = new Asset("", source.Id, relative, fileName, "", -1, 0, null, false, Names.Parse(fileName, source.Library));
            }

            await using var host = await ChildHost.StartAsync("SourceHost", token);
            status.Text = "正在测试目录列表与读取权限…";
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(35));
            await host.Channel.SendAsync("source", new SourceRequest(source, "probe", probe), timeout.Token);
            var response = await host.Channel.ReadAsync(timeout.Token);
            if (response.Type == "error") throw new IOException(HostChannel.Payload<string>(response));
            var result = HostChannel.Payload<ProbeResult>(response);
            Result = source;
            ReplacedCredential = previous is { CredentialRef.Length: > 0 } && previous.CredentialRef != reference ? previous.CredentialRef : null;
            status.Text = result.Seekable switch
            {
                true => $"目录可访问，已验证随机读取：{result.Sample}",
                false => $"目录可访问，样例只能顺序读取：{result.Sample}",
                null => "目录可访问。当前目录没有可测试的视频，可以保存并扫描子目录。"
            };
            save.IsEnabled = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (OperationCanceledException) { status.Text = "媒体源目录或样例文件读取超时。"; }
        catch (Exception error) when (error is ArgumentException or IOException or System.ComponentModel.Win32Exception)
        {
            status.Text = error is EndOfStreamException ? "媒体源宿主提前退出。" : error.Message;
        }
        finally { form.IsEnabled = true; }
    }

    internal static void Field(Panel panel, string text, Control input)
    {
        var label = new Label { Content = text, Target = input, Padding = new Thickness(0,7,0,4) };
        label.SetResourceReference(Label.ForegroundProperty, "Ink");
        AutomationProperties.SetName(input, text);
        panel.Children.Add(label);
        panel.Children.Add(input);
    }
}

