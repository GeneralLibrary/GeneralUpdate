using GeneralUpdate.Core.Configuration;

namespace CoreTest.Configuration;

/// <summary>
/// Guards the request → context → IPC-contract pipeline for the fields added with the
/// unified update flow: a host-set value must survive both hops, and the diagnostic
/// upload fields must stay gated behind the opt-in switch.
/// </summary>
public class ConfigurationMapperRoundTripTests
{
    private static UpdateRequest BuildRequest() => new()
    {
        UpdateUrl = "https://api.example.com/upgrade",
    };

    [Fact]
    public void Request_to_context_carries_new_fields()
    {
        var request = BuildRequest();
        request.DiagnosticUploadEnabled = true;
        request.DiagnosticUploadUrl = "https://ops.example.com/diag";
        request.DiagnosticUploadHeaders = new Dictionary<string, string> { ["X-Tenant-Id"] = "t1" };
        request.DiagnosticUploadFormFields = new Dictionary<string, string> { ["scope"] = "update" };
        request.StateDirectory = "D:\\state";
        request.PackageSignaturePublicKey = "<RSAKeyValue><Modulus>abc</Modulus></RSAKeyValue>";

        var context = ConfigurationMapper.MapToUpdateContext(request);

        Assert.True(context.DiagnosticUploadEnabled);
        Assert.Equal(request.DiagnosticUploadUrl, context.DiagnosticUploadUrl);
        Assert.Equal(request.DiagnosticUploadHeaders, context.DiagnosticUploadHeaders);
        Assert.Equal(request.DiagnosticUploadFormFields, context.DiagnosticUploadFormFields);
        Assert.Equal(request.StateDirectory, context.StateDirectory);
        Assert.Equal(request.PackageSignaturePublicKey, context.PackageSignaturePublicKey);
    }

    [Fact]
    public void Contract_mapping_gates_diagnostic_fields_behind_opt_in()
    {
        var enabled = ConfigurationMapper.MapToUpdateContext(BuildRequest());
        enabled.DiagnosticUploadEnabled = true;
        enabled.DiagnosticUploadUrl = "https://ops.example.com/diag";
        enabled.DiagnosticUploadHeaders = new Dictionary<string, string> { ["X-Tenant-Id"] = "t1" };
        enabled.DiagnosticUploadFormFields = new Dictionary<string, string> { ["scope"] = "update" };
        enabled.StateDirectory = "D:\\state";

        enabled.ClientVersion = "1.0.0";
        enabled.LastVersion = "2.0.0";
        enabled.Encoding = System.Text.Encoding.UTF8;
        enabled.AppSecretKey = "test-secret";
        enabled.BackupDirectory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mapper-roundtrip-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(enabled.BackupDirectory);
        var contract = ConfigurationMapper.MapToProcessContract(
            enabled, updateVersions: new List<VersionEntry> { new VersionEntry { Name = "a.zip", Hash = "h", Url = "https://x/a.zip", Version = "2.0.0" } }, blackFileFormats: new List<string>(),
            blackFiles: new List<string>(), skipDirectories: new List<string>());
        Assert.Equal(enabled.DiagnosticUploadUrl, contract.DiagnosticUploadUrl);
        Assert.Equal(enabled.DiagnosticUploadHeaders, contract.DiagnosticUploadHeaders);
        Assert.Equal(enabled.DiagnosticUploadFormFields, contract.DiagnosticUploadFormFields);
        Assert.Equal(enabled.StateDirectory, contract.StateDirectory);

        var disabled = ConfigurationMapper.MapToUpdateContext(BuildRequest());
        disabled.DiagnosticUploadEnabled = false;
        disabled.DiagnosticUploadUrl = "https://ops.example.com/diag";
        disabled.DiagnosticUploadHeaders = new Dictionary<string, string> { ["X-Tenant-Id"] = "t1" };
        disabled.DiagnosticUploadFormFields = new Dictionary<string, string> { ["scope"] = "update" };

        disabled.ClientVersion = "1.0.0";
        disabled.LastVersion = "2.0.0";
        disabled.Encoding = System.Text.Encoding.UTF8;
        disabled.AppSecretKey = "test-secret";
        disabled.BackupDirectory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mapper-roundtrip-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(disabled.BackupDirectory);
        var offContract = ConfigurationMapper.MapToProcessContract(
            disabled, updateVersions: new List<VersionEntry> { new VersionEntry { Name = "a.zip", Hash = "h", Url = "https://x/a.zip", Version = "2.0.0" } }, blackFileFormats: new List<string>(),
            blackFiles: new List<string>(), skipDirectories: new List<string>());
        Assert.Null(offContract.DiagnosticUploadUrl);
        Assert.Null(offContract.DiagnosticUploadHeaders);
        Assert.Null(offContract.DiagnosticUploadFormFields);
    }
}
