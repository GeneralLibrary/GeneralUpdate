using GeneralUpdate.Drivelution.Core.Pipeline;
using GeneralUpdate.Drivelution.Abstractions.Configuration;
using GeneralUpdate.Drivelution.Abstractions.Models;
using GeneralUpdate.Drivelution.Abstractions;
using Moq;

namespace DrivelutionTest.Pipeline;

/// <summary>
/// DefaultPipelineSteps 测试
/// 分支覆盖点:
/// - CreateValidateStep: 文件不存在 -> Fail, Hash验证失败 -> Fail, 签名验证失败 -> Fail, 兼容性失败 -> Fail
/// - CreateValidateStep: SkipHashValidation/SkipSignatureValidation 在非调试会话中被忽略（仍然验证 + 记录警告）
/// - CreateValidateStep: 空Hash跳过, TrustedPublishers为空且选项中未配置信任时跳过签名验证; 仅选项中配置信任时仍验证
/// - CreateValidateStep: 所有验证通过 -> Ok
/// - CreateBackupStep: RequireBackup=true执行备份(写manifest), RequireBackup=false跳过
/// - CreateBackupStep: 备份成功 -> Ok 并设置BackupPath, 备份失败 -> Fail
/// - CreateInstallStep: 调用核心安装函数, 成功 -> Ok
/// - CreateVerifyStep: 验证通过 -> Ok, 验证失败默认非阻塞 -> Ok; FailOnVerificationFailure=true -> Fail
/// 触发条件：使用 Mock 的 IDriverValidator 和 IDriverBackup
/// 预期结果：管道步骤正确执行和跳过
/// </summary>
public class DefaultPipelineStepsTests
{
    private static DriverInfo CreateDriver(string filePath = "/test/driver.sys") => new()
    {
        Name = "TestDriver", Version = "1.0.0", FilePath = filePath,
        TargetOS = "Windows", Architecture = "x64",
        Hash = "abc123", HashAlgorithm = "SHA256",
        TrustedPublishers = new List<string> { "Microsoft" }
    };

    private static UpdateStrategy CreateStrategy() => new()
    {
        RequireBackup = true, BackupPath = "/backups",
        SkipHashValidation = false, SkipSignatureValidation = false
    };

    private static PipelineContext CreateContext(DriverInfo? driver = null, UpdateStrategy? strategy = null)
    {
        return new PipelineContext(
            driver ?? CreateDriver(), strategy ?? CreateStrategy(), new UpdateResult());
    }

    [Fact(DisplayName = "CreateValidateStep_文件不存在_返回Fail")]
    public async Task CreateValidateStep_FileNotFound_ReturnsFail()
    {
        var mockValidator = new Mock<IDriverValidator>();
        var context = CreateContext(CreateDriver("/nonexistent/file.sys"));
        var step = DefaultPipelineSteps.CreateValidateStep(mockValidator.Object);
        var result = await step.ExecuteAsync(context, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains("not found", result.ErrorMessage);
    }

    [Fact(DisplayName = "CreateValidateStep_Hash验证失败_返回Fail")]
    public async Task CreateValidateStep_HashValidationFails_ReturnsFail()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            var mockValidator = new Mock<IDriverValidator>();
            mockValidator.Setup(v => v.ValidateIntegrityAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(false);
            var context = CreateContext(CreateDriver(tempFile));
            var step = DefaultPipelineSteps.CreateValidateStep(mockValidator.Object);
            var result = await step.ExecuteAsync(context, CancellationToken.None);
            Assert.False(result.Success);
            Assert.Equal("Driver hash validation failed", result.ErrorMessage);
        }
        finally { if (File.Exists(tempFile)) File.Delete(tempFile); }
    }

