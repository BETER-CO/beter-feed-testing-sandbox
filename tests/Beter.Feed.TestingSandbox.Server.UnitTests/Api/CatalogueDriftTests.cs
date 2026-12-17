using Beter.Feed.TestingSandbox.Server.Cases;
using Beter.Feed.TestingSandbox.Server.UnitTests.Hosting;

namespace Beter.Feed.TestingSandbox.Server.UnitTests.Api;

/// <summary>
/// The drift check of the catalogue: <c>doc/CASES.md</c> as committed against the catalogue
/// generated from the case set of the repository, <c>cases/</c>, as the image carries it.
/// </summary>
[Collection(ImageCaseSet.Name)]
public class CatalogueDriftTests
{
    private const string DocumentPath = "doc/CASES.md";

    private readonly ImageCaseSetHost _host;

    public CatalogueDriftTests(ImageCaseSetHost host)
    {
        _host = host;
    }

    [Fact]
    public void CommittedCatalogue_IsTheCatalogueOfTheCaseSet()
    {
        // The build copies cases/ with PreserveNewest, which never deletes the copy of a removed file.
        var inRepository = CaseFileNames(Path.Combine(RepositoryRoot(), "cases"));
        var loaded = CaseFileNames(CaseSetLoader.DirectoryOf(new CaseOptions()));
        var stale = "The build output holds a stale copy of cases/; a clean rebuild is needed. Only in the build output: "
            + string.Join(", ", loaded.Except(inRepository).Order(StringComparer.Ordinal))
            + ". Only in cases/: "
            + string.Join(", ", inRepository.Except(loaded).Order(StringComparer.Ordinal));
        Assert.True(inRepository.SetEquals(loaded), stale);

        var committed = File.ReadAllText(Path.Combine(RepositoryRoot(), DocumentPath)).Replace("\r\n", "\n", StringComparison.Ordinal);
        var generated = CatalogueDocument.Render(_host.Catalogue);

        var message = $"{DocumentPath} is not the catalogue of cases/. Regenerate it from the repository root with{Environment.NewLine}"
            + $"  {CatalogueDocument.RegenerateCommand}{Environment.NewLine}"
            + $"and commit the result. First difference at line {FirstDifferentLine(committed, generated)}.";

        Assert.True(string.Equals(committed, generated, StringComparison.Ordinal), message);
    }

    private static HashSet<string> CaseFileNames(string directory) =>
        Directory.EnumerateFiles(directory, "*.json").Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal);

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Beter.Feed.TestingSandbox.sln")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException($"No directory above {AppContext.BaseDirectory} holds Beter.Feed.TestingSandbox.sln.");
    }

    private static int FirstDifferentLine(string committed, string generated)
    {
        var left = committed.Split('\n');
        var right = generated.Split('\n');
        var line = 0;
        while (line < left.Length && line < right.Length && string.Equals(left[line], right[line], StringComparison.Ordinal))
        {
            line++;
        }

        return line + 1;
    }
}
