using System.Text;
using GeneralUpdate.Core.Configuration;
using GeneralUpdate.Core.Security;
using GeneralUpdate.Core.Ipc;

namespace CoreTest.Ipc;

/// <summary>
/// Covers the IPC hardening fixes: corrupt ciphertext no longer destroys the
/// contract file, the write is atomic, and per-installation scoping isolates
/// concurrent updates of different products.
/// </summary>
public class IpcHardeningTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gu-ipc-hardening-" + Guid.NewGuid().ToString("N"));

    public IpcHardeningTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* ignore */ }
    }

    private ProcessContract SampleContract() => new(
        "app", _root, "1.0.0", "2.0.0", null,
        Encoding.UTF8, "ZIP", 30, "secret",
        new List<VersionEntry> { new() { Version = "2.0.0", Name = "pkg.zip" } },
        null, _root, null, null, null, AuthScheme.Hmac,
        null, null, null, null,
        new List<string>(), new List<string>(), new List<string>(), null, true);

    [Fact]
    public void DecryptFromFile_CorruptCiphertext_KeepsTheFileForRetry()
    {
        var dir = Path.Combine(_root, "corrupt");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "process_info.enc");
        File.WriteAllBytes(file, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }); // not valid ciphertext

        var provider = new EncryptedFileProcessContractProvider(dir);
        Assert.Null(provider.Receive());
        Assert.True(File.Exists(file), "a failed decrypt must not consume the contract");
    }

    [Fact]
    public void SendReceive_RoundTrip_InLiteralDirectory()
    {
        var dir = Path.Combine(_root, "roundtrip");
        Directory.CreateDirectory(dir);
        var provider = new EncryptedFileProcessContractProvider(dir);
        provider.Send(SampleContract());

        var received = provider.Receive();
        Assert.NotNull(received);
        Assert.Equal("app", received!.AppName);
        Assert.False(File.Exists(Path.Combine(dir, "process_info.enc")), "a successful read consumes the file");
    }

    [Fact]
    public void CreateForInstall_ScopesContractByInstallation()
    {
        var installA = Path.Combine(_root, "apps", "alpha");
        var installB = Path.Combine(_root, "apps", "beta");
        Directory.CreateDirectory(installA);
        Directory.CreateDirectory(installB);

        var senderA = EncryptedFileProcessContractProvider.CreateForInstall(installA);
        senderA.Send(SampleContract());

        var senderB = EncryptedFileProcessContractProvider.CreateForInstall(installB);
        senderB.Send(SampleContract());

        // Two distinct scoped files exist; neither clobbered the other.
        Assert.NotEqual(IpcScope.ForInstall(installA), IpcScope.ForInstall(installB));
        Assert.True(File.Exists(Path.Combine(IpcScope.ForInstall(installA), "process_info.enc")));
        Assert.True(File.Exists(Path.Combine(IpcScope.ForInstall(installB), "process_info.enc")));
    }

    [Fact]
    public void Environments_ScopedMarkers_AreIsolatedPerInstall()
    {
        var installA = Path.Combine(_root, "one");
        var installB = Path.Combine(_root, "two");
        Directory.CreateDirectory(installA);
        Directory.CreateDirectory(installB);

        Environments.SetEnvironmentVariable("UpgradeFail", "1.2.3", installA);
        Environments.SetEnvironmentVariable("UpgradeFail", "9.9.9", installB);

        Assert.Equal("1.2.3", Environments.GetEnvironmentVariable("UpgradeFail", installA));
        Assert.Equal("9.9.9", Environments.GetEnvironmentVariable("UpgradeFail", installB));
    }
}
