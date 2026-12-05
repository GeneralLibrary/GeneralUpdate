using System.Text;
using GeneralUpdate.Core.Compress;
using GeneralUpdate.Core.Configuration;

namespace CoreTest.Compress;

public class GeneralZipCompressionStrategyTests
{
    private static GeneralZipCompressionStrategy Create(Format format) => new(format);

    // ────────────────────────── ZIP (legacy-contract coverage) ──────────────────────────

    [Fact]
    public void Compress_DirectoryToNewZip_CreatesArchive()
    {
        var (srcDir, destPath, _) = CreateTempPaths(".zip");
        Directory.CreateDirectory(srcDir);
        File.WriteAllText(Path.Combine(srcDir, "file.txt"), "content");
        try
        {
            Create(Format.Zip).Compress(srcDir, destPath, false, Encoding.UTF8);
            Assert.True(File.Exists(destPath));
        }
        finally { Cleanup(srcDir, destPath); }
    }

    [Fact]
    public void Compress_DirectoryToExistingZip_ReplacesArchive()
    {
        var (srcDir, destZip, _) = CreateTempPaths(".zip");
        Directory.CreateDirectory(srcDir);
        File.WriteAllText(Path.Combine(srcDir, "file1.txt"), "first");
        System.IO.Compression.ZipFile.CreateFromDirectory(srcDir, destZip);
        File.WriteAllText(Path.Combine(srcDir, "file2.txt"), "second");
        try
        {
            Create(Format.Zip).Compress(srcDir, destZip, false, Encoding.UTF8);
            Assert.True(File.Exists(destZip));
        }
        finally { Cleanup(srcDir, destZip); }
    }

    [Fact]
    public void Compress_SingleFileInDirectoryToNewZip_CreatesArchive()
    {
        var (srcDir, destZip, _) = CreateTempPaths(".zip");
        Directory.CreateDirectory(srcDir);
        File.WriteAllText(Path.Combine(srcDir, "single.txt"), "single file content");
        try
        {
            Create(Format.Zip).Compress(srcDir, destZip, false, Encoding.UTF8);
            Assert.True(File.Exists(destZip));
        }
        finally { Cleanup(srcDir, destZip); }
    }

