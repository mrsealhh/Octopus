#!/usr/bin/env bash
# Unified cross-platform AwAUI desktop packager for src/Octopus.App.
#
# Supports all 5 desktop release targets:
#   - macOS   : osx-arm64, osx-x64   -> Octopus-<v>-<rid>.dmg + Octopus-<v>-<rid>.zip (minos 13.0 verified)
#   - Linux   : linux-x64, linux-arm64 -> Octopus-<v>-<rid>.run + Octopus-<v>-<rid>.tar.gz (glibc 2.28 verified)
#   - Windows : win-x64              -> Octopus-<v>-win-x64-setup.exe (Inno Setup) + Octopus-<v>-win-x64.zip
#
# Usage:
#   packaging/awaui/pack-desktop.sh <rid> <version> <out-dir> [--skip-publish <dir>] [--no-docker]
#
# Environment (macOS):
#   SIGN_IDENTITY               Developer ID Application identity ("-" or unset = ad-hoc).
#   NOTARIZE=1                  Notarize + staple Octopus.app and .dmg (requires APPLE_ID, APPLE_TEAM_ID, APPLE_APP_SPECIFIC_PASSWORD).
#   BUNDLE_ID                   CFBundleIdentifier (default: com.aidotnet.octopus).
#   EXPECTED_MINOS              Required macOS LC_BUILD_VERSION minos (default: 13.0).
#
# Environment (Linux):
#   OCTOPUS_LINUX_USE_DOCKER    1 (default) builds inside AlmaLinux 8 (glibc 2.28); 0 builds directly on host.
#   OCTOPUS_LINUX_BUILD_IMAGE   Docker image for glibc 2.28 builds (default: almalinux:8).
#   OCTOPUS_MAX_GLIBC           Maximum GLIBC symbol version (default: 2.28).
#   OCTOPUS_MAX_GLIBCXX         Maximum GLIBCXX symbol version (default: 3.4.25).
#
# Environment (Windows):
#   AUTHENTICODE_PFX            Optional path to Authenticode .pfx for tools/sign-windows.ps1.
#   ISCC_PATH                   Optional explicit path to Inno Setup ISCC.exe.
#
# Note (tools/awaui-poc/API_SURVEY.md §0.4):
#   Never pass -p:PublishAot=true as a global CLI argument because it propagates into
#   netstandard2.0 analyzer ProjectReferences (Octopus.Localization.Generator) and fails with NETSDK1207.
#   Octopus.App.csproj activates NativeAOT automatically when -c Release -r <rid> is supplied.
set -euo pipefail

usage() {
  cat <<'EOF'
Usage: packaging/awaui/pack-desktop.sh <rid> <version> <out-dir> [--skip-publish <dir>] [--no-docker]

Targets (<rid>):
  osx-arm64 | osx-x64 | linux-x64 | linux-arm64 | win-x64

Options:
  --skip-publish <dir>  Reuse an existing NativeAOT publish directory instead of invoking dotnet publish.
  --no-docker           On Linux, run dotnet publish directly on the host instead of AlmaLinux 8 Docker.
  -h, --help            Show this help message.
EOF
}

