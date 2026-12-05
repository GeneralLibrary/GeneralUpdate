using GeneralUpdate.Core.Configuration;

namespace CoreTest.Configuration;

/// <summary>
/// The package file name resolver shared by every stage of an update (download target, hash
/// verification, extraction, cleanup): a name must end up carrying exactly the extension of the
/// format the package is really packaged in, whichever extensions it started with.
/// </summary>
public class ArchiveFileNameTests
{
    [Theory]
    [InlineData("release", Format.Zip, "release.zip")]
    [InlineData("release.zip", Format.Zip, "release.zip")]
    [InlineData("release.tar", Format.Zip, "release.zip")]          // used to download as .zip and verify as .tar.zip
    [InlineData("release.tar.gz", Format.SevenZip, "release.7z")]
    [InlineData("release.ZIP", Format.SevenZip, "release.7z")]
    [InlineData("release.zip.7z", Format.Zip, "release.zip")]        // stacked archive extensions all go
    [InlineData("backup.bak.tar.gz", Format.Zip, "backup.bak.zip")]  // only archive extensions go
    [InlineData("1.0.0.0", Format.TarGz, "1.0.0.0.tar.gz")]
    [InlineData("release ", Format.Zip, "release.zip")]
    [InlineData(".zip", Format.Zip, ".zip")]
    [InlineData(null, Format.Zip, ".zip")]
    [InlineData("", Format.Brotli, ".br")]
    public void NormalizeArchiveFileName_LeavesExactlyTheFormatsExtension(string? name, Format format, string expected)
    {
        Assert.Equal(expected, FormatExtensions.NormalizeArchiveFileName(name, format));
    }
}
