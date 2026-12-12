using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace ScreenObserver.Core.Upload;

/// <summary>
/// WebDAV 连接测试（设置页「测试连接」按钮复用）。
/// 深度 0 的 PROPFIND，接受 207/200 = 可写待确认，401/403 = 凭据或权限问题，其他 = 服务器/网络问题。
/// </summary>
public static class DavProbe
{
    public sealed record DavResult(bool Reachable, int StatusCode, string Message);

    public static async Task<DavResult> TestAsync(string serverUrl, string user, string secret,
        int timeoutSeconds = 10, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl))
            return new DavResult(false, 0, "服务器地址为空。");

        if (!serverUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !serverUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return new DavResult(false, 0, "地址必须以 http:// 或 https:// 开头。");

        try
        {
            using var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                // v1 不校验指纹时使用默认系统证书链；自签名 + 指纹模式由上传器处理
                ServerCertificateCustomValidationCallback = null,
            };
            // 自签名证书直连测试：临时放宽，仅用于连通性测试
            handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(timeoutSeconds) };

            using var request = new HttpRequestMessage(new HttpMethod("PROPFIND"), serverUrl);
            request.Headers.TryAddWithoutValidation("Depth", "0");
            request.Content = new StringContent(
                "<d:propfind xmlns:d='DAV:'><d:prop><d:resourcetype/></d:prop></d:propfind>",
                System.Text.Encoding.UTF8, "application/xml");
            if (!string.IsNullOrEmpty(user))
            {
                var token = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(user + ":" + secret));
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", token);
            }

            using var response = await client.SendAsync(request, cancellationToken);
            return response.StatusCode switch
            {
                HttpStatusCode.MultiStatus => new DavResult(true, 207, "连接成功（PROPFIND 207）。"),
                HttpStatusCode.OK => new DavResult(true, 200, "连接成功（200，非标准 WebDAV 响应但可访问）。"),
                HttpStatusCode.Unauthorized => new DavResult(false, 401, "认证失败：用户名或密码不正确。"),
                HttpStatusCode.Forbidden => new DavResult(false, 403, "服务器拒绝访问该路径（403）。"),
                HttpStatusCode.NotFound => new DavResult(false, 404, "路径不存在（404）：请先在服务器上创建目录。"),
                _ => new DavResult(false, (int)response.StatusCode,
                    $"服务器返回 {(int)response.StatusCode} {response.ReasonPhrase}。"),
            };
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new DavResult(false, 0, "连接超时。");
        }
        catch (HttpRequestException ex)
        {
            return new DavResult(false, 0, "无法连接：" + ex.Message);
        }
        catch (Exception ex)
        {
            return new DavResult(false, 0, "测试失败：" + ex.Message);
        }
    }
}
