using GeneralUpdate.Drivelution.Abstractions;
using GeneralUpdate.Drivelution.Abstractions.Exceptions;
using GeneralUpdate.Drivelution.Linux.Implementation;
using GeneralUpdate.Drivelution.Windows.Implementation;

namespace DrivelutionTest.DriverBackup;

/// <summary>
/// The driver backup of the current platform on a real file system: the package tree is what
/// gets backed up, a backup location that overlaps the package is refused, and the directory a
/// backup is restores to both kinds of target.
/// </summary>
public class DriverBackupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"drivelution_backup_{Guid.NewGuid():N}");
    private readonly IDriverBackup _backup = CreatePlatformBackup();

    /// <summary>The package directory, holding the driver file, its catalog and a subdirectory.</summary>
    private string Package { get; }

    /// <summary>The driver file: an INF on Windows, a kernel module on Linux.</summary>
    private string DriverFile { get; }

    private static string DriverFileName => OperatingSystem.IsWindows() ? "driver.inf" : "driver.ko";

    public DriverBackupTests()
    {
        Package = Path.Combine(_root, "package");
        Directory.CreateDirectory(Path.Combine(Package, "x64"));
        DriverFile = Path.Combine(Package, DriverFileName);
        File.WriteAllText(DriverFile, "driver");
        File.WriteAllText(Path.Combine(Package, OperatingSystem.IsWindows() ? "driver.cat" : "modules.dep"), "catalog");
        File.WriteAllText(Path.Combine(Package, "x64", "helper"), "helper");
    }

    [Fact]
    public async Task BackupAsync_DriverFile_CopiesTheWholePackageTree()
    {
        // A driver file is reinstalled together with everything next to it, subdirectories included.
        var backup = Path.Combine(_root, "backups", "one");

        Assert.True(await _backup.BackupAsync(DriverFile, backup, CancellationToken.None));

        AssertContent(Path.Combine(backup, DriverFileName), "driver");
        AssertContent(Path.Combine(backup, "x64", "helper"), "helper");
        Assert.Equal(3, Directory.GetFiles(backup, "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task BackupAsync_Directory_CopiesTheTree()
    {
        var backup = Path.Combine(_root, "backups", "one");

        Assert.True(await _backup.BackupAsync(Package, backup, CancellationToken.None));

        AssertContent(Path.Combine(backup, "x64", "helper"), "helper");
    }

    [Fact]
    public async Task BackupAsync_BackupInsideThePackage_IsRefusedBeforeAnythingIsCopied()
    {
        // The copy would enumerate its own output and grow until the disk or the path limit gives.
        var backup = Path.Combine(Package, "backups", "one");

        var error = await Assert.ThrowsAsync<DriverBackupException>(() => _backup.BackupAsync(DriverFile, backup));

        Assert.False(error.CanRetry); // a configuration error does not get better by retrying
        Assert.Contains("overlaps the driver package", error.Message);
        Assert.False(Directory.Exists(backup));
        Assert.Equal(3, Directory.GetFiles(Package, "*", SearchOption.AllDirectories).Length);
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("absolute")]
    public async Task BackupAsync_BackupInsideThePackageInAnotherSpelling_IsRefusedToo(string kind)
    {
        // The same location spelled differently: with a "." segment and a trailing separator —
        // and on Windows, in another case.
        var target = Path.Combine(Package, "backups", "one");
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, target);
        if (kind == "relative" && Path.IsPathRooted(relative))
        {
            return; // the working directory and the temp directory are on different drives (CI): no relative spelling exists
        }

        var backup = kind == "relative"
            ? Path.Combine(".", relative)
            : Path.Combine(Path.GetDirectoryName(Package)!, Path.GetFileName(Package), ".", "backups", "one");
        backup += Path.DirectorySeparatorChar;
        if (OperatingSystem.IsWindows())
            backup = backup.ToUpperInvariant();

        var error = await Assert.ThrowsAsync<DriverBackupException>(() => _backup.BackupAsync(DriverFile, backup));

        Assert.False(error.CanRetry);
        Assert.False(Directory.Exists(Path.Combine(Package, "backups")));
    }

    [Fact]
    public async Task BackupAsync_PackageInsideTheBackup_IsRefusedToo()
    {
        // Backing a package up "around" itself would write package files over their own directory.
        var error = await Assert.ThrowsAsync<DriverBackupException>(() => _backup.BackupAsync(DriverFile, _root));

        Assert.False(error.CanRetry);
        Assert.Equal(3, Directory.GetFiles(Package, "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task BackupAsync_MissingSource_FailsWithoutRetry()
    {
        var missing = Path.Combine(Package, "missing" + Path.GetExtension(DriverFile));

        var error = await Assert.ThrowsAsync<DriverBackupException>(
            () => _backup.BackupAsync(missing, Path.Combine(_root, "backups", "one")));

        Assert.False(error.CanRetry);
    }

    [Fact]
    public async Task RestoreAsync_DirectoryBackup_ToTheDriverFile_PutsItsCopyBack()
    {
        var backup = Path.Combine(_root, "backups", "one");
        await _backup.BackupAsync(DriverFile, backup);
        var installed = Path.Combine(_root, "installed", DriverFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
        await File.WriteAllTextAsync(installed, "replaced");

        Assert.True(await _backup.RestoreAsync(backup, installed));

        AssertContent(installed, "driver");
        AssertContent(installed + ".old", "replaced"); // what was there is kept aside
    }

    [Fact]
    public async Task RestoreAsync_FileNotInTheBackup_FailsBeforeTouchingTheTarget()
    {
        var backup = Path.Combine(_root, "backups", "one");
        await _backup.BackupAsync(DriverFile, backup);
        var target = Path.Combine(_root, "installed", "unrelated" + Path.GetExtension(DriverFile));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await File.WriteAllTextAsync(target, "still here");

        await Assert.ThrowsAsync<DriverRollbackException>(() => _backup.RestoreAsync(backup, target));

        AssertContent(target, "still here");
        Assert.False(File.Exists(target + ".old"));
    }

    [Fact]
    public async Task RestoreAsync_DirectoryBackup_ToThePackageDirectory_RestoresTheTree()
    {
        var backup = Path.Combine(_root, "backups", "one");
        await _backup.BackupAsync(DriverFile, backup);
        // As the pipeline leaves it: its metadata next to the driver files.
        await File.WriteAllTextAsync(Path.Combine(backup, "backup_manifest.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(backup, "install_state.json"), "{}");

        // The installed package lost a file, its driver file is damaged and read-only.
        File.Delete(Path.Combine(Package, "x64", "helper"));
        await File.WriteAllTextAsync(DriverFile, "damaged");
        File.SetAttributes(DriverFile, FileAttributes.ReadOnly);

        Assert.True(await _backup.RestoreAsync(backup, Package));

        AssertContent(DriverFile, "driver");
        AssertContent(Path.Combine(Package, "x64", "helper"), "helper");
        Assert.False(File.Exists(Path.Combine(Package, "backup_manifest.json")));
        Assert.False(File.Exists(Path.Combine(Package, "install_state.json")));
        Assert.Equal(3, Directory.GetFiles(Package, "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task RestoreAsync_SingleFileBackup_RestoresTheFile()
    {
        // Backups made by older versions are a lone file.
        var legacy = Path.Combine(_root, "legacy", DriverFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        await File.WriteAllTextAsync(legacy, "previous driver");
        var target = Path.Combine(_root, "installed", DriverFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);

        Assert.True(await _backup.RestoreAsync(legacy, target));

        AssertContent(target, "previous driver");
        Assert.False(File.Exists(target + ".old"));
    }

    [Fact]
    public async Task RestoreAsync_MissingBackup_Fails()
    {
        await Assert.ThrowsAsync<DriverRollbackException>(
            () => _backup.RestoreAsync(Path.Combine(_root, "nowhere"), Path.Combine(_root, "installed", DriverFileName)));
    }

    [Fact]
    public async Task RestoreAsync_InterruptedAfterTheTargetWasMovedAside_LeavesTheTargetAsItWas()
    {
        var backup = Path.Combine(_root, "backups", "one");
        await _backup.BackupAsync(DriverFile, backup);
        var target = Path.Combine(_root, "installed", DriverFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await File.WriteAllTextAsync(target, "the driver in place");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        // The copy gives up only after the target had been moved to ".old".
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _backup.RestoreAsync(backup, target, cancelled.Token));

        AssertContent(target, "the driver in place");
        Assert.False(File.Exists(target + ".old"));
    }

    private static void AssertContent(string path, string expected) => Assert.Equal(expected, File.ReadAllText(path));

    private static IDriverBackup CreatePlatformBackup()
    {
        if (OperatingSystem.IsWindows())
            return new WindowsDriverBackup();
        if (OperatingSystem.IsLinux())
            return new LinuxDriverBackup();

        throw new PlatformNotSupportedException("The driver backup implementations exist for Windows and Linux.");
    }

    public void Dispose()
    {
        try
        {
            // Read-only files would make the recursive delete fail on Windows.
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // best effort
        }
    }
}
