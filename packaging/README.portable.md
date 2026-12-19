# 栖幕 Muqi v{{Version}} Windows 11 x64 便携包

将 ZIP 完整解压到同一个目录，双击 `Muqi.exe`。使用前请安装 x64 版 .NET 10 Desktop Runtime 和 ASP.NET Core Runtime。SQLite 使用 Windows 自带的 `winsqlite3.dll`。 [Microsoft .NET 10 下载页](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)

播放需要另行取得客户端 API 主版本为 2 的 Windows x64 `libmpv-2.dll`。在「设置 → 播放引擎」选择 DLL，或把 DLL 放在 `Muqi.exe` 同一目录。如果 DLL 的供应方提供额外运行依赖，请将它们放在 DLL 同一目录。 [mpv 构建来源](https://mpv.io/installation/)

请保留 `Muqi.exe`、两个 `Muqi.*Host.exe`、配套的 DLL 和 JSON 文件。应用数据保存在 `%LOCALAPPDATA%\Muqi`，媒体源凭据和 TMDB 令牌由 Windows 凭据管理器保存。

首次打开旧资料库时，应用会在数据库所在目录生成升级前备份，再升级到 schema 5。此版本支持字幕组常见集号、可恢复的原盘附加素材排除，以及可查看结果、取消和定向重试的 TMDB 任务。已排除目录和恢复方法可在「已排除」查看。

在媒体库「设置 → 弹幕」保存自建服务的部署根地址，可开启「自动匹配并加载弹幕」。开启后，打开视频或切集时按片名和已识别的季集查询弹幕。远程服务使用 HTTPS，本机回环服务也支持 HTTP。播放器「播放设置 → 加载弹幕」支持手动搜索选集和打开本地 Bilibili XML 文件，「显示弹幕」可随时隐藏或恢复弹幕。 [danmu_api 接口说明](https://github.com/huangxd-/danmu_api#功能)

## 许可与署名

- Muqi 应用使用 MIT 许可证，完整文本见 [LICENSE](LICENSE)。
- Lucide 图标的许可与版权声明见 [licenses/Lucide.txt](licenses/Lucide.txt)。
- 此 ZIP 为未签名的便携程序包。供再分发时请保留本页和两份许可文本。若另行合包 libmpv，请核对所选构建及其依赖的许可与对应源码。 [mpv 许可证说明](https://raw.githubusercontent.com/mpv-player/mpv/master/Copyright)

This product uses the TMDB API but is not endorsed or certified by TMDB.
