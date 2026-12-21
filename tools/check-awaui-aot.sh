#!/usr/bin/env bash
# NativeAOT publish & binary compatibility verifier for Octopus.App.
#
# Usage:
#   tools/check-awaui-aot.sh [rid: osx-arm64|osx-x64|linux-x64|linux-arm64|win-x64] [out-dir]
#
# Environment:
#   EXPECTED_MINOS       Minimum macOS deployment target enforced via otool -l (default: 13.0).
#   MAX_GLIBC            Maximum GLIBC symbol version on Linux (default: 2.28).
#   MAX_GLIBCXX          Maximum GLIBCXX symbol version on Linux (default: 3.4.25).
#   FAIL_ON_IL_WARNINGS  Set to 0 to inspect binary output even when IL2xxx/IL3xxx warnings occur (default: 1).
#
# Note (API_SURVEY.md §0.4):
#   Never pass -p:PublishAot=true as a global CLI argument because it propagates into
#   netstandard2.0 analyzer ProjectReferences (Octopus.Localization.Generator) and fails with NETSDK1207.
#   Octopus.App.csproj activates PublishAot automatically when -c Release -r <rid> is supplied.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PROJECT="$ROOT/src/Octopus.App/Octopus.App.csproj"

detect_default_rid() {
  local uname_s uname_m
  uname_s="$(uname -s)"
  uname_m="$(uname -m)"
  case "$uname_s" in
    Darwin)
      case "$uname_m" in
        arm64) echo "osx-arm64" ;;
        *) echo "osx-x64" ;;
      esac
      ;;
    Linux)
      case "$uname_m" in
        aarch64|arm64) echo "linux-arm64" ;;
        *) echo "linux-x64" ;;
      esac
      ;;
    MINGW*|MSYS*|CYGWIN*)
      echo "win-x64"
      ;;
    *)
      echo "error: unable to detect default RID for $uname_s/$uname_m; pass RID explicitly" >&2
      exit 2
      ;;
  esac
}

RID="${1:-$(detect_default_rid)}"
case "$RID" in
  osx-arm64|osx-x64|linux-x64|linux-arm64|win-x64) ;;
  *)
    echo "error: unsupported RID '$RID' (expected osx-arm64, osx-x64, linux-x64, linux-arm64, or win-x64)" >&2
    exit 2
    ;;
esac

OUT_DIR="${2:-/tmp/octopus-awaui-aot-check-${RID}}"
EXPECTED_MINOS="${EXPECTED_MINOS:-13.0}"
MAX_GLIBC="${MAX_GLIBC:-2.28}"
MAX_GLIBCXX="${MAX_GLIBCXX:-3.4.25}"
FAIL_ON_IL_WARNINGS="${FAIL_ON_IL_WARNINGS:-1}"

LOG_FILE="${OUT_DIR%/}.publish.log"
rm -rf "$OUT_DIR"
mkdir -p "$OUT_DIR"

now_seconds() {
  if command -v python3 >/dev/null 2>&1; then
    python3 -c 'import time; print(f"{time.monotonic():.2f}")'
  else
    date +%s
  fi
}

elapsed_seconds() {
  if command -v python3 >/dev/null 2>&1; then
    python3 -c "print(f'{float($2) - float($1):.2f}')"
  else
    echo $(( $2 - $1 ))
  fi
}

echo "==> Publishing Octopus.App (NativeAOT, Release, $RID)"
echo "    Project : $PROJECT"
echo "    Output  : $OUT_DIR"
echo "    Log     : $LOG_FILE"

START_TS="$(now_seconds)"
set +e
dotnet publish "$PROJECT" -c Release -r "$RID" -o "$OUT_DIR" 2>&1 | tee "$LOG_FILE"
PUBLISH_EXIT="${PIPESTATUS[0]}"
set -e
END_TS="$(now_seconds)"
DURATION="$(elapsed_seconds "$START_TS" "$END_TS")"

echo ""
echo "==> Publish finished in ${DURATION}s (exit code: ${PUBLISH_EXIT})"

