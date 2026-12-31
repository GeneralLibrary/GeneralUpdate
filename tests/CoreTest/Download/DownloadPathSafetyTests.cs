using GeneralUpdate.Core.Download;

namespace CoreTest.Download;

/// <summary>
///     Defensive validation for server-provided package names. Platform-independent cases
///     run everywhere; the platform character set cases are OS-gated because
///     <see cref="Path.GetInvalidFileNameChars"/> differs between Windows and Unix.
/// </summary>
public class DownloadPathSafetyTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("dir\\package.zip")]
    [InlineData("dir/package.zip")]
    [InlineData("\\package.zip")]
    [InlineData("/package.zip")]
    [InlineData("..\\package.zip")]
    [InlineData("sub\\..\\package.zip")]
    public void Directory_components_and_dot_entries_are_rejected(string? name)
    {
        Assert.False(DownloadPathSafety.IsValidFileName(name));
    }

    [Fact]
    public void Absolute_paths_are_rejected()
    {
        Assert.False(DownloadPathSafety.IsValidFileName("/etc/passwd"));
        Assert.False(DownloadPathSafety.IsValidFileName(@"C:\package.zip"));
    }

    [Fact]
    public void Plain_file_names_are_accepted()
    {
        Assert.True(DownloadPathSafety.IsValidFileName("package.zip"));
        Assert.True(DownloadPathSafety.IsValidFileName("client-2.0.0-full.zip"));
        Assert.True(DownloadPathSafety.IsValidFileName("Manifest#1.tar.gz"));
    }

    [Fact]
    public void Windows_illegal_characters_are_rejected_on_windows()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.False(DownloadPathSafety.IsValidFileName("package<1>.zip"));
        Assert.False(DownloadPathSafety.IsValidFileName("a|b.zip"));
        Assert.False(DownloadPathSafety.IsValidFileName("quote\"d.zip"));
    }

    [Theory]
    [InlineData("dir\\package.zip", "package.zip")]
    [InlineData("dir/package.zip", "package.zip")]
    [InlineData("package.zip", "package.zip")]
    public void Qualified_names_reduce_to_their_final_segment(string name, string expected)
    {
        Assert.Equal(expected, DownloadPathSafety.ToSafeFileName(name));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("dir\\..")]
    public void Unsafe_values_yield_no_safe_name(string? name)
    {
        Assert.Null(DownloadPathSafety.ToSafeFileName(name));
    }

    [Fact]
    public void Traversal_hidden_behind_normalization_cannot_escape()
    {
        // "a/../b" collapses to "b" only as a final segment — the dot entries themselves
        // are rejected as a segment, so no traversal survives ToSafeFileName.
        var safe = DownloadPathSafety.ToSafeFileName("a/../package.zip");
        Assert.True(safe == null || DownloadPathSafety.IsValidFileName(safe));
    }
}
