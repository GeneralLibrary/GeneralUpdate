using System.Security.Cryptography;
using CoreTest.Shared;
using GeneralUpdate.Core.Pipeline;

namespace CoreTest.Pipeline;

/// <summary>
///     Boundary behavior of <see cref="HashMiddleware"/> that the basic tests do not
///     cover: the documented skip-when-no-hash rule (an OSS record without a Hash must
///     not fail the pipeline) and the hard requirement that the package file exists.
/// </summary>
public class HashMiddlewareBoundaryTests : IDisposable
{
    private readonly TempDirectory _scratch = new("hash-boundary");

    [Fact]
    public async Task Missing_expected_hash_skips_verification_but_still_requires_the_file()
    {
        var middleware = new HashMiddleware();
        var context = new PipelineContext();
        var path = _scratch.Child("pkg.zip");
        ArchiveBuilder.CreateZip(path, ("x.txt", "content"));

        context.Add("ZipFilePath", path);
        context.Add("Hash", "");

        await middleware.InvokeAsync(context); // must not throw — verification is skipped
    }

    [Fact]
    public async Task Missing_expected_hash_and_missing_file_throws_file_not_found()
    {
        var middleware = new HashMiddleware();
        var context = new PipelineContext();
        context.Add("ZipFilePath", _scratch.Child("missing.zip"));
        context.Add<string?>("Hash", null);

        await Assert.ThrowsAsync<FileNotFoundException>(() => middleware.InvokeAsync(context));
    }

    [Fact]
    public async Task Real_sha256_uppercase_hash_passes()
    {
        var middleware = new HashMiddleware();
        var path = _scratch.Child("ok.zip");
        ArchiveBuilder.CreateZip(path, ("x.txt", "content"));
        var context = new PipelineContext();
        context.Add("ZipFilePath", path);
        context.Add("Hash", ArchiveBuilder.Sha256(path));

        await middleware.InvokeAsync(context);
    }

    public void Dispose() => _scratch.Dispose();
}
