using GeneralUpdate.Core.Pipeline;

namespace DifferentialTest.Pipeline;

/// <summary>
/// End-to-end coverage for the Dirty-phase fixes:
/// same-named files in different subdirectories must receive their own patch,
/// a deletions-only version must still emit the delete manifest, and a delete
/// entry must match by BOTH hash and relative path (same-content copies elsewhere
/// must survive).
/// </summary>
public class DirtyScopingAndDeleteTests : IDisposable
{
    private readonly string _testDir;

    public DirtyScopingAndDeleteTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), $"GU_DirtyScope_{Guid.NewGuid()}");
        Directory.CreateDirectory(_testDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_testDir, true); } catch { /* ignore */ }
    }

    private static void WriteFile(string dir, string relative, string content)
    {
        var path = Path.Combine(dir, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public async Task Dirty_SameNamedFilesInDifferentDirs_EachGetTheirOwnPatch()
    {
        // Arrange: plugins/a/sdk.dll and plugins/b/sdk.dll — same name, different content.
        var src = Path.Combine(_testDir, "src");
        var tgt = Path.Combine(_testDir, "tgt");
        var patch = Path.Combine(_testDir, "patch");
        var app = Path.Combine(_testDir, "app");
        Directory.CreateDirectory(src); Directory.CreateDirectory(tgt); Directory.CreateDirectory(app);

        WriteFile(src, "plugins/a/sdk.dll", "AAA-old-content-aaaaaaaaaaaa");
        WriteFile(src, "plugins/b/sdk.dll", "BBB-old-content-bbbbbbbbbbbb");
        WriteFile(tgt, "plugins/a/sdk.dll", "AAA-new-content-AAAAAAAAAAAA");
        WriteFile(tgt, "plugins/b/sdk.dll", "BBB-new-content-BBBBBBBBBBBB");

        var gen = new DiffPipelineBuilder().WithParallelism(1).Build();
        await gen.CleanAsync(src, tgt, patch);

        Assert.True(File.Exists(Path.Combine(patch, "plugins", "a", "sdk.dll.patch")));
        Assert.True(File.Exists(Path.Combine(patch, "plugins", "b", "sdk.dll.patch")));

        // The installed app starts from the OLD tree.
        WriteFile(app, "plugins/a/sdk.dll", "AAA-old-content-aaaaaaaaaaaa");
        WriteFile(app, "plugins/b/sdk.dll", "BBB-old-content-bbbbbbbbbbbb");

        var apply = new DiffPipelineBuilder().WithParallelism(1).Build();
        await apply.DirtyAsync(app, patch);

        // Assert each file received exactly its own update — no cross-directory mismatch.
        Assert.Equal("AAA-new-content-AAAAAAAAAAAA", File.ReadAllText(Path.Combine(app, "plugins", "a", "sdk.dll")));
        Assert.Equal("BBB-new-content-BBBBBBBBBBBB", File.ReadAllText(Path.Combine(app, "plugins", "b", "sdk.dll")));
    }

    [Fact]
    public async Task Clean_DeletionsOnlyVersion_StillWritesDeleteManifest()
    {
        var src = Path.Combine(_testDir, "d_src");
        var tgt = Path.Combine(_testDir, "d_tgt");
        var patch = Path.Combine(_testDir, "d_patch");
        Directory.CreateDirectory(src); Directory.CreateDirectory(tgt);

        File.WriteAllText(Path.Combine(src, "keep.txt"), "unchanged");
        File.WriteAllText(Path.Combine(tgt, "keep.txt"), "unchanged");
        File.WriteAllText(Path.Combine(src, "obsolete.txt"), "going away");

        var pipeline = new DiffPipelineBuilder().Build();
        await pipeline.CleanAsync(src, tgt, patch);

        Assert.True(File.Exists(Path.Combine(patch, "generalupdate.delete.json")));
    }

    [Fact]
    public async Task Dirty_DeleteManifest_RemovesOnlyTheExactPathNotSameContentCopies()
    {
        var patch = Path.Combine(_testDir, "del_patch");
        var app = Path.Combine(_testDir, "del_app");
        Directory.CreateDirectory(patch); Directory.CreateDirectory(app);

        // Two identical-content files; only plugins/a/old.dll is deleted in the new version.
        const string content = "same-bytes-hash-will-match";
        WriteFile(app, "plugins/a/old.dll", content);
        WriteFile(app, "plugins/b/old.dll", content);

        // Manifest built the way CleanAsync would: RelativePath is URI-encoded.
        var relative = Uri.EscapeDataString("plugins/a/old.dll").Replace("%2F", "/");
        var hash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content)))
            .ToLowerInvariant();
        var manifest = $"[{{\"Id\":1,\"Path\":\"x\",\"Name\":\"old.dll\",\"Hash\":\"{hash}\",\"FullName\":\"x\",\"RelativePath\":\"{relative}\"}}]";
        File.WriteAllText(Path.Combine(patch, "generalupdate.delete.json"), manifest);

        var pipeline = new DiffPipelineBuilder().Build();
        await pipeline.DirtyAsync(app, patch);

        Assert.False(File.Exists(Path.Combine(app, "plugins", "a", "old.dll")), "the exact deleted path must be removed");
        Assert.True(File.Exists(Path.Combine(app, "plugins", "b", "old.dll")), "an unrelated same-content copy must survive");
    }

    [Fact]
    public async Task Dirty_FailedPatch_ThrowsInsteadOfReportingSuccess()
    {
        var src = Path.Combine(_testDir, "f_src");
        var tgt = Path.Combine(_testDir, "f_tgt");
        var patch = Path.Combine(_testDir, "f_patch");
        var app = Path.Combine(_testDir, "f_app");
        Directory.CreateDirectory(src); Directory.CreateDirectory(tgt); Directory.CreateDirectory(app);

        var oldContent = new string('o', 4096);
        var drifted = oldContent.ToCharArray(); drifted[20] = 'x';
        var newContent = new string('n', 4200);

        File.WriteAllText(Path.Combine(src, "app.bin"), oldContent);
        File.WriteAllText(Path.Combine(tgt, "app.bin"), newContent);
        File.WriteAllText(Path.Combine(app, "app.bin"), new string(drifted)); // base mismatch

        var gen = new DiffPipelineBuilder().Build();
        await gen.CleanAsync(src, tgt, patch);

        // No full-file fallback: the apply must now surface the failure rather than
        // silently leaving the old file while reporting success.
        var apply = new DiffPipelineBuilder().Build();
        await Assert.ThrowsAsync<AggregateException>(() => apply.DirtyAsync(app, patch));
        Assert.Equal(new string(drifted), File.ReadAllText(Path.Combine(app, "app.bin")));
    }
}
