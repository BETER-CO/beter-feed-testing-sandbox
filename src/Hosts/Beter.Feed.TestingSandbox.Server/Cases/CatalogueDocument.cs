#nullable enable

using System.Globalization;
using System.Text;

namespace Beter.Feed.TestingSandbox.Server.Cases;

/// <summary>
/// The catalogue of the case set as a Markdown document, <c>doc/CASES.md</c> in the
/// repository, and the <c>catalogue</c> command of the host that writes it.
/// </summary>
internal static class CatalogueDocument
{
    /// <summary>The first argument that selects the command.</summary>
    public const string CommandName = "catalogue";

    /// <summary>
    /// The command that regenerates <c>doc/CASES.md</c>, run from the repository root.
    /// <c>dotnet run</c> runs the host in its project directory, so its paths are relative to it.
    /// </summary>
    public const string RegenerateCommand =
        "dotnet run --project src/Hosts/Beter.Feed.TestingSandbox.Server -- catalogue ../../../cases ../../../doc/CASES.md";

    private const string NoValue = "none";

    /// <summary>Tells whether the arguments of the host select the <c>catalogue</c> command.</summary>
    /// <param name="args">The arguments of the host.</param>
    /// <returns>True when the first argument is <c>catalogue</c>.</returns>
    public static bool IsCommand(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return args.Count > 0 && string.Equals(args[0], CommandName, StringComparison.Ordinal);
    }

    /// <summary>
    /// Runs the <c>catalogue</c> command: loads the case set of a directory, as the host loads
    /// it, and writes its catalogue to a file. Starts no host.
    /// </summary>
    /// <param name="args">The arguments: <c>catalogue &lt;cases directory&gt; &lt;output file&gt;</c>.</param>
    /// <param name="output">Where the one line of a success goes.</param>
    /// <param name="error">Where the error goes.</param>
    /// <returns>The exit code: 0 when the file is written; 1 for wrong arguments, a case set that does not load or a directory without a case file.</returns>
    public static int Run(IReadOnlyList<string> args, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        if (args.Count != 3 || !IsCommand(args) || string.IsNullOrWhiteSpace(args[1]) || string.IsNullOrWhiteSpace(args[2]))
        {
            error.WriteLine($"Usage: {CommandName} <cases directory> <output file>");
            return 1;
        }

        var directory = args[1];
        var file = args[2];
        try
        {
            var catalogue = new CaseCatalogue(new CaseSchema());
            catalogue.Load(directory);
            if (!catalogue.List(Array.Empty<string>(), active: true, retired: true).Any(entry => entry.FilePath is not null))
            {
                error.WriteLine($"The catalogue of '{directory}' was not written: the directory holds no case file.");
                return 1;
            }

            var text = Render(catalogue);

            var parent = Path.GetDirectoryName(Path.GetFullPath(file));
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            File.WriteAllText(file, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            var active = catalogue.List(Array.Empty<string>(), active: true, retired: false).Count;
            var retired = catalogue.List(Array.Empty<string>(), active: false, retired: true).Count;
            output.WriteLine($"Wrote {Path.GetFullPath(file)}: {active} active cases, {retired} retired ids.");
            return 0;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            error.WriteLine($"The catalogue of '{directory}' was not written: {exception.Message}");
            return 1;
        }
    }

    /// <summary>
    /// Renders the catalogue of the case files of a loaded case set: the active cases and the
    /// retired ids, each ordered by id. Cases loaded at runtime are left out. The text has LF
    /// line endings and ends with one newline.
    /// </summary>
    /// <param name="catalogue">The loaded case set.</param>
    /// <returns>The Markdown text.</returns>
    public static string Render(CaseCatalogue catalogue)
    {
        ArgumentNullException.ThrowIfNull(catalogue);

        var active = catalogue.List(Array.Empty<string>(), active: true, retired: false)
            .Where(entry => entry.CaseId < CaseCatalogue.FirstRuntimeId)
            .ToArray();
        var retired = catalogue.List(Array.Empty<string>(), active: false, retired: true);

        var text = new StringBuilder();
        Line(text, "# Case catalogue");
        Line(text);
        Line(text, "This file is generated from `cases/` and `cases/retired.json`; do not edit it by hand.");
        Line(text, $"Regenerate it from the repository root with `{RegenerateCommand}`;");
        Line(text, "`dotnet run` runs the host in its project directory, so the two paths are relative to it.");
        Line(text);
        Line(text, "## Active cases");
        Line(text);
        if (active.Length == 0)
        {
            Line(text, "No active case.");
        }
        else
        {
            Line(text, "| Case | Version | Class | Sport | Tags | Terminal | Duration (seconds) | Description |");
            Line(text, "| --- | --- | --- | --- | --- | --- | --- | --- |");
            foreach (var entry in active)
            {
                var summary = entry.Summary!;
                Row(
                    text,
                    Number(entry.CaseId),
                    summary.Version,
                    summary.Class,
                    summary.Sport is { } sport ? Number(sport) : NoValue,
                    string.Join(", ", summary.Tags),
                    summary.Terminal,
                    Number(summary.Duration),
                    summary.Description);
            }
        }

        Line(text);
        Line(text, "## Retired ids");
        Line(text);
        if (retired.Count == 0)
        {
            Line(text, "No retired id.");
        }
        else
        {
            Line(text, "| Case | Retired on | Replaced by |");
            Line(text, "| --- | --- | --- |");
            foreach (var entry in retired)
            {
                Row(
                    text,
                    Number(entry.CaseId),
                    entry.RetiredOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? NoValue,
                    entry.ReplacedBy is { } replacement ? Number(replacement) : NoValue);
            }
        }

        return text.ToString();
    }

    /// <summary>Escapes the text of a table cell: a pipe, and a line break, which would end the row.</summary>
    /// <param name="value">The text.</param>
    /// <returns>The text as one cell.</returns>
    public static string Cell(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value
            .Replace("|", "\\|", StringComparison.Ordinal)
            .Replace("\r\n", "<br>", StringComparison.Ordinal)
            .Replace("\r", "<br>", StringComparison.Ordinal)
            .Replace("\n", "<br>", StringComparison.Ordinal);
    }

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static void Row(StringBuilder text, params string[] cells) =>
        Line(text, "| " + string.Join(" | ", cells.Select(Cell)) + " |");

    private static void Line(StringBuilder text, string line = "") => text.Append(line).Append('\n');
}
