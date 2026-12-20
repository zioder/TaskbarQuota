using System;
using System.Globalization;
using System.Net;
using System.Text.Json;
using TaskbarQuota.Usage;
using TaskbarQuota.Usage.Providers;

namespace TaskbarQuota.Tests;

public class ProviderHelpersTests
{
    [Fact]
    public void ProviderHttp_SharedHandler_DisablesCookiesAndSetsLifetimeAndDecompression()
    {
        var handler = ProviderHttp.SharedHandler;

        Assert.False(handler.UseCookies);
        Assert.Equal(TimeSpan.FromMinutes(5), handler.PooledConnectionLifetime);
        Assert.Equal(
            DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            handler.AutomaticDecompression);
    }

    [Fact]
    public void ProviderHttp_Clients_HaveExpectedTimeoutsAndAreDistinct()
    {
        Assert.Equal(TimeSpan.FromSeconds(15), ProviderHttp.Client15s.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(20), ProviderHttp.Client20s.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(30), ProviderHttp.Client30s.Timeout);
        Assert.NotSame(ProviderHttp.Client15s, ProviderHttp.Client20s);
        Assert.NotSame(ProviderHttp.Client20s, ProviderHttp.Client30s);
    }

    [Fact]
    public void ResetTimeFormatter_FormatCountdown_FormatsRanges()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

        Assert.Null(ResetTimeFormatter.FormatCountdown(null, now));
        Assert.Equal("now", ResetTimeFormatter.FormatCountdown(now, now));
        Assert.Equal("now", ResetTimeFormatter.FormatCountdown(now.AddMinutes(-5), now));
        Assert.Equal("45m", ResetTimeFormatter.FormatCountdown(now.AddMinutes(45), now));
        Assert.Equal("2h", ResetTimeFormatter.FormatCountdown(now.AddHours(2), now));
        Assert.Equal("2h 15m", ResetTimeFormatter.FormatCountdown(now.AddHours(2).AddMinutes(15), now));
        Assert.Equal("3d", ResetTimeFormatter.FormatCountdown(now.AddDays(3), now));
        Assert.Equal("1d 5h", ResetTimeFormatter.FormatCountdown(now.AddHours(29), now));
    }

    [Fact]
    public void ResetTimeFormatter_FormatTimeUntil_FormatsRanges()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

        Assert.Equal("0m", ResetTimeFormatter.FormatTimeUntil(now.AddMinutes(-10), now));
        Assert.Equal("25m", ResetTimeFormatter.FormatTimeUntil(now.AddMinutes(25), now));
        Assert.Equal("3h 10m", ResetTimeFormatter.FormatTimeUntil(now.AddHours(3).AddMinutes(10), now));
        Assert.Equal("3d", ResetTimeFormatter.FormatTimeUntil(now.AddDays(3), now));
    }

    [Fact]
    public void ResetTimeFormatter_CodexWrapper_ForwardsNull()
    {
        Assert.Null(CodexProvider.FormatResetCountdown(null));
    }

    [Fact]
    public void ProviderJson_TryGetFirstProperty_SkipsMissingAndNull()
    {
        using var doc = JsonDocument.Parse("""{"a":null,"b":"ok","c":123}""");
        Assert.True(ProviderJson.TryGetFirstProperty(doc.RootElement, out var found, "missing", "a", "b", "c"));
        Assert.Equal("ok", found.GetString());
        Assert.False(ProviderJson.TryGetFirstProperty(doc.RootElement, out _, "missing", "a"));
    }

    [Fact]
    public void ProviderJson_TryGetObject_RequiresObjectKind()
    {
        using var doc = JsonDocument.Parse("""{"obj":{"x":1},"num":2,"nil":null}""");
        Assert.True(ProviderJson.TryGetObject(doc.RootElement, "obj", out var obj));
        Assert.Equal(1, obj.GetProperty("x").GetInt32());
        Assert.False(ProviderJson.TryGetObject(doc.RootElement, "num", out _));
        Assert.False(ProviderJson.TryGetObject(doc.RootElement, "nil", out _));
        Assert.False(ProviderJson.TryGetObject(doc.RootElement, "absent", out _));
    }

    [Fact]
    public void ProviderJson_GetString_SingleAndMultipleNames()
    {
        using var doc = JsonDocument.Parse("""{"name":"alice","num":42,"alt":"fallback"}""");
        Assert.Equal("alice", ProviderJson.GetString(doc.RootElement, "name"));
        Assert.Null(ProviderJson.GetString(doc.RootElement, "num"));
        Assert.Null(ProviderJson.GetString(doc.RootElement, "missing"));
        Assert.Equal("fallback", ProviderJson.GetString(doc.RootElement, "missing", "num", "alt"));
    }

    [Fact]
    public void ProviderJson_GetDouble_ParsesNumberAndInvariantString()
    {
        using var doc = JsonDocument.Parse("""{"n":12.5,"s":"3.25","bad":"nope","b":true,"alt":9}""");
        Assert.Equal(12.5, ProviderJson.GetDouble(doc.RootElement, "n"));
        Assert.Equal(3.25, ProviderJson.GetDouble(doc.RootElement, "s"));
        Assert.Null(ProviderJson.GetDouble(doc.RootElement, "bad"));
        Assert.Null(ProviderJson.GetDouble(doc.RootElement, "b"));
        Assert.Equal(9.0, ProviderJson.GetDouble(doc.RootElement, "bad", "alt"));
    }

    [Fact]
    public void ProviderJson_GetInt32_ParsesNumberAndIntegerString()
    {
        using var doc = JsonDocument.Parse("""{"n":7,"s":"42","f":1.5,"bad":"abc"}""");
        Assert.Equal(7, ProviderJson.GetInt32(doc.RootElement, "n"));
        Assert.Equal(42, ProviderJson.GetInt32(doc.RootElement, "s"));
        Assert.Null(ProviderJson.GetInt32(doc.RootElement, "f"));
        Assert.Null(ProviderJson.GetInt32(doc.RootElement, "bad"));
    }

    [Fact]
    public void ProviderJson_GetBool_MatchesFirstBoolean()
    {
        using var doc = JsonDocument.Parse("""{"t":true,"f":false,"n":1,"s":"true"}""");
        Assert.True(ProviderJson.GetBool(doc.RootElement, "missing", "n", "s", "t"));
        Assert.False(ProviderJson.GetBool(doc.RootElement, "f", "t"));
        Assert.Null(ProviderJson.GetBool(doc.RootElement, "n", "s"));
    }

    [Fact]
    public void ProviderJson_GetDateTimeOffset_ParsesIsoAndHonorsStyles()
    {
        using var doc = JsonDocument.Parse("""{"utc":"2026-06-01T12:00:00Z","naive":"2026-06-01T12:00:00","bad":"nope"}""");
        var expected = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

        Assert.Equal(expected, ProviderJson.GetDateTimeOffset(doc.RootElement, "utc"));
        Assert.Equal(expected, ProviderJson.GetDateTimeOffset(doc.RootElement, "naive"));
        Assert.Equal(expected, ProviderJson.GetDateTimeOffset(doc.RootElement, "utc", DateTimeStyles.AssumeUniversal));
        Assert.Null(ProviderJson.GetDateTimeOffset(doc.RootElement, "bad"));
        Assert.Null(ProviderJson.GetDateTimeOffset(doc.RootElement, "missing"));
    }
}
