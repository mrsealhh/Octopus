#!/usr/bin/env bash
# End-to-end HarmonyOS NEXT (arm64-v8a) AwAUI build, ELF/ABI verification, staging, HAP assembly,
# and fail-closed release signing for src/Octopus.Mobile.Ohos + official AwAUI.HarmonyOS.
#
# Emits libAwAUIApp.so and packages a HarmonyOS HAP with ZERO Avalonia.OpenHarmony,
# ZERO SkiaSharp/HarfBuzzSharp/FreeType native dependencies.
#
# Usage:
#   packaging/awaui/pack-ohos.sh [options]
#
# Options:
#   --release           Build HAP in release mode (default: debug)
#   --no-install        Assemble HAP without running hdc install
#   --launch            Launch si.octoterm.app/EntryAbility after hdc install
#   --skip-dotnet       Reuse existing NativeAOT output under packaging/awaui/build/ohos/publish
#   --out-dir <dir>     Copy resulting signed/unsigned HAP into <dir> using Octopus-<v>-ohos-arm64*.hap naming
#   --require-signed    Fail closed if signed HAP was not produced (enforced automatically when GITHUB_REF_TYPE=tag)
#   -h, --help          Show this help message
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/../.." && pwd -P)"
LEGACY_OHOS_DIR="${REPO_ROOT}/packaging/ohos"

# Two toolchain layouts are supported (matching packaging/ohos/scripts/build-ohos.sh):
#  - standalone Command Line Tools (CI, Linux): OHOS_CLT_ROOT=<command-line-tools dir>
#  - DevEco Studio (developer macOS): DEVECO_ROOT=/Applications/DevEco-Studio.app/Contents
if [[ -n "${OHOS_CLT_ROOT:-}" ]]; then
  DEVECO_ROOT="${DEVECO_ROOT:-}"
  OHOS_SDK_ROOT="${OHOS_SDK_ROOT:-${OHOS_CLT_ROOT}/sdk/default}"
else
  DEVECO_ROOT="${DEVECO_ROOT:-/Applications/DevEco-Studio.app/Contents}"
  OHOS_SDK_ROOT="${OHOS_SDK_ROOT:-${DEVECO_ROOT}/sdk/default}"
fi
OHOS_NATIVE_ROOT="${OHOS_NATIVE_ROOT:-${OHOS_SDK_ROOT}/openharmony/native}"
HDC="${HDC:-${OHOS_SDK_ROOT}/openharmony/toolchains/hdc}"
if [[ -z "${JAVA_HOME:-}" && -n "${DEVECO_ROOT}" ]]; then
  JAVA_HOME="${DEVECO_ROOT}/jbr/Contents/Home"
fi

API_LEVEL="${OHOS_API_LEVEL:-26}"
ABI="arm64-v8a"
RID="linux-musl-arm64"
BUILD_MODE="${OHOS_BUILD_MODE:-debug}"
BUNDLE_NAME="si.octoterm.app"
ABILITY_NAME="EntryAbility"

DO_INSTALL=1
DO_LAUNCH=0
SKIP_DOTNET=0
OUT_DIR=""
REQUIRE_SIGNED=0
if [[ "${GITHUB_REF_TYPE:-}" == "tag" ]]; then
  REQUIRE_SIGNED=1
fi

usage() {
  cat <<EOF
Usage: $(basename "$0") [options]

Options:
  --release           Build HAP in release mode (default: debug)
  --no-install        Build and assemble the HAP without running hdc install
  --launch            Launch ${BUNDLE_NAME}/${ABILITY_NAME} after hdc install
  --skip-dotnet       Skip dotnet publish (reuse existing output under packaging/awaui/build/ohos/publish)
  --out-dir <dir>     Copy final HAP to <dir>/Octopus-<version>-ohos-arm64[-unsigned].hap
  --require-signed    Fail closed if a signed HAP is not produced
  -h, --help          Show this help
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --no-install) DO_INSTALL=0 ;;
    --launch) DO_LAUNCH=1 ;;
    --skip-dotnet) SKIP_DOTNET=1 ;;
    --release) BUILD_MODE="release" ;;
    --require-signed) REQUIRE_SIGNED=1 ;;
    --out-dir)
      [[ $# -ge 2 ]] || { echo "error: --out-dir requires a directory" >&2; exit 2; }
      OUT_DIR="$2"
      shift
      ;;
    -h|--help) usage; exit 0 ;;
    *) echo "error: unknown option '$1'" >&2; usage >&2; exit 2 ;;
  esac
  shift
