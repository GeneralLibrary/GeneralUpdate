using System.Text;
using GeneralUpdate.Core.Compress;
using GeneralUpdate.Core.Pipeline;
using GeneralUpdate.Core.Configuration;
using Xunit;

namespace CoreTest.Pipeline
{
    /// <summary>
    /// Contains test cases for the CompressMiddleware class.
    /// Tests decompression functionality for update packages.
    /// </summary>
    public class CompressMiddlewareTests
    {
        /// <summary>
        /// Tests that InvokeAsync requires necessary context values.
        /// Missing required context keys cause the pipeline to fail.
        /// </summary>
        [Fact]
        public async Task InvokeAsync_WithMissingContextValues_ThrowsException()
        {
            var middleware = new CompressMiddleware();
            var context = new PipelineContext();

            await Assert.ThrowsAsync<Exception>(() => middleware.InvokeAsync(context));
        }

        /// <summary>
        /// Tests that context contains expected keys after setup.
        /// </summary>
        [Fact]
        public void Context_CanStoreAndRetrieveValues()
        {
            // Arrange
            var context = new PipelineContext();
            var format = Format.Zip;
            var sourcePath = "/test/source.zip";
            var patchPath = "/test/patch";
            var encoding = Encoding.UTF8;
            var appPath = "/test/app";
            var patchEnabled = true;

            // Act
            context.Add("Format", format);
            context.Add("ZipFilePath", sourcePath);
            context.Add("PatchPath", patchPath);
            context.Add("Encoding", encoding);
            context.Add("SourcePath", appPath);
            context.Add("PatchEnabled", patchEnabled);

            // Assert
            Assert.Equal(format, context.Get<Format>("Format"));
            Assert.Equal(sourcePath, context.Get<string>("ZipFilePath"));
            Assert.Equal(patchPath, context.Get<string>("PatchPath"));
            Assert.Equal(encoding, context.Get<Encoding>("Encoding"));
            Assert.Equal(appPath, context.Get<string>("SourcePath"));
            Assert.Equal(patchEnabled, context.Get<bool?>("PatchEnabled"));
        }

        /// <summary>
        /// 中间件密码流：加密 zip 包随 "Password" 上下文键解压成功；
        /// 无密码或密码错误时解压失败（Password 键可缺省，向后兼容旧管道）。
        /// </summary>
        [Fact]
        public async Task InvokeAsync_WithPasswordInContext_ExtractsEncryptedPackage()
        {
            var srcDir = Path.Combine(Path.GetTempPath(), $"mw_src_{Guid.NewGuid():N}");
            var zipPath = Path.Combine(Path.GetTempPath(), $"mw_{Guid.NewGuid():N}.zip");
            var patchDir = Path.Combine(Path.GetTempPath(), $"mw_patch_{Guid.NewGuid():N}");
            Directory.CreateDirectory(srcDir);
            File.WriteAllText(Path.Combine(srcDir, "secret.txt"), "middleware password flow");
            try
            {
                CompressProvider.Compress(Format.Zip, srcDir, zipPath, false, Encoding.UTF8, "middleware-pw");

                var context = new PipelineContext();
                context.Add("Format", Format.Zip);
                context.Add("ZipFilePath", zipPath);
                context.Add("PatchPath", patchDir);
                context.Add("Encoding", Encoding.UTF8);
                context.Add("SourcePath", Path.Combine(Path.GetTempPath(), $"mw_app_{Guid.NewGuid():N}"));
                context.Add("PatchEnabled", true);
                context.Add("PackageType", (int)PackageType.Chain);
                context.Add("Password", "middleware-pw");

                var middleware = new CompressMiddleware();
                var ex = await Record.ExceptionAsync(() => middleware.InvokeAsync(context));
                Assert.Null(ex);
                Assert.Equal("middleware password flow", File.ReadAllText(Path.Combine(patchDir, "secret.txt")));
            }
            finally
            {
                if (Directory.Exists(srcDir)) Directory.Delete(srcDir, true);
                if (File.Exists(zipPath)) File.Delete(zipPath);
                if (Directory.Exists(patchDir)) Directory.Delete(patchDir, true);
            }
        }

        [Fact]
        public async Task InvokeAsync_PasswordKeyAbsent_WorksWithUnencryptedPackage()
        {
            var srcDir = Path.Combine(Path.GetTempPath(), $"mw2_src_{Guid.NewGuid():N}");
            var zipPath = Path.Combine(Path.GetTempPath(), $"mw2_{Guid.NewGuid():N}.zip");
            var patchDir = Path.Combine(Path.GetTempPath(), $"mw2_patch_{Guid.NewGuid():N}");
            Directory.CreateDirectory(srcDir);
            File.WriteAllText(Path.Combine(srcDir, "plain.txt"), "no password context key");
            try
            {
                CompressProvider.Compress(Format.Zip, srcDir, zipPath, false, Encoding.UTF8);

                var context = new PipelineContext();
                context.Add("Format", Format.Zip);
                context.Add("ZipFilePath", zipPath);
                context.Add("PatchPath", patchDir);
                context.Add("Encoding", Encoding.UTF8);
                context.Add("SourcePath", Path.Combine(Path.GetTempPath(), $"mw2_app_{Guid.NewGuid():N}"));
                context.Add("PatchEnabled", true);
                context.Add("PackageType", (int)PackageType.Chain);
                // No "Password" key — legacy pipelines must keep working.

                var middleware = new CompressMiddleware();
                var ex = await Record.ExceptionAsync(() => middleware.InvokeAsync(context));
                Assert.Null(ex);
                Assert.True(File.Exists(Path.Combine(patchDir, "plain.txt")));
            }
            finally
            {
                if (Directory.Exists(srcDir)) Directory.Delete(srcDir, true);
                if (File.Exists(zipPath)) File.Delete(zipPath);
                if (Directory.Exists(patchDir)) Directory.Delete(patchDir, true);
            }
        }
    }
}
