#!/usr/bin/env bash
# Local release checks: run before tagging or publishing a release. Nothing here runs on GitHub.
#   ./build/release-check.sh
# Optional: HL7LIB_SQL_CONNECTION=... to include the SQL Server integration tests.
set -euo pipefail
cd "$(dirname "$0")/.."
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

step() { printf '\n==> %s\n' "$1"; }

step "1/6 Restore exactly what the lock files record (fails if any package changed)"
dotnet tool restore
dotnet restore Hl7Lib.slnx --locked-mode

step "2/6 Build Release, deterministic, warnings as errors (includes NuGet vulnerability audit)"
dotnet build Hl7Lib.slnx -c Release --no-restore -p:ContinuousIntegrationBuild=true

step "3/6 Check every package, direct and indirect, against known vulnerabilities"
report=$(dotnet list Hl7Lib.slnx package --vulnerable --include-transitive)
echo "$report"
if echo "$report" | grep -q "has the following vulnerable packages"; then
  echo "FAILED: vulnerable packages found." >&2
  exit 1
fi

step "4/6 Run all tests (SQL Server tests run when HL7LIB_SQL_CONNECTION is set)"
dotnet test --solution Hl7Lib.slnx -c Release --no-build

step "5/6 Check no secrets or session details are committed"
if git grep -nIiE "(password|pwd)\s*=\s*[^;.\"' ]{6,}|BEGIN (RSA |EC )?PRIVATE KEY|claude\.ai/code/session" -- . ':!README.md' ':!build/*'; then
  echo "FAILED: possible secret found (see above)." >&2
  exit 1
fi

step "6/6 Software bill of materials (CycloneDX)"
mkdir -p artifacts/sbom
dotnet tool run dotnet-CycloneDX src/Hl7Lib/Hl7Lib.csproj -o artifacts/sbom -fn Hl7Lib.sbom.json -F Json
dotnet tool run dotnet-CycloneDX src/Hl7Lib.SqlServer/Hl7Lib.SqlServer.csproj -o artifacts/sbom -fn Hl7Lib.SqlServer.sbom.json -F Json

printf '\nAll release checks passed. SBOMs are in artifacts/sbom/.\n'
