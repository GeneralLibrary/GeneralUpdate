using GeneralUpdate.Extension.Catalog;
using GeneralUpdate.Extension.Common.Enums;
using GeneralUpdate.Extension.Common.Models;
using GeneralUpdate.Extension.Download;
using Newtonsoft.Json;

namespace ExtensionTest.Catalog;

/// <summary>
/// The catalog's manifest and pointer writes: sanitized names that cannot leave the catalog
/// directory, side-by-side pointers that survive an unrelated concurrent change, and a legacy
/// root manifest that does not outrank the selected version.
/// </summary>
public class ExtensionCatalogPathAndPointerTests : IDisposable
{
    private readonly string _catalogPath = Path.Combine(Path.GetTempPath(), $"ExtCatalogPath_{Guid.NewGuid():N}");

    public ExtensionCatalogPathAndPointerTests() => Directory.CreateDirectory(_catalogPath);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_catalogPath)) Directory.Delete(_catalogPath, true);
        }
        catch { /* best effort */ }
    }

    private ExtensionCatalog CreateSideBySide() => new(_catalogPath, sideBySideVersions: true);

    [Fact]
    public void Save_服务器Version为相对路径组件_写入目录内而不是目录外()
    {
        // Version ".." sanitized like the installation does: the manifest lands in
        // {catalog}/{name}/unknown/, not in {catalog}/manifest.json.
        var catalog = CreateSideBySide();
        catalog.AddOrUpdateInstalledExtension(new ExtensionMetadata { Id = "dotdot", Name = "dotdot", Version = ".." });

        Assert.True(File.Exists(Path.Combine(_catalogPath, "dotdot", "unknown", "manifest.json")));
        Assert.False(File.Exists(Path.Combine(_catalogPath, "manifest.json")));
        Assert.False(Directory.Exists(Path.GetDirectoryName(_catalogPath) + Path.DirectorySeparatorChar + "manifest.json"));
    }

    [Fact]
    public void Save_服务器Name为相对路径组件_目录名被中和()
    {
        // Name ".." must not make SaveCatalog write {catalog}/../manifest.json — nor
        // RemoveInstalledExtension delete the parent directory.
        var catalog = CreateSideBySide();
        catalog.AddOrUpdateInstalledExtension(new ExtensionMetadata { Id = "upup", Name = "..", Version = "1.0.0" });

        var parent = Path.GetDirectoryName(Path.GetFullPath(_catalogPath))!;
        Assert.False(File.Exists(Path.Combine(parent, "manifest.json")));
        Assert.True(Directory.Exists(Path.Combine(_catalogPath, "unknown"))); // the sanitized name

        // The same metadata can be removed again without deleting anything above the catalog.
        var markerInsideParent = Path.Combine(parent, "keep-me.txt");
        File.WriteAllText(markerInsideParent, "still here");
        catalog.RemoveInstalledExtension("upup");
        Assert.True(File.Exists(markerInsideParent));
        Assert.True(Directory.Exists(parent));
        File.Delete(markerInsideParent);
    }

    [Fact]
    public void Active指针指向目录外_读取时被中和()
    {
        // A hostile .active file ("../../outside") must not make the catalog read a manifest
        // outside the extension directory.
        var extensionDir = Path.Combine(_catalogPath, "hostile");
        Directory.CreateDirectory(extensionDir);
        File.WriteAllText(Path.Combine(extensionDir, ".active"), "..\\..\\outside");
        File.WriteAllText(Path.Combine(_catalogPath, "outside-manifest.json"), JsonConvert.SerializeObject(
            new ExtensionMetadata { Id = "outside-should-not-load", Name = "outside" }));

        var catalog = CreateSideBySide();
        catalog.LoadInstalledExtensions();

        Assert.Null(catalog.GetInstalledExtensionById("outside-should-not-load"));
        Assert.Empty(catalog.GetInstalledExtensions());
    }

    [Fact]
    public void SideBySide_改另一个扩展的设置_不会把其它扩展的指针写回旧版本()
    {
        // Two catalogs loaded at v1 (as two host instances would be). Host A installs v2;
        // host B then changes settings of an unrelated extension. Rewriting every entry of the
        // snapshot used to push A's new pointer back to v1; now only the changed extension is
        // written, and the disk keeps A's selection.
        var name = "shared-ext";
        var v1 = Path.Combine(_catalogPath, name, "1.0.0");
        var v2 = Path.Combine(_catalogPath, name, "2.0.0");
        Directory.CreateDirectory(v1);
        Directory.CreateDirectory(v2);
        File.WriteAllText(Path.Combine(v1, "manifest.json"), JsonConvert.SerializeObject(
            new ExtensionMetadata { Id = name, Name = name, Version = "1.0.0" }));
        File.WriteAllText(Path.Combine(v2, "manifest.json"), JsonConvert.SerializeObject(
            new ExtensionMetadata { Id = name, Name = name, Version = "2.0.0" }));
        File.WriteAllText(Path.Combine(_catalogPath, name, ".active"), "1.0.0");

        // Host B loaded the catalog while v1 was active.
        var hostB = CreateSideBySide();
        hostB.LoadInstalledExtensions();

        // Host A selects v2 — through the same catalog API the install path uses.
        var hostA = CreateSideBySide();
        hostA.LoadInstalledExtensions();
        hostA.AddOrUpdateInstalledExtension(new ExtensionMetadata { Id = name, Name = name, Version = "2.0.0" });
        Assert.Equal("2.0.0", File.ReadAllText(Path.Combine(_catalogPath, name, ".active")).Trim());

        // Host B updates settings of an unrelated extension.
        hostB.AddOrUpdateInstalledExtension(new ExtensionMetadata { Id = "unrelated", Name = "unrelated", Version = "3.0.0" });

        // A's selection survives B's write.
        Assert.Equal("2.0.0", File.ReadAllText(Path.Combine(_catalogPath, name, ".active")).Trim());
    }

    [Fact]
    public void SideBySide_旧版根manifest仍在_选中版本优先()
    {
        // An extension installed before side-by-side mode keeps its legacy {name}/manifest.json.
        // Installing a newer version writes {name}/{version}/manifest.json and the pointer —
        // the root manifest must not win on the next load.
        var name = "legacy-ext";
        var extensionDir = Path.Combine(_catalogPath, name);
        Directory.CreateDirectory(extensionDir);
        File.WriteAllText(Path.Combine(extensionDir, "manifest.json"), JsonConvert.SerializeObject(
            new ExtensionMetadata { Id = name, Name = name, Version = "1.0.0" }));

        var catalog = CreateSideBySide();
        catalog.LoadInstalledExtensions();
        Assert.Equal("1.0.0", catalog.GetInstalledExtensionById(name)!.Version);

        // The host installs v2 side-by-side.
        var v2 = Path.Combine(extensionDir, "2.0.0");
        Directory.CreateDirectory(v2);
        File.WriteAllText(Path.Combine(v2, "manifest.json"), JsonConvert.SerializeObject(
            new ExtensionMetadata { Id = name, Name = name, Version = "2.0.0" }));
        File.WriteAllText(Path.Combine(extensionDir, ".active"), "2.0.0");

        catalog.LoadInstalledExtensions();

        Assert.Equal("2.0.0", catalog.GetInstalledExtensionById(name)!.Version);
    }
}
