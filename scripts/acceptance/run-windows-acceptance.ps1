#Requires -Version 5.1
<#
.SYNOPSIS
    GeneralUpdate.Drivelution Windows acceptance gate.
    Runs REAL driver-store install/rollback tests on a DISPOSABLE Windows machine (VM/snapshot).

.DESCRIPTION
    Preconditions:
      1. Run from an ELEVATED PowerShell (admin).
      2. Run on a disposable VM / restore-point snapshot — the tests install and delete driver
         packages in the real driver store.
      3. Provide a TEST driver package: a directory whose INF (+ catalog) is test-signed or
         otherwise approved for this machine. Unsigned packages will be rejected by pnputil
         with 0x800B0100. For a self-made package enable test signing first:
           bcdedit /set testsigning on   (then reboot)
         and sign the package with your own catalog (Inf2Cat + Signtool from the WDK).
      4. dotnet SDK available on PATH (tests are built and run with `dotnet test`).

    What it runs:
      - Acceptance_Install_ThenRollback_RoundTrip : fresh install -> installed inventory contains
        the package -> rollback deletes exactly the package recorded in install_state.json.
      - Acceptance_InstalledBackupHook_ExportsStorePackage : second install must back up the
        previously installed package via `pnputil /export-driver` (manifest Source=installed).

    All other Drivelution tests (unit + non-destructive smoke) run as well.

    Exit codes:
      0  the gate was exercised and passed
      1  a test failed, or the gate could not be exercised although -InfPath was given
      2  only the non-destructive tests ran (-InfPath omitted): they passed, but the gate was
         NOT evaluated and is not cleared

.PARAMETER InfPath
    Path to the test package INF (inside its package directory). Optional; when omitted only
    the non-destructive tests run, the destructive ones are reported as skipped, and the script
    exits with code 2.

.EXAMPLE
    .\run-windows-acceptance.ps1 -InfPath C:\testpkg\sample.inf
#>
[CmdletBinding()]
param(
    [string]$InfPath = "",
    [string]$RepoRoot = ""
)

$ErrorActionPreference = "Stop"

# ── Preconditions ─────────────────────────────────────────────────────
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Error "Must run elevated (administrator). Aborting."
    exit 1
}

if ([string]::IsNullOrEmpty($RepoRoot)) {
    $RepoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)  # scripts/acceptance -> repo root
}
$testProject = Join-Path $RepoRoot "tests/DrivelutionTest/DrivelutionTest.csproj"
if (-not (Test-Path $testProject)) {
    Write-Error "Test project not found: $testProject"
    exit 1
}

Write-Host "== Drivelution Windows acceptance gate ==" -ForegroundColor Cyan
Write-Host "Machine    : $env:COMPUTERNAME ($([Environment]::OSVersion.VersionString))"
Write-Host "Elevated   : yes"
Write-Host "Test signing: $((bcdedit /enum '{current}' | Select-String 'testsigning') -join ' ')"
Write-Host ""

# The destructive tests need a package; whether one was given decides what this run can certify.
$destructive = -not [string]::IsNullOrEmpty($InfPath)
if ($destructive) {
    if (-not (Test-Path $InfPath)) { Write-Error "INF not found: $InfPath"; exit 1 }
    $InfPath = (Resolve-Path $InfPath).Path
    if (-not (Test-Path (Join-Path (Split-Path -Parent $InfPath) '*.cat'))) {
        Write-Warning "No .cat file next to the INF — pnputil may reject an unsigned package (0x800B0100)."
    }
    $env:DRIVELUTION_ACCEPTANCE_INF = $InfPath
    Write-Host "Test INF   : $InfPath"
}
else {
    # An INF inherited from the environment would arm the destructive tests, although this
    # branch announces that they skip.
    Remove-Item Env:DRIVELUTION_ACCEPTANCE_INF -ErrorAction SilentlyContinue
    Write-Host "Test INF   : (none) — destructive acceptance tests are reported as skipped"
}

$env:DRIVELUTION_ACCEPTANCE = "1"

# ── Build & run ───────────────────────────────────────────────────────
Push-Location $RepoRoot
$testOutput = @()
$exit = 1
try {
    Write-Host "`n== Building test project ==" -ForegroundColor Cyan
    dotnet build $testProject -f net10.0 -c Release --nologo
    if ($LASTEXITCODE -ne 0) { Write-Error "Build failed"; exit 1 }

    Write-Host "`n== Running acceptance + smoke + unit tests ==" -ForegroundColor Cyan
    $testOutput = @(dotnet test $testProject -f net10.0 -c Release --no-build --nologo `
            --filter "FullyQualifiedName~DrivelutionTest")
    $exit = $LASTEXITCODE
    $testOutput | ForEach-Object { Write-Host $_ }
}
finally {
    Remove-Item Env:DRIVELUTION_ACCEPTANCE -ErrorAction SilentlyContinue
    Remove-Item Env:DRIVELUTION_ACCEPTANCE_INF -ErrorAction SilentlyContinue
    Pop-Location
}

if ($exit -ne 0) {
    Write-Host "`nRESULT: FAILED — do not release." -ForegroundColor Red
    exit $exit
}

# The destructive tests report themselves as skipped when they could not run. A skipped gate
# test is a green run, but not a passed gate.
$skippedGate = @($testOutput | Select-String -Pattern 'Skipped\s+DrivelutionTest\.Acceptance\.')
if ($destructive) {
    if ($skippedGate.Count -gt 0) {
        Write-Host "`nRESULT: NOT CLEARED — the install/rollback acceptance tests were skipped although a test INF was given:" -ForegroundColor Red
        $skippedGate | ForEach-Object { Write-Host "  $($_.Line.Trim())" -ForegroundColor Red }
        Write-Host "Do not release: the acceptance gate was not exercised." -ForegroundColor Red
        exit 1
    }

    Write-Host "`nRESULT: PASSED — Windows install/rollback gate cleared." -ForegroundColor Green
    exit 0
}

Write-Host "`nRESULT: PASSED (non-destructive) — the unit and smoke tests passed, but the install/rollback acceptance gate was NOT evaluated: no -InfPath was given." -ForegroundColor Yellow
Write-Host "Run again with -InfPath on a disposable machine to clear the gate. Exit code 2 means: not cleared." -ForegroundColor Yellow
exit 2
