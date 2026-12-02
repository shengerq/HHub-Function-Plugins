using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using QRCoder;

namespace Hhub.PhoneRemote;

internal sealed class RemoteServer : IAsyncDisposable
{
    private const string ClaimCookie = "__Host-hhub-claim";
    private const string SessionCookie = "__Host-hhub-session";
    private readonly WebApplication _app;
    private readonly X509Certificate2 _certificate;
    private readonly Uri _address;
    private readonly Func<string, object, CancellationToken, Task<JsonElement>> _host;
    private readonly object _pairing = new();
    private readonly SemaphoreSlim _requests = new(1, 1);
    private string? _code, _qr, _claim, _session;
    private DateTimeOffset _codeExpiry, _claimExpiry, _sessionExpiry;
    private int _failedAttempts;
    private bool _approved;

    private RemoteServer(WebApplication app, X509Certificate2 certificate, Uri address,
        Func<string, object, CancellationToken, Task<JsonElement>> host)
    { _app = app; _certificate = certificate; _address = address; _host = host; }

    public static async Task<RemoteServer> StartAsync(RemoteSettings settings, X509Certificate2 certificate, string web,
        Func<string, object, CancellationToken, Task<JsonElement>> host, bool deviceSettings = false)
    {
        var bind = settings.Validate();
        var serverCertificate = new X509Certificate2(certificate);
        WebApplication? app = null;
        try
        {
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = web });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.AddServerHeader = false;
                options.Limits.MaxConcurrentConnections = 12;
                options.Limits.MaxRequestBodySize = 4096;
                options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(8);
                options.Listen(bind, settings.Port, listener => { listener.Protocols = HttpProtocols.Http1; listener.UseHttps(serverCertificate); });
            });
            app = builder.Build();
            var server = new RemoteServer(app, serverCertificate, settings.Address, host);
            server.Routes(web, deviceSettings);
            server.Renew();
            await app.StartAsync();
            return server;
        }
        catch
        {
            if (app is not null) await app.DisposeAsync();
            serverCertificate.Dispose();
            throw;
        }
    }

    public (string Address, string? Qr, bool Pending, bool Approved, bool Connected) Status()
    {
        lock (_pairing)
        {
            var now = DateTimeOffset.UtcNow;
            bool pending = _claim is not null && _claimExpiry > now;
            return (_address.GetLeftPart(UriPartial.Authority), _codeExpiry > now ? _qr : null,
                pending, pending && _approved, _session is not null && _sessionExpiry > now);
        }
    }

    public void Renew()
    {
        lock (_pairing)
        {
            _code = Token(); _claim = null; _approved = false; _failedAttempts = 0;
            _codeExpiry = DateTimeOffset.UtcNow.AddMinutes(2);
            using var qr = QRCodeGenerator.GenerateQrCode(_address.AbsoluteUri + "#pair=" + _code, QRCodeGenerator.ECCLevel.M);
            using var png = new PngByteQRCode(qr);
            _qr = Convert.ToBase64String(png.GetGraphic(4));
        }
    }

    public void Approve()
    {
        lock (_pairing)
        {
            if (_claim is null || _claimExpiry <= DateTimeOffset.UtcNow) throw new InvalidOperationException("配对请求已过期");
            _approved = true;
        }
    }

    public void Revoke()
    {
        lock (_pairing) { _session = null; Renew(); }
    }

    private void Routes(string web, bool deviceSettings)
    {
        string origin = _address.GetLeftPart(UriPartial.Authority);
        _app.Use(async (context, next) =>
        {
            string host = context.Request.Host.Host;
            int port = context.Request.Host.Port ?? 443;
            if (!host.Equals(_address.IdnHost, StringComparison.OrdinalIgnoreCase) || port != _address.Port)
            { context.Response.StatusCode = 421; return; }
            if (HttpMethods.IsPost(context.Request.Method) && (context.Request.Headers.Origin != origin
                || context.Request.Headers["X-Hhub-Request"] != "1"))
            { context.Response.StatusCode = 403; return; }
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Content-Security-Policy"] = "default-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            await next(context);
        });
        foreach (var (path, name, mime) in new[]
        {
            ("/", "index.html", "text/html; charset=utf-8"), ("/app.css", "app.css", "text/css; charset=utf-8"),
            ("/app.js", "app.js", "application/javascript; charset=utf-8"), ("/manifest.webmanifest", "manifest.webmanifest", "application/manifest+json"),
            ("/icon.png", "icon.png", "image/png"), ("/icon-large.png", "icon-large.png", "image/png")
        })
        {
            string asset = Path.Combine(web, name);
            if (!File.Exists(asset)) throw new FileNotFoundException("手机页面资源缺失", name);
            _app.MapGet(path, () => Results.File(asset, mime));
        }
        if (deviceSettings)
            _app.MapGet("/device.css", () => Results.File(Path.Combine(web, "device.css"), "text/css; charset=utf-8"));
        _app.MapPost("/api/pair", (HttpContext context, PairInput input) =>
        {
            lock (_pairing)
            {
                if (_codeExpiry <= DateTimeOffset.UtcNow || _code is null || _failedAttempts >= 8) return Results.Unauthorized();
                if (!Equal(_code, input.Token))
                {
                    if (++_failedAttempts >= 8) _code = _qr = null;
                    return Results.Unauthorized();
                }
                _code = _qr = null;
                _claim = Token(); _claimExpiry = DateTimeOffset.UtcNow.AddMinutes(2); _approved = false;
                context.Response.Cookies.Append(ClaimCookie, _claim, Cookie(TimeSpan.FromMinutes(2)));
                return Results.Accepted();
            }
        });
        _app.MapPost("/api/session", (HttpContext context) =>
        {
            lock (_pairing)
            {
                if (_claimExpiry <= DateTimeOffset.UtcNow || !Equal(_claim, context.Request.Cookies[ClaimCookie])) return Results.Unauthorized();
                if (!_approved) return Results.Accepted();
                _session = Token(); _sessionExpiry = DateTimeOffset.UtcNow.AddHours(8);
                _claim = null; _approved = false;
                context.Response.Cookies.Append(SessionCookie, _session, Cookie(TimeSpan.FromHours(8)));
                context.Response.Cookies.Delete(ClaimCookie, Cookie(TimeSpan.Zero));
                return Results.NoContent();
            }
        });
        // Use the route-handler overload so ASP.NET writes the returned IResult.
        _app.MapGet("/api/state", (Delegate)((HttpContext context) =>
            Forward(context, "state.read", new { monitor = context.Request.Query["monitor"] == "1" })));
        _app.MapPost("/api/scene", (HttpContext context, SceneInput input) => Forward(context, "scene.select", new { input.Id }));
        if (deviceSettings)
        {
            _app.MapPost("/api/device", (HttpContext context, DeviceInput input) => Forward(context, "device.read", input));
            _app.MapPost("/api/device/setting", (HttpContext context, SettingInput input) => Forward(context, "device.set", input));
            _app.MapGet("/api/device/artwork", (HttpContext context, string pluginId, string target) => Artwork(context, pluginId, target));
        }
        _app.MapPost("/api/disconnect", (HttpContext context) =>
        {
            lock (_pairing)
            {
                if (!Authorized(context)) return Results.Unauthorized();
                Revoke(); context.Response.Cookies.Delete(SessionCookie, Cookie(TimeSpan.Zero));
                return Results.NoContent();
            }
        });
    }

    private async Task<IResult> Artwork(HttpContext context, string pluginId, string target)
    {
        if (!Authorized(context)) return Results.Unauthorized();
        if (target.Length is < 1 or > 256) return Results.BadRequest();
        await _requests.WaitAsync(context.RequestAborted);
        try
        {
            if (!Authorized(context)) return Results.Unauthorized();
            var image = await _host("device.artwork", new DeviceInput(pluginId, target), context.RequestAborted);
            return image.TryGetProperty("png", out var png) && png.GetString() is { } encoded
                ? Results.Bytes(Convert.FromBase64String(encoded), "image/png") : Results.NotFound();
        }
        catch (TimeoutException) { return Results.StatusCode(504); }
        catch (InvalidOperationException) { return Results.NotFound(); }
        finally { _requests.Release(); }
    }

    private async Task<IResult> Forward(HttpContext context, string action, object values)
    {
        if (!Authorized(context)) return Results.Unauthorized();
        if (!await _requests.WaitAsync(TimeSpan.FromSeconds(2), context.RequestAborted)) return Results.StatusCode(429);
        try
        {
            if (!Authorized(context)) return Results.Unauthorized();
            return Results.Json(await _host(action, values, context.RequestAborted));
        }
        catch (TimeoutException) { return Results.Json(new { error = "等待电脑响应超时" }, statusCode: 504); }
        catch (InvalidOperationException error) { return Results.Json(new { error = error.Message }, statusCode: 409); }
        finally { _requests.Release(); }
    }

    private bool Authorized(HttpContext context)
    {
        lock (_pairing) return _sessionExpiry > DateTimeOffset.UtcNow && Equal(_session, context.Request.Cookies[SessionCookie]);
    }

    private static CookieOptions Cookie(TimeSpan duration) => new() { Secure = true, HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/", MaxAge = duration };
    private static string Token() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private static bool Equal(string? expected, string? value) => expected is not null && value?.Length == expected.Length
        && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(value));
    public async ValueTask DisposeAsync()
    {
        lock (_pairing) { _session = _claim = _code = _qr = null; }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await _app.StopAsync(timeout.Token); }
        finally { await _app.DisposeAsync(); _certificate.Dispose(); }
    }
    public sealed record PairInput(string Token);
    public sealed record SceneInput(string Id);
    public sealed record DeviceInput(string PluginId, string? Target);
    public sealed record SettingInput(string PluginId, string Target, string Capability, JsonElement Expected, JsonElement Value);
}
