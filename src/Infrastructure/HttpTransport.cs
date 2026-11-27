using System.Net;
using System.Net.Http;

namespace Muqi.Infrastructure;

public static class HttpTransport
{
    public static SocketsHttpHandler CreateHandler() => new()
    {
        // The platform default honors the user's Windows proxy, including its bypass rules.
        UseProxy = true,
        Proxy = HttpClient.DefaultProxy,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(10)
    };

    public static string Explain(HttpRequestException error, string service)
    {
        if (error.StatusCode == HttpStatusCode.ProxyAuthenticationRequired)
            return $"系统代理需要身份验证，暂时无法访问{service}（407）。";
        return error.HttpRequestError switch
        {
            HttpRequestError.ProxyTunnelError => $"系统代理无法建立到{service}的连接，请检查 Windows 代理设置。",
            HttpRequestError.NameResolutionError => $"无法解析{service}的网络地址，请检查网络或 Windows 代理设置。",
            HttpRequestError.SecureConnectionError => $"无法建立到{service}的安全连接，请检查代理和证书。",
            _ => $"无法连接{service}，请检查网络或 Windows 代理设置。"
        };
    }
}
