namespace Beter.Feed.TestingSandbox.Server.UnitTests.Hosting;

/// <summary>
/// Test classes that read or write <see cref="Environment.ExitCode"/> run one after another.
/// The value belongs to the process, which here is the test run: the loader of a host whose
/// case set does not load sets it, and so does the <c>catalogue</c> command. Two such tests
/// side by side read each other's value. A new test that touches the value joins this
/// collection.
/// </summary>
internal static class ProcessExitCode
{
    /// <summary>The name of the collection.</summary>
    public const string Name = "Process exit code";
}
