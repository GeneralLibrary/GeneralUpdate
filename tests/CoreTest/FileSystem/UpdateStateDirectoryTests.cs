using GeneralUpdate.Core.FileSystem;

namespace CoreTest.FileSystem;

public class UpdateStateDirectoryTests
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "state-dir-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void ForInstall_is_stable_and_scoped_per_installation()
    {
        var first = UpdateStateDirectory.ForInstall(_root);
        var second = UpdateStateDirectory.ForInstall(_root);
        Assert.Equal(first, second);

        var other = UpdateStateDirectory.ForInstall(Path.Combine(_root, "other"));
        Assert.NotEqual(first, other);
        Assert.Contains(Path.Combine("GeneralUpdate", string.Empty).TrimEnd(Path.DirectorySeparatorChar),
            first, StringComparison.Ordinal);
    }

    [Fact]
    public void ForInstall_honors_an_explicit_override()
    {
        var root = UpdateStateDirectory.ForInstall(_root, overrideRoot: _root);
        Assert.StartsWith(_root, root, StringComparison.Ordinal);
        Assert.Contains("GeneralUpdate", root, StringComparison.Ordinal);
    }

    [Fact]
    public void PackagesDirectory_is_unique_per_attempt()
    {
        var root = UpdateStateDirectory.ForInstall(_root);
        var first = UpdateStateDirectory.PackagesDirectory(root, Guid.NewGuid());
        var second = UpdateStateDirectory.PackagesDirectory(root, Guid.NewGuid());
        Assert.NotEqual(first, second);
        Assert.Contains(Path.Combine(root, "packages"), first, StringComparison.Ordinal);
        Assert.True(Directory.Exists(first));
    }

    [Fact]
    public void CleanupStalePackages_only_removes_old_directories()
    {
        var root = UpdateStateDirectory.ForInstall(_root);
        var fresh = UpdateStateDirectory.PackagesDirectory(root, Guid.NewGuid());
        var stale = UpdateStateDirectory.PackagesDirectory(root, Guid.NewGuid());
        File.WriteAllText(Path.Combine(fresh, "pkg.zip"), "fresh");
        File.WriteAllText(Path.Combine(stale, "pkg.zip"), "stale");
        Directory.SetLastWriteTimeUtc(stale, DateTime.UtcNow - TimeSpan.FromDays(8));

        UpdateStateDirectory.CleanupStalePackages(root, TimeSpan.FromDays(7));

        Assert.True(Directory.Exists(fresh));
        Assert.False(Directory.Exists(stale));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
