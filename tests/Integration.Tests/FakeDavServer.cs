using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ScreenObserver.Integration.Tests;

/// <summary>
/// Minimal WebDAV server (PUT / MKCOL / PROPFIND only) on an ephemeral Kestrel port,
/// storing files under a temp directory. Enough fidelity for WebDavUploader:
/// directory auto-creation, size verification and basic-auth challenges.
/// </summary>
internal sealed class FakeDavServer : IDisposable
{
    private readonly WebApplication _app;
    private readonly string _root;

    /// <summary>When set, PROPFIND reports this size instead of the real one (verify-failure probe).</summary>
    public long? LieAboutSize { get; set; }

    /// <summary>When set, requests must carry matching basic auth.</summary>
    public string? Username { get; set; }
    public string? Password { get; set; }

    public string BaseUrl { get; }

    /// <summary>Physical path a stored file lands at (for test verification).</summary>
    public string StoredPath(string relativePath) => PhysicalPath(relativePath);

    public FakeDavServer()
    {
        _root = Path.Combine(Path.GetTempPath(), "so-fakedav-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        _app = builder.Build();

        _app.MapMethods("/{**path}", PutVerbs, async (HttpContext ctx) => await HandlePutAsync(ctx));
        _app.MapMethods("/{**path}", MkcolVerbs, (HttpContext ctx) => HandleMkcol(ctx));
        _app.MapMethods("/{**path}", PropFindVerbs, async (HttpContext ctx) => await HandlePropFindAsync(ctx));

        _app.Start();
        var addresses = _app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!;
        BaseUrl = addresses.Addresses.Single().TrimEnd('/');
    }

    private static readonly string[] PutVerbs = ["PUT"];
    private static readonly string[] MkcolVerbs = ["MKCOL"];
    private static readonly string[] PropFindVerbs = ["PROPFIND"];

    private bool Authorized(HttpContext ctx)
    {
        if (Username is null) return true;
        var header = ctx.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.StatusCode = 401;
            ctx.Response.Headers.WWWAuthenticate = "Basic realm=\"fakedav\"";
            return false;
        }
        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header["Basic ".Length..]));
            return decoded == $"{Username}:{Password}";
        }
        catch (FormatException)
        {
            ctx.Response.StatusCode = 401;
            ctx.Response.Headers.WWWAuthenticate = "Basic realm=\"fakedav\"";
            return false;
        }
    }

    private string PhysicalPath(string path)
    {
        var clean = path.Trim('/').Replace('/', Path.DirectorySeparatorChar);
        if (clean.Contains("..", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("invalid path");
        }
        return string.IsNullOrEmpty(clean) ? _root : Path.Combine(_root, clean);
    }

    private async Task HandlePutAsync(HttpContext ctx)
    {
        if (!Authorized(ctx)) return;
        try
        {
            var physical = PhysicalPath(ctx.Request.Path.Value ?? "/");
            if (Directory.Exists(physical))
            {
                ctx.Response.StatusCode = 405; // MKCOL target
                return;
            }
            var dir = Path.GetDirectoryName(physical)!;
            Directory.CreateDirectory(dir);
            var existed = File.Exists(physical);
            await using (var target = File.Create(physical))
            {
                await ctx.Request.Body.CopyToAsync(target);
            }
            ctx.Response.StatusCode = existed ? 204 : 201;
        }
        catch (InvalidOperationException)
        {
            ctx.Response.StatusCode = 400;
        }
    }

    private void HandleMkcol(HttpContext ctx)
    {
        if (!Authorized(ctx)) return;
        try
        {
            var physical = PhysicalPath(ctx.Request.Path.Value ?? "/");
            if (Directory.Exists(physical))
            {
                ctx.Response.StatusCode = 405; // already exists
                return;
            }
            if (File.Exists(physical))
            {
                ctx.Response.StatusCode = 405;
                return;
            }
            Directory.CreateDirectory(physical);
            ctx.Response.StatusCode = 201;
        }
        catch (Exception)
        {
            ctx.Response.StatusCode = 409;
        }
    }

    private async Task HandlePropFindAsync(HttpContext ctx)
    {
        if (!Authorized(ctx)) return;
        try
        {
            var physical = PhysicalPath(ctx.Request.Path.Value ?? "/");
            if (Directory.Exists(physical))
            {
                ctx.Response.StatusCode = 207;
                ctx.Response.ContentType = "application/xml";
                await ctx.Response.WriteAsync(
                    $"""
                    <?xml version="1.0" encoding="utf-8"?>
                    <d:multistatus xmlns:d="DAV:">
                      <d:response>
                        <d:href>{ctx.Request.Path}</d:href>
                        <d:propstat>
                          <d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop>
                          <d:status>HTTP/1.1 200 OK</d:status>
                        </d:propstat>
                      </d:response>
                    </d:multistatus>
                    """);
                return;
            }
            if (File.Exists(physical))
            {
                var size = LieAboutSize ?? new FileInfo(physical).Length;
                ctx.Response.StatusCode = 207;
                ctx.Response.ContentType = "application/xml";
                await ctx.Response.WriteAsync(
                    $"""
                    <?xml version="1.0" encoding="utf-8"?>
                    <d:multistatus xmlns:d="DAV:">
                      <d:response>
                        <d:href>{ctx.Request.Path}</d:href>
                        <d:propstat>
                          <d:prop><d:getcontentlength>{size}</d:getcontentlength></d:prop>
                          <d:status>HTTP/1.1 200 OK</d:status>
                        </d:propstat>
                      </d:response>
                    </d:multistatus>
                    """);
                return;
            }
            ctx.Response.StatusCode = 404;
        }
        catch (Exception)
        {
            ctx.Response.StatusCode = 500;
        }
    }

    public void Dispose()
    {
        try { _app.StopAsync(CancellationToken.None).GetAwaiter().GetResult(); }
        catch { /* best effort */ }
        _app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        try { Directory.Delete(_root, true); } catch { /* best effort */ }
    }
}
