#nullable enable

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>Where the runs write their output.</summary>
internal sealed class RunOutputOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "Output";

    /// <summary>The folder of the output directory that holds one directory per run.</summary>
    public const string RunsFolder = "runs";

    /// <summary>
    /// Gets or sets the output directory; a relative path is read from the working
    /// directory. A run writes to <c>runs/&lt;runId&gt;/</c> under it. The image sets it to
    /// <c>/output</c>.
    /// </summary>
    public string Directory { get; set; } = "output";
}
