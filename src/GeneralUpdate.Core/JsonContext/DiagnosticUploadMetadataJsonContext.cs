using System.Text.Json.Serialization;
using GeneralUpdate.Core.Diagnostics;

namespace GeneralUpdate.Core.JsonContext;

/// <summary>Source-generated JSON metadata for persisted diagnostic bundles (AOT-safe).</summary>
[JsonSerializable(typeof(ArtifactUploadMetadata))]
public partial class DiagnosticUploadMetadataJsonContext : JsonSerializerContext;
