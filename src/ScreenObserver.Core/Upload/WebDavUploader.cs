using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using ScreenObserver.Core.Logging;

namespace ScreenObserver.Core.Upload;

/// <summary>
/// WebDAV client for segment upload: MKCOL parent folders, PUT with retry,
/// optional size verification via PROPFIND, optional TLS fingerprint pinning.
/// </summary>
public sealed partial class WebDavUploader : IDisposable
{
    private readonly Uri _serverUri;
    private readonly string _username;
    private readonly string _password;
    private readonly string? _fingerprint;
    private readonly bool _verifyBySize;
    private readonly HttpClient _client;

    public WebDavUploader(string serverUrl, string username, string password,
        string? fingerprint = null, bool verifyBySize = true)
    {
        var trimmed = serverUrl.Trim().TrimEnd('/');
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            throw new UriFormatException("WebDAV 服务器地址必须以 http:// 或 https:// 开头");
        }
        _serverUri = new Uri(trimmed);
        _username = username;
        _password = password;
        _fingerprint = string.IsNullOrWhiteSpace(fingerprint) ? null : fingerprint.Replace(":", "").ToUpperInvariant();
        _verifyBySize = verifyBySize;

        var handler = new HttpClientHandler
        {
            PreAuthenticate = true,
            Credentials = new NetworkCredential(username, password),
        };
        if (_fingerprint is not null)
        {
            handler.ServerCertificateCustomValidationCallback = CheckFingerprint;
        }
        _client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(10),
        };
    }

    private bool CheckFingerprint(HttpRequestMessage message, X509Certificate2? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (certificate is null) return false;
        var hash = certificate.GetCertHashString();
        return string.Equals(hash, _fingerprint, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>PUT a file. Creates remote folders when needed. Throws with a readable message on failure.</summary>
    public async Task PutFileAsync(UploadTask task, CancellationToken ct)
    {
        if (!File.Exists(task.AbsolutePath))
        {
            throw new FileNotFoundException("本地文件已不存在", task.AbsolutePath);
        }

        var targetUri = CombineUri(_serverUri, task.RelativePath);
        await EnsureDirectoriesAsync(task.RelativePath, ct).ConfigureAwait(false);

        Exception? lastError = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                await using var stream = new FileStream(task.AbsolutePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                    bufferSize: 81920, useAsync: true);
                using var content = new StreamContent(stream);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                content.Headers.ContentLength = task.Bytes;

                using var request = new HttpRequestMessage(HttpMethod.Put, targetUri) { Content = content };
                AddBasicAuth(request);
                using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    if (_verifyBySize)
                    {
                        await VerifyBySizeAsync(targetUri, task, ct).ConfigureAwait(false);
                    }
                    return;
                }

                if (response.StatusCode == HttpStatusCode.Conflict)
                {
                    // Remote path missing: create directories and retry immediately.
                    await EnsureDirectoriesAsync(task.RelativePath, ct, force: true).ConfigureAwait(false);
                    continue;
                }

                var body = await SafeReadBodyAsync(response, ct).ConfigureAwait(false);
                throw new WebDavException($"上传失败 HTTP {(int)response.StatusCode}: {body}");
            }
            catch (WebDavException)
            {
                throw;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                if (attempt < 2)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2 * (attempt + 1)), ct).ConfigureAwait(false);
                }
            }
        }

        throw lastError ?? new WebDavException("上传失败（未知错误）");
    }

    /// <summary>PROPFIND the file and compare getcontentlength with the local size.</summary>
    private async Task VerifyBySizeAsync(Uri targetUri, UploadTask task, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(new HttpMethod("PROPFIND"), targetUri);
        request.Headers.Add("Depth", "0");
        AddBasicAuth(request);
        using var response = await _client.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode && (int)response.StatusCode != 207)
        {
            var body = await SafeReadBodyAsync(response, ct).ConfigureAwait(false);
            throw new WebDavException($"验证失败：服务器未返回文件属性 HTTP {(int)response.StatusCode}: {body}");
        }

        var xml = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var match = ContentLengthRegex().Match(xml);
        if (!match.Success || !long.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out var remoteBytes))
        {
            throw new WebDavException("验证失败：服务器未返回文件大小（可能不支持 PROPFIND）");
        }
        if (remoteBytes != task.Bytes)
        {
            throw new WebDavException($"验证失败：服务器大小 {remoteBytes} ≠ 本地 {task.Bytes}");
        }
    }

    /// <summary>Create each missing folder along the relative path (20261212/ style day folders).</summary>
    private async Task EnsureDirectoriesAsync(string relativePath, CancellationToken ct, bool force = false)
    {
        var segments = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // last segment is the file name
        var current = _serverUri;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            current = CombineUri(current, segments[i]);
            if (!force && await ExistsAsync(current, ct).ConfigureAwait(false))
            {
                continue;
            }
            using var request = new HttpRequestMessage(new HttpMethod("MKCOL"), current);
            AddBasicAuth(request);
            using var response = await _client.SendAsync(request, ct).ConfigureAwait(false);
            // 405 = already exists; 201/200 = created; 301/403 handled as failure
            if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.MethodNotAllowed)
            {
                var body = await SafeReadBodyAsync(response, ct).ConfigureAwait(false);
                throw new WebDavException($"创建远程目录失败 HTTP {(int)response.StatusCode}: {body}");
            }
        }
    }

    private async Task<bool> ExistsAsync(Uri uri, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(new HttpMethod("PROPFIND"), uri);
            request.Headers.Add("Depth", "0");
            AddBasicAuth(request);
            using var response = await _client.SendAsync(request, ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode || (int)response.StatusCode == 207;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void AddBasicAuth(HttpRequestMessage request)
    {
        var token = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(_username + ":" + _password));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", token);
    }

    private static async Task<string> SafeReadBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return body.Length > 300 ? body[..300] + "…" : body;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static Uri CombineUri(Uri baseUri, string relativePath)
    {
        var escaped = string.Join("/",
            relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(Uri.EscapeDataString));
        return new Uri(baseUri, escaped);
    }

    [GeneratedRegex(@"[<]?[Dd]?:?getcontentlength[>]?\s*(\d+)\s*[<]")]
    private static partial Regex ContentLengthRegex();

    public void Dispose() => _client.Dispose();
}

/// <summary>WebDAV operation failure with a user-readable message.</summary>
public sealed class WebDavException(string message) : Exception(message);
