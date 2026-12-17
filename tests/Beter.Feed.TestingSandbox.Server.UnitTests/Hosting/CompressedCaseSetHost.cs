using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Beter.Feed.TestingSandbox.Server.Cases;

namespace Beter.Feed.TestingSandbox.Server.UnitTests.Hosting;

/// <summary>
/// The host with the case set of <c>Fixtures/cases</c> as the image holds a case set: each
/// case file compressed with gzip, <c>&lt;caseId&gt;.json.gz</c>, beside a plain
/// <c>retired.json</c>. Case 7001 is padded beyond one copy buffer, case 7002 ends in white
/// space, and case 7003, with another description, is shorter than the window its closing
/// brace is searched in.
/// </summary>
public sealed class CompressedCaseSetHost : SandboxHost, IDisposable
{
    /// <summary>The case padded with white space after its opening brace.</summary>
    public const int PaddedCase = 7001;

    /// <summary>The case that ends in white space after its closing brace.</summary>
    public const int TrailedCase = 7002;

    /// <summary>The case written without white space, shorter than <see cref="CaseEntry.ClosingBraceWindow"/>.</summary>
    public const int ShortCase = 7003;

    private const int Padding = 200_000;
    private const int Trail = 200;

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "sandbox-cases-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<int, string> _content = new();

    public CompressedCaseSetHost()
    {
        Directory.CreateDirectory(_directory);
        foreach (var path in Directory.EnumerateFiles(FixtureCases, "*.json"))
        {
            var name = Path.GetFileName(path);
            if (!int.TryParse(Path.GetFileNameWithoutExtension(name), out var caseId))
            {
                File.Copy(path, Path.Combine(_directory, name));
                continue;
            }

            var text = File.ReadAllText(path);
            text = caseId switch
            {
                PaddedCase => string.Concat("{", new string(' ', Padding), text.AsSpan(text.IndexOf('{', StringComparison.Ordinal) + 1)),
                TrailedCase => text.TrimEnd() + new string('\n', Trail),
                ShortCase => Shortened(text),
                _ => text,
            };

            _content[caseId] = text;
            Compress(Path.Combine(_directory, name + ".gz"), text);
        }
    }

    protected override string CaseDirectory => _directory;

    /// <summary>Writes a text to a file compressed with gzip.</summary>
    /// <param name="path">The path of the file.</param>
    /// <param name="text">The text.</param>
    public static void Compress(string path, string text)
    {
        using var file = File.Create(path);
        using var gzip = new GZipStream(file, CompressionLevel.SmallestSize);
        gzip.Write(Encoding.UTF8.GetBytes(text));
    }

    /// <summary>The case file of a case, as it was before its compression.</summary>
    /// <param name="caseId">The case id.</param>
    /// <returns>The text of the case file.</returns>
    public string ContentOf(int caseId) => _content[caseId];

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static string Shortened(string text)
    {
        var caseFile = JsonNode.Parse(text).AsObject();
        caseFile["description"] = "Short.";
        return caseFile.ToJsonString();
    }
}