    [Fact(DisplayName = "CreateValidateStep_SkipHashValidation_非调试会话仍然验证并警告")]
    public async Task CreateValidateStep_SkipHashValidation_OutsideDebugSession_StillValidates()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            var mockValidator = new Mock<IDriverValidator>();
            mockValidator.Setup(v => v.ValidateIntegrityAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            mockValidator.Setup(v => v.ValidateCompatibilityAsync(It.IsAny<DriverInfo>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            mockValidator.Setup(v => v.ValidateSignatureAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<IEnumerable<string>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var strategy = new UpdateStrategy { SkipHashValidation = true, RequireBackup = true, BackupPath = "/backups" };
            var context = CreateContext(CreateDriver(tempFile), strategy);
            var step = DefaultPipelineSteps.CreateValidateStep(mockValidator.Object);
            var result = await step.ExecuteAsync(context, CancellationToken.None);
            Assert.True(result.Success);
            // Test runners run without an attached debugger: the skip switch must be ignored.
            mockValidator.Verify(v => v.ValidateIntegrityAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
            Assert.Contains(context.Result.StepLogs, l => l.Contains("WARNING") && l.Contains("SkipHashValidation"));
        }
        finally { if (File.Exists(tempFile)) File.Delete(tempFile); }
    }

    [Fact(DisplayName = "CreateValidateStep_Hash为空跳过哈希验证")]
    public async Task CreateValidateStep_EmptyHash_SkipsHashCheck()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            var mockValidator = new Mock<IDriverValidator>();
            mockValidator.Setup(v => v.ValidateCompatibilityAsync(It.IsAny<DriverInfo>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            mockValidator.Setup(v => v.ValidateSignatureAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<IEnumerable<string>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var driver = CreateDriver(tempFile);
            driver.Hash = "";
            var context = CreateContext(driver);
            var step = DefaultPipelineSteps.CreateValidateStep(mockValidator.Object);
            var result = await step.ExecuteAsync(context, CancellationToken.None);
            Assert.True(result.Success);
            mockValidator.Verify(v => v.ValidateIntegrityAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally { if (File.Exists(tempFile)) File.Delete(tempFile); }
    }

    [Fact(DisplayName = "CreateValidateStep_SkipSignatureValidation_非调试会话仍然验证并警告")]
    public async Task CreateValidateStep_SkipSignatureValidation_OutsideDebugSession_StillValidates()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            var mockValidator = new Mock<IDriverValidator>();
            mockValidator.Setup(v => v.ValidateIntegrityAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            mockValidator.Setup(v => v.ValidateCompatibilityAsync(It.IsAny<DriverInfo>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            mockValidator.Setup(v => v.ValidateSignatureAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<IEnumerable<string>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var strategy = new UpdateStrategy { SkipSignatureValidation = true, RequireBackup = true, BackupPath = "/backups" };
            var context = CreateContext(CreateDriver(tempFile), strategy);
            var step = DefaultPipelineSteps.CreateValidateStep(mockValidator.Object);
            var result = await step.ExecuteAsync(context, CancellationToken.None);
            Assert.True(result.Success);
            mockValidator.Verify(v => v.ValidateSignatureAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<IEnumerable<string>?>(), It.IsAny<CancellationToken>()), Times.Once);
            Assert.Contains(context.Result.StepLogs, l => l.Contains("WARNING") && l.Contains("SkipSignatureValidation"));
        }
        finally { if (File.Exists(tempFile)) File.Delete(tempFile); }
    }

    [Fact(DisplayName = "CreateValidateStep_TrustedPublishers为空且未配置其他信任_跳过签名验证")]
    public async Task CreateValidateStep_EmptyTrustedPublishers_SkipsSignatureCheck()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            var mockValidator = new Mock<IDriverValidator>();
            mockValidator.Setup(v => v.ValidateIntegrityAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            mockValidator.Setup(v => v.ValidateCompatibilityAsync(It.IsAny<DriverInfo>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var driver = CreateDriver(tempFile);
            driver.TrustedPublishers.Clear();
            var context = CreateContext(driver);
            var step = DefaultPipelineSteps.CreateValidateStep(mockValidator.Object);
            var result = await step.ExecuteAsync(context, CancellationToken.None);
            Assert.True(result.Success);
            mockValidator.Verify(v => v.ValidateSignatureAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<IEnumerable<string>?>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally { if (File.Exists(tempFile)) File.Delete(tempFile); }
    }

    [Theory(DisplayName = "CreateValidateStep_仅在选项中配置信任_仍按它验证签名")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateValidateStep_TrustConfiguredOnlyInOptions_StillValidatesTheSignature(bool signatureValid)
    {
        // The options hold signer trust of their own — certificate thumbprints on Windows, GPG
        // keys on Linux. A driver that lists no publishers is checked against it: trust that is
        // configured but never consulted would accept every package.
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            return;

        var tempFile = Path.GetTempFileName();
        try
        {
            var mockValidator = new Mock<IDriverValidator>();
            mockValidator.Setup(v => v.ValidateIntegrityAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            mockValidator.Setup(v => v.ValidateSignatureAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<IEnumerable<string>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(signatureValid);
            mockValidator.Setup(v => v.ValidateCompatibilityAsync(It.IsAny<DriverInfo>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var driver = CreateDriver(tempFile);
            driver.TrustedPublishers.Clear();
            var options = new DrivelutionOptions();
            if (OperatingSystem.IsWindows())
                options.TrustedCertificateThumbprints.Add("ABCDEF0123456789ABCDEF0123456789ABCDEF01");
            else
                options.TrustedGpgKeys.Add("0123456789ABCDEF0123456789ABCDEF01234567");
            var context = new PipelineContext(driver, CreateStrategy(), new UpdateResult(), options);
            var step = DefaultPipelineSteps.CreateValidateStep(mockValidator.Object);

            var result = await step.ExecuteAsync(context, CancellationToken.None);

            Assert.Equal(signatureValid, result.Success);
            mockValidator.Verify(v => v.ValidateSignatureAsync(
                tempFile, It.IsAny<IEnumerable<string>>(), It.IsAny<IEnumerable<string>?>(), It.IsAny<CancellationToken>()), Times.Once);
            Assert.Contains(context.Result.StepLogs, l => l.Contains("trust configured in the options"));
        }
        finally { if (File.Exists(tempFile)) File.Delete(tempFile); }
    }

    [Fact(DisplayName = "CreateValidateStep_签名验证失败_返回Fail")]
    public async Task CreateValidateStep_SignatureFails_ReturnsFail()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            var mockValidator = new Mock<IDriverValidator>();
            mockValidator.Setup(v => v.ValidateIntegrityAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            mockValidator.Setup(v => v.ValidateSignatureAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<IEnumerable<string>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
            var context = CreateContext(CreateDriver(tempFile));
            var step = DefaultPipelineSteps.CreateValidateStep(mockValidator.Object);
            var result = await step.ExecuteAsync(context, CancellationToken.None);
            Assert.False(result.Success);
            Assert.Equal("Driver signature validation failed", result.ErrorMessage);
        }
        finally { if (File.Exists(tempFile)) File.Delete(tempFile); }
    }

    [Fact(DisplayName = "CreateValidateStep_兼容性失败_返回Fail")]
    public async Task CreateValidateStep_CompatibilityFails_ReturnsFail()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            var mockValidator = new Mock<IDriverValidator>();
            mockValidator.Setup(v => v.ValidateIntegrityAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            mockValidator.Setup(v => v.ValidateSignatureAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<IEnumerable<string>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            mockValidator.Setup(v => v.ValidateCompatibilityAsync(It.IsAny<DriverInfo>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
            var context = CreateContext(CreateDriver(tempFile));
            var step = DefaultPipelineSteps.CreateValidateStep(mockValidator.Object);
            var result = await step.ExecuteAsync(context, CancellationToken.None);
            Assert.False(result.Success);
            Assert.Contains("not compatible", result.ErrorMessage);
        }
        finally { if (File.Exists(tempFile)) File.Delete(tempFile); }
    }

    [Fact(DisplayName = "CreateValidateStep_全部通过_返回Ok")]
    public async Task CreateValidateStep_AllPass_ReturnsOk()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            var mockValidator = new Mock<IDriverValidator>();
            mockValidator.Setup(v => v.ValidateIntegrityAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            mockValidator.Setup(v => v.ValidateSignatureAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<IEnumerable<string>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            mockValidator.Setup(v => v.ValidateCompatibilityAsync(It.IsAny<DriverInfo>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var context = CreateContext(CreateDriver(tempFile));
            var step = DefaultPipelineSteps.CreateValidateStep(mockValidator.Object);
            var result = await step.ExecuteAsync(context, CancellationToken.None);
            Assert.True(result.Success);
        }
        finally { if (File.Exists(tempFile)) File.Delete(tempFile); }
    }

    [Fact(DisplayName = "CreateBackupStep_RequireBackup为true_执行备份并写manifest")]
    public async Task CreateBackupStep_RequireBackupTrue_RunsBackup()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"drivelution_backup_{Guid.NewGuid():N}");
        try
        {
            var mockBackup = new Mock<IDriverBackup>();
            mockBackup.Setup(b => b.BackupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            var strategy = CreateStrategy();
            strategy.BackupPath = tempRoot;
            var context = CreateContext(strategy: strategy);
            var step = DefaultPipelineSteps.CreateBackupStep(mockBackup.Object);
            Assert.True(step.ShouldExecute(context));
            var result = await step.ExecuteAsync(context, CancellationToken.None);
            Assert.True(result.Success);
            Assert.NotNull(context.Result.BackupPath);
            Assert.True(context.Bag.ContainsKey("BackupPath"));
            // A manifest describing the backup must be written next to it.
            Assert.True(File.Exists(Path.Combine(context.Result.BackupPath!, "backup_manifest.json")));
            Assert.Equal(BackupManifest.SourcePackage, context.Bag["BackupSource"]);
        }
        finally { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); }
    }

    [Fact(DisplayName = "CreateBackupStep_RequireBackup为false_跳过备份")]
    public void CreateBackupStep_RequireBackupFalse_SkipsBackup()
    {
        var mockBackup = new Mock<IDriverBackup>();
        var strategy = new UpdateStrategy { RequireBackup = false, BackupPath = "/backups" };
        var context = CreateContext(strategy: strategy);
        var step = DefaultPipelineSteps.CreateBackupStep(mockBackup.Object);
        Assert.False(step.ShouldExecute(context));
    }

    [Fact(DisplayName = "CreateBackupStep_DryRun_跳过备份")]
    public void CreateBackupStep_DryRun_SkipsBackup()
    {
        var mockBackup = new Mock<IDriverBackup>();
        var strategy = new UpdateStrategy { RequireBackup = true, DryRun = true, BackupPath = "/backups" };
        var context = CreateContext(strategy: strategy);
        var step = DefaultPipelineSteps.CreateBackupStep(mockBackup.Object);
        Assert.False(step.ShouldExecute(context));
    }

    [Fact(DisplayName = "CreateBackupStep_备份失败_返回Fail")]
    public async Task CreateBackupStep_BackupFails_ReturnsFail()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"drivelution_backup_{Guid.NewGuid():N}");
        try
        {
            var mockBackup = new Mock<IDriverBackup>();
            mockBackup.Setup(b => b.BackupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(false);
            var strategy = CreateStrategy();
            strategy.BackupPath = tempRoot;
            var context = CreateContext(strategy: strategy);
            var step = DefaultPipelineSteps.CreateBackupStep(mockBackup.Object);
            var result = await step.ExecuteAsync(context, CancellationToken.None);
            Assert.False(result.Success);
            Assert.Equal("Failed to create driver backup", result.ErrorMessage);
        }
        finally { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); }
    }

    [Fact(DisplayName = "CreateInstallStep_调用InstallCore_返回Ok")]
    public async Task CreateInstallStep_CallsInstallCore_ReturnsOk()
    {
        bool installCalled = false;
        var driver = CreateDriver();
        var context = CreateContext(driver);
        var step = DefaultPipelineSteps.CreateInstallStep((ctx, ct) =>
        {
            installCalled = true;
            Assert.Same(driver, ctx.DriverInfo);
            return Task.CompletedTask;
        });
        var result = await step.ExecuteAsync(context, CancellationToken.None);
        Assert.True(result.Success);
        Assert.True(installCalled);
    }

    [Fact(DisplayName = "CreateInstallStep_DryRun_跳过安装")]
    public void CreateInstallStep_DryRun_SkipsInstall()
    {
        var strategy = new UpdateStrategy { DryRun = true };
        var context = CreateContext(strategy: strategy);
        var step = DefaultPipelineSteps.CreateInstallStep((_, _) => Task.CompletedTask);
        Assert.False(step.ShouldExecute(context));
    }

    [Fact(DisplayName = "CreateVerifyStep_验证成功_返回Ok")]
    public async Task CreateVerifyStep_VerificationSuccess_ReturnsOk()
    {
        var driver = CreateDriver();
        var context = CreateContext(driver);
        var step = DefaultPipelineSteps.CreateVerifyStep((ctx, ct) => Task.FromResult(true));
        var result = await step.ExecuteAsync(context, CancellationToken.None);
        Assert.True(result.Success);
    }

    [Fact(DisplayName = "CreateVerifyStep_验证失败_默认仍返回Ok非阻塞")]
    public async Task CreateVerifyStep_VerificationFails_StillReturnsOk()
    {
        var driver = CreateDriver();
        var context = CreateContext(driver);
        var step = DefaultPipelineSteps.CreateVerifyStep((ctx, ct) => Task.FromResult(false));
        var result = await step.ExecuteAsync(context, CancellationToken.None);
        Assert.True(result.Success);
        Assert.Contains(context.Result.StepLogs, l => l.Contains("WARNING"));
    }

    [Fact(DisplayName = "CreateVerifyStep_验证失败且FailOnVerificationFailure_返回Fail")]
    public async Task CreateVerifyStep_VerificationFails_StrictMode_ReturnsFail()
    {
        var driver = CreateDriver();
        var strategy = CreateStrategy();
        strategy.FailOnVerificationFailure = true;
        var context = CreateContext(driver, strategy);
        var step = DefaultPipelineSteps.CreateVerifyStep((ctx, ct) => Task.FromResult(false));
        var result = await step.ExecuteAsync(context, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains("verification failed", result.ErrorMessage);
    }

    [Fact(DisplayName = "CreatePermissionCheckStep_检查失败且强制终止_返回Fail")]
    public async Task CreatePermissionCheckStep_Fails_ForceTerminate_ReturnsFail()
    {
        var context = CreateContext();
        var step = DefaultPipelineSteps.CreatePermissionCheckStep("CheckPerms", () => "no permission");
        var result = await step.ExecuteAsync(context, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains("no permission", result.ErrorMessage);
    }

    [Fact(DisplayName = "CreatePermissionCheckStep_检查失败但允许继续_返回Ok并警告")]
    public async Task CreatePermissionCheckStep_Fails_ContinueAllowed_ReturnsOkWithWarning()
    {
        var options = new GeneralUpdate.Drivelution.Abstractions.Configuration.DrivelutionOptions
        {
            ForceTerminateOnPermissionFailure = false
        };
        var ctx = new PipelineContext(CreateDriver(), CreateStrategy(), new UpdateResult(), options);
        var step = DefaultPipelineSteps.CreatePermissionCheckStep("CheckPerms", () => "no permission");
        var result = await step.ExecuteAsync(ctx, CancellationToken.None);
        Assert.True(result.Success);
        Assert.Contains(ctx.Result.StepLogs, l => l.Contains("WARNING"));
    }

    [Fact(DisplayName = "CreatePermissionCheckStep_检查通过_返回Ok")]
    public async Task CreatePermissionCheckStep_Passes_ReturnsOk()
    {
        var context = CreateContext();
        var step = DefaultPipelineSteps.CreatePermissionCheckStep("CheckPerms", () => null);
        var result = await step.ExecuteAsync(context, CancellationToken.None);
        Assert.True(result.Success);
    }

    [Fact(DisplayName = "CreateVersionCheckStep_已装版本更新_返回Skip")]
    public async Task CreateVersionCheckStep_InstalledNewerOrEqual_Skips()
    {
        var driver = CreateDriver();
        driver.Version = "1.0.0";
        var context = CreateContext(driver);
        context.Strategy.GetType(); // no-op
        var strategy = new UpdateStrategy { Mode = UpdateMode.Incremental };
        var ctx = new PipelineContext(driver, strategy, context.Result);

        var step = DefaultPipelineSteps.CreateVersionCheckStep(ct => Task.FromResult(new List<InstalledDriverInfo>
        {
            new InstalledDriverInfo { Name = "TestDriver", Version = "2.0.0" }
        }));

        var result = await step.ExecuteAsync(ctx, CancellationToken.None);
        Assert.True(result.Success);
        Assert.True(result.Skipped);
        Assert.Equal("2.0.0", ctx.Result.PreviousVersion);
    }

    [Fact(DisplayName = "CreateVersionCheckStep_新版本更高_继续安装")]
    public async Task CreateVersionCheckStep_NewerVersion_Proceeds()
    {
        var driver = CreateDriver();
        driver.Version = "3.0.0";
        var strategy = new UpdateStrategy { Mode = UpdateMode.Incremental };
        var context = new PipelineContext(driver, strategy, new UpdateResult());

        var step = DefaultPipelineSteps.CreateVersionCheckStep(ct => Task.FromResult(new List<InstalledDriverInfo>
        {
            new InstalledDriverInfo { Name = "TestDriver", Version = "2.0.0" }
        }));

        var result = await step.ExecuteAsync(context, CancellationToken.None);
        Assert.True(result.Success);
        Assert.False(result.Skipped);
    }

    [Fact(DisplayName = "CreateVersionCheckStep_无匹配已装驱动_继续安装")]
    public async Task CreateVersionCheckStep_NoMatch_Proceeds()
    {
        var driver = CreateDriver();
        driver.Version = "1.0.0";
        var strategy = new UpdateStrategy { Mode = UpdateMode.Incremental };
        var context = new PipelineContext(driver, strategy, new UpdateResult());

        var step = DefaultPipelineSteps.CreateVersionCheckStep(ct => Task.FromResult(new List<InstalledDriverInfo>()));

        var result = await step.ExecuteAsync(context, CancellationToken.None);
        Assert.True(result.Success);
        Assert.False(result.Skipped);
    }

    [Fact(DisplayName = "CreateVersionCheckStep_Full模式_不执行")]
    public void CreateVersionCheckStep_FullMode_Skips()
    {
        var context = CreateContext();
        var step = DefaultPipelineSteps.CreateVersionCheckStep(ct => Task.FromResult(new List<InstalledDriverInfo>()));
        Assert.False(step.ShouldExecute(context));
    }

    [Fact(DisplayName = "CreateValidateStep_StepName为Validate")]
    public void CreateValidateStep_StepName_IsValidate()
    {
        var step = DefaultPipelineSteps.CreateValidateStep(new Mock<IDriverValidator>().Object);
        Assert.Equal("Validate", step.StepName);
    }

    [Fact(DisplayName = "CreateBackupStep_StepName为Backup")]
    public void CreateBackupStep_StepName_IsBackup()
    {
        var step = DefaultPipelineSteps.CreateBackupStep(new Mock<IDriverBackup>().Object);
        Assert.Equal("Backup", step.StepName);
    }

    [Fact(DisplayName = "CreateInstallStep_StepName为Install")]
    public void CreateInstallStep_StepName_IsInstall()
    {
        var step = DefaultPipelineSteps.CreateInstallStep((_, _) => Task.CompletedTask);
        Assert.Equal("Install", step.StepName);
    }

    [Fact(DisplayName = "CreateVerifyStep_StepName为Verify")]
    public void CreateVerifyStep_StepName_IsVerify()
    {
        var step = DefaultPipelineSteps.CreateVerifyStep((_, _) => Task.FromResult(true));
        Assert.Equal("Verify", step.StepName);
    }
}