done

BUILD_ROOT="${SCRIPT_DIR}/build/ohos"
PUBLISH_DIR="${BUILD_ROOT}/publish"
HAP_DIR="${BUILD_ROOT}/hap"
CACHE_DIR="${BUILD_ROOT}/cache"
APP_PROJ="${REPO_ROOT}/src/Octopus.Mobile.Ohos/Octopus.Mobile.Ohos.csproj"
READELF="${OHOS_NATIVE_ROOT}/llvm/bin/llvm-readelf"

if [[ ! -f "${APP_PROJ}" ]]; then
  echo "error: AwAUI HarmonyOS project not found at ${APP_PROJ}" >&2
  exit 1
fi
if [[ ! -x "${READELF}" ]]; then
  echo "error: llvm-readelf not found at ${READELF} (set OHOS_CLT_ROOT or DEVECO_ROOT)" >&2
  exit 1
fi

mkdir -p "${BUILD_ROOT}" "${CACHE_DIR}/hvigor" "${CACHE_DIR}/ohpm"

if [[ "${SKIP_DOTNET}" -eq 0 ]]; then
  echo "==> [1/5] Cleaning Octopus.Mobile.Ohos bin/obj to avoid stale NativeAOT cache"
  rm -rf "${REPO_ROOT}/src/Octopus.Mobile.Ohos/bin" \
         "${REPO_ROOT}/src/Octopus.Mobile.Ohos/obj" \
         "${PUBLISH_DIR}"

  echo "==> [2/5] Publishing Octopus.Mobile.Ohos (AwAUI.HarmonyOS, NativeAOT ${RID} -> libAwAUIApp.so)"
  VERSION_ARGS=()
  if [[ -n "${OCTOPUS_VERSION:-}" ]]; then
    VERSION_ARGS=(-p:Version="${OCTOPUS_VERSION#v}")
  fi

  dotnet publish "${APP_PROJ}" \
    -c Release \
    -r "${RID}" \
    "${VERSION_ARGS[@]}" \
    -o "${PUBLISH_DIR}" \
    -p:OpenHarmonyBuild=true \
    -p:OpenHarmonyApiLevel="${API_LEVEL}" \
    -p:OpenHarmonyAbi="${ABI}" \
    -p:OpenHarmonySdkRoot="${OHOS_SDK_ROOT}" \
    -p:OpenHarmonyNativeRoot="${OHOS_NATIVE_ROOT}" \
    -m:1 -nr:false
else
  echo "==> [1-2/5] Skipping dotnet publish (--skip-dotnet)"
fi

# Guard against the .NET 11 double-prefix pitfall (liblibAwAUIApp.so) and legacy default AssemblyName.
APP_SO="${PUBLISH_DIR}/libAwAUIApp.so"
if [[ ! -f "${APP_SO}" && -f "${PUBLISH_DIR}/liblibAwAUIApp.so" ]]; then
  cp "${PUBLISH_DIR}/liblibAwAUIApp.so" "${APP_SO}"
elif [[ ! -f "${APP_SO}" && -f "${PUBLISH_DIR}/liboctopus_ohos_awaui.so" ]]; then
  cp "${PUBLISH_DIR}/liboctopus_ohos_awaui.so" "${APP_SO}"
fi
if [[ ! -f "${APP_SO}" ]]; then
  echo "error: NativeAOT output ${APP_SO} not found in ${PUBLISH_DIR}" >&2
  ls -la "${PUBLISH_DIR}" >&2 || true
  exit 1
fi

