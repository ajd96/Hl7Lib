#!/usr/bin/env bash
# Runs all tests on other Linux distributions, in containers, as root and as an ordinary user. Needs Docker and the .NET 11 SDK.
#   ./build/linux-distros.sh [image...]
# Uses the processor type of this computer. Optional: HL7LIB_SQL_CONNECTION=... to include the SQL Server tests (containers use the host's network).
set -euo pipefail
cd "$(dirname "$0")/.."

images=("$@")
if [ ${#images[@]} -eq 0 ]; then
  images=(debian:13-slim fedora:44 redhat/ubi10 redhat/ubi9 redhat/ubi8 almalinux:10 rockylinux/rockylinux:10 oraclelinux:10
    amazonlinux:2023 opensuse/leap:16.0 mcr.microsoft.com/dotnet/runtime:11.0-azurelinux3.0 mcr.microsoft.com/dotnet/sdk:11.0-alpine)
fi

work=$(mktemp -d)
box=
trap '[ -z "$box" ] || docker rm -f "$box" >/dev/null 2>&1; rm -rf "$work"' EXIT

echo "==> Build the tests"
dotnet restore Hl7Lib.slnx --locked-mode
dotnet build tests/Hl7Lib.SqlServer.Tests -c Release --no-restore -o "$work/sql"
dotnet build tests/Hl7Lib.Tests -c Release --no-restore -o "$work/core"
dotnet_home=$(dirname "$(readlink -f "$(command -v dotnet)")")
chmod -R a+rX "$work"

cat > "$work/prepare.sh" <<'EOF'
# What .NET itself needs (ICU, OpenSSL, Kerberos, time zones) and setpriv for one test. Microsoft's images already have it.
. /etc/os-release; echo "$PRETTY_NAME, $(uname -m)"
command -v dotnet >/dev/null && exit 0
if command -v apt-get >/dev/null; then
  apt-get update -qq
  apt-get install -y -qq --no-install-recommends "$(apt-cache search '^libicu[0-9]+$' | cut -d' ' -f1 | tail -1)" libssl3 libgssapi-krb5-2 tzdata util-linux
elif command -v dnf >/dev/null; then dnf install -y -q libicu openssl-libs krb5-libs tzdata util-linux
elif command -v zypper >/dev/null; then
  zypper -q -n in --no-recommends "$(zypper -q se 'libicu*' | grep -oE 'libicu[0-9_]+' | sort -u | tail -1)" libopenssl3 krb5 timezone util-linux
fi
EOF
cat > "$work/test.sh" <<'EOF'
cd /tmp; dotnet=$(command -v dotnet || echo /opt/dotnet/dotnet)
export TMPDIR="/tmp/for-$(id -u)"; mkdir -p "$TMPDIR" # root's files would be in the ordinary user's way
"$dotnet" /work/core/Hl7Lib.Tests.dll -noColor > "/tmp/log$(id -u)" 2>&1 || { cat "/tmp/log$(id -u)"; exit 1; }
tail -n 1 "/tmp/log$(id -u)"
[ -n "$HL7LIB_SQL_CONNECTION" ] || exit 0
"$dotnet" /work/sql/Hl7Lib.SqlServer.Tests.dll -noColor > "/tmp/sql$(id -u)" 2>&1 || { cat "/tmp/sql$(id -u)"; exit 1; }
tail -n 1 "/tmp/sql$(id -u)"
EOF

failed=()
for image in "${images[@]}"; do
  echo; echo "==> $image"
  box=$(docker run -d --network host --entrypoint sleep -v "$work:/work:ro" -v "$dotnet_home:/opt/dotnet:ro" -e HL7LIB_SQL_CONNECTION \
    -e HOME=/tmp -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e TESTINGPLATFORM_TELEMETRY_OPTOUT=1 "$image" 3600)
  if ! docker exec "$box" sh /work/prepare.sh > "$work/prepare.log" 2>&1; then
    cat "$work/prepare.log"
    failed+=("$image (packages)")
  else
    head -n 1 "$work/prepare.log"
    docker exec "$box" sh /work/test.sh || failed+=("$image (root)")
    docker exec --user 1000:1000 "$box" sh /work/test.sh || failed+=("$image (ordinary user)")
  fi
  docker rm -f "$box" >/dev/null
  box=
done

echo
if [ ${#failed[@]} -gt 0 ]; then
  printf 'FAILED: %s\n' "${failed[@]}" >&2
  exit 1
fi
echo "All tests passed on ${#images[@]} distributions."
