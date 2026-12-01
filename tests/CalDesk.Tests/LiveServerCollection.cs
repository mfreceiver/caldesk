namespace CalDesk.Tests;

/// <summary>
/// The live tests of <see cref="CalDavIntegrationTests"/> and
/// <see cref="SyncEngineIntegrationTests"/> share one CalDAV server (CALDAV_TEST_URL). They run
/// one after another and not next to the offline collections: a stock Radicale answers parallel
/// bursts with dropped connections and HTTP 500 (lock timeouts), and tests that assert "a run
/// has no errors" would then fail because of the test server rather than because of CalDesk.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LiveServerCollection
{
    public const string Name = "CalDAV live server";
}
