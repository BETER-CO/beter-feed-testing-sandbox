using System.Net;
using System.Text.Json;
using Beter.Feed.TestingSandbox.Server.Cases;
using Beter.Feed.TestingSandbox.Server.Runs;
using Beter.Feed.TestingSandbox.Server.UnitTests.Hosting;

namespace Beter.Feed.TestingSandbox.Server.UnitTests.Api;

/// <summary>
/// A case set whose case files are compressed with gzip, as the image holds its case set,
/// against the same case set in plain files.
/// </summary>
public sealed class CompressedCaseSetTests : IClassFixture<CompressedCaseSetHost>, IClassFixture<SandboxHost>, IDisposable
{
    private readonly CompressedCaseSetHost _compressed;
    private readonly SandboxHost _plain;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "sandbox-cases-" + Guid.NewGuid().ToString("N"));

    public CompressedCaseSetTests(CompressedCaseSetHost compressed, SandboxHost plain)
    {
        _compressed = compressed;
        _plain = plain;
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("/api/cases")]
    [InlineData("/api/cases?tag=smoke")]
    [InlineData("/api/cases/7009")]
    public async Task CompressedCaseSet_AnswersAsThePlainCaseSet(string path)
    {
        using var compressed = await _compressed.Client.GetAsync(path);
        using var plain = await _plain.Client.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, compressed.StatusCode);
        Assert.Equal(await plain.Content.ReadAsStringAsync(), await compressed.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ListCases_OfACompressedCaseSet_ListsTheRetiredCaseWhoseFileIsKeptAndTheRetiredId()
    {
        using var rows = JsonDocument.Parse(await _compressed.Client.GetStringAsync("/api/cases?status=retired"));

        Assert.Equal(new[] { 7003, 7009 }, rows.RootElement.EnumerateArray().Select(row => row.GetProperty("caseId").GetInt32()));
        Assert.Equal("Short.", rows.RootElement[0].GetProperty("description").GetString());
    }

    [Theory]
    [InlineData(CompressedCaseSetHost.PaddedCase, ""","status":"active"}""")]
    [InlineData(CompressedCaseSetHost.TrailedCase, ""","status":"active"}""")]
    [InlineData(CompressedCaseSetHost.ShortCase, ""","status":"retired","replacedBy":7001}""")]
    public async Task GetCase_OfACompressedCaseFile_ReturnsTheFileUpToItsClosingBraceWithItsStatus(int caseId, string status)
    {
        var file = _compressed.ContentOf(caseId);
        Assert.True(caseId != CompressedCaseSetHost.ShortCase || file.Length < CaseEntry.ClosingBraceWindow, "The short case is not short.");
        Assert.True(caseId != CompressedCaseSetHost.TrailedCase || file.Length - file.LastIndexOf('}') > 100, "The trailed case has no trail.");

        using var response = await _compressed.Client.GetAsync($"/api/cases/{caseId}");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(file[..file.LastIndexOf('}')] + status, body);
    }

    [Fact]
    public async Task GetCase_OfAPlainCaseFile_ReturnsTheFileUpToItsClosingBraceWithItsStatus()
    {
        var file = await File.ReadAllTextAsync(Path.Combine(SandboxHost.FixtureCases, "7002.json"));

        var body = await _plain.Client.GetStringAsync("/api/cases/7002");

        Assert.Equal(file[..file.LastIndexOf('}')] + ""","status":"active"}""", body);
    }

    [Fact]
    public async Task Script_OfACompressedCaseFile_IsTheScriptOfThePlainFile()
    {
        var compressed = await CaseScript.LoadAsync(_compressed.Catalogue.Find(7002), CancellationToken.None);
        var plain = await CaseScript.LoadAsync(_plain.Catalogue.Find(7002), CancellationToken.None);

        Assert.Equal(3, compressed.Timeline.Count);
        Assert.Equal(plain.Timeline.Select(entry => entry.At), compressed.Timeline.Select(entry => entry.At));
    }

    [Fact]
    public void Load_OfACaseInBothForms_IsRefusedNamingBothFiles()
    {
        Directory.CreateDirectory(_directory);
        var file = File.ReadAllText(Path.Combine(SandboxHost.FixtureCases, "7002.json"));
        File.WriteAllText(Path.Combine(_directory, "7002.json"), file);
        CompressedCaseSetHost.Compress(Path.Combine(_directory, "7002.json.gz"), file);

        var refusal = Assert.Throws<InvalidDataException>(() => new CaseCatalogue(new CaseSchema()).Load(_directory));

        Assert.Contains("'7002.json'", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("'7002.json.gz'", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_OfACompressedFileNamedByAnotherId_IsRefused()
    {
        Directory.CreateDirectory(_directory);
        CompressedCaseSetHost.Compress(
            Path.Combine(_directory, "7001.json.gz"),
            File.ReadAllText(Path.Combine(SandboxHost.FixtureCases, "7002.json")));

        var refusal = Assert.Throws<InvalidDataException>(() => new CaseCatalogue(new CaseSchema()).Load(_directory));

        Assert.Contains("'7001.json.gz' carries the case id 7002", refusal.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Load_OfACaseFileWithMoreBytesAfterItsClosingBraceThanTheCaseOperationSearches_IsRefused(bool compressed)
    {
        Directory.CreateDirectory(_directory);
        var name = compressed ? "7002.json.gz" : "7002.json";
        var file = File.ReadAllText(Path.Combine(SandboxHost.FixtureCases, "7002.json")).TrimEnd() + new string(' ', CaseEntry.ClosingBraceWindow);
        if (compressed)
        {
            CompressedCaseSetHost.Compress(Path.Combine(_directory, name), file);
        }
        else
        {
            File.WriteAllText(Path.Combine(_directory, name), file);
        }

        var refusal = Assert.Throws<InvalidDataException>(() => new CaseCatalogue(new CaseSchema()).Load(_directory));

        Assert.Contains($"'{name}' holds 256 bytes after its closing brace", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_OfACaseFileWithOneByteLessAfterItsClosingBrace_IsLoaded()
    {
        Directory.CreateDirectory(_directory);
        var file = File.ReadAllText(Path.Combine(SandboxHost.FixtureCases, "7002.json")).TrimEnd() + new string(' ', CaseEntry.ClosingBraceWindow - 1);
        CompressedCaseSetHost.Compress(Path.Combine(_directory, "7002.json.gz"), file);
        var catalogue = new CaseCatalogue(new CaseSchema());

        catalogue.Load(_directory);

        Assert.NotNull(catalogue.Find(7002));
    }

    [Fact]
    public void Load_OfACompressedRetiredList_IsRefusedNamingThePlainFile()
    {
        Directory.CreateDirectory(_directory);
        CompressedCaseSetHost.Compress(
            Path.Combine(_directory, "retired.json.gz"),
            File.ReadAllText(Path.Combine(SandboxHost.FixtureCases, "retired.json")));

        var refusal = Assert.Throws<InvalidDataException>(() => new CaseCatalogue(new CaseSchema()).Load(_directory));

        Assert.Contains("'retired.json.gz'", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("'retired.json'", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_OfAFileThatIsNotGzipUnderTheCompressedName_IsRefusedNamingTheFile()
    {
        Directory.CreateDirectory(_directory);
        File.Copy(Path.Combine(SandboxHost.FixtureCases, "7002.json"), Path.Combine(_directory, "7002.json.gz"));

        var refusal = Assert.Throws<InvalidDataException>(() => new CaseCatalogue(new CaseSchema()).Load(_directory));

        Assert.Contains("'7002.json.gz'", refusal.Message, StringComparison.Ordinal);
    }
}
