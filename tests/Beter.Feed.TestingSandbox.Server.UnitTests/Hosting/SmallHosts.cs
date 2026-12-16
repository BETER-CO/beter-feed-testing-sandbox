namespace Beter.Feed.TestingSandbox.Server.UnitTests.Hosting;

/// <summary>
/// Test classes that run one after another, each still with its own host if it has one. A
/// class that plays runs on real time or writes files joins it when it would otherwise be
/// one more class at work beside the others: on a small runner that held up the real-time
/// tests of the other classes.
/// </summary>
internal static class SmallHosts
{
    /// <summary>The name of the collection.</summary>
    public const string Name = "Small hosts";
}
