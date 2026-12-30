using DeskBox.Features.Search;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class SearchAppSmartOrderTests : IDisposable
{
    private readonly string _dir;
    private readonly string _store;

    public SearchAppSmartOrderTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "deskbox-app-usage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _store = Path.Combine(_dir, SearchAppUsageService.StoreFileName);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
        }
        catch
        {
        }
    }

    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private static SearchRecommendationItem Item(string key) => new()
    {
        Kind = SearchResultKind.PackagedApp,
        Title = key,
        ResolvedIdentityKeys = new AppRecommendationIdentity.Keys(key, key, null, "name:" + key)
    };

    private static string KeyOf(SearchRecommendationItem item) => item.ResolvedIdentityKeys!.Value.CanonicalKey;

    [Fact]
    public void RecordLaunch_CountsAndStampsUsage()
    {
        var service = new SearchAppUsageService(_store);

        service.RecordLaunch("app:a", "A", T0);
        service.RecordLaunch("app:a", "A", T0.AddHours(2));

        var snapshot = service.Capture();
        var record = snapshot.TryGet("app:a", out SearchAppUsageRecord found) ? found : null;
        Assert.NotNull(record);
        Assert.Equal(2, record!.LaunchCount);
        Assert.Equal(T0.UtcTicks, record.FirstUsedUtcTicks);
        Assert.Equal(T0.AddHours(2).UtcTicks, record.LastUsedUtcTicks);
        Assert.Equal(0, snapshot.GetLaunchCount("app:missing"));
        Assert.Equal(0, snapshot.GetScore("app:missing", T0));
    }

    [Fact]
    public void Score_HalvesEveryFourteenDaysWithoutLaunches()
    {
        var service = new SearchAppUsageService(_store);
        for (int i = 0; i < 4; i++) service.RecordLaunch("app:a", "A", T0);

        var snapshot = service.Capture();
        Assert.Equal(4.0, snapshot.GetScore("app:a", T0), 6);
        Assert.Equal(2.0, snapshot.GetScore("app:a", T0.AddDays(14)), 6);
        Assert.Equal(1.0, snapshot.GetScore("app:a", T0.AddDays(28)), 6);
    }

    [Fact]
    public void Order_PutsUsedByFrecencyThenNewThenRemainingInStableOrder()
    {
        var service = new SearchAppUsageService(_store);
        string[] baseline = ["app:a", "app:b", "app:c", "app:d"];
        service.ObserveCatalog(baseline.Select(key => (key, key)), T0);

        // c: launched 3 times, 10 days before ranking. b: launched once, 1 day before ranking.
        service.RecordLaunch("app:c", "C", T0.AddDays(1));
        service.RecordLaunch("app:c", "C", T0.AddDays(1));
        service.RecordLaunch("app:c", "C", T0.AddDays(1));
        service.RecordLaunch("app:b", "B", T0.AddDays(10));

        DateTimeOffset now = T0.AddDays(11);
        service.ObserveCatalog([("app:e", "E"), ("app:f", "F")], now);
        var snapshot = service.Capture();

        var ordered = SearchAppSmartRanker.Order(
            [Item("app:a"), Item("app:b"), Item("app:c"), Item("app:d"), Item("app:e"), Item("app:f")],
            KeyOf,
            snapshot,
            now);

        Assert.Equal(["app:c", "app:b", "app:e", "app:f", "app:a", "app:d"], ordered.Select(ItemKey));
        Assert.True(snapshot.IsNew("app:e", now));
        Assert.True(snapshot.IsNew("app:f", now));
        Assert.False(snapshot.IsNew("app:a", now));
        Assert.False(snapshot.IsNew("app:c", now));
    }

    [Fact]
    public void IsNew_ExpiresAfterWindow_AndAfterFirstLaunch()
    {
        var service = new SearchAppUsageService(_store);
        service.ObserveCatalog([("app:a", "A")], T0);
        DateTimeOffset installed = T0.AddDays(1);
        service.ObserveCatalog([("app:a", "A"), ("app:new", "New")], installed);
        var snapshot = service.Capture();

        Assert.True(snapshot.IsNew("app:new", installed));
        Assert.True(snapshot.IsNew("app:new", installed.AddDays(SearchAppUsageService.NewAppWindowDays)));
        Assert.False(snapshot.IsNew("app:new", installed.AddDays(SearchAppUsageService.NewAppWindowDays + 1)));

        service.RecordLaunch("app:new", "New", installed.AddHours(1));
        Assert.False(service.Capture().IsNew("app:new", installed.AddHours(1)));
        Assert.True(service.Capture().GetScore("app:new", installed.AddHours(1)) > 0);
    }

    [Fact]
    public void FirstObservation_IsBaseline_SoPreexistingAppsAreNotNew()
    {
        var service = new SearchAppUsageService(_store);
        service.ObserveCatalog([("app:a", "A"), ("app:b", "B")], T0);
        var snapshot = service.Capture();

        Assert.Equal(T0.UtcTicks, snapshot.BaselineUtcTicks);
        Assert.False(snapshot.IsNew("app:a", T0));
        Assert.False(snapshot.IsNew("app:b", T0.AddDays(1)));
    }

    [Fact]
    public void Usage_SurvivesReload()
    {
        var first = new SearchAppUsageService(_store);
        first.ObserveCatalog([("app:a", "A")], T0);
        first.RecordLaunch("app:a", "A", T0.AddMinutes(5));

        var second = new SearchAppUsageService(_store);
        var snapshot = second.Capture();
        Assert.Equal(1, snapshot.GetLaunchCount("app:a"));
        Assert.Equal(T0.UtcTicks, snapshot.BaselineUtcTicks);
        Assert.Equal(T0.AddMinutes(5).UtcTicks, snapshot.GetLastUsedUtcTicks("app:a"));
    }

    [Fact]
    public void Order_WithoutUsage_KeepsCatalogOrder()
    {
        var service = new SearchAppUsageService(_store);
        var snapshot = service.Capture();
        var ordered = SearchAppSmartRanker.Order(
            [Item("app:a"), Item("app:b"), Item("app:c")], KeyOf, snapshot, T0);
        Assert.Equal(["app:a", "app:b", "app:c"], ordered.Select(ItemKey));
    }

    [Fact]
    public void LongFadedUsage_ReturnsToStableCatalogOrder()
    {
        var service = new SearchAppUsageService(_store);
        service.ObserveCatalog([("app:a", "A"), ("app:b", "B")], T0);
        service.RecordLaunch("app:a", "A", T0);
        var snapshot = service.Capture();

        // One launch is still prioritized a month later (a jumps ahead of b)...
        var recent = SearchAppSmartRanker.Order([Item("app:b"), Item("app:a")], KeyOf, snapshot, T0.AddDays(30));
        Assert.Equal(["app:a", "app:b"], recent.Select(ItemKey));

        // ...but has faded below the priority floor after two months, so b keeps its place.
        var faded = SearchAppSmartRanker.Order([Item("app:b"), Item("app:a")], KeyOf, snapshot, T0.AddDays(61));
        Assert.Equal(["app:b", "app:a"], faded.Select(ItemKey));
        Assert.True(snapshot.GetScore("app:a", T0.AddDays(61)) < SearchAppUsageService.MinPriorityScore);
        Assert.True(snapshot.GetScore("app:a", T0.AddDays(30)) >= SearchAppUsageService.MinPriorityScore);
    }

    private static string ItemKey(SearchRecommendationItem item) => KeyOf(item);

    [Theory]
    [InlineData("P:\\Cebtenz Svyrf\\Tbbtyr\\Puebzr\\Nccyvpngvba\\puebzr.rkr", "C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe")]
    [InlineData("Uryyb", "Hello")]
    [InlineData("{ABC}", "{NOP}")]
    public void UserAssistValueNames_AreRot13Decoded(string encoded, string expected)
    {
        Assert.Equal(expected, SearchUserAssistSeedReader.DecodeRot13(encoded));
    }

    [Fact]
    public void SmartOrder_IgnoresMaterializedSavedAppOrder_ButKeepsHiddenItemsAndFolders()
    {
        string layoutPath = Path.Combine(_dir, "search-recommendations.json");
        File.WriteAllText(layoutPath, """
            {
              "version": 1,
              "entries": [
                { "kind": "app", "appKey": "app:c", "folderId": null, "folderName": null, "folderAppKeys": [] },
                { "kind": "folder", "appKey": null, "folderId": "f1", "folderName": "Group", "folderAppKeys": ["app:a", "app:b"] },
                { "kind": "app", "appKey": "app:d", "folderId": null, "folderName": null, "folderAppKeys": [] }
              ],
              "hiddenAppKeys": ["app:hidden"],
              "everythingPromptDismissed": false,
              "everythingEnabledAtDismiss": false
            }
            """);
        var layout = new SearchRecommendationLayoutService(layoutPath);
        SearchResultItem[] incoming =
        [
            Result("app:a"), Result("app:b"), Result("app:c"), Result("app:d"), Result("app:hidden")
        ];

        // Manual layout (smart ordering off): saved app order wins, folder stays in its slot.
        SearchRecommendationProjection manual = layout.BuildProjection(incoming, "Folder");
        Assert.Equal(["app:c", "app:a", "app:b", "app:d"], manual.VisibleFlatItems.Select(ItemKey));
        Assert.False(manual.VisibleEntries[0].IsFolder);
        Assert.True(manual.VisibleEntries[1].IsFolder);
        Assert.Equal(["app:hidden"], manual.HiddenItems.Select(ItemKey));

        // Smart ordering on: saved top-level app order is ignored (incoming smart order wins),
        // while hidden filtering and the folder group are still honored.
        SearchRecommendationProjection smart = layout.BuildProjection(
            incoming, "Folder", ignoreSavedAppOrder: true);
        Assert.True(smart.VisibleEntries[0].IsFolder);
        Assert.Equal(["app:a", "app:b", "app:c", "app:d"], smart.VisibleFlatItems.Select(ItemKey));
        Assert.Equal(["app:hidden"], smart.HiddenItems.Select(ItemKey));
    }

    private static SearchResultItem Result(string key) => new()
    {
        Kind = SearchResultKind.File,
        Title = key,
        RecommendationKey = key
    };

    private static string ItemKey(SearchResultItem item) => AppRecommendationIdentity.GetCanonicalKey(item);
}
