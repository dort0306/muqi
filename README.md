# 栖幕 Muqi

栖幕是一款面向 Windows 11 x64 的开源视频播放器。你可以直接打开视频，也可以把电脑、NAS 和 WebDAV 上的电影与剧集放进同一个媒体库，从首页继续上次的播放。

扫描和播放只会读取原始文件。观看进度保存在本机，离线播放本地视频无需配置任何在线服务。

## 快速开始

1. 在 [GitHub Releases](https://github.com/dort0306/muqi/releases) 查看便携版，下载 Windows x64 的 ZIP 包并完整解压。请保留目录中的所有配套文件。
2. 从 [.NET 10 下载页](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0) 安装 **Windows x64** 版的 **.NET Desktop Runtime** 和 **ASP.NET Core Runtime**。
3. 从 [mpv 安装页](https://mpv.io/installation/)列出的 Windows 构建来源获取 x64 开发包。将 `libmpv-2.dll` 和随附的运行依赖放到 `Muqi.exe` 所在目录。
4. 双击 `Muqi.exe`，点击「打开本地视频」，选择一个视频文件即可播放。

> 便携包不含播放引擎。如果已有 `libmpv-2.dll`，也可以在「设置 → 播放引擎」中选择它。请使用客户端 API 主版本为 2 的 x64 版本。

## 建立媒体库

点击「添加媒体源」，选择电影或剧集库，填写媒体位置，然后点击「测试连接」并保存。扫描过程中就能播放已入库的视频。

| 媒体位置 | 路径示例 |
| --- | --- |
| 本地文件夹 | `D:\Movies` |
| NAS 或 Windows 共享（SMB） | `\\nas\video\TV` |
| WebDAV | `https://example.com/dav/movies/` |

WebDAV 请填写最终的 HTTPS 目录地址，服务器证书须受 Windows 信任。

在首页查看「继续观看」和「最近添加」，按 `Ctrl+F` 搜索整个媒体库。双击剧集封面可以选季、选集。

### 获取海报和简介

在「设置」中保存自己的 [TMDB API 读取访问令牌](https://developer.themoviedb.org/docs/authentication-application)，再为需要的媒体源开启「联网资料」。新扫描的影片会自动尝试匹配，已有媒体源可以点击「更新资料」。

- **匹配有误**时，在「待确认」中选择正确条目，或手动修改标题和简介。
- **只有集号**时，在「纠正资料」中填写季号和集号，点击「只确认季集」后重新更新。
- **找不到文件**时，先查看「已排除」。扫描默认忽略带有 `.nomedia` 的目录、`Extras` 和 `Specials` 子目录，以及部分片头、片尾和菜单视频。特别篇也可能被排除，可在媒体源设置中调整规则。

如需查看烂番茄评分，可在「设置 → 烂番茄评分」中开启。已缓存的评分和海报可以离线查看。

## 播放功能

**字幕**　把外挂字幕放在视频旁边，例如 `影片.mkv` 搭配 `影片.zh-Hans.ass` 或 `影片.srt`。播放时按 `J` 切换内嵌字幕、外挂字幕或关闭字幕。

**弹幕**　在「播放设置 → 加载弹幕 → 打开本地 XML」中选择 Bilibili 格式的弹幕文件即可离线显示。也可以在「设置 → 弹幕」中填写自建 [danmu_api](https://github.com/huangxd-/danmu_api) 服务地址，手动搜索或开启自动匹配。自动匹配默认关闭。

**跳过片头片尾**　视频有明确的章节信息或手工标记时，画面右下角会出现跳过按钮。可在「设置 → 播放与扫描」开启自动跳过已确认的片段，跳过后 5 秒内可撤销。

### 常用快捷键

| 按键 | 操作 |
| --- | --- |
| 空格 | 播放或暂停 |
| `←` / `→` | 后退或前进 10 秒 |
| `F` 或双击画面 | 进入或退出全屏 |
| `M` | 静音或取消静音 |
| `A` | 选择音轨 |
| `J` | 选择或关闭字幕 |

## 数据与隐私

媒体库、观看进度和图片缓存保存在 `%LOCALAPPDATA%\Muqi`。媒体源凭据和 TMDB 令牌由 Windows 凭据管理器保存。应用默认不上传诊断信息或遥测数据。

可在「设置」中导出数据库备份。**媒体库数据库未加密**，备份包含媒体路径和观看记录，请妥善保管。

## 从源码构建

安装 .NET 10 SDK（10.0.302 或同一特性带内的更新补丁），在仓库根目录打开 PowerShell。播放引擎的配置方法见[快速开始](#快速开始)。

```powershell
dotnet build .\muqi.slnx -c Release -m:1
.\src\Desktop\bin\Release\net10.0-windows\Muqi.exe
```

构建完成后，运行契约测试或将便携包输出到 `artifacts` 目录。

```powershell
# 运行契约测试
.\tests\Contract\bin\Release\net10.0-windows\Contract.exe

# 打包便携版
.\packaging\pack-release.ps1
```

如需额外验证真实播放，请在运行契约测试前设置以下环境变量，并提供至少 6 秒的测试视频。

```powershell
$env:MUQI_TEST_MPV_DLL = 'C:\path\to\libmpv-2.dll'
$env:MUQI_TEST_VIDEO = 'C:\path\to\sample.mp4'
```

## 许可与致谢

栖幕采用 [MIT 许可证](LICENSE)。感谢 [mpv](https://mpv.io/)、[Lucide](licenses/Lucide.txt) 和 [TMDB](https://www.themoviedb.org/)。

This product uses the TMDB API but is not endorsed or certified by TMDB.
