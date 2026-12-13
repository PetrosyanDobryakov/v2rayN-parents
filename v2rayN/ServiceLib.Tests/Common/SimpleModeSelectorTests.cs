using ServiceLib.Common;

namespace ServiceLib.Tests.Common;

public class SimpleModeSelectorTests
{
    [Test]
    public async Task RussianServersAreDetected()
    {
        await SimpleModeSelector.IsRussian("Moscow VLESS", "example.com").Should().BeTrue();
        await SimpleModeSelector.IsRussian("Москва 1", "").Should().BeTrue();
        await SimpleModeSelector.IsRussian("node", "srv.example.ru").Should().BeTrue();
    }

    [Test]
    public async Task FrankfurtIsNotRussian()
    {
        await SimpleModeSelector.DetectRegion("Frankfurt 12", "de.example.com").Should().BeEqualTo(SimpleModeSelector.RegionDE);
    }

    [Test]
    public async Task AutoExcludesRussiaAndPrefersBaltics()
    {
        var servers = new List<SimpleServerSnapshot>
        {
            new("ru", "Moscow 1", "", 120),
            new("de", "Frankfurt 1", "", 100),
            new("lv", "Riga 1", "", 200),
        };
        await SimpleModeSelector.PickBest(servers, "AUTO")!.IndexId.Should().BeEqualTo("lv");
    }

    [Test]
    public async Task ManualRegionKeepsOnlyThatRegion()
    {
        var servers = new List<SimpleServerSnapshot>
        {
            new("de1", "Frankfurt 1", "", 100),
            new("lv1", "Riga 1", "", 50),
        };
        await SimpleModeSelector.PickBest(servers, "DE")!.IndexId.Should().BeEqualTo("de1");
        await SimpleModeSelector.PickBest(servers, "RU").Should().BeNull();
    }

    [Test]
    public async Task NoUsablePingReturnsNull()
    {
        var servers = new List<SimpleServerSnapshot>
        {
            new("a", "Riga 1", "", 0),
            new("b", "Riga 2", "", -1),
        };
        await SimpleModeSelector.PickBest(servers, "AUTO").Should().BeNull();
    }

    [Test]
    public async Task TopNOrdersByPriorityThenDelay()
    {
        var servers = new List<SimpleServerSnapshot>
        {
            new("de", "Frankfurt 1", "", 100),
            new("ru", "Moscow 1", "", 50),
            new("lv", "Riga 1", "", 200),
            new("dead", "Riga 2", "", -1),
        };
        var top = SimpleModeSelector.TopN(servers, "AUTO", 2);
        await top.Select(s => s.IndexId).ToList().Should().BeEqualTo(new List<string> { "lv", "de" });
    }

    [Test]
    public async Task QualityThresholds()
    {
        await SimpleModeSelector.QualityFor(120, true).Should().BeEqualTo(SimpleModeSelector.Quality.Excellent);
        await SimpleModeSelector.QualityFor(500, true).Should().BeEqualTo(SimpleModeSelector.Quality.Good);
        await SimpleModeSelector.QualityFor(3000, true).Should().BeEqualTo(SimpleModeSelector.Quality.Poor);
        await SimpleModeSelector.QualityFor(200, false).Should().BeEqualTo(SimpleModeSelector.Quality.None);
    }
}
