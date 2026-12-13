using GeneralUpdate.Core.FileSystem;

namespace CoreTest.FileSystem;

/// <summary>
/// Covers the hardened backup/restore and directory-skip matching:
/// backups publish via staging (a re-backup never destroys an existing one),
/// Restore overwrites read-only targets, and the exact-name skip rule no longer
/// matches prefixes like "failover".
/// </summary>
public class BackupRestoreHardeningTests
{
    [Fact]
    public void Backup_OverExistingDestination_ReplacesItWithCurrentContent()
    {
        var root = Path.Combine(Path.GetTempPath(), "gu-bak-hardening-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(root, "source");
        var backup = Path.Combine(root, "backup");
        try
        {
            Directory.CreateDirectory(source);

            File.WriteAllText(Path.Combine(source, "a.txt"), "v1");
            StorageManager.Backup(source, backup, new List<string>());
            Assert.Equal("v1", File.ReadAllText(Path.Combine(backup, "a.txt")));

            File.WriteAllText(Path.Combine(source, "a.txt"), "v2");
            File.WriteAllText(Path.Combine(source, "b.txt"), "new");
            StorageManager.Backup(source, backup, new List<string>());

            Assert.Equal("v2", File.ReadAllText(Path.Combine(backup, "a.txt")));
            Assert.Equal("new", File.ReadAllText(Path.Combine(backup, "b.txt")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Restore_OverwritesReadOnlyFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "gu-restore-ro-" + Guid.NewGuid().ToString("N"));
        var backup = Path.Combine(root, "backup");
        var install = Path.Combine(root, "install");
        try
        {
            Directory.CreateDirectory(backup);
            Directory.CreateDirectory(install);
            File.WriteAllText(Path.Combine(backup, "app.dll"), "new-bytes");
            var target = Path.Combine(install, "app.dll");
            File.WriteAllText(target, "old-bytes");
            File.SetAttributes(target, FileAttributes.ReadOnly);

            StorageManager.Restore(backup, install);

            Assert.Equal("new-bytes", File.ReadAllText(target));
        }
        finally
        {
            // Clear read-only so cleanup works.
            foreach (var f in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void DirectorySkipRule_ExactNameDoesNotMatchPrefix_BackupPrefixStillMatches()
    {
        Assert.False(BlackMatcher.MatchesSkipRule("failover", "fail"));
        Assert.False(BlackMatcher.MatchesSkipRule("failure-logs", "fail"));
        Assert.True(BlackMatcher.MatchesSkipRule("fail", "fail"));
        Assert.True(BlackMatcher.MatchesSkipRule("backup-20260101", "backup-"));
        Assert.False(BlackMatcher.MatchesSkipRule("mybackups", "backup-"));
    }
}
