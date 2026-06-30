using System.Text.Json;
using CS2ChatTranslator.Models;

namespace CS2ChatTranslator.Tests;

public class AppConfigTests
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    [Fact]
    public void BackfillMessageCount_DefaultsTo30()
    {
        Assert.Equal(30, new AppConfig().BackfillMessageCount);
    }

    [Fact]
    public void BackfillMessageCount_MissingInJson_UsesDefault()
    {
        var cfg = JsonSerializer.Deserialize<AppConfig>(
            "{\"targetLanguage\":\"de\",\"consoleLogPath\":\"x\"}", Options);
        Assert.NotNull(cfg);
        Assert.Equal(30, cfg!.BackfillMessageCount);
    }

    [Fact]
    public void BackfillMessageCount_RoundTrips()
    {
        var json = JsonSerializer.Serialize(
            new AppConfig { BackfillMessageCount = 75 }, Options);
        var cfg = JsonSerializer.Deserialize<AppConfig>(json, Options);
        Assert.Equal(75, cfg!.BackfillMessageCount);
    }
}
