# Local release checks for Windows: run before tagging or publishing a release. The Windows tests workflow, started by hand, also runs this.
#   pwsh ./build/release-check.ps1      (or: powershell -ExecutionPolicy Bypass -File build\release-check.ps1)
# Optional: $env:HL7LIB_SQL_CONNECTION = '...' to include the SQL Server integration tests.
$ErrorActionPreference = 'Stop'
Set-Location (Join-Path $PSScriptRoot '..')
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'

function Step($text) { Write-Host "`n==> $text" -ForegroundColor Cyan }
function Run([string[]]$cmd) {
    & $cmd[0] $cmd[1..($cmd.Length - 1)]
    if ($LASTEXITCODE -ne 0) { throw "FAILED: $($cmd -join ' ')" }
}

Step '1/6 Restore exactly what the lock files record (fails if any package changed)'
Run @('dotnet', 'tool', 'restore')
Run @('dotnet', 'restore', 'Hl7Lib.slnx', '--locked-mode')

Step '2/6 Build Release, deterministic, warnings as errors (includes NuGet vulnerability audit)'
Run @('dotnet', 'build', 'Hl7Lib.slnx', '-c', 'Release', '--no-restore', '-p:ContinuousIntegrationBuild=true')

Step '3/6 Check every package, direct and indirect, against known vulnerabilities'
$report = dotnet list Hl7Lib.slnx package --vulnerable --include-transitive | Out-String
Write-Host $report
if ($LASTEXITCODE -ne 0 -or $report -match 'has the following vulnerable packages') { throw 'FAILED: vulnerable packages found.' }

Step '4/6 Run all tests (SQL Server tests run when HL7LIB_SQL_CONNECTION is set)'
Run @('dotnet', 'test', '--solution', 'Hl7Lib.slnx', '-c', 'Release', '--no-build')

Step '5/6 Check no secrets or session details are committed'
$found = git grep -nIiE "(password|pwd)\s*=\s*[^;.`"' ]{6,}|BEGIN (RSA |EC )?PRIVATE KEY|claude\.ai/code/session" -- . ':!README.md' ':!build/*'
if ($LASTEXITCODE -eq 0) { Write-Host $found; throw 'FAILED: possible secret found (see above).' }

Step '6/6 Software bill of materials (CycloneDX)'
New-Item -ItemType Directory -Force -Path artifacts/sbom | Out-Null
Run @('dotnet', 'tool', 'run', 'dotnet-CycloneDX', 'src/Hl7Lib/Hl7Lib.csproj', '-o', 'artifacts/sbom', '-fn', 'Hl7Lib.sbom.json', '-F', 'Json')
Run @('dotnet', 'tool', 'run', 'dotnet-CycloneDX', 'src/Hl7Lib.SqlServer/Hl7Lib.SqlServer.csproj', '-o', 'artifacts/sbom', '-fn', 'Hl7Lib.SqlServer.sbom.json', '-F', 'Json')

Write-Host "`nAll release checks passed. SBOMs are in artifacts/sbom/." -ForegroundColor Green