echo "==> Verifying AArch64 ELF, AwAUI.HarmonyOS exports, and zero Avalonia.OpenHarmony dependencies"
ELF_INFO="$("${READELF}" --file-header --dynamic --dyn-syms --wide "${APP_SO}")"
if ! grep -q "Machine:.*AArch64" <<<"${ELF_INFO}"; then
  echo "error: ${APP_SO} is not an AArch64 ELF binary" >&2
  exit 1
fi

REQUIRED_EXPORTS=(
  octopus_ohos_init
  octopus_ohos_shutdown
  octopus_ohos_open_uri
  octopus_ohos_notify_network_changed
  awaui_ohos_surface_created
  awaui_ohos_surface_changed
  awaui_ohos_surface_destroyed
  awaui_ohos_touch
  awaui_ohos_key
  awaui_ohos_vsync
  awaui_ohos_safe_area
  awaui_ohos_lifecycle
  awaui_ohos_back_pressed
  awaui_ohos_drain_dispatcher
)
for sym in "${REQUIRED_EXPORTS[@]}"; do
  if ! grep -qw "${sym}" <<<"${ELF_INFO}"; then
    echo "error: ${APP_SO} is missing required AwAUI/Octopus export: ${sym}" >&2
    exit 1
  fi
done

FORBIDDEN_PATTERNS=(
  "avaoh_"
  "libavalonia_ohos"
  "libSkiaSharp"
  "libHarfBuzzSharp"
)
for forbidden in "${FORBIDDEN_PATTERNS[@]}"; do
  if grep -q "${forbidden}" <<<"${ELF_INFO}"; then
    echo "error: ${APP_SO} unexpectedly references forbidden legacy symbol/library '${forbidden}'" >&2
    exit 1
  fi
done

size_of() { stat -c '%s' "$1" 2>/dev/null || stat -f '%z' "$1"; }
echo "OK: verified $(size_of "${APP_SO}") bytes, AArch64 ELF, all ${#REQUIRED_EXPORTS[@]} AwAUI/Octopus exports, zero Avalonia.OpenHarmony dependencies."

echo "==> [3/5] Staging pure AwAUI HAP project at ${HAP_DIR} (zero Avalonia.OpenHarmony / Skia)"
rm -rf "${HAP_DIR}"
mkdir -p "${HAP_DIR}"
cp -R "${LEGACY_OHOS_DIR}/Hap-template/." "${HAP_DIR}/"

# Replace legacy Avalonia ArkTS/C++ entry files with the pure AwAUI.HarmonyOS host bridge.
rm -rf "${HAP_DIR}/entry/src/main/ets"
mkdir -p "${HAP_DIR}/entry/src/main/ets" "${HAP_DIR}/entry/src/main/cpp"
cp -R "${SCRIPT_DIR}/ohos-bridge/ets/." "${HAP_DIR}/entry/src/main/ets/"
cp "${SCRIPT_DIR}/ohos-bridge/cpp/CMakeLists.txt" "${HAP_DIR}/entry/src/main/cpp/CMakeLists.txt"
cp "${SCRIPT_DIR}/ohos-bridge/cpp/awaui_ohos_bridge.cpp" "${HAP_DIR}/entry/src/main/cpp/awaui_ohos_bridge.cpp"

# Stamp versionName & versionCode into AppScope/app.json5 when OCTOPUS_VERSION is provided.
if [[ -n "${OCTOPUS_VERSION:-}" && -f "${HAP_DIR}/AppScope/app.json5" ]]; then
  V_CLEAN="${OCTOPUS_VERSION#v}"
  IFS=. read -r MAJOR MINOR PATCH <<< "${V_CLEAN%%[-+]*}"
  VERSION_CODE=$(( MAJOR * 10000000 + MINOR * 100000 + PATCH ))
  python3 - "${HAP_DIR}/AppScope/app.json5" "${V_CLEAN}" "${VERSION_CODE}" <<'PY_EOF'
