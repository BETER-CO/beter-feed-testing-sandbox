using Beter.Feed.TestingSandbox.Server.Cases;
using Beter.Feed.TestingSandbox.Server.UnitTests.Hosting;

namespace Beter.Feed.TestingSandbox.Server.UnitTests.Api;

/// <summary>
/// The catalogue document rendered from the case set of <c>Fixtures/cases</c>: active cases
/// 7001 and 7002, case 7003 retired and replaced by 7001, and the retired id 7009 with no
/// case file and no replacement. Also the <c>catalogue</c> command of the host.
/// </summary>
[Collection(ProcessExitCode.Name)]
public class CatalogueDocumentTests
{
    private static readonly string[] ActiveRows =
    [
        "| 7001 | 1.2.0 | baseline | 6 | smoke, baseline, efootball | Finished | 61 | Test fixture: a baseline case with covers, expected and exposes. Not a playable case. |",
        "| 7002 | 1.0.0 | transport-faults | none | resilience, transport-faults, smoke | Canceled | 20 | Test fixture: a transport-faults case without a sport. Not a playable case. |",
    ];

    private static readonly string[] RetiredRows = ["| 7003 | 2026-11-12 | 7001 |", "| 7009 | 2026-11-12 | none |"];

    private static readonly string[] CommandArguments = ["catalogue", "cases", "CASES.md"];

    private static readonly string[] HostArguments = ["--urls", "http://localhost:5000"];

    [Fact]
    public void Render_ListsTheActiveCasesByIdWithEveryColumn()
    {
        var lines = Render().Split('\n');
        var header = Array.IndexOf(lines, "| Case | Version | Class | Sport | Tags | Terminal | Duration (seconds) | Description |");
        var rows = lines.Skip(header + 2).TakeWhile(line => line.StartsWith('|')).ToArray();

        Assert.True(header > 0, "The document has no table of active cases.");
        Assert.Equal(ActiveRows, rows);
    }

    [Fact]
    public void Render_ListsTheRetiredIdsWithTheirDateAndReplacement()
    {
        var lines = Render().Split('\n');
        var header = Array.IndexOf(lines, "| Case | Retired on | Replaced by |");
        var rows = lines.Skip(header + 2).TakeWhile(line => line.StartsWith('|')).ToArray();

        Assert.True(header > 0, "The document has no table of retired ids.");
        Assert.Equal(RetiredRows, rows);
    }

    [Fact]
    public void Render_IsLfOnly_EndsWithOneNewline_AndNamesTheRegenerateCommand()
    {
        var text = Render();

        Assert.DoesNotContain('\r', text);
        Assert.EndsWith("|\n", text, StringComparison.Ordinal);
        Assert.False(text.EndsWith("\n\n", StringComparison.Ordinal), "The document ends with more than one newline.");
        Assert.StartsWith("# Case catalogue\n", text, StringComparison.Ordinal);
        Assert.Contains(CatalogueDocument.RegenerateCommand, text, StringComparison.Ordinal);
        Assert.Equal(text, Render());
    }

    [Theory]
    [InlineData("a | b", "a \\| b")]
    [InlineData("first\nsecond", "first<br>second")]
    [InlineData("first\r\nsecond\rthird", "first<br>second<br>third")]
    [InlineData("plain", "plain")]
    public void Cell_EscapesPipesAndLineBreaks(string value, string expected)
    {
        Assert.Equal(expected, CatalogueDocument.Cell(value));
    }

