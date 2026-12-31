using System.Text.Json;

namespace CoreTest.Shared;

/// <summary>
///     Isolated per-test workspace: one unique temp root holding the installation tree,
///     an IPC root and any packages. Every derived path (IPC scope, state directory,
///     journal) keys off <see cref="InstallPath"/>, so a fresh instance is enough to keep
///     tests — and concurrent test classes — from touching each other's global state.
/// </summary>
public sealed class InstallTree : IDisposable
{
    public string Root { get; }
    public string InstallPath { get; }
    public string IpcDirectory { get; }

    public InstallTree(string name = "install")
    {
        Root = Path.Combine(Path.GetTempPath(), "coretest-tree-" + Guid.NewGuid().ToString("N"));
        InstallPath = Path.Combine(Root, name);
        IpcDirectory = Path.Combine(Root, "GeneralUpdate", "ipc");
        Directory.CreateDirectory(InstallPath);
        Directory.CreateDirectory(IpcDirectory);
    }

    /// <summary>Writes <c>generalupdate.manifest.json</c> from the supplied identity fields.</summary>
    public string WriteManifest(
        string? mainAppName = "App.exe",
        string? clientVersion = "1.0.0",
        string? appType = null,
        string? updateAppName = null,
        string? upgradeClientVersion = null,
        string? productId = null,
        string? updatePath = null)
    {
        var payload = new Dictionary<string, string?>();
        if (mainAppName != null) payload["mainAppName"] = mainAppName;
        if (clientVersion != null) payload["clientVersion"] = clientVersion;
        if (appType != null) payload["appType"] = appType;
        if (updateAppName != null) payload["updateAppName"] = updateAppName;
        if (upgradeClientVersion != null) payload["upgradeClientVersion"] = upgradeClientVersion;
        if (productId != null) payload["productId"] = productId;
        if (updatePath != null) payload["updatePath"] = updatePath;
        return WriteRawManifest(JsonSerializer.Serialize(payload));
    }

    /// <summary>Writes pre-formed manifest text (valid or corrupt, for failure-path tests).</summary>
    public string WriteRawManifest(string json) =>
        Shared.ArchiveBuilder.WriteFile(Path.Combine(InstallPath, "generalupdate.manifest.json"), json);

    /// <summary>Seeds the installation tree with the standard two-file old app.</summary>
    public void SeedApp(string appState = "before-update") =>
        Shared.ArchiveBuilder.CreateInstallTree(InstallPath, appState);

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); }
        catch { /* temp cleanup is best-effort in tests */ }
    }
}

/// <summary>
///     Plain disposable temp directory for tests that need scratch space without the
///     full installation-tree shape.
/// </summary>
public sealed class TempDirectory : IDisposable
{
    public string Path { get; }

    public TempDirectory(string prefix = "coretest-scratch")
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), prefix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Child(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch { /* temp cleanup is best-effort in tests */ }
    }
}

/// <summary>JSON helpers for assertions on request/report payloads.</summary>
public static class TestJson
{
    public static JsonElement Parse(string json) =>
        JsonDocument.Parse(json).RootElement.Clone();
}
