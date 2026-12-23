using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using BlueArchiveAPI.Configuration;

namespace Schale_Server.Controllers;

/// <summary>
/// Access gate for <c>/api/admin</c>: a correct <c>X-Admin-Key</c> is accepted from any address, loopback is accepted without one (the Control Center hardcodes <c>http://127.0.0.1</c>), and everything else is refused.
/// <c>app.UseAuthorization()</c> alone does nothing here - no scheme is registered and no action carries <c>[Authorize]</c> - so without this the mail, currency, console-command and account-delete endpoints answer anything that can reach the port.
/// An Android deployment is published through a tunnel, which makes every internet request look like loopback, so there neither loopback nor the built-in default key is trusted: without a key of its own the admin surface stays closed.
/// Loopback acceptance leans on the CORS policy staying narrow; widening it needs this revisited.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class AdminAuthAttribute : Attribute, IAuthorizationFilter
{
    public const string HeaderName = "X-Admin-Key";
    public const string CookieName = "schale_admin_key";
    private const string DefaultKey = "schale2026";

    /// <summary>For the <c>/dev</c> tools, which stay open on a PC server as they always were.</summary>
    public bool AndroidOnly { get; set; }

    public void OnAuthorization(AuthorizationFilterContext context)
    {
        var isAndroid = Config.Instance.ServerConfiguration.IsAndroidClient;
        if (AndroidOnly && !isAndroid)
            return;

        var configuredKey = ResolveKey(ReadOwnKey(), isAndroid);

        if (configuredKey != null)
        {
            var presented = context.HttpContext.Request.Headers[HeaderName].ToString();
            if (string.IsNullOrEmpty(presented) && context.HttpContext.Request.Cookies.TryGetValue(CookieName, out var cookieVal))
                presented = cookieVal;
            if (string.IsNullOrEmpty(presented) && context.HttpContext.Request.Query.TryGetValue("key", out var queryVal))
                presented = queryVal;

            if (MatchesKey(presented, configuredKey))
                return;
        }

        if (TrustsAddress(context.HttpContext.Connection.RemoteIpAddress, isAndroid))
            return;

        context.Result = new ObjectResult(new
        {
            error = configuredKey == null
                ? $"Admin API is closed to this address. Set ServerConfiguration.AdminApiKey (or SCHALE_ADMIN_API_KEY) and send it as {HeaderName} to administer this server remotely."
                : $"Admin API requires a valid {HeaderName} header or authentication cookie."
        })
        {
            StatusCode = (int)HttpStatusCode.Forbidden
        };
    }

    private static string? ReadOwnKey()
    {
        var key = Environment.GetEnvironmentVariable("SCHALE_ADMIN_API_KEY");
        return string.IsNullOrWhiteSpace(key) ? Config.Instance.ServerConfiguration.AdminApiKey : key;
    }

    // The default key is published in the source, so it is worthless on a server the internet can reach.
    internal static string? ResolveKey(string? ownKey, bool isAndroid)
    {
        if (isAndroid)
            return string.IsNullOrWhiteSpace(ownKey) || ownKey == DefaultKey ? null : ownKey;

        return string.IsNullOrWhiteSpace(ownKey) ? DefaultKey : ownKey;
    }

    internal static bool TrustsAddress(IPAddress? address, bool isAndroid) => !isAndroid && IsLoopback(address);

    private static bool MatchesKey(string presented, string configured)
    {
        if (string.IsNullOrEmpty(presented))
            return false;

        // Compared without an early-exit on the first differing byte so the timing of a rejection doesn't reveal how much of the key was correct.
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(presented),
            Encoding.UTF8.GetBytes(configured));
    }

    private static bool IsLoopback(IPAddress? address)
    {
        if (address == null)
            return false;

        // A v4 client arriving on a dual-stack socket shows up as ::ffff:127.0.0.1, which IPAddress.IsLoopback does not recognise on its own.
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        return IPAddress.IsLoopback(address);
    }
}
