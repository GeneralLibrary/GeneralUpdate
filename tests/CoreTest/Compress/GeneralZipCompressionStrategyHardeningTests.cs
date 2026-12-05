using System.Text;
using GeneralUpdate.Core.Compress;
using GeneralUpdate.Core.Configuration;

namespace CoreTest.Compress;

/// <summary>
/// Guards of <see cref="GeneralZipCompressionStrategy"/> that run before anything on disk is
/// changed, and its handling of read-only installed files during extraction.
/// </summary>
public class GeneralZipCompressionStrategyHardeningTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"GzHardening_{Guid.NewGuid():N}");

    public GeneralZipCompressionStrategyHardeningTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            // Read-only files would make the recursive delete fail on Windows.
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_root, true);
        }
        catch { /* best effort */ }
    }

    private string InRoot(string name) => Path.Combine(_root, name);

    public static IEnumerable<object[]> SingleFileFormats()
    {
        yield return new object[] { Format.GZip };
        yield return new object[] { Format.BZip2 };
        yield return new object[] { Format.Xz };
        yield return new object[] { Format.Zstd };
        yield return new object[] { Format.Lz4 };
        yield return new object[] { Format.Brotli };
    }

    [Fact]
    public void Compress_SameSourceAndDestination_ThrowsAndKeepsTheFile()
    {
        string file = InRoot("release.zip"); // the single-file source merely happens to carry an archive extension
        File.WriteAllText(file, "the only copy");
        // Another spelling of the same path (possibly relative) must be recognised as well.
        string sameFile = Path.GetRelativePath(Environment.CurrentDirectory, file);

        Assert.Throws<ArgumentException>(
            () => new GeneralZipCompressionStrategy(Format.Zip).Compress(file, sameFile, false, Encoding.UTF8));

        Assert.Equal("the only copy", File.ReadAllText(file));
    }

    [Fact]
    public void Compress_DestinationInsideSourceDirectory_Throws()
    {
        string source = InRoot("app");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), "a");

        string destination = Path.Combine(source, "..", "app", "self.zip");

        Assert.Throws<ArgumentException>(
            () => new GeneralZipCompressionStrategy(Format.Zip).Compress(source, destination, false, Encoding.UTF8));
        Assert.False(File.Exists(Path.Combine(source, "self.zip")));
    }

    [Theory]
    [MemberData(nameof(SingleFileFormats))]
    public void Compress_SingleFileFormat_DirectoryWithOneFile_IsRejectedBeforeTouchingTheDestination(Format format)
    {
        // GeneralZip accepts a directory that holds a single file for these codecs and drops its
        // path, so only an up-front check can report the misuse.
        string source = InRoot("app");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "only.txt"), "only");
        string destination = InRoot($"existing{format.ToExtension()}");
        File.WriteAllText(destination, "previous archive");

        Assert.Throws<NotSupportedException>(
            () => new GeneralZipCompressionStrategy(format).Compress(source, destination, false, Encoding.UTF8));

        Assert.Equal("previous archive", File.ReadAllText(destination));
    }

    [Fact]
    public void Decompress_ReplacesReadOnlyTargets_AndLeavesOtherFilesAlone()
    {
        string source = InRoot("source");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "app.dll"), "new");
        File.WriteAllText(Path.Combine(source, "other.dll"), "other-new");
        string archive = InRoot("update.zip");
        new GeneralZipCompressionStrategy(Format.Zip).Compress(source, archive, false, Encoding.UTF8);

        // Installed files, all read-only; "untouched.dll" is not part of the update.
        string install = InRoot("install");
        Directory.CreateDirectory(install);
        File.WriteAllText(Path.Combine(install, "app.dll"), "old");
        File.WriteAllText(Path.Combine(install, "other.dll"), "old");
        File.WriteAllText(Path.Combine(install, "untouched.dll"), "keep");
        foreach (var name in new[] { "app.dll", "other.dll", "untouched.dll" })
            File.SetAttributes(Path.Combine(install, name), FileAttributes.ReadOnly);

        new GeneralZipCompressionStrategy(Format.Zip).Decompress(archive, install, Encoding.UTF8);

        Assert.Equal("new", File.ReadAllText(Path.Combine(install, "app.dll")));
        Assert.Equal("other-new", File.ReadAllText(Path.Combine(install, "other.dll")));
        // Only the files that were replaced lose the read-only attribute.
        Assert.Equal("keep", File.ReadAllText(Path.Combine(install, "untouched.dll")));
        Assert.True(File.GetAttributes(Path.Combine(install, "untouched.dll")).HasFlag(FileAttributes.ReadOnly));
    }
}
