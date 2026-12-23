using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Schale_Server.Controllers;
using Xunit;

namespace Schale_Server.Tests;

public class AdminAuthTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    public void TunnelledTrafficIsNotTrustedOnAndroid(string address)
    {
        Assert.False(AdminAuthAttribute.TrustsAddress(IPAddress.Parse(address), isAndroid: true));
        Assert.True(AdminAuthAttribute.TrustsAddress(IPAddress.Parse(address), isAndroid: false));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("schale2026")]
    public void ThePublishedDefaultKeyNeverOpensAndroid(string? ownKey)
        => Assert.Null(AdminAuthAttribute.ResolveKey(ownKey, isAndroid: true));

    [Fact]
    public void AnOwnKeyWorksOnBothAndPcKeepsItsDefault()
    {
        Assert.Equal("own", AdminAuthAttribute.ResolveKey("own", isAndroid: true));
        Assert.Equal("own", AdminAuthAttribute.ResolveKey("own", isAndroid: false));
        Assert.Equal("schale2026", AdminAuthAttribute.ResolveKey("", isAndroid: false));
    }

    [Fact]
    public void EveryDevAndAdminControllerIsGated()
    {
        var open = typeof(AdminAuthAttribute).Assembly.GetTypes()
            .Where(t => t.GetCustomAttributes<RouteAttribute>().Any(r =>
                r.Template.TrimStart('/').Split('/')[0] == "dev" || r.Template.TrimStart('/').StartsWith("api/admin")))
            .Where(t => t.GetCustomAttribute<AdminAuthAttribute>() == null)
            .Select(t => t.FullName)
            .ToList();

        Assert.Empty(open);
    }
}
