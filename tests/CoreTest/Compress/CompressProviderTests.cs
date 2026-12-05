using System.Text;
using GeneralUpdate.Core.Compress;
using GeneralUpdate.Core.Configuration;

namespace CoreTest.Compress;

public class CompressProviderTests
{
    [Fact]
    public void Compress_ZipFormat_CreatesArchive()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"compress_test_{Guid.NewGuid():N}");
        var destZip = Path.Combine(Path.GetTempPath(), $"result_{Guid.NewGuid():N}.zip");
        Directory.CreateDirectory(tempDir);
        File.WriteAllText(Path.Combine(tempDir, "test.txt"), "hello");
        try
        {
            var ex = Record.Exception(() =>
                CompressProvider.Compress(Format.Zip, tempDir, destZip, false, Encoding.UTF8));
            Assert.Null(ex);
            Assert.True(File.Exists(destZip));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            if (File.Exists(destZip)) File.Delete(destZip);
        }
    }

    [Fact]
    public void Compress_UnknownFormat_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() =>
            CompressProvider.Compress((Format)99, "source", "dest", false, Encoding.UTF8));
    }

    [Fact]
    public void Compress_RarFormat_ThrowsNotSupportedException()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"compress_rar_{Guid.NewGuid():N}");
        var destPath = Path.Combine(Path.GetTempPath(), $"result_{Guid.NewGuid():N}.rar");
        Directory.CreateDirectory(tempDir);
        try
        {
            Assert.Throws<NotSupportedException>(() =>
                CompressProvider.Compress(Format.Rar, tempDir, destPath, false, Encoding.UTF8));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            if (File.Exists(destPath)) File.Delete(destPath);
        }
    }

    [Fact]
    public void Decompress_ZipFormat_ExtractsContent()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"decompress_src_{Guid.NewGuid():N}");
        var zipPath = Path.Combine(Path.GetTempPath(), $"test_{Guid.NewGuid():N}.zip");
        var destDir = Path.Combine(Path.GetTempPath(), $"decompress_dst_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        File.WriteAllText(Path.Combine(tempDir, "test.txt"), "hello world");
        try
        {
            System.IO.Compression.ZipFile.CreateFromDirectory(tempDir, zipPath);
            var ex = Record.Exception(() =>
                CompressProvider.Decompress(Format.Zip, zipPath, destDir, Encoding.UTF8));
            Assert.Null(ex);
            Assert.True(File.Exists(Path.Combine(destDir, "test.txt")));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            if (File.Exists(zipPath)) File.Delete(zipPath);
            if (Directory.Exists(destDir)) Directory.Delete(destDir, true);
        }
    }

    [Fact]
    public void Decompress_UnknownFormat_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() =>
            CompressProvider.Decompress((Format)99, "source", "dest", Encoding.UTF8));
    }

    [Fact]
    public void CompressDecompress_PasswordOverload_ZipRoundTrip()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"pwd_src_{Guid.NewGuid():N}");
        var zipPath = Path.Combine(Path.GetTempPath(), $"pwd_{Guid.NewGuid():N}.zip");
        var destDir = Path.Combine(Path.GetTempPath(), $"pwd_dst_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        File.WriteAllText(Path.Combine(tempDir, "secret.txt"), "provider password roundtrip");
        try
        {
            CompressProvider.Compress(Format.Zip, tempDir, zipPath, false, Encoding.UTF8, "provider-pw");
            Assert.True(File.Exists(zipPath));

            CompressProvider.Decompress(Format.Zip, zipPath, destDir, Encoding.UTF8, "provider-pw");
            Assert.Equal("provider password roundtrip", File.ReadAllText(Path.Combine(destDir, "secret.txt")));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            if (File.Exists(zipPath)) File.Delete(zipPath);
            if (Directory.Exists(destDir)) Directory.Delete(destDir, true);
        }
    }

    [Fact]
    public void CompressDecompress_TarGz_RoundTrip()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"tgz_src_{Guid.NewGuid():N}");
        var archivePath = Path.Combine(Path.GetTempPath(), $"tgz_{Guid.NewGuid():N}.tar.gz");
        var destDir = Path.Combine(Path.GetTempPath(), $"tgz_dst_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        File.WriteAllText(Path.Combine(tempDir, "file.txt"), "tar.gz content");
        try
        {
            CompressProvider.Compress(Format.TarGz, tempDir, archivePath, false, Encoding.UTF8);
            Assert.True(File.Exists(archivePath));

            CompressProvider.Decompress(Format.TarGz, archivePath, destDir, Encoding.UTF8);
            Assert.Equal("tar.gz content", File.ReadAllText(Path.Combine(destDir, "file.txt")));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            if (File.Exists(archivePath)) File.Delete(archivePath);
            if (Directory.Exists(destDir)) Directory.Delete(destDir, true);
        }
    }
}