import re, sys
from pathlib import Path
path = Path(sys.argv[1])
version_name = sys.argv[2]
version_code = sys.argv[3]
text = path.read_text(encoding="utf-8")
text = re.sub(r'"versionName"\s*:\s*"[^"]*"', f'"versionName": "{version_name}"', text)
text = re.sub(r'"versionCode"\s*:\s*\d+', f'"versionCode": {version_code}', text)
path.write_text(text, encoding="utf-8")
PY_EOF
fi

LIBS_DIR="${HAP_DIR}/entry/libs/${ABI}"
mkdir -p "${LIBS_DIR}"
cp "${APP_SO}" "${LIBS_DIR}/libAwAUIApp.so"

# Stage OpenSSL runtime companion libs (Alpine musl-patched pair for real MobileRemote TLS & AES-GCM).
for ssl_lib in libcrypto.so.3 libssl.so.3; do
  ssl_src="${LEGACY_OHOS_DIR}/runtime-native/${ssl_lib}"
  if [[ ! -f "${ssl_src}" ]]; then
    echo "error: required OpenSSL runtime library missing: ${ssl_src}" >&2
    exit 1
  fi
  if "${READELF}" --dynamic "${ssl_src}" | grep -q "libc\.musl-"; then
    echo "error: ${ssl_src} still references musl loader DT_NEEDED; patch to libc.so first" >&2
    exit 1
  fi
  cp "${ssl_src}" "${LIBS_DIR}/${ssl_lib}"
done

# Stage optional OHOS musl terminal emulation library when present.
if [[ -f "${LEGACY_OHOS_DIR}/ghostty/dist/libghostty-vt.so" ]]; then
  cp "${LEGACY_OHOS_DIR}/ghostty/dist/libghostty-vt.so" "${LIBS_DIR}/libghostty-vt.so"
fi

echo "==> [4/5] Building HAP via ohpm + hvigorw (buildMode=${BUILD_MODE})"
if [[ -n "${OHOS_CLT_ROOT:-}" ]]; then
  export DEVECO_SDK_HOME="${OHOS_CLT_ROOT}/sdk"
else
  export DEVECO_SDK_HOME="${DEVECO_ROOT}/sdk"
fi
export JAVA_HOME="${JAVA_HOME:-}"
export HVIGOR_USER_HOME="${CACHE_DIR}/hvigor"
export OHPM_HOME="${CACHE_DIR}/ohpm"

EXTRA_PATH=""
if [[ -n "${OHOS_CLT_ROOT:-}" ]]; then
  for cand in "${OHOS_CLT_ROOT}/tool/node/bin" "${OHOS_CLT_ROOT}/tools/node/bin"; do
    if [[ -d "${cand}" ]]; then
      EXTRA_PATH="${cand}:"
      break
    fi
  done
  EXTRA_PATH="${EXTRA_PATH}${OHOS_CLT_ROOT}/bin"
else
  EXTRA_PATH="${DEVECO_ROOT}/tools/node/bin:${DEVECO_ROOT}/tools/ohpm/bin:${DEVECO_ROOT}/tools/hvigor/bin"
fi
if [[ -n "${JAVA_HOME}" ]]; then
  EXTRA_PATH="${EXTRA_PATH}:${JAVA_HOME}/bin"
fi
export PATH="${EXTRA_PATH}:${PATH}"

(
  cd "${HAP_DIR}"
  ohpm install --all
  hvigorw assembleHap --mode module -p product=default -p module=entry@default -p "buildMode=${BUILD_MODE}" --no-daemon
)

UNSIGNED_HAP="${HAP_DIR}/entry/build/default/outputs/default/entry-default-unsigned.hap"
SIGNED_HAP_PATH="${HAP_DIR}/entry/build/default/outputs/default/entry-default-signed.hap"
HAP_OUT="${UNSIGNED_HAP}"
IS_SIGNED=0

