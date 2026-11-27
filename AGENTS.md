# Muqi 仓库协作说明

## 开始工作

先读根目录的 `PRD.md`，以第 22 章工作包为实施顺序。需求文件保留在本地并由现有忽略配置排除。如果检出环境缺少它，可先用 [需求追踪与验证记录](docs/verification.md) 确认已交付范围，在需要改变产品行为时取得需求基线。

目标平台为 Windows 11 x64。沿用 C#、.NET 10、WPF、SQLite 和独立 libmpv 播放宿主。开始工作时注明相关需求编号与适用 AC，修改完成后更新验证记录。

## 目录与边界

| 目录 | 职责 |
| --- | --- |
| `src/Domain` | 领域记录、命名和匹配规则、观看推进与字节范围规则 |
| `src/Application` | 跨进程请求、租约和播放事件契约 |
| `src/Infrastructure` | SQLite、Windows 凭据、受限管道、进程生命周期和 TMDB |
| `src/SourceHost` | 本地和 SMB 读取、HTTPS WebDAV、媒体代理和旁车文件 |
| `src/PlayerHost` | libmpv 适配、原生子窗口、播放交互与片段跳过 |
| `src/Desktop` | WPF 媒体库、用例编排、播放会话和唯一数据库写入入口 |
| `tests/Contract` | 可执行的规则、存储、媒体源和宿主契约测试 |

## 需要保留的行为

- 扫描与播放对原始媒体和源目录只读。缺失判定依赖完成的目录覆盖。取消、权限错误和离线不能充当删除证据。
- 播放位置、时长和片段边界使用 `long` 毫秒。持久化区分资产、文件内容版本和播放会话。同一会话只接受递增事件序号，并支持回退后保存更小的进度。
- 部分扫描结果允许播放。用户锁定与旁车资料有独立优先级。TMDB 或海报服务失败不能封锁媒体入口。
- 凭据存入 Windows Credential Manager。短期媒体令牌只用于环回代理。保持 TLS 校验、同用户命名管道、有限消息大小、源路径约束及读取上限。
- 跳过以可信章节或手工确认的片段为依据。新建设置默认只显示按钮。自动检测与 P2 交付必须使用独立测试和真实样本。

## 构建与验证

```powershell
dotnet build .\muqi.slnx -c Release -m:1
.\tests\Contract\bin\Release\net10.0-windows\Contract.exe
```

修改播放器后，用 README 的两个测试环境变量启用真实 libmpv 测试。网络测试使用回环连接，独立宿主测试使用同用户管道和 Job Object。记录真实 NAS、WebDAV、DPI、显示器、音视频组合的实际证据。第三方二进制、媒体素材、凭据、测试生成的本地文件和用户数据库不纳入提交。

