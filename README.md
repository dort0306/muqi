# 栖幕 Muqi

Muqi 是面向 Windows 11 x64 的本地优先媒体播放器。可以打开本地视频，也可以扫描本地目录、SMB 共享和 HTTPS WebDAV，在同一媒体库中浏览电影与剧集。播放器和媒体源各自运行在独立宿主进程中，观看进度由桌面进程保存到本机 SQLite。

## 构建与启动

需要 .NET 10 SDK、.NET 10 Windows Desktop Runtime 和 ASP.NET Core Runtime。项目锁定 SDK 10.0.302 特性带内的补丁版本。SQLite 使用 Windows 自带的 `winsqlite3.dll`，无需还原 NuGet 包。

播放还需要 Windows x64 版 `libmpv-2.dll`，客户端 API 主版本为 2。可以从 [mpv 安装页](https://mpv.io/installation/)列出的 Windows 构建来源取得开发包，然后在 Muqi 的「设置 → 播放引擎」选择 DLL，或者在构建时传入 DLL 路径。若构建另带运行依赖，请将其放在 DLL 同一目录。仓库不分发解码二进制。

```powershell
dotnet build .\muqi.slnx -c Release -m:1
.\src\Desktop\bin\Release\net10.0-windows\Muqi.exe
```

也可以将 DLL 复制到构建输出，随应用启动时加载。

```powershell
dotnet build .\muqi.slnx -c Release -m:1 -p:MuqiLibMpvPath="C:\path\to\libmpv-2.dll"
```

## 使用

1. 点击「打开本地视频」直接观看，或点击「添加媒体源」创建长期使用的媒体库。SMB 路径采用 `\\server\share\folder`。WebDAV 使用最终 HTTPS 目录 URL，服务器证书需受 Windows 信任。
2. 选择库类型，执行「测试连接」后保存。可以指定测试视频的相对路径。不指定时，会尝试读取根目录中的首个候选视频。扫描期间可以播放已入库的文件。
3. 首页显示继续观看与最近添加。可在海报视图和列表视图间切换，选中影片查看背景图、简介和播放入口。`Ctrl+F` 搜索本地媒体库。进入「剧集」后，每部剧显示一张竖版封面。点击封面进入分集，选择季后即可浏览单集的 16:9 视频截图、集号和进度。海报缺失时，封面会用该剧代表视频的截图补位。
4. 播放时自动识别内嵌字幕，以及本地、SMB、WebDAV 同目录的同名外挂字幕。例如 `影片.mkv` 可关联 `影片.srt` 和 `影片.zh-Hans.ass`。点击「字幕」或按 `J` 查看内嵌与外挂轨道、切换语言，或关闭字幕。
5. 有明确章节或手工标记时，「跳过片头」或「跳过片尾」会出现在画面右下角，8 秒未点击自动隐藏。可在主界面「设置 → 播放与扫描」或播放器「播放设置」关闭提示。已确认片段的自动跳过另有开关，跳过后 5 秒内可撤销。
6. 支持随机读取的文件可以点击进度条直接定位，或拖动进度条查看目标画面，松手后跳转。点击或拖动音量条可设置音量，下次打开播放器会恢复上次的音量。空格键切换播放与暂停，双击画面或按 `F` 切换全屏和窗口，左右方向键前后 10 秒，`M` 静音，`A` 打开音轨菜单。窗口播放时，单行控制栏始终显示在画面下方。全屏时，视频使用整个屏幕，控制栏覆盖在画面底部，播放中闲置 3 秒后隐藏，移动鼠标或按键可唤回。前后跳转 10 秒及停止播放位于「播放设置」。WebDAV 视频可显式下载到本地后播放。
7. 在「设置」保存自己的 TMDB Read Access Token，再在媒体源中开启联网资料。新扫描会自动查找高置信匹配，获取海报、背景图、片长、评分、简介和演职员。已有媒体源可点「更新资料」补全。剧集或动漫目录可在「编辑与重试」切换为「剧集」库。可在「待确认」编辑资料或选择 TMDB 候选，手工保存的标题和简介会锁定。联网搜索仅发送清理后的片名、年份和外部 ID。
8. 在「设置 → 外观 → 主题」选择深色、浅色或跟随系统。媒体库和已打开的播放器会立即更新，重启后恢复上次选择。跟随系统使用 Windows 的应用颜色模式。

TMDB 简介、海报和 HTTPS WebDAV 请求默认使用 .NET 在 Windows 上的代理设置。设置代理后，重启 Muqi，再到「媒体源 → 更新资料」重试。如果启动环境已配置 `HTTP_PROXY`、`HTTPS_PROXY` 或 `ALL_PROXY`，.NET 会优先读取这些变量。播放器直连本机环回媒体代理。 [Microsoft .NET 代理规则](https://learn.microsoft.com/en-us/dotnet/api/system.net.http.httpclient.defaultproxy?view=net-10.0)

数据保存在 `%LOCALAPPDATA%\Muqi`，其中 `artwork` 存放可离线显示的海报与背景图，默认缓存上限 2 GiB。 `episode-thumbnails` 按视频版本缓存剧集截图，上限 256 MiB。截图在浏览当前页时按需生成，提取期间仍可浏览界面，截图生成不会更改观看进度。数据库迁移到 schema 2 时保留旧库备份。凭据由 Windows 凭据管理器保存。数据库备份可在「设置」中导出，包含已登记目录和观看记录。媒体库数据库未加密。应用默认不上传诊断或遥测。 [TMDB 应用认证说明](https://developer.themoviedb.org/docs/authentication-application)

## 测试

```powershell
dotnet build .\muqi.slnx -c Release -m:1
.\tests\Contract\bin\Release\net10.0-windows\Contract.exe
```

契约测试需要当前用户能够启动子进程、创建命名管道及访问本机 `127.0.0.1`。测试使用临时目录和程序内的 WebDAV 响应数据。通过指定经校验的 DLL 和一段至少 6 秒的测试视频，可额外运行独立 PlayerHost 的本地与媒体代理播放测试。

```powershell
$env:MUQI_TEST_MPV_DLL = 'C:\path\to\libmpv-2.dll'
$env:MUQI_TEST_VIDEO = 'C:\path\to\sample.mp4'
.\tests\Contract\bin\Release\net10.0-windows\Contract.exe
```

本仓库当前交付的是按 PRD 构建的开发版。详见 [需求追踪与验证记录](docs/verification.md)，其中列出了部分实现、外部环境验证和发布条件。

This product uses the TMDB API but is not endorsed or certified by TMDB.

按钮使用 Lucide 0.468.0 图标，随程序离线加载。 [图标许可证](licenses/Lucide.txt)
