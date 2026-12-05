using GeneralUpdate.Core.Configuration;

namespace CoreTest.Configuration;

public class FormatTests
{
    [Fact]
    public void ToExtension_AllFormats()
    {
        Assert.Equal(".zip", Format.Zip.ToExtension());
        Assert.Equal(".7z", Format.SevenZip.ToExtension());
        Assert.Equal(".rar", Format.Rar.ToExtension());
        Assert.Equal(".tar", Format.Tar.ToExtension());
        Assert.Equal(".tar.gz", Format.TarGz.ToExtension());
        Assert.Equal(".tar.bz2", Format.TarBz2.ToExtension());
        Assert.Equal(".gz", Format.GZip.ToExtension());
        Assert.Equal(".bz2", Format.BZip2.ToExtension());
        Assert.Equal(".xz", Format.Xz.ToExtension());
        Assert.Equal(".zst", Format.Zstd.ToExtension());
        Assert.Equal(".lz4", Format.Lz4.ToExtension());
        Assert.Equal(".br", Format.Brotli.ToExtension());
        Assert.Equal(".cpio", Format.Cpio.ToExtension());
        Assert.Equal(".iso", Format.Iso.ToExtension());
        Assert.Equal(".cab", Format.Cab.ToExtension());
    }

    [Fact]
    public void ToExtension_UnknownValue_FallsBackToZip()
    {
        Assert.Equal(".zip", ((Format)99).ToExtension());
    }

    [Fact]
    public void ToFormatName_MapsToGeneralZipRegistryNames()
    {
        Assert.Equal("ZIP", Format.Zip.ToFormatName());
        Assert.Equal("7Z", Format.SevenZip.ToFormatName());
        Assert.Equal("RAR", Format.Rar.ToFormatName());
        Assert.Equal("TAR.GZ", Format.TarGz.ToFormatName());
        Assert.Equal("TAR.BZ2", Format.TarBz2.ToFormatName());
        Assert.Equal("BROTLI", Format.Brotli.ToFormatName());
    }

    [Fact]
    public void ToFormatName_AllFormats_ResolveInGeneralZipRegistry()
    {
        foreach (Format format in Enum.GetValues<Format>())
        {
            var info = global::GeneralZip.GeneralZipFormatRegistry.Default.FindByName(format.ToFormatName())?.Info;
            Assert.True(info != null, $"format '{format.ToFormatName()}' is not registered in GeneralZip");
        }
    }

    [Fact]
    public void TryFromExtension_PrimaryExtensions()
    {
        Assert.True(FormatExtensions.TryFromExtension(".zip", out var zip) && zip == Format.Zip);
        Assert.True(FormatExtensions.TryFromExtension(".7z", out var sevenZip) && sevenZip == Format.SevenZip);
        Assert.True(FormatExtensions.TryFromExtension(".rar", out var rar) && rar == Format.Rar);
        Assert.True(FormatExtensions.TryFromExtension(".tar", out var tar) && tar == Format.Tar);
        Assert.True(FormatExtensions.TryFromExtension(".tar.gz", out var tarGz) && tarGz == Format.TarGz);
        Assert.True(FormatExtensions.TryFromExtension(".tar.bz2", out var tarBz2) && tarBz2 == Format.TarBz2);
        Assert.True(FormatExtensions.TryFromExtension(".gz", out var gz) && gz == Format.GZip);
        Assert.True(FormatExtensions.TryFromExtension(".bz2", out var bz2) && bz2 == Format.BZip2);
        Assert.True(FormatExtensions.TryFromExtension(".xz", out var xz) && xz == Format.Xz);
        Assert.True(FormatExtensions.TryFromExtension(".zst", out var zstd) && zstd == Format.Zstd);
        Assert.True(FormatExtensions.TryFromExtension(".lz4", out var lz4) && lz4 == Format.Lz4);
        Assert.True(FormatExtensions.TryFromExtension(".br", out var brotli) && brotli == Format.Brotli);
        Assert.True(FormatExtensions.TryFromExtension(".cpio", out var cpio) && cpio == Format.Cpio);
        Assert.True(FormatExtensions.TryFromExtension(".iso", out var iso) && iso == Format.Iso);
        Assert.True(FormatExtensions.TryFromExtension(".cab", out var cab) && cab == Format.Cab);
    }

    [Fact]
    public void TryFromExtension_Aliases()
    {
        Assert.True(FormatExtensions.TryFromExtension(".tgz", out var tgz) && tgz == Format.TarGz);
        Assert.True(FormatExtensions.TryFromExtension(".tbz2", out var tbz2) && tbz2 == Format.TarBz2);
        Assert.True(FormatExtensions.TryFromExtension(".tbz", out var tbz) && tbz == Format.TarBz2);
        Assert.True(FormatExtensions.TryFromExtension(".gzip", out var gzip) && gzip == Format.GZip);
        Assert.True(FormatExtensions.TryFromExtension(".bzip2", out var bzip2) && bzip2 == Format.BZip2);
        Assert.True(FormatExtensions.TryFromExtension(".zstd", out var zstd) && zstd == Format.Zstd);
    }

    [Fact]
    public void TryFromExtension_CaseAndDotInsensitive()
    {
        Assert.True(FormatExtensions.TryFromExtension("ZIP", out var upper) && upper == Format.Zip);
        Assert.True(FormatExtensions.TryFromExtension("7Z", out var sevenZip) && sevenZip == Format.SevenZip);
        Assert.True(FormatExtensions.TryFromExtension(".TAR.GZ", out var tarGz) && tarGz == Format.TarGz);
    }

    [Fact]
    public void TryFromExtension_CompoundExtensionWinsOverSuffix()
    {
        Assert.True(FormatExtensions.TryFromExtension(".tar.gz", out var tarGz) && tarGz == Format.TarGz);
        Assert.True(FormatExtensions.TryFromExtension(".tar.bz2", out var tarBz2) && tarBz2 == Format.TarBz2);
    }

    [Fact]
    public void TryFromExtension_UnknownOrNull_ReturnsFalse()
    {
        Assert.False(FormatExtensions.TryFromExtension(".exe", out _));
        Assert.False(FormatExtensions.TryFromExtension("", out _));
        Assert.False(FormatExtensions.TryFromExtension(null, out _));
        Assert.False(FormatExtensions.TryFromExtension("   ", out _));
    }

    [Fact]
    public void FromExtension_FallsBackWhenUnknown()
    {
        Assert.Equal(Format.Zip, FormatExtensions.FromExtension(".exe"));
        Assert.Equal(Format.SevenZip, FormatExtensions.FromExtension(".exe", Format.SevenZip));
        Assert.Equal(Format.TarGz, FormatExtensions.FromExtension(".tgz"));
    }
}