# Sign post-build with hap-sign-tool when signing materials exist (never print key/password values).
SIGN_DIR="${OHOS_SIGN_DIR:-${HOME}/.octopus/ohos-sign}"
SIGN_CERT=""
SIGN_P7B=""
SIGN_P12=""
SIGN_ALIAS=""
SIGN_PASS_FILE=""
if [[ "${BUILD_MODE}" == "release" && -f "${SIGN_DIR}/octopus-release.p7b" ]]; then
  SIGN_CERT="${SIGN_DIR}/octopus-release.cer"
  SIGN_P7B="${SIGN_DIR}/octopus-release.p7b"
  SIGN_P12="${SIGN_DIR}/octopus-ohos-release.p12"
  SIGN_ALIAS="octopus-ohos-release"
  SIGN_PASS_FILE="${SIGN_DIR}/.storepass-release"
elif [[ -f "${SIGN_DIR}/octopus-debug.p7b" ]]; then
  SIGN_CERT="${SIGN_DIR}/octopus-debug.cer"
  SIGN_P7B="${SIGN_DIR}/octopus-debug.p7b"
  SIGN_P12="${SIGN_DIR}/octopus-ohos.p12"
  SIGN_ALIAS="octopus-ohos"
  SIGN_PASS_FILE="${SIGN_DIR}/.storepass"
fi

if [[ -f "${UNSIGNED_HAP}" && -n "${SIGN_CERT}" && -f "${SIGN_PASS_FILE}" && -f "${SIGN_CERT}" && -f "${SIGN_P12}" ]]; then
  echo "==> Signing HAP with hap-sign-tool (cert=${SIGN_CERT##*/}, alias=${SIGN_ALIAS})"
  "${JAVA_HOME}/bin/java" -jar "${OHOS_SDK_ROOT}/openharmony/toolchains/lib/hap-sign-tool.jar" sign-app \
    -mode localSign \
    -keyAlias "${SIGN_ALIAS}" \
    -keyPwd "$(cat "${SIGN_PASS_FILE}")" \
    -appCertFile "${SIGN_CERT}" \
    -profileFile "${SIGN_P7B}" \
    -inFile "${UNSIGNED_HAP}" \
    -signAlg SHA256withECDSA \
    -keystoreFile "${SIGN_P12}" \
    -keystorePwd "$(cat "${SIGN_PASS_FILE}")" \
    -outFile "${SIGNED_HAP_PATH}" \
    -compatibleVersion "${API_LEVEL}"
  HAP_OUT="${SIGNED_HAP_PATH}"
  IS_SIGNED=1
fi

if [[ "${REQUIRE_SIGNED}" -eq 1 && "${IS_SIGNED}" -ne 1 ]]; then
  echo "error: signed HAP was not produced and fail-closed signing is enforced" >&2
  exit 1
fi
if [[ ! -f "${HAP_OUT}" ]]; then
  echo "error: expected HAP not produced at ${HAP_OUT}" >&2
  exit 1
fi

echo "Built AwAUI HAP: ${HAP_OUT} ($(size_of "${HAP_OUT}") bytes, signed=${IS_SIGNED})"

if [[ -n "${OUT_DIR}" ]]; then
  mkdir -p "${OUT_DIR}"
  V_TAG="${OCTOPUS_VERSION:-0.0.0-dev}"
  V_TAG="${V_TAG#v}"
  if [[ "${IS_SIGNED}" -eq 1 ]]; then
    DEST_HAP="${OUT_DIR}/Octopus-${V_TAG}-ohos-arm64.hap"
  else
    DEST_HAP="${OUT_DIR}/Octopus-${V_TAG}-ohos-arm64-unsigned.hap"
  fi
  cp "${HAP_OUT}" "${DEST_HAP}"
  echo "==> ${DEST_HAP}"
fi

if [[ "${DO_INSTALL}" -eq 1 ]]; then
  echo "==> [5/5] Installing HAP on HarmonyOS device/emulator via hdc"
  "${HDC}" install "${HAP_OUT}"
  if [[ "${DO_LAUNCH}" -eq 1 ]]; then
    echo "==> Launching ${BUNDLE_NAME}/${ABILITY_NAME}"
    "${HDC}" shell aa start -b "${BUNDLE_NAME}" -a "${ABILITY_NAME}"
  fi
else
  echo "==> [5/5] Skipping hdc install (--no-install)"
fi
