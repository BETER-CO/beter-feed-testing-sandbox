#nullable enable

using System.IO.Compression;
using System.Runtime.InteropServices;

namespace Beter.Feed.TestingSandbox.Server.Cases;

/// <summary>One id of the catalogue: a case, or a retired id.</summary>
public sealed class CaseEntry
{
    /// <summary>The extension a case file compressed with gzip carries after its name: <c>&lt;caseId&gt;.json.gz</c>.</summary>
    public const string CompressedExtension = ".gz";

    /// <summary>
    /// How far from its end a case file is searched for its closing brace, in bytes. A case
    /// file holds fewer bytes after the brace; the load of the case set refuses one that holds more.
    /// </summary>
    public const int ClosingBraceWindow = 256;

    /// <summary>Gets the case id.</summary>
    public required int CaseId { get; init; }

    /// <summary>Gets a value indicating whether <c>retired.json</c> lists the id.</summary>
    public bool Retired { get; init; }

    /// <summary>Gets the id of the case that replaces a retired one; null when none does.</summary>
    public int? ReplacedBy { get; init; }

    /// <summary>Gets the date <c>retired.json</c> gives a retired id; null for an id that is not retired.</summary>
    public DateOnly? RetiredOn { get; init; }

    /// <summary>Gets the catalogue fields of the case file; null for a retired id that has no case file.</summary>
    public CaseSummary? Summary { get; init; }

    /// <summary>Gets the path of the case file of a case of the image, plain or compressed with gzip; null otherwise.</summary>
    public string? FilePath { get; init; }

    /// <summary>Gets the case file of a case loaded at runtime, held in memory only; null otherwise.</summary>
    public ReadOnlyMemory<byte>? Content { get; init; }

    /// <summary>Opens the case file for reading.</summary>
    /// <returns>The case file, or null for a retired id that has no case file.</returns>
    public Stream? OpenFile()
    {
        if (Content is { } content)
        {
            return MemoryMarshal.TryGetArray(content, out var segment)
                ? new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false)
                : new MemoryStream(content.ToArray(), writable: false);
        }

        return FilePath is null ? null : Open(FilePath);
    }

    /// <summary>Whether a file of a case set is compressed with gzip, by its name.</summary>
    /// <param name="path">The path of the file.</param>
    /// <returns>True for a name that ends in <see cref="CompressedExtension"/>.</returns>
    internal static bool IsCompressed(string path) => path.EndsWith(CompressedExtension, StringComparison.Ordinal);

    /// <summary>Opens a file of a case set for reading its JSON: a compressed file is decompressed as it is read.</summary>
    /// <param name="path">The path of the file.</param>
    /// <returns>The JSON of the file. It reads forward only.</returns>
    internal static Stream Open(string path)
    {
        var file = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return IsCompressed(path) ? new GZipStream(file, CompressionMode.Decompress) : file;
    }
}
