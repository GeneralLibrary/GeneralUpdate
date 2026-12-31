using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GeneralUpdate.Core.Network;

namespace GeneralUpdate.Core.Diagnostics;

/// <summary>Uploads an already prepared, immutable diagnostic ZIP to a diagnostic endpoint.</summary>
/// <remarks>
/// This transport sends host-supplied immutable snapshots. Callers must acquire a
/// coordinated snapshot and retain the same ZIP bytes for every retry.
/// Server-identity semantics stay host-side: the client accepts generic extra headers
/// and extra form fields and never interprets their keys. Requests also flow through
/// the global <see cref="HttpClientProvider.ApplyAuthAsync"/> pipeline (auth provider
/// plus <see cref="HttpClientProvider.ExtraHeaders"/>, the same extension points the
/// status reporter uses).
/// </remarks>
public sealed class ArtifactUploadClient
{
    private const long RequestLimit = 20_971_520;
    private const int ResponseLimit = 64 * 1024;
    private readonly HttpClient _client;
    private readonly Uri _endpoint;
    private readonly IReadOnlyDictionary<string, string>? _extraHeaders;
    private readonly IReadOnlyDictionary<string, string>? _extraFormFields;
    private readonly long _maxZipBytes;

    /// <summary>
    /// Creates an opt-in transport. The host owns the HTTP client, including its
    /// redirect and TLS policies, and supplies any server-identity headers and form
    /// fields itself (e.g. a tenant header or an AppKey form field). The dictionaries
    /// are copied at construction; their keys are never interpreted by this library.
    /// </summary>
    public ArtifactUploadClient(HttpClient client, Uri endpoint,
        IReadOnlyDictionary<string, string>? extraHeaders = null,
        IReadOnlyDictionary<string, string>? extraFormFields = null,
        long maxZipBytes = DiagnosticBundleBuilder.MaxBundleBytes)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
        // HTTPS required for production endpoints; plain HTTP is only allowed for
        // loopback hosts (127.0.0.1/localhost) so local server deployments can
        // still collect diagnostics in development and integration-test setups.
        var loopback = endpoint.IsLoopback;
        if (!endpoint.IsAbsoluteUri || (endpoint.Scheme != Uri.UriSchemeHttps && !loopback) ||
            !string.IsNullOrEmpty(endpoint.UserInfo) || !string.IsNullOrEmpty(endpoint.Fragment))
            throw new ArgumentException("The artifact endpoint must be an absolute HTTPS URI (or loopback HTTP) without credentials or a fragment.", nameof(endpoint));
        _extraHeaders = extraHeaders is { Count: > 0 } ? ToSnapshot(extraHeaders) : null;
        _extraFormFields = extraFormFields is { Count: > 0 } ? ToSnapshot(extraFormFields) : null;
        if (maxZipBytes <= 0 || maxZipBytes > RequestLimit)
            throw new ArgumentOutOfRangeException(nameof(maxZipBytes));
        _maxZipBytes = maxZipBytes;
    }

    /// <summary>
    /// Sends one ZIP. Older servers deduplicate by GUID alone and cannot confirm
    /// that their stored bytes match this request.
    /// </summary>
    /// <param name="artifact">Metadata for the snapshot, supplied by the host.</param>
    /// <param name="zip">ZIP bytes that must remain unchanged while copied and across retries.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<ArtifactUploadResult> UploadAsync(ArtifactUploadMetadata artifact, byte[] zip,
        CancellationToken cancellationToken = default)
    {
        if (artifact == null) throw new ArgumentNullException(nameof(artifact));
        if (zip == null) throw new ArgumentNullException(nameof(zip));
        if (zip.Length == 0 || zip.LongLength > _maxZipBytes)
            throw new ArgumentException("The ZIP is empty or exceeds the configured size limit.", nameof(zip));
        var guid = artifact.Guid;
        var kind = artifact.Kind;
        var schema = artifact.Schema;
        if (!Guid.TryParseExact(guid, "D", out _) ||
            !(string.Equals(kind, "crash", StringComparison.Ordinal) ||
              string.Equals(kind, "update", StringComparison.Ordinal) ||
              string.Equals(kind, "selfcheck", StringComparison.Ordinal)) ||
            (schema != 2 && schema != 3))
            throw new ArgumentException(
                "Only crash/update/selfcheck artifacts with schema 2 or 3 and a canonical GUID are supported.", nameof(artifact));

        var version = RequireText(artifact.Version, nameof(artifact.Version));
        var target = RequireText(artifact.TargetName, nameof(artifact.TargetName));
        var snapshot = (byte[])zip.Clone();
        string hash;
        using (var sha256 = SHA256.Create())
            hash = BitConverter.ToString(sha256.ComputeHash(snapshot)).Replace("-", "").ToLowerInvariant();
        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint);
        using var form = new MultipartFormDataContent();
        request.Content = form;
        AddFormFields(form, artifact, version, target);
        var file = new ByteArrayContent(snapshot);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        form.Add(file, "file", guid + ".zip");

        // Global auth provider + custom headers first (same extension points the status
        // reporter uses), then the client-scoped diagnostic headers. A diagnostic header
        // with the same name replaces the global one (server-issued identity must win,
        // and duplicate names would concatenate on the wire, breaking server-side
        // single-value validation like X-Tenant-Id).
        await HttpClientProvider.ApplyAuthAsync(request, cancellationToken).ConfigureAwait(false);
        if (_extraHeaders != null)
        {
            foreach (var header in _extraHeaders)
            {
                request.Headers.Remove(header.Key);
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        var requestLength = form.Headers.ContentLength;
        if (!requestLength.HasValue || requestLength.Value > RequestLimit)
            throw new InvalidOperationException("The multipart request exceeds the transport limit.");

        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(chunk, 0, chunk.Length, cancellationToken).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + read > ResponseLimit)
                throw new InvalidDataException("The artifact response exceeds the size limit.");
            buffer.Write(chunk, 0, read);
        }

        using var json = JsonDocument.Parse(buffer.ToArray());
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("code", out var code) || code.ValueKind != JsonValueKind.Number ||
            !code.TryGetInt32(out var status) || status != 200 ||
            !root.TryGetProperty("isSuccess", out var success) || success.ValueKind != JsonValueKind.True ||
            !root.TryGetProperty("body", out var body) || body.ValueKind != JsonValueKind.Object ||
            !body.TryGetProperty("artifactId", out var id) || id.ValueKind != JsonValueKind.String ||
            !string.Equals(id.GetString(), guid, StringComparison.OrdinalIgnoreCase) ||
            !body.TryGetProperty("duplicate", out var duplicate) ||
            (duplicate.ValueKind != JsonValueKind.True && duplicate.ValueKind != JsonValueKind.False) ||
            !body.TryGetProperty("parsed", out var parsed) ||
            (parsed.ValueKind != JsonValueKind.True && parsed.ValueKind != JsonValueKind.False))
            throw new InvalidDataException("The diagnostic endpoint did not confirm the artifact upload.");

        var hashVerified = false;
        if (body.TryGetProperty("contentSha256", out var returnedHash))
        {
            if (returnedHash.ValueKind != JsonValueKind.String ||
                !string.Equals(returnedHash.GetString(), hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The diagnostic endpoint returned a different artifact content hash.");
            hashVerified = true;
        }
        else
        {
            // Older servers do not echo contentSha256. The upload itself was accepted
            // (code 200 + isSuccess + artifactId match), so treat it as received —
            // otherwise the bundle would be re-uploaded forever.
            GeneralTracer.Warn("ArtifactUploadClient: server accepted the artifact but did not return contentSha256; accepting without hash confirmation.");
            hashVerified = true;
        }

        return new ArtifactUploadResult(duplicate.GetBoolean(), parsed.GetBoolean(), hashVerified);
    }

    private void AddFormFields(MultipartFormDataContent form, ArtifactUploadMetadata artifact, string version, string target)
    {
        form.Add(new StringContent(artifact.Guid), "Guid");
        form.Add(new StringContent(artifact.Kind), "Kind");
        form.Add(new StringContent(artifact.Schema.ToString(CultureInfo.InvariantCulture)), "Schema");
        form.Add(new StringContent(version), "Version");
        form.Add(new StringContent(target), "TargetName");
        if (!string.IsNullOrWhiteSpace(artifact.ProductId))
            form.Add(new StringContent(artifact.ProductId), "ProductId");
        if (artifact.Platform.HasValue)
            form.Add(new StringContent(artifact.Platform.Value.ToString(CultureInfo.InvariantCulture)), "Platform");
        if (artifact.RecordId.HasValue)
            form.Add(new StringContent(artifact.RecordId.Value.ToString(CultureInfo.InvariantCulture)), "RecordId");
        if (artifact.RecordType.HasValue)
            form.Add(new StringContent(artifact.RecordType.Value.ToString(CultureInfo.InvariantCulture)), "RecordType");
        if (_extraFormFields != null)
        {
            foreach (var field in _extraFormFields)
                form.Add(new StringContent(field.Value), field.Key);
        }
    }

    private static Dictionary<string, string> ToSnapshot(IReadOnlyDictionary<string, string> source)
    {
        var copy = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in source) copy[pair.Key] = pair.Value;
        return copy;
    }

    private static string RequireText(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value) || value!.Length > 256 ||
            value.IndexOf('\r') >= 0 || value.IndexOf('\n') >= 0)
            throw new ArgumentException("The value must be nonempty, at most 256 characters, and contain no line breaks.", name);
        return value;
    }
}

