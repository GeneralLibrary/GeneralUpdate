# Diagnostic artifact transport

Core ships two independent diagnostic channels:

1. **Basic update-status reports** (always on): `UpdateReport` entries go through
   the write-ahead reporter to `ReportUrl`.
2. **Full diagnostic bundles** (opt-in via `UpdateRequest.DiagnosticUploadEnabled`):
   on update failures Core collects a schema 3 bundle (OS info, Windows event
   log, failure context, trace excerpt), persists it locally, and uploads it
   when the host configures an endpoint. With the switch off — or the endpoint
   configuration incomplete — only channel 1 is active.

## Schema 3 bundle (kind=update)

`POST {endpoint}` (multipart/form-data). Optional host-supplied identity headers
(e.g. `X-Tenant-Id`) travel via `DiagnosticUploadHeaders`; Core never interprets
their names:

| Field | Meaning |
|---|---|
| `Guid` | Idempotency key (D-format GUID), also the local file name |
| `Kind` | `update` (this contract) — `crash`/`selfcheck` share the endpoint |
| `Schema` | `3` (unified bundle); `2` remains reserved for the archived Bowl crash outbox |
| `Version` | Failed target version |
| `TargetName` | Main application name |
| `ProductId` / `Platform` | Optional filtering identity |
| `RecordId` / `RecordType` | Update-record association (1 = polled, 2 = push); stored only when the server can match the record identity |
| *(host form fields)* | Anything the host added via `DiagnosticUploadFormFields` — e.g. GeneralSpace's `AppKey` |
| `file` | The bundle ZIP (≤ 19 MiB client-side cap) |

ZIP contents (each capped and truncated with a marker):

| Entry | Content |
|---|---|
| `manifest.json` | schema=3, identity, `failure` context, file list |
| `os-info.json` | OS description, OS/process architecture, framework description, CPU count. **No machine name, no user identity** |
| `failure.json` | Phase, failure category, record ids, attempt id, exception type, sanitized message — no URLs, credentials or stacks |
| `event-log.json` | Windows only: Application + System channels, Critical/Error/Warning entries inside the configured window (default 24 h, ≤ 200 entries, ≤ 1 MiB) |
| `trace.log` | Tail excerpt (≤ 512 KiB) of the current process's `generalupdate-trace` log |

Non-Windows platforms omit `event-log.json`; the manifest's `files` array
always reflects what the bundle actually contains.

## Wiring (host side)

The library is server-agnostic: identity semantics (tenant headers, AppKey form
fields, signatures) stay host-side and ride along as generic dictionaries whose
keys Core never interprets. Requests also pass through the global
`HttpClientProvider.ApplyAuthAsync` pipeline (a registered `IHttpAuthProvider`
plus `CustomHeaders`) — the same extension points the status reporter uses.

```csharp
// Non-functional deployment parameters travel with the configuration object (UpdateRequest),
// not through SetOption — the library is server-agnostic and never interprets their keys.
var request = new UpdateRequest
{
    UpdateUrl = updateUrl,
    AppSecretKey = appSecretKey,
    // Full diagnostics: off by default. Enable + configure to switch them on.
    DiagnosticUploadEnabled = true,
    DiagnosticUploadUrl = "https://gateway.example/Fault/UploadArtifact",
    // Server-identity extras — for a GeneralSpace endpoint:
    DiagnosticUploadHeaders = new Dictionary<string, string>
    {
        ["X-Tenant-Id"] = tenantId,
    },
    DiagnosticUploadFormFields = new Dictionary<string, string>
    {
        ["AppKey"] = appKey,
    },
};

var bootstrap = new GeneralUpdateBootstrap()
    .SetConfig(request)
    .SetOption(Option.AppType, AppType.Client);
```

With the switch on:

- update failures (`Download`/`Apply` in the application, `Apply`/rollback
  verification in the updater — the endpoint rides in the IPC contract) build a
  bundle into `{state}/diagnostics/{guid}.zip` plus a `.meta.json` sidecar;
- at startup and before every check cycle the uploader sends pending bundles
  (single-flight, background);
- a confirmed upload (`code=200`, `isSuccess`, matching artifactId) deletes
  both local files; failures keep the **same bytes** for the next attempt.

The transport requires an absolute HTTPS endpoint and a redirect-free client
(Core builds one with `AllowAutoRedirect = false`); server-identity headers and
form fields must come from trusted host configuration. Diagnostic upload is
best-effort: every failure is logged and never affects the update flow.

## GeneralSpace contract

The server stores any ZIP and lists its entries; `FaultArtifactInspector` marks
a bundle parsed when the manifest's `schema` is in its supported set (`2` and
`3`). `kind=update` bundles surface through the same artifact list/detail/
download endpoints; text entries (json/log) get inline previews, binaries
(e.g. dumps) never load their bytes into memory.

## Schema 2 (archived Bowl crash outbox)

`ArtifactUploadClient` still accepts Bowl schema 2 crash artifacts (hosts that
collected them before the Bowl archive). New integrations should use schema 3.
