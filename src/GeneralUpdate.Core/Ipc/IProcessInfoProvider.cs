using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GeneralUpdate.Core.Configuration;
using GeneralUpdate.Core.JsonContext;

namespace GeneralUpdate.Core.Ipc;

/// <summary>
/// Contract for providers that pass a <see cref="ProcessContract"/> between cooperating processes.
/// </summary>
public interface IProcessContractProvider
{
    /// <summary>Sends the process contract to the upgrade process.</summary>
    Task SendAsync(ProcessContract info, CancellationToken token = default);

    /// <summary>Reads the process contract, or null when none is available.</summary>
    Task<ProcessContract?> ReceiveAsync(CancellationToken token = default);
}

/// <summary>
/// IPC provider for Client-to-Upgrade process communication.
/// AES-encrypted temp files in a per-installation scoped directory, auto-deleted after read.
/// </summary>
public class EncryptedFileProcessContractProvider : IProcessContractProvider
{
    private const string FileName = "process_info.enc";

    private static readonly byte[] Key = System.Security.Cryptography.SHA256.Create()
        .ComputeHash(Encoding.UTF8.GetBytes("GeneralUpdate.ProcessContract.IPC.v1"));
    private static readonly byte[] IV = new byte[16] { 0x47, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

    private readonly string? _filePath;

    /// <summary>
    /// Creates a provider bound to a literal IPC directory (tests/special hosts)
    /// or, with no argument, a receiver that discovers the scoped path at read time.
    /// Senders should use <see cref="CreateForInstall"/> to bind to an installation.
    /// </summary>
    /// <param name="basePath">Literal IPC directory; when null the path is discovered on receive.</param>
    public EncryptedFileProcessContractProvider(string? basePath = null)
    {
        _filePath = string.IsNullOrWhiteSpace(basePath) ? null : Path.Combine(basePath, FileName);
    }

    private EncryptedFileProcessContractProvider(string? basePath, bool scoped)
        => _filePath = Path.Combine(basePath!, FileName);

    /// <summary>
    /// Creates a sender provider whose contract file lives in the per-installation
    /// scope derived from <paramref name="installPath"/>, so concurrent updates of
    /// different products/copies on one machine cannot overwrite each other.
    /// </summary>
    public static EncryptedFileProcessContractProvider CreateForInstall(string installPath)
        => new(IpcScope.ForInstall(installPath), scoped: true);

    /// <summary>
    /// Resolves the contract file: the scoped location for the current
    /// installation, with a one-time fallback to the legacy machine-wide path.
    /// </summary>
    public static string GetDefaultFilePath()
    {
        var scoped = Path.Combine(IpcScope.DiscoverForCurrentProcess(), FileName);
        if (File.Exists(scoped)) return scoped;

        var legacy = Path.Combine(IpcScope.LegacyDirectory, FileName);
        if (File.Exists(legacy)) return legacy;

        return scoped;
    }

    /// <summary>
    /// Returns the contract file path inside a literal IPC directory.
    /// Kept for callers/tests that manage the directory explicitly.
    /// </summary>
    public static string GetDefaultFilePath(string directory)
        => Path.Combine(directory, FileName);

    public Task SendAsync(ProcessContract info, CancellationToken token = default)
    {
        Send(info);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Encrypt and write the ProcessContract to the scoped IPC file.
    /// Overwrites any existing file.
    /// </summary>
    /// <remarks>
    /// <para>The write is atomic (temp file + replace), so a receiver that starts
    /// early cannot observe a partial ciphertext.</para>
    /// </remarks>
    public void Send(ProcessContract info)
    {
        var json = JsonSerializer.Serialize(info, ProcessContractJsonContext.Default.ProcessContract);
        var plainBytes = Encoding.UTF8.GetBytes(json);
        IpcEncryption.EncryptToFile(plainBytes, _filePath, Key, IV);
    }

    /// <summary>
    /// Read and decrypt the ProcessContract.
    /// Returns null if no scoped (or legacy) file is found, if it is unreadable,
    /// or if decryption fails — in every case the file survives failure so the
    /// upgrade process can be retried.
    /// </summary>
    public ProcessContract? Receive()
    {
        var path = _filePath ?? GetDefaultFilePath();
        ProcessContract? processInfo = null;
        var plain = IpcEncryption.DecryptFromFile(path, Key, IV);
        if (plain == null) return null;
        var json = Encoding.UTF8.GetString(plain);
        return JsonSerializer.Deserialize(json, ProcessContractJsonContext.Default.ProcessContract);
    }

    public Task<ProcessContract?> ReceiveAsync(CancellationToken token = default)
        => Task.FromResult(Receive());
}