    [Fact]
    public void Command_WritesTheCatalogueOfTheDirectory()
    {
        var file = Path.Combine(Path.GetTempPath(), "catalogue-" + Guid.NewGuid().ToString("N"), "CASES.md");
        using var output = new StringWriter();
        using var error = new StringWriter();
        try
        {
            var exitCode = CatalogueDocument.Run(new[] { "catalogue", SandboxHost.FixtureCases, file }, output, error);

            Assert.Equal(0, exitCode);
            Assert.Equal(string.Empty, error.ToString());
            Assert.Single(output.ToString().TrimEnd().Split('\n'));
            Assert.Equal(Render(), File.ReadAllText(file));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(file)!, recursive: true);
        }
    }

    [Fact]
    public void Command_FailsOnADirectoryWithoutAValidCaseSet()
    {
        var directory = Path.Combine(Path.GetTempPath(), "catalogue-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(directory, "CASES.md");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "1.json"), """{ "caseId": 1 }""");
        using var output = new StringWriter();
        using var error = new StringWriter();
        try
        {
            var exitCode = CatalogueDocument.Run(new[] { "catalogue", directory, file }, output, error);

            Assert.NotEqual(0, exitCode);
            Assert.Contains("1.json", error.ToString(), StringComparison.Ordinal);
            Assert.False(File.Exists(file), "The command wrote a catalogue of a case set that does not load.");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Command_FailsOnADirectoryWithoutACaseFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), "catalogue-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(directory, "CASES.md");
        Directory.CreateDirectory(directory);
        using var output = new StringWriter();
        using var error = new StringWriter();
        try
        {
            var exitCode = CatalogueDocument.Run(new[] { "catalogue", directory, file }, output, error);

            Assert.NotEqual(0, exitCode);
            Assert.Contains("no case file", error.ToString(), StringComparison.Ordinal);
            Assert.Equal(string.Empty, output.ToString());
            Assert.False(File.Exists(file), "The command wrote a catalogue of a directory without a case file.");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Command_FailsOnAMissingDirectory()
    {
        var missing = Path.Combine(Path.GetTempPath(), "catalogue-" + Guid.NewGuid().ToString("N"));
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = CatalogueDocument.Run(new[] { "catalogue", missing, Path.Combine(missing, "CASES.md") }, output, error);

        Assert.NotEqual(0, exitCode);
        Assert.NotEqual(string.Empty, error.ToString());
    }

    [Theory]
    [InlineData]
    [InlineData("cases")]
    [InlineData("cases", "CASES.md", "extra")]
    [InlineData("cases", "")]
    [InlineData(" ", "CASES.md")]
    public void Command_FailsOnWrongArguments(params string[] rest)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = CatalogueDocument.Run(["catalogue", .. rest], output, error);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("Usage:", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, output.ToString());
    }

    [Fact]
    public void Command_FailsOnAnInvalidOutputPath()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = CatalogueDocument.Run(new[] { "catalogue", SandboxHost.FixtureCases, "bad\0path.md" }, output, error);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("was not written", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, output.ToString());
    }

    [Fact]
    public void Main_WithTheCatalogueArguments_WritesTheFileAndStartsNoHost()
    {
        var directory = Path.Combine(Path.GetTempPath(), "catalogue-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(directory, "CASES.md");
        var exitCode = Environment.ExitCode;
        try
        {
            var main = Task.Run(() => Program.Main(new[] { "catalogue", SandboxHost.FixtureCases, file }));

            Assert.True(main.Wait(TimeSpan.FromSeconds(30)), "Main did not return: it started the host.");
            Assert.Equal(0, Environment.ExitCode);
            Assert.Equal(Render(), File.ReadAllText(file));
        }
        finally
        {
            Environment.ExitCode = exitCode;
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void IsCommand_SelectsOnlyTheCatalogueArgument()
    {
        Assert.True(CatalogueDocument.IsCommand(CommandArguments));
        Assert.False(CatalogueDocument.IsCommand(Array.Empty<string>()));
        Assert.False(CatalogueDocument.IsCommand(HostArguments));
    }

    private static string Render()
    {
        var catalogue = new CaseCatalogue(new CaseSchema());
        catalogue.Load(SandboxHost.FixtureCases);
        return CatalogueDocument.Render(catalogue);
    }
}