/// <summary>Metadata for a diagnostic snapshot; identity is configured separately.</summary>
public sealed class ArtifactUploadMetadata
{
    public string Guid { get; set; } = string.Empty;

    /// <summary>crash, update or selfcheck.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Client contract version: 2 (Bowl crash outbox) or 3 (unified diagnostic bundle).</summary>
    public int Schema { get; set; }

    public string Version { get; set; } = string.Empty;

    public string TargetName { get; set; } = string.Empty;

    /// <summary>Optional product identity, echoed by the server for filtering.</summary>
    public string? ProductId { get; set; }

    /// <summary>Optional platform code, echoed by the server for filtering.</summary>
    public int? Platform { get; set; }

    /// <summary>Optional update-record association; stored when the server can match the record identity.</summary>
    public int? RecordId { get; set; }

    /// <summary>Record type for <see cref="RecordId"/>: 1 = polled upgrade, 2 = push.</summary>
    public int? RecordType { get; set; }
}

/// <summary>The server's acknowledgment; it does not authorize source deletion.</summary>
public sealed class ArtifactUploadResult
{
    internal ArtifactUploadResult(bool duplicate, bool parsed, bool hashVerified)
    {
        Duplicate = duplicate;
        Parsed = parsed;
        HashVerified = hashVerified;
    }

    public bool Duplicate { get; }
    public bool Parsed { get; }
    /// <summary>Whether the server returned a matching SHA-256 for the ZIP bytes.</summary>
    public bool HashVerified { get; }
    /// <summary>The server confirmed receipt of the artifact (with or without hash echo).</summary>
    public bool Success => true;
}