if [[ $# -eq 0 || "${1:-}" == "-h" || "${1:-}" == "--help" ]]; then
  usage
  exit 0
fi

RID="${1:?usage: pack-desktop.sh <rid> <version> <out-dir>}"
VERSION="${2:?usage: pack-desktop.sh <rid> <version> <out-dir>}"
OUT="${3:?usage: pack-desktop.sh <rid> <version> <out-dir>}"
shift 3

SKIP_PUBLISH_DIR=""
USE_DOCKER="${OCTOPUS_LINUX_USE_DOCKER:-1}"

while [[ $# -gt 0 ]]; do
  case "$1" in
    --skip-publish)
      [[ $# -ge 2 ]] || { echo "error: --skip-publish requires a directory" >&2; exit 2; }
      SKIP_PUBLISH_DIR="$2"
      shift 2
      ;;
    --no-docker)
      USE_DOCKER=0
      shift
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    *)
      echo "error: unknown option '$1'" >&2
      usage >&2
      exit 2
      ;;
  esac
done

case "$RID" in
  osx-arm64|osx-x64|linux-x64|linux-arm64|win-x64) ;;
  *)
    echo "error: unsupported RID '$RID' (expected osx-arm64, osx-x64, linux-x64, linux-arm64, or win-x64)" >&2
    exit 2
    ;;
esac

VERSION="${VERSION#v}"
NUMERIC_VERSION="${VERSION%%[-+]*}"
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
PROJECT="$ROOT/src/Octopus.App/Octopus.App.csproj"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

mkdir -p "$OUT"
OUT="$(cd "$OUT" && pwd)"

normalize_main_binary() {
  local dir="$1"
  local ext="$2"
  if [[ -f "$dir/Octopus.App${ext}" && ! -f "$dir/Octopus${ext}" ]]; then
    mv "$dir/Octopus.App${ext}" "$dir/Octopus${ext}"
  fi
  if [[ ! -f "$dir/Octopus${ext}" ]]; then
    echo "error: expected published binary Octopus${ext} (or Octopus.App${ext}) not found in $dir" >&2
    ls -la "$dir" >&2 || true
    exit 1
  fi
}

strip_publish_junk() {
  local dir="$1"
  find "$dir" -type d -name '*.dSYM' -prune -exec rm -rf {} +
  find "$dir" -type f \( -name '*.pdb' -o -name '*.dbg' -o -name '*.xml' -o -name '*.lib' -o -name '*.exp' -o -name '*.a' \) -delete
}

# ==============================================================================
# macOS (osx-arm64, osx-x64) -> .dmg + .zip + minos 13.0 verification
# ==============================================================================
pack_macos() {
  local sign_identity="${SIGN_IDENTITY:--}"
  local bundle_id="${BUNDLE_ID:-com.aidotnet.octopus}"
  local expected_minos="${EXPECTED_MINOS:-13.0}"
  local pub_dir="$WORK/publish"

  if [[ -n "$SKIP_PUBLISH_DIR" ]]; then
    echo "==> reusing macOS publish output from $SKIP_PUBLISH_DIR"
    mkdir -p "$pub_dir"
    cp -R "$SKIP_PUBLISH_DIR/." "$pub_dir/"
  else
    echo "==> publishing Octopus.App (NativeAOT, Release, $RID, v$VERSION)"
    dotnet publish "$PROJECT" -c Release -r "$RID" \
      -p:Version="$VERSION" -p:DebugType=None -p:DebugSymbols=false -o "$pub_dir"
  fi

  strip_publish_junk "$pub_dir"
  normalize_main_binary "$pub_dir" ""

  echo "==> assembling Octopus.app ($RID)"
  local app="$WORK/Octopus.app"
  mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources" "$app/Contents/Resources/Notices"
  cp -R "$pub_dir/." "$app/Contents/MacOS/"
  find "$app" -name '*.a' -delete
  find "$app/Contents/MacOS" -maxdepth 1 -type f \( -name '*.md' -o -name '*.txt' \) -exec mv {} "$app/Contents/Resources/Notices/" \;
  if [[ -d "$app/Contents/MacOS/BuiltinPlugins" ]]; then
    mv "$app/Contents/MacOS/BuiltinPlugins" "$app/Contents/Resources/BuiltinPlugins"
  fi
  if [[ -d "$app/Contents/MacOS/BuiltinSkills" ]]; then
    mv "$app/Contents/MacOS/BuiltinSkills" "$app/Contents/Resources/BuiltinSkills"
  fi

  cp "$ROOT/src/Octopus.App/Assets/Icon/octopus.icns" "$app/Contents/Resources/octopus.icns"
  sed -e "s|@BUNDLE_ID@|$bundle_id|g" -e "s|@VERSION@|$NUMERIC_VERSION|g" \
    "$ROOT/packaging/macos/Info.plist" > "$app/Contents/Info.plist"
  chmod +x "$app/Contents/MacOS/Octopus"

  echo "==> verifying macOS minos ${expected_minos} and macOS 13 symbol compatibility"
  if ! command -v otool >/dev/null 2>&1; then
    echo "error: otool is required to verify macOS minos on $RID" >&2
    exit 2
  fi
  local build_ver actual_minos
  build_ver="$(otool -l "$app/Contents/MacOS/Octopus" | grep -A 4 LC_BUILD_VERSION || true)"
  actual_minos="$(printf '%s\n' "$build_ver" | awk '/minos/ { print $2; exit }')"
  if [[ "$actual_minos" != "$expected_minos" ]]; then
    echo "error: expected minos ${expected_minos} on Octopus binary, got '${actual_minos:-missing}'" >&2
    printf '%s\n' "$build_ver" >&2
    exit 1
  fi
  echo "OK: macOS minos verified (${actual_minos})"

  local bin bad_syms
  while IFS= read -r -d '' bin; do
    if file -b "$bin" | grep -q 'Mach-O'; then
      bad_syms="$(nm -u "$bin" | grep -E 'findDynamicUnwindSections|swift_getTypeByMangledNameInContext(InMetadataState)?2$' || true)"
      if [[ -n "$bad_syms" ]]; then
        echo "error: $(basename "$bin") imports macOS 14+ restricted symbol(s) (breaks macOS 13 launch):" >&2
        printf '%s\n' "$bad_syms" >&2
        exit 1
      fi
    fi
  done < <(find "$app/Contents/MacOS" -maxdepth 1 -type f -print0)
  echo "OK: 0 macOS 14+ restricted symbol imports"

  local dylib tmp orig_sz new_sz
  while IFS= read -r -d '' dylib; do
    tmp="$WORK/$(basename "$dylib").stripped"
    if strip -S -x -o "$tmp" "$dylib" 2>/dev/null; then
      orig_sz="$(stat -f%z "$dylib")"
      new_sz="$(stat -f%z "$tmp")"
      if [[ "$new_sz" -lt "$orig_sz" ]]; then
        mv "$tmp" "$dylib"
      else
        rm -f "$tmp"
      fi
    else
      rm -f "$tmp"
    fi
  done < <(find "$app/Contents" -type f -name '*.dylib' -print0)

  echo "==> codesign ($([[ "$sign_identity" == "-" ]] && echo ad-hoc || echo "$sign_identity"))"
  local timestamp_args
  if [[ "$sign_identity" == "-" ]]; then
    timestamp_args=(--timestamp=none)
  else
    timestamp_args=(--timestamp)
  fi

  local f
  while IFS= read -r -d '' f; do
    if file -b "$f" | grep -q 'Mach-O'; then
      codesign --force --options runtime "${timestamp_args[@]}" --sign "$sign_identity" "$f"
    fi
  done < <(find "$app/Contents" -type f ! -path "$app/Contents/MacOS/Octopus" -print0)

  codesign --force --options runtime "${timestamp_args[@]}" \
    --entitlements "$ROOT/packaging/macos/entitlements.plist" --sign "$sign_identity" "$app"
  codesign --verify --deep --strict --verbose=2 "$app"

  notarize_macos() {
    local target="$1"
    local result status id
    result="$(xcrun notarytool submit "$target" --apple-id "$APPLE_ID" --team-id "$APPLE_TEAM_ID" \
      --password "$APPLE_APP_SPECIFIC_PASSWORD" --wait --output-format json)"
    status="$(plutil -extract status raw -o - - <<<"$result")"
    id="$(plutil -extract id raw -o - - <<<"$result")"
    echo "notarization $id: $status"
    if [[ "$status" != "Accepted" ]]; then
      xcrun notarytool log "$id" --apple-id "$APPLE_ID" --team-id "$APPLE_TEAM_ID" \
        --password "$APPLE_APP_SPECIFIC_PASSWORD" || true
      exit 1
    fi
  }

  if [[ "${NOTARIZE:-0}" == "1" ]]; then
    [[ "$sign_identity" != "-" ]] || { echo "error: NOTARIZE=1 requires a Developer ID SIGN_IDENTITY" >&2; exit 1; }
    echo "==> notarizing Octopus.app"
    ditto -c -k --keepParent "$app" "$WORK/Octopus-notarize.zip"
    notarize_macos "$WORK/Octopus-notarize.zip"
    xcrun stapler staple "$app"
  fi

  local zip_path="$OUT/Octopus-$VERSION-$RID.zip"
  echo "==> creating update zip: $zip_path"
  rm -f "$zip_path"
  ditto -c -k --keepParent "$app" "$zip_path"

  local dmg_path="$OUT/Octopus-$VERSION-$RID.dmg"
  local stage="$WORK/dmg"
  echo "==> creating ULMO dmg: $dmg_path"
  mkdir -p "$stage"
  cp -R "$app" "$stage/"
  ln -s /Applications "$stage/Applications"
  rm -f "$dmg_path"
  hdiutil create -volname "Octopus" -srcfolder "$stage" -fs HFS+ -format ULMO -ov "$dmg_path"

  if [[ "$sign_identity" != "-" ]]; then
    codesign --force --timestamp --sign "$sign_identity" "$dmg_path"
  fi
  if [[ "${NOTARIZE:-0}" == "1" ]]; then
    echo "==> notarizing dmg"
    notarize_macos "$dmg_path"
    xcrun stapler staple "$dmg_path"
    xcrun stapler validate "$dmg_path"
  fi

  echo "==> $dmg_path"
  echo "==> $zip_path"
}

# ==============================================================================
# Linux (linux-x64, linux-arm64) -> .run + .tar.gz + glibc 2.28 verification
# ==============================================================================
pack_linux() {
  local max_glibc="${OCTOPUS_MAX_GLIBC:-2.28}"
  local max_glibcxx="${OCTOPUS_MAX_GLIBCXX:-3.4.25}"
  local image="${OCTOPUS_LINUX_BUILD_IMAGE:-almalinux:8}"
  local pub_dir="$WORK/publish"
  mkdir -p "$pub_dir"

  if [[ -n "$SKIP_PUBLISH_DIR" ]]; then
    echo "==> reusing Linux publish output from $SKIP_PUBLISH_DIR"
    cp -R "$SKIP_PUBLISH_DIR/." "$pub_dir/"
  elif [[ "$USE_DOCKER" == "1" ]]; then
    local docker_platform
    case "$RID" in
      linux-x64) docker_platform="linux/amd64" ;;
      linux-arm64) docker_platform="linux/arm64" ;;
    esac
    docker_platform="${OCTOPUS_LINUX_PLATFORM:-$docker_platform}"

    echo "==> publishing Octopus.App in $image ($RID, $docker_platform, glibc <= $max_glibc)"
    docker run --rm -i --platform "$docker_platform" \
      -v "$ROOT:/src:ro" \
      -v "$pub_dir:/out" \
      -e "VERSION=$VERSION" \
      -e "RID=$RID" \
      -e "MAX_GLIBC=$max_glibc" \
      -e "MAX_GLIBCXX=$max_glibcxx" \
      -e "HOST_UID=$(id -u)" \
      -e "HOST_GID=$(id -g)" \
      -e "DOTNET_NOLOGO=true" \
      -e "DOTNET_CLI_TELEMETRY_OPTOUT=true" \
      -e "DOTNET_SKIP_FIRST_TIME_EXPERIENCE=true" \
      "$image" \
      bash -s <<'CONTAINER_EOF'