    [Fact]
    public void Compress_MissingSource_ReturnsWithoutError()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"noexist_{Guid.NewGuid():N}");
        var destZip = Path.Combine(Path.GetTempPath(), $"dest_{Guid.NewGuid():N}.zip");
        try
        {
            var ex = Record.Exception(() => Create(Format.Zip).Compress(missing, destZip, false, Encoding.UTF8));
            Assert.Null(ex);
        }
        finally { Cleanup(null, destZip); }
    }

    [Fact]
    public void Decompress_ZipToDirectory_ExtractsFiles()
    {
        var (srcDir, zipPath, destDir) = CreateTempPaths(".zip");
        Directory.CreateDirectory(srcDir);
        File.WriteAllText(Path.Combine(srcDir, "data.txt"), "decompress test");
        System.IO.Compression.ZipFile.CreateFromDirectory(srcDir, zipPath);
        try
        {
            Create(Format.Zip).Decompress(zipPath, destDir, Encoding.UTF8);
            Assert.Equal("decompress test", File.ReadAllText(Path.Combine(destDir, "data.txt")));
        }
        finally { Cleanup(srcDir, zipPath, destDir); }
    }

    [Fact]
    public void Decompress_ZipFileNotFound_ReturnsWithoutError()
    {
        var nonexistent = Path.Combine(Path.GetTempPath(), $"noexist_{Guid.NewGuid():N}.zip");
        var destDir = Path.Combine(Path.GetTempPath(), $"dst_{Guid.NewGuid():N}");
        var ex = Record.Exception(() => Create(Format.Zip).Decompress(nonexistent, destDir, Encoding.UTF8));
        Assert.Null(ex);
    }

    [Fact]
    public void Decompress_NestedDirectories_PreservesStructure()
    {
        var (srcDir, zipPath, destDir) = CreateTempPaths(".zip");
        var nestedDir = Path.Combine(srcDir, "sub", "deep");
        Directory.CreateDirectory(nestedDir);
        File.WriteAllText(Path.Combine(nestedDir, "deep_file.txt"), "deep content");
        System.IO.Compression.ZipFile.CreateFromDirectory(srcDir, zipPath);
        try
        {
            Create(Format.Zip).Decompress(zipPath, destDir, Encoding.UTF8);
            Assert.True(File.Exists(Path.Combine(destDir, "sub", "deep", "deep_file.txt")));
        }
        finally { Cleanup(srcDir, zipPath, destDir); }
    }

    [Fact]
    public void Decompress_UnicodeEntryName_Utf8()
    {
        var (srcDir, zipPath, destDir) = CreateTempPaths(".zip");
        Directory.CreateDirectory(srcDir);
        File.WriteAllText(Path.Combine(srcDir, "unicode.txt"), "你好世界", Encoding.UTF8);
        System.IO.Compression.ZipFile.CreateFromDirectory(srcDir, zipPath);
        try
        {
            Create(Format.Zip).Decompress(zipPath, destDir, Encoding.UTF8);
            Assert.Equal("你好世界", File.ReadAllText(Path.Combine(destDir, "unicode.txt"), Encoding.UTF8));
        }
        finally { Cleanup(srcDir, zipPath, destDir); }
    }

    [Fact]
    public void Compress_IncludeRootDirectoryTrue_NestsEntriesUnderDirectoryName()
    {
        var (srcDir, zipPath, destDir) = CreateTempPaths(".zip");
        Directory.CreateDirectory(srcDir);
        File.WriteAllText(Path.Combine(srcDir, "file.txt"), "content");
        try
        {
            Create(Format.Zip).Compress(srcDir, zipPath, true, Encoding.UTF8);
            Create(Format.Zip).Decompress(zipPath, destDir, Encoding.UTF8);
            Assert.True(Directory.Exists(Path.Combine(destDir, Path.GetFileName(srcDir))));
        }
        finally { Cleanup(srcDir, zipPath, destDir); }
    }

    // ────────────────────────── Multi-format roundtrips ──────────────────────────

    /// <summary>Container formats — accept directory sources (multi-entry archives).</summary>
    public static TheoryData<Format> ContainerRoundTripFormats => new()
    {
        Format.Zip, Format.Tar, Format.TarGz, Format.TarBz2, Format.SevenZip, Format.Cpio
    };

    /// <summary>Single-entry codec formats — accept single-file sources only.</summary>
    public static TheoryData<Format> SingleFileRoundTripFormats => new()
    {
        Format.GZip, Format.BZip2, Format.Xz, Format.Zstd, Format.Lz4, Format.Brotli
    };

    [Theory]
    [MemberData(nameof(ContainerRoundTripFormats))]
    public void CompressDecompress_RoundTrip_RestoresContent(Format format)
    {
        var (srcDir, archivePath, destDir) = CreateTempPaths(format.ToExtension());
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(Path.Combine(srcDir, "sub"));
        File.WriteAllText(Path.Combine(srcDir, "hello.txt"), $"payload:{format}");
        File.WriteAllText(Path.Combine(srcDir, "sub", "nested.txt"), "nested");
        try
        {
            Create(format).Compress(srcDir, archivePath, false, Encoding.UTF8);
            Assert.True(File.Exists(archivePath), $"archive was not created: {archivePath}");

            Create(format).Decompress(archivePath, destDir, Encoding.UTF8);
            Assert.True(File.Exists(Path.Combine(destDir, "hello.txt")), "root file missing after extraction");
            Assert.Equal($"payload:{format}", File.ReadAllText(Path.Combine(destDir, "hello.txt")));
            Assert.True(File.Exists(Path.Combine(destDir, "sub", "nested.txt")), "nested file missing after extraction");
        }
        finally { Cleanup(srcDir, archivePath, destDir); }
    }

    [Theory]
    [MemberData(nameof(SingleFileRoundTripFormats))]
    public void CompressDecompress_SingleFileFormat_RestoresContent(Format format)
    {
        // Single-entry codec formats (gz/bz2/xz/zst/lz4/br) store exactly one entry.
        var (srcDir, archivePath, destDir) = CreateTempPaths(format.ToExtension());
        Directory.CreateDirectory(srcDir);
        var sourceFile = Path.Combine(srcDir, $"payload{format.ToExtension()}");
        File.WriteAllText(sourceFile, $"payload:{format}");
        try
        {
            Create(format).Compress(sourceFile, archivePath, false, Encoding.UTF8);
            Assert.True(File.Exists(archivePath), $"archive was not created: {archivePath}");

            Create(format).Decompress(archivePath, destDir, Encoding.UTF8);
            var extracted = Directory.EnumerateFiles(destDir, "*", SearchOption.AllDirectories).ToList();
            Assert.True(extracted.Count >= 1, "no file extracted");
            Assert.Contains($"payload:{format}", extracted.Select(File.ReadAllText));
        }
        finally { Cleanup(srcDir, archivePath, destDir); }
    }

    [Theory]
    [MemberData(nameof(SingleFileRoundTripFormats))]
    public void Compress_SingleFileFormat_DirectorySource_ThrowsNotSupported(Format format)
    {
        var (srcDir, archivePath, _) = CreateTempPaths(format.ToExtension());
        Directory.CreateDirectory(srcDir);
        File.WriteAllText(Path.Combine(srcDir, "a.txt"), "a");
        File.WriteAllText(Path.Combine(srcDir, "b.txt"), "b");
        try
        {
            Assert.Throws<NotSupportedException>(() =>
                Create(format).Compress(srcDir, archivePath, false, Encoding.UTF8));
        }
        finally { Cleanup(srcDir, archivePath); }
    }

    // ────────────────────────── Password support ──────────────────────────

    [Fact]
    public void Zip_PasswordRoundTrip_RestoresContent()
    {
        var (srcDir, zipPath, destDir) = CreateTempPaths(".zip");
        Directory.CreateDirectory(srcDir);
        File.WriteAllText(Path.Combine(srcDir, "secret.txt"), "encrypted payload");
        try
        {
            Create(Format.Zip).Compress(srcDir, zipPath, false, Encoding.UTF8, "p@ssw0rd-密码");
            Assert.True(File.Exists(zipPath));

            Create(Format.Zip).Decompress(zipPath, destDir, Encoding.UTF8, "p@ssw0rd-密码");
            Assert.Equal("encrypted payload", File.ReadAllText(Path.Combine(destDir, "secret.txt")));
        }
        finally { Cleanup(srcDir, zipPath, destDir); }
    }

    [Fact]
    public void Zip_WrongPassword_Throws()
    {
        var (srcDir, zipPath, destDir) = CreateTempPaths(".zip");
        Directory.CreateDirectory(srcDir);
        File.WriteAllText(Path.Combine(srcDir, "secret.txt"), "encrypted payload");
        try
        {
            Create(Format.Zip).Compress(srcDir, zipPath, false, Encoding.UTF8, "correct-password");
            Assert.ThrowsAny<Exception>(() =>
                Create(Format.Zip).Decompress(zipPath, destDir, Encoding.UTF8, "wrong-password"));
        }
        finally { Cleanup(srcDir, zipPath, destDir); }
    }

    [Fact]
    public void Zip_EncryptedWithoutPassword_Throws()
    {
        var (srcDir, zipPath, destDir) = CreateTempPaths(".zip");
        Directory.CreateDirectory(srcDir);
        File.WriteAllText(Path.Combine(srcDir, "secret.txt"), "encrypted payload");
        try
        {
            Create(Format.Zip).Compress(srcDir, zipPath, false, Encoding.UTF8, "correct-password");
            Assert.ThrowsAny<Exception>(() =>
                Create(Format.Zip).Decompress(zipPath, destDir, Encoding.UTF8));
        }
        finally { Cleanup(srcDir, zipPath, destDir); }
    }

    [Fact]
    public void SevenZip_PasswordRoundTrip_RestoresContent()
    {
        var (srcDir, archivePath, destDir) = CreateTempPaths(".7z");
        Directory.CreateDirectory(srcDir);
        File.WriteAllText(Path.Combine(srcDir, "secret.txt"), "7z encrypted payload");
        try
        {
            Create(Format.SevenZip).Compress(srcDir, archivePath, false, Encoding.UTF8, "7z-password");
            Assert.True(File.Exists(archivePath));

            Create(Format.SevenZip).Decompress(archivePath, destDir, Encoding.UTF8, "7z-password");
            Assert.Equal("7z encrypted payload", File.ReadAllText(Path.Combine(destDir, "secret.txt")));
        }
        finally { Cleanup(srcDir, archivePath, destDir); }
    }

    [Fact]
    public void Tar_Password_IsIgnoredAndExtractionSucceeds()
    {
        // 不支持密码的压缩格式可跳过：password supplied on a non-encryptable format is ignored.
        var (srcDir, archivePath, destDir) = CreateTempPaths(".tar");
        Directory.CreateDirectory(srcDir);
        File.WriteAllText(Path.Combine(srcDir, "plain.txt"), "no encryption here");
        try
        {
            Create(Format.Tar).Compress(srcDir, archivePath, false, Encoding.UTF8, "ignored-password");
            Create(Format.Tar).Decompress(archivePath, destDir, Encoding.UTF8, "ignored-password");
            Assert.Equal("no encryption here", File.ReadAllText(Path.Combine(destDir, "plain.txt")));
        }
        finally { Cleanup(srcDir, archivePath, destDir); }
    }

    [Fact]
    public void Rar_Compress_ThrowsNotSupported()
    {
        var srcDir = Path.Combine(Path.GetTempPath(), $"src_{Guid.NewGuid():N}");
        var destPath = Path.Combine(Path.GetTempPath(), $"dest_{Guid.NewGuid():N}.rar");
        Directory.CreateDirectory(srcDir);
        try
        {
            Assert.Throws<NotSupportedException>(() =>
                Create(Format.Rar).Compress(srcDir, destPath, false, Encoding.UTF8, "pw"));
        }
        finally { Cleanup(srcDir, destPath); }
    }

    // ────────────────────────── Zip-slip (path traversal) ──────────────────────────

    [Fact]
    public void Decompress_MaliciousTraversalEntry_DoesNotEscapeDestination()
    {
        var zipPath = Path.Combine(Path.GetTempPath(), $"evil_{Guid.NewGuid():N}.zip");
        var destDir = Path.Combine(Path.GetTempPath(), $"dst_{Guid.NewGuid():N}");
        var parentDir = Path.GetDirectoryName(destDir)!;

        // Craft an archive whose entry path tries to escape the destination directory.
        try
        {
            using (var fs = File.Create(zipPath))
            using (var archive = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("../evil_slip.txt");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("malicious");
            }

            Assert.ThrowsAny<Exception>(() => Create(Format.Zip).Decompress(zipPath, destDir, Encoding.UTF8));
            Assert.False(File.Exists(Path.Combine(parentDir, "evil_slip.txt")), "traversal entry escaped the destination directory");
            Assert.False(File.Exists(Path.Combine(destDir, "evil_slip.txt")));
        }
        finally { Cleanup(null, zipPath, destDir); }
    }

    // ────────────────────────── helpers ──────────────────────────

    private static (string SrcDir, string ArchivePath, string DestDir) CreateTempPaths(string extension)
    {
        var srcDir = Path.Combine(Path.GetTempPath(), $"src_{Guid.NewGuid():N}");
        var archivePath = Path.Combine(Path.GetTempPath(), $"archive_{Guid.NewGuid():N}{extension}");
        var destDir = Path.Combine(Path.GetTempPath(), $"dst_{Guid.NewGuid():N}");
        return (srcDir, archivePath, destDir);
    }

    private static void Cleanup(string? srcDir, string? archivePath, string? destDir = null)
    {
        if (srcDir != null && Directory.Exists(srcDir)) Directory.Delete(srcDir, true);
        if (archivePath != null && File.Exists(archivePath)) File.Delete(archivePath);
        if (destDir != null && Directory.Exists(destDir)) Directory.Delete(destDir, true);
    }
}
