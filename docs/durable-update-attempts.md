# Update attempt journal (durable update attempts)

Every client-side update is tracked in a per-installation journal under
`{InstallPath}/.backups/.attempts/`. The journal is the single source of truth
shared by the application (which prepares the update), the updater process
(which applies it and guards the switch) and a restarted process (which
recovers an interrupted one). There is no opt-in flag: the journal is always
written for main-application updates.

## Lifecycle phases

`UpdateAttemptPhase` advances strictly forward:

| Phase | Meaning |
|-------|---------|
| `Downloading` | Packages are downloading into the attempt's package directory. |
| `Ready` | Packages verified and the pre-update snapshot is bound; waiting for the install trigger. |
| `Installing` | The install was claimed (single flight); the updater owns applying the packages. |
| `Verifying` | Packages applied and the new version is starting; health confirmation pending. |
| `Committed` | The new version confirmed healthy. Terminal — artifacts cleaned up. |
| `RolledBack` | The pre-update snapshot was restored. Terminal — artifacts cleaned up. |
| `Failed` | The attempt aborted (download, verification or apply failure). Terminal. |

Every transition is a compare-and-swap under the cross-process journal lock, so
a second application instance can never double-install or double-rollback.

## Flow

1. **Application (client)** — creates the attempt (`BeginAttempt`,
   `MarkDownloading`), downloads packages into
   `UpdateStateDirectory.PackagesDirectory`, verifies SHA-256 (and the optional
   package signature), applies updater packages in place, takes the backup
   (`ReserveSnapshot` → `Backup` → `BindSnapshot`) and publishes `MarkReady`.
   It then stages the IPC contract and raises the ready notification.
2. **Install decision** — the `UpdateReady` event lets the host install
   immediately (`ClaimInstalling` with its PID, launch the updater, exit) or
   install at process exit (the exit hook claims and launches then).
3. **Updater** — claims the install if it was not claimed yet, waits for the
   launching process to exit, applies the packages, writes the manifest
   version, records the post-install path inventory
   (`PostInstallPathsManifest`) and publishes `MarkVerifying` with the health
   timeout. When it launches the new version it stays alive as its guardian:
   `MarkCommitted` cleans up and reports success; a crash or deadline expiry
   triggers `ClaimRecovery` → snapshot restore → `MarkRolledBack` → failure
   report → relaunch the old version. With `LaunchClientAfterUpdate = false`
   the updater does not guard; the new version confirms on its own.
4. **New version** — calls `GeneralUpdateBootstrap.ConfirmHealthy()` after its
   business readiness checks pass, registers `StartupHealthHooks<T>()` for a
   real self-check, or relies on the automatic confirmation after surviving a
   short grace period (30 s). Rollback restores the snapshot and removes every
   file the new version introduced (post-install inventory minus snapshot
   manifest), writes the failed-version marker so the bad version is not
   reinstalled, and reports the failure.
5. **Startup recovery** — the next launch inspects the active attempt:
   `Downloading` restarts cleanly, `Ready` re-verifies the packages and
   re-raises the notification, `Installing` relaunches the updater (or abandons
   when the contract was already consumed), `Verifying` confirms or rolls back
   depending on the deadline and the running version, and terminal phases clean
   up leftovers.

## Reporting semantics

Success is reported only after the health confirmation, never on file
application. Failure reports (download, verify, apply, rollback) are written to
the per-installation report outbox first (`OutboxUpdateReporter`) and replayed
at startup and before each check cycle.

## Compatibility and limits

- Journal format v3 reads v1 and v2 records; legacy records report
  `UpdateAttemptPhase.NotStarted` and stay pinned like before.
- With `BackupEnabled = false` there is no snapshot, so the journal flow is
  skipped entirely and the flow degrades to the legacy immediate launch; a
  verification failure is reported but nothing can be restored.
- The IPC contract file still carries the version list (one-shot, encrypted);
  the journal carries the phase coordination. An updater started by an older
  application finds no journal record and falls back to the legacy apply path.
- When the updater does not guard the new version (`LaunchClientAfterUpdate =
  false`) and the host never confirms, no success report is sent until the next
  startup finalizes the attempt; failure and rollback reports are unaffected.
- Hashes bind content, not authorization; protect the installation, journal
  and state directories from untrusted local writers as before.