set -euo pipefail

dnf install -y --setopt=install_weak_deps=False gcc zlib-devel libicu

mkdir -p /work
tar -C /src \
  --exclude=./.git \
  --exclude=./build \
  --exclude=./dist \
  --exclude=./images \
  --exclude=./design \
  --exclude='*/bin' \
  --exclude='*/obj' \
  -cf - . | tar -C /work -xf -

cd /work
SDK_VERSION="$(sed -nE 's/.*"version"[[:space:]]*:[[:space:]]*"([^"]+)".*/\1/p' /work/global.json | head -n 1)"
[ -n "$SDK_VERSION" ] || { echo "error: could not read sdk.version from global.json" >&2; exit 1; }

curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
bash /tmp/dotnet-install.sh --version "$SDK_VERSION" --install-dir /opt/dotnet --no-path
export DOTNET_ROOT=/opt/dotnet
export PATH="/opt/dotnet:$PATH"
export CppCompilerAndLinker=gcc

rm -rf /tmp/publish
dotnet publish src/Octopus.App/Octopus.App.csproj -c Release -r "$RID" \
  -p:Version="$VERSION" -p:DebugType=None -p:DebugSymbols=false -o /tmp/publish

if [ -f /tmp/publish/Octopus.App ] && [ ! -f /tmp/publish/Octopus ]; then
  mv /tmp/publish/Octopus.App /tmp/publish/Octopus
fi
find /tmp/publish -type f \( -name '*.dbg' -o -name '*.pdb' -o -name '*.xml' -o -name '*.a' \) -delete
find /tmp/publish -type f -name '*.so' -exec strip --strip-unneeded {} +

bash /work/tools/check-linux-glibc.sh /tmp/publish "$MAX_GLIBC" "$MAX_GLIBCXX"

for bin in /tmp/publish/Octopus /tmp/publish/octopus-signal /tmp/publish/libe_sqlite3.so; do
  if [ -f "$bin" ]; then
    ldd_out="$(ldd "$bin" 2>&1 || true)"
    if printf '%s\n' "$ldd_out" | grep -qE "version \`GLIBC_|version \`GLIBCXX_"; then
      echo "ERROR: dynamic loader version mismatch for $bin:" >&2
      printf '%s\n' "$ldd_out" >&2
      exit 1
    fi
  fi
done

rm -rf /out/* /out/.[!.]* /out/..?* 2>/dev/null || true
cp -a /tmp/publish/. /out/
chown -R "$HOST_UID:$HOST_GID" /out
CONTAINER_EOF
  else
    echo "==> publishing Octopus.App natively on host (Release, $RID, v$VERSION)"
    dotnet publish "$PROJECT" -c Release -r "$RID" \
      -p:Version="$VERSION" -p:DebugType=None -p:DebugSymbols=false -o "$pub_dir"
  fi

  strip_publish_junk "$pub_dir"
  normalize_main_binary "$pub_dir" ""

  if command -v strip >/dev/null 2>&1 && strip --version 2>/dev/null | grep -qi 'GNU'; then
    find "$pub_dir" -type f -name '*.so' -exec strip --strip-unneeded {} +
  fi

  echo "==> verifying Linux glibc <= $max_glibc / GLIBCXX <= $max_glibcxx"
  bash "$ROOT/tools/check-linux-glibc.sh" "$pub_dir" "$max_glibc" "$max_glibcxx"

  # 1. Portable .tar.gz archive
  local tar_stage="$WORK/Octopus-$VERSION-$RID"
  local tar_path="$OUT/Octopus-$VERSION-$RID.tar.gz"
  cp -R "$pub_dir" "$tar_stage"
  chmod +x "$tar_stage/Octopus"
  GZIP=-9 tar -C "$WORK" -czf "$tar_path" "Octopus-$VERSION-$RID"

  # 2. Self-extracting .run installer
  local payload="$WORK/payload"
  local run_path="$OUT/Octopus-$VERSION-$RID.run"
  mkdir -p "$payload"
  cp -R "$pub_dir/." "$payload/"
  cp "$ROOT/src/Octopus.App/Assets/Icon/octopus.png" "$payload/octopus.png"
  cp "$ROOT/packaging/linux/uninstall.sh" "$payload/uninstall.sh"
  chmod +x "$payload/Octopus" "$payload/uninstall.sh"
  XZ_OPT="-6 -T0" tar -C "$payload" -cJf "$WORK/payload.tar.xz" .
  sed -e "s|@VERSION@|$VERSION|g" -e "s|@RID@|$RID|g" "$ROOT/packaging/linux/install-header.sh" > "$run_path"
  cat "$WORK/payload.tar.xz" >> "$run_path"
  chmod +x "$run_path"

  echo "==> $tar_path"
  echo "==> $run_path"
}

# ==============================================================================
# Windows (win-x64) -> Inno Setup -setup.exe + portable .zip
# ==============================================================================
pack_windows() {
  local pub_dir="$WORK/win-x64"
  mkdir -p "$pub_dir"

  if [[ -n "$SKIP_PUBLISH_DIR" ]]; then
    echo "==> reusing Windows publish output from $SKIP_PUBLISH_DIR"
    cp -R "$SKIP_PUBLISH_DIR/." "$pub_dir/"
  else
    echo "==> publishing Octopus.App (NativeAOT, Release, win-x64, v$VERSION)"
    dotnet publish "$PROJECT" -c Release -r win-x64 \
      -p:Version="$VERSION" -p:DebugType=None -p:DebugSymbols=false -o "$pub_dir"
  fi

  strip_publish_junk "$pub_dir"
  normalize_main_binary "$pub_dir" ".exe"

  local magic
  magic="$(od -An -tx1 -N2 "$pub_dir/Octopus.exe" 2>/dev/null | tr -d ' \n' || true)"
  if [[ "$magic" != "4d5a" ]]; then
    echo "error: $pub_dir/Octopus.exe does not start with PE/MZ magic bytes (got '${magic}')" >&2
    exit 1
  fi
  echo "OK: Windows PE/MZ native binary verified"

  local pwsh_bin=""
  if command -v pwsh >/dev/null 2>&1; then
    pwsh_bin="pwsh"
  elif command -v powershell >/dev/null 2>&1; then
    pwsh_bin="powershell"
  fi

  if [[ -n "${AUTHENTICODE_PFX:-}" && -f "${AUTHENTICODE_PFX}" ]]; then
    [[ -n "$pwsh_bin" ]] || { echo "error: PowerShell is required to invoke tools/sign-windows.ps1" >&2; exit 2; }
    echo "==> signing Windows binaries via tools/sign-windows.ps1"
    "$pwsh_bin" -NoProfile -File "$ROOT/tools/sign-windows.ps1" \
      -SourceDir "$pub_dir" -CertificatePath "$AUTHENTICODE_PFX"
  fi

  # 1. Portable .zip archive
  local zip_stage="$WORK/Octopus-$VERSION-win-x64"
  local zip_path="$OUT/Octopus-$VERSION-win-x64.zip"
  cp -R "$pub_dir" "$zip_stage"
  rm -f "$zip_path"
  if command -v 7z >/dev/null 2>&1; then
    (cd "$WORK" && 7z a -tzip -mx=9 "$zip_path" "Octopus-$VERSION-win-x64")
  elif [[ -n "$pwsh_bin" ]]; then
    "$pwsh_bin" -NoProfile -Command \
      "Compress-Archive -Path '$zip_stage' -DestinationPath '$zip_path' -CompressionLevel Optimal"
  elif command -v zip >/dev/null 2>&1; then
    (cd "$WORK" && zip -9 -r "$zip_path" "Octopus-$VERSION-win-x64")
  else
    echo "error: 7z, pwsh, or zip is required to create $zip_path" >&2
    exit 2
  fi

  # 2. Inno Setup installer (-setup.exe)
  local iscc="${ISCC_PATH:-}"
  if [[ -z "$iscc" ]]; then
    if command -v iscc >/dev/null 2>&1; then
      iscc="$(command -v iscc)"
    elif command -v ISCC.exe >/dev/null 2>&1; then
      iscc="$(command -v ISCC.exe)"
    elif [[ -x "/c/Program Files (x86)/Inno Setup 6/ISCC.exe" ]]; then
      iscc="/c/Program Files (x86)/Inno Setup 6/ISCC.exe"
    fi
  fi

  if [[ -z "$iscc" ]]; then
    echo "error: Inno Setup compiler (iscc / ISCC.exe) not found; install Inno Setup 6 or set ISCC_PATH" >&2
    exit 2
  fi

  local win_source_dir="$pub_dir"
  local win_out_dir="$OUT"
  local win_iss="$ROOT/packaging/windows/octopus.iss"
  if command -v cygpath >/dev/null 2>&1; then
    win_source_dir="$(cygpath -w "$pub_dir")"
    win_out_dir="$(cygpath -w "$OUT")"
    win_iss="$(cygpath -w "$win_iss")"
  fi

  echo "==> compiling Inno Setup installer"
  "$iscc" "/DAppVersion=$VERSION" "/DSourceDir=$win_source_dir" "/DOutputDir=$win_out_dir" "$win_iss"

  local setup_exe="$OUT/Octopus-$VERSION-win-x64-setup.exe"
  if [[ ! -f "$setup_exe" ]]; then
    echo "error: expected installer not produced at $setup_exe" >&2
    exit 1
  fi

  if [[ -n "${AUTHENTICODE_PFX:-}" && -f "${AUTHENTICODE_PFX}" ]]; then
    echo "==> signing Windows installer via tools/sign-windows.ps1"
    "$pwsh_bin" -NoProfile -File "$ROOT/tools/sign-windows.ps1" \
      -Installer "$setup_exe" -CertificatePath "$AUTHENTICODE_PFX"
  fi

  echo "==> $zip_path"
  echo "==> $setup_exe"
}

case "$RID" in
  osx-arm64|osx-x64) pack_macos ;;
  linux-x64|linux-arm64) pack_linux ;;
  win-x64) pack_windows ;;
esac
