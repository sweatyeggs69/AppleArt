using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace AnimatedArtworks.Admin;

// Signed session cookie for the admin page. The key comes from ADMIN_PASSWORD, so changing it signs everyone out.
public sealed class AdminAuth
{
    public const string CookieName = "appleart_admin";
    private static readonly TimeSpan SessionLength = TimeSpan.FromDays(30);

    private readonly byte[]? _password;
    private readonly byte[]? _key;

    public AdminAuth(string? password)
    {
        if (string.IsNullOrEmpty(password))
        {
            return;
        }
        _password = SHA256.HashData(Encoding.UTF8.GetBytes(password));
        _key = SHA256.HashData(Encoding.UTF8.GetBytes("appleart-admin-session|" + password));
    }

    public bool IsEnabled => _key != null;

    public bool CheckPassword(string? password) =>
        _password != null && CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(password ?? "")), _password);

    public void SignIn(HttpContext context)
    {
        long expires = DateTimeOffset.UtcNow.Add(SessionLength).ToUnixTimeSeconds();
        string payload = expires.ToString(CultureInfo.InvariantCulture);
        context.Response.Cookies.Append(CookieName, $"{payload}.{Sign(payload)}", CookieOptions(context, SessionLength));
    }

    public void SignOut(HttpContext context) =>
        context.Response.Cookies.Delete(CookieName, CookieOptions(context, TimeSpan.Zero));

    public bool IsSignedIn(HttpContext context)
    {
        if (_key == null || context.Request.Cookies[CookieName] is not { } cookie)
        {
            return false;
        }

        int dot = cookie.IndexOf('.');
        if (dot <= 0)
        {
            return false;
        }

        string payload = cookie[..dot];
        byte[] presented = Encoding.ASCII.GetBytes(cookie[(dot + 1)..]);
        byte[] expected = Encoding.ASCII.GetBytes(Sign(payload));
        return CryptographicOperations.FixedTimeEquals(presented, expected) &&
               long.TryParse(payload, NumberStyles.None, CultureInfo.InvariantCulture, out long expires) &&
               DateTimeOffset.UtcNow.ToUnixTimeSeconds() < expires;
    }

    private string Sign(string payload) => WebEncoders.Base64UrlEncode(HMACSHA256.HashData(_key!, Encoding.ASCII.GetBytes(payload)));

    // Cloudflare ends TLS before the tunnel, so the request reaching the container is plain HTTP.
    private static CookieOptions CookieOptions(HttpContext context, TimeSpan maxAge) => new()
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Strict,
        Secure = context.Request.IsHttps || context.Request.Headers["CF-Visitor"].ToString().Contains("https", StringComparison.Ordinal),
        Path = "/admin",
        MaxAge = maxAge
    };
}
