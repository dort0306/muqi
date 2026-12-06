# 栖幕 Muqi

Muqi 是面向 Windows 11 x64 的本地优先媒体播放器。可以打开本地视频，也可以扫描本地目录、SMB 共享和 HTTPS WebDAV，在同一媒体库中浏览电影与剧集。播放器和媒体源各自运行在独立宿主进程中，观看进度由桌面进程保存到本机 SQLite。

v0.1.3 新增播放器弹幕，支持自建服务搜索和本地 Bilibili XML 文件。v0.1.2 改善动漫命名识别、原盘附加素材排除，以及 TMDB 资料更新的容错和任务反馈。 [v0.1.2 版本计划](ROADMAP.md)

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

## 打包便携版

Release 构建、文件收集、ZIP 压缩和 SHA-256 清单由脚本完成，产物输出到 `artifacts`。

```powershell
.\packaging\pack-release.ps1
```

输出 `artifacts\muqi-portable-win-x64`（解压即可运行的 18 个文件）、同名 ZIP 与 `.sha256.txt` 清单。包内不含 PDB，也不含 `libmpv-2.dll`；启动说明与许可文本取自 `packaging/README.portable.md`、`LICENSE` 和 `licenses/Lucide.txt`。

## 使用

1. 点击「打开本地视频」直接观看，或点击「添加媒体源」创建长期使用的媒体库。SMB 路径采用 `\\server\share\folder`。WebDAV 使用最终 HTTPS 目录 URL，服务器证书需受 Windows 信任。
2. 选择库类型，执行「测试连接」后保存。可以指定测试视频的相对路径。不指定时，会尝试读取根目录中的首个候选视频。扫描期间可以播放已入库的文件。
3. 首页显示继续观看与最近添加。可在海报视图和列表视图间切换，选中影片查看背景图、简介和播放入口。`Ctrl+F` 搜索本地媒体库。进入「剧集」后，每部剧显示一张竖版封面。单击选中剧集并更新上方资料，双击进入分集。选择季后即可浏览单集的 16:9 视频截图、集号和进度。已匹配 TMDB 且允许联网资料的剧集会按需获取本季简介和海报，之后可离线查看。某项季资料缺失时会显示已有的整剧资料。可用顶部的刷新按钮重新获取当前季资料。 [TMDB 季详情接口](https://developer.themoviedb.org/reference/tv-season-details)
4. 播放时自动识别内嵌字幕，以及本地、SMB、WebDAV 同目录的同名外挂字幕。例如 `影片.mkv` 可关联 `影片.srt` 和 `影片.zh-Hans.ass`。点击「字幕」或按 `J` 查看内嵌与外挂轨道、切换语言，或关闭字幕。
5. 有明确章节或手工标记时，「跳过片头」或「跳过片尾」会出现在画面右下角，8 秒未点击自动隐藏。可在主界面「设置 → 播放与扫描」或播放器「播放设置」关闭提示。已确认片段的自动跳过另有开关，跳过后 5 秒内可撤销。
6. 支持随机读取的文件可以点击进度条直接定位，或拖动进度条查看目标画面，松手后跳转。点击或拖动音量条可设置音量，下次打开播放器会恢复上次的音量。空格键切换播放与暂停，双击画面或按 `F` 切换全屏和窗口，左右方向键前后 10 秒，`M` 静音，`A` 打开音轨菜单。窗口播放时，单行控制栏始终显示在画面下方。全屏时，视频使用整个屏幕，控制栏覆盖在画面底部，播放中闲置 3 秒后隐藏，移动鼠标或按键可唤回。前后跳转 10 秒及停止播放位于「播放设置」。WebDAV 视频可显式下载到本地后播放。
7. 在「设置」保存自己的 TMDB Read Access Token，再在媒体源中开启联网资料。新扫描会自动查找高置信匹配，获取海报、背景图、片长、评分、简介和演职员。已有媒体源可点「更新资料」补全。剧集或动漫目录可在「编辑与重试」切换为「剧集」库。可在「待确认」编辑资料或选择 TMDB 候选，手工保存的标题和简介会锁定。联网搜索仅发送清理后的片名、年份和外部 ID。
8. 在「设置 → 外观 → 主题」选择深色、浅色或跟随系统。媒体库和已打开的播放器会立即更新，重启后恢复上次选择。跟随系统使用 Windows 的应用颜色模式。
9. 扫描默认忽略带 `.nomedia` 的目录、名为 `Extras` 或 `Specials` 的子目录，以及名称明确的 NCOP、NCED 和 Menu 视频。「已排除」显示原因和恢复方法。可从媒体源设置调整默认规则，也可右键文件或单集手动排除。键盘选中条目后可按 `Shift+F10` 打开菜单。原视频和观看记录会保留。
10. 在「任务」或窗口底部的「任务明细」查看已更新、待确认、未匹配、已跳过、待重试和失败的条目。资料更新可取消，失败或图片未下载时可定向重试。TMDB 限流期间，任务会显示下次可试时间。仅有集号的文件可在「纠正资料」填入季集并点「只确认季集」，下次更新会按保存的坐标查找资料。

可在「设置 → 烂番茄评分」开启新鲜度与爆米花评分。选中已允许联网资料的媒体源条目时，应用按需查询，按标题或别名、年份和类型匹配。分集详情显示整部剧的评分。已取得的评分缓存在本地，可离线查看。搜索使用烂番茄网页的公开索引。 [RottenDouban 取数参考](https://github.com/LXJ070514/rottendouban)

TMDB 简介、海报、烂番茄搜索和 HTTPS WebDAV 请求默认使用 .NET 在 Windows 上的代理设置。设置代理后，重启 Muqi，再到「媒体源 → 更新资料」重试 TMDB。如果启动环境已配置 `HTTP_PROXY`、`HTTPS_PROXY` 或 `ALL_PROXY`，.NET 会优先读取这些变量。播放器直连本机环回媒体代理。 [Microsoft .NET 代理规则](https://learn.microsoft.com/en-us/dotnet/api/system.net.http.httpclient.defaultproxy?view=net-10.0)

数据保存在 `%LOCALAPPDATA%\Muqi`，其中 `artwork` 存放可离线显示的海报与背景图，默认缓存上限 2 GiB。 `episode-thumbnails` 按视频版本缓存剧集截图，上限 256 MiB。截图在浏览当前页时按需生成，提取期间仍可浏览界面，截图生成不会更改观看进度。数据库迁移到 schema 5 时保留旧库备份。凭据由 Windows 凭据管理器保存。数据库备份可在「设置」中导出，包含已登记目录、排除规则和观看记录。媒体库数据库未加密。应用默认不上传诊断或遥测。 [TMDB 应用认证说明](https://developer.themoviedb.org/docs/authentication-application)

### 播放弹幕

在媒体库「设置 → 弹幕」保存自建服务的部署根地址，按需在地址末尾带上令牌路径。远程部署使用 HTTPS，本机回环服务也支持 HTTP，例如 `http://127.0.0.1:9321`。地址保存在 Windows 凭据管理器。

勾选「自动匹配并加载弹幕」后，打开视频或切集时会按片名、年份和已识别的集数查询弹幕。有明确季号时一并发送，合并集可手动选择。开关默认关闭。

在播放器「播放设置 → 加载弹幕」可以手动搜索和选集，也可以点「打开本地 XML」选择 Bilibili 格式的文件离线显示。 [danmu_api 接口说明](https://github.com/huangxd-/danmu_api#功能)

滚动、顶部和底部弹幕随当前播放位置显示，可以与字幕同时开启。在「播放设置 → 显示弹幕」里可随时隐藏或恢复。弹幕选择仅对当前视频会话生效。每份弹幕上限为 8 MiB、10 万条，画面同一区域排满时会略过多出的弹幕。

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
