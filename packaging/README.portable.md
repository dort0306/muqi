# 栖幕 Muqi Windows 11 x64 便携包

将 ZIP 完整解压到同一个目录，双击 `Muqi.exe`。使用前请安装 x64 版 .NET 10 Desktop Runtime 和 ASP.NET Core Runtime。SQLite 使用 Windows 自带的 `winsqlite3.dll`。 [Microsoft .NET 10 下载页](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)

播放需要另行取得客户端 API 主版本为 2 的 Windows x64 `libmpv-2.dll`。在「设置 → 播放引擎」选择 DLL，或把 DLL 放在 `Muqi.exe` 同一目录。如果 DLL 的供应方提供额外运行依赖，请将它们放在 DLL 同一目录。 [mpv 构建来源](https://mpv.io/installation/)

请保留 `Muqi.exe`、两个 `Muqi.*Host.exe`、配套的 DLL 和 JSON 文件。应用数据保存在 `%LOCALAPPDATA%\Muqi`，媒体源凭据和 TMDB 令牌由 Windows 凭据管理器保存。

## 许可与署名

- Muqi 应用使用 MIT 许可证，完整文本见 [LICENSE](LICENSE)。
- Lucide 图标的许可与版权声明见 [licenses/Lucide.txt](licenses/Lucide.txt)。
- 此 ZIP 为未签名的便携程序包。供再分发时请保留本页和两份许可文本。若另行合包 libmpv，请核对所选构建及其依赖的许可与对应源码。 [mpv 许可证说明](https://raw.githubusercontent.com/mpv-player/mpv/master/Copyright)

This product uses the TMDB API but is not endorsed or certified by TMDB.
