namespace Beter.Feed.TestingSandbox.Server.UnitTests.Hosting;

/// <summary>
/// The test classes that read the case set of the repository share one host. The set is over
/// a hundred megabytes of JSON: a second host loading it beside the first held up the
/// real-time tests of the other classes on a small runner.
/// </summary>
[CollectionDefinition(Name)]
public sealed class ImageCaseSet : ICollectionFixture<ImageCaseSetHost>
{
    /// <summary>The name of the collection.</summary>
    public const string Name = "Image case set";
}