IL_LINES="$(grep -E 'IL[23][0-9]{3}' "$LOG_FILE" || true)"
if [ -n "$IL_LINES" ]; then
  IL_COUNT="$(printf '%s\n' "$IL_LINES" | wc -l | tr -d ' ')"
  echo "WARNING: detected ${IL_COUNT} trimming/AOT diagnostic line(s) (IL2xxx/IL3xxx):" >&2
  printf '%s\n' "$IL_LINES" >&2
else
  IL_COUNT=0
  echo "OK: 0 IL2xxx/IL3xxx trimming/AOT diagnostics"
fi

if [ "$PUBLISH_EXIT" -ne 0 ]; then
  echo "ERROR: NativeAOT publish failed with exit code ${PUBLISH_EXIT}" >&2
  exit "$PUBLISH_EXIT"
fi

if [ "$FAIL_ON_IL_WARNINGS" = "1" ] && [ "$IL_COUNT" -gt 0 ]; then
  echo "ERROR: failing because FAIL_ON_IL_WARNINGS=1 and ${IL_COUNT} IL2xxx/IL3xxx diagnostic(s) were emitted" >&2
  exit 1
fi

case "$RID" in
  win-*) BIN="$OUT_DIR/Octopus.exe" ;;
  *)     BIN="$OUT_DIR/Octopus" ;;
esac

if [ ! -f "$BIN" ]; then
  echo "ERROR: expected native binary not found at $BIN" >&2
  ls -la "$OUT_DIR" >&2
  exit 1
fi

if stat -f%z "$BIN" >/dev/null 2>&1; then
  SIZE_BYTES="$(stat -f%z "$BIN")"
else
  SIZE_BYTES="$(stat -c%s "$BIN")"
fi
SIZE_MIB="$(awk -v b="$SIZE_BYTES" 'BEGIN { printf "%.2f", b / (1024 * 1024) }')"
echo "==> Stripped binary: $BIN (${SIZE_BYTES} bytes / ${SIZE_MIB} MiB)"

case "$RID" in
  osx-*)
    if ! command -v otool >/dev/null 2>&1; then
      echo "ERROR: otool is required to verify macOS minos on $RID" >&2
      exit 2
    fi
    BUILD_VER="$(otool -l "$BIN" | grep -A 4 LC_BUILD_VERSION || true)"
    echo "==> macOS LC_BUILD_VERSION:"
    printf '%s\n' "$BUILD_VER"
    ACTUAL_MINOS="$(printf '%s\n' "$BUILD_VER" | awk '/minos/ { print $2; exit }')"
    if [ "$ACTUAL_MINOS" != "$EXPECTED_MINOS" ]; then
      echo "ERROR: expected minos ${EXPECTED_MINOS}, got '${ACTUAL_MINOS:-missing}'" >&2
      exit 1
    fi
    echo "OK: macOS minos verified (${ACTUAL_MINOS})"

    if command -v nm >/dev/null 2>&1; then
      BAD_SYMS="$(nm -u "$BIN" | grep -E 'findDynamicUnwindSections|swift_getTypeByMangledNameInContext(InMetadataState)?2$' || true)"
      if [ -n "$BAD_SYMS" ]; then
        echo "ERROR: binary imports macOS 14+ restricted symbol(s) that break macOS 13 launch:" >&2
        printf '%s\n' "$BAD_SYMS" >&2
        exit 1
      fi
      echo "OK: 0 macOS 14+ restricted symbol imports"
    fi
    ;;

  linux-*)
    echo "==> Verifying Linux glibc ceiling (<= ${MAX_GLIBC}) via tools/check-linux-glibc.sh"
    bash "$ROOT/tools/check-linux-glibc.sh" "$OUT_DIR" "$MAX_GLIBC" "$MAX_GLIBCXX"
    ;;

  win-*)
    MAGIC="$(od -An -tx1 -N2 "$BIN" 2>/dev/null | tr -d ' \n' || true)"
    if [ "$MAGIC" != "4d5a" ]; then
      echo "ERROR: $BIN does not start with PE/MZ magic bytes (got '${MAGIC}')" >&2
      exit 1
    fi
    echo "OK: Windows PE native binary verified"
    ;;
esac

echo ""
echo "PASS: AwAUI NativeAOT check succeeded ($RID, ${DURATION}s, ${SIZE_MIB} MiB, ${IL_COUNT} IL diagnostics)"
