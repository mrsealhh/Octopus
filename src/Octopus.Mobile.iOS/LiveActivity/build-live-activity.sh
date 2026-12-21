#!/usr/bin/env bash
set -euo pipefail

# Compiles the shared Swift ActivityKit / WidgetKit bridge (libOctopusLiveActivityBridge.a) and
# WidgetKit + iOS 18 Control Center Extension bundle (OctopusLiveActivity.appex) with a single shared
# Swift module name ("OctopusLiveActivity") so ActivityKit matches ActivityAttributes across processes
# and AppIntents metadata is embedded for Control Center discovery.
#
# Usage: build-live-activity.sh <iossimulator-arm64|iossimulator-x64|ios-arm64> <output-dir>

RID="${1:-iossimulator-arm64}"
OUT_DIR_RAW="${2:?output dir required}"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

mkdir -p "$OUT_DIR_RAW"
OUT_DIR="$(cd "$OUT_DIR_RAW" && pwd)"

case "$RID" in
  iossimulator-arm64)
    SDK_NAME="iphonesimulator"
    TARGET="arm64-apple-ios16.2-simulator"
    PLATFORM_FAMILY="iOS"
    ;;
  iossimulator-x64)
    SDK_NAME="iphonesimulator"
    TARGET="x86_64-apple-ios16.2-simulator"
    PLATFORM_FAMILY="iOS"
    ;;
  ios-arm64)
    SDK_NAME="iphoneos"
    TARGET="arm64-apple-ios16.2"
    PLATFORM_FAMILY="iOS"
    ;;
  *)
    echo "Unsupported RuntimeIdentifier for Live Activity: $RID" >&2
    exit 1
    ;;
esac

SDK_PATH="$(xcrun --sdk "$SDK_NAME" --show-sdk-path)"
DEV_DIR="$(xcode-select -p)"
TOOLCHAIN_DIR="$DEV_DIR/Toolchains/XcodeDefault.xctoolchain"
OBJ_DIR="$OUT_DIR/obj"
CONSTVALS_DIR="$OUT_DIR/constvals"
APPEX_DIR="$OUT_DIR/OctopusLiveActivity.appex"

mkdir -p "$OBJ_DIR" "$CONSTVALS_DIR" "$APPEX_DIR"

# 1. Host-side static library (linked into main .NET iOS app executable)
xcrun --sdk "$SDK_NAME" swiftc \
  -sdk "$SDK_PATH" \
  -target "$TARGET" \
  -module-name OctopusLiveActivity \
  -parse-as-library \
  -whole-module-optimization \
  -O \
  -c \
  -o "$OBJ_DIR/OctopusLiveActivityBridge.o" \
  "$SCRIPT_DIR/OctopusLiveActivityAttributes.swift" \
  "$SCRIPT_DIR/OctopusWidgetSharedStore.swift" \
  "$SCRIPT_DIR/OctopusLiveActivityBridge.swift"

xcrun libtool -static -o "$OUT_DIR/libOctopusLiveActivityBridge.a" "$OBJ_DIR/OctopusLiveActivityBridge.o"

# 2. Native SwiftUI WidgetKit + iOS 18 Control Center Extension (.appex)
EXT_SOURCES=(
  "$SCRIPT_DIR/OctopusLiveActivityAttributes.swift"
  "$SCRIPT_DIR/OctopusWidgetSharedStore.swift"
  "$SCRIPT_DIR/OctopusHomeWidgets.swift"
  "$SCRIPT_DIR/OctopusControlCenterWidgets.swift"
  "$SCRIPT_DIR/OctopusLiveActivityWidget.swift"
)

OUTPUT_FILE_MAP="$OBJ_DIR/ext-output-file-map.json"
SOURCE_LIST="$OBJ_DIR/ext-sources.txt"
CONST_LIST="$OBJ_DIR/ext-constvals.txt"

rm -f "$SOURCE_LIST" "$CONST_LIST"
{
  printf '{\n'
  for i in "${!EXT_SOURCES[@]}"; do
    src="${EXT_SOURCES[$i]}"
    base="$(basename "$src" .swift)"
    obj="$OBJ_DIR/ext-${base}.o"
    cv="$CONSTVALS_DIR/${base}.swiftconstvalues"
    printf '%s\n' "$src" >> "$SOURCE_LIST"
    printf '%s\n' "$cv" >> "$CONST_LIST"
    comma=","
    if [ "$i" -eq $(( ${#EXT_SOURCES[@]} - 1 )) ]; then
      comma=""
    fi
    printf '  "%s": { "object": "%s", "const-values": "%s" }%s\n' "$src" "$obj" "$cv" "$comma"
  done
  printf '}\n'
} > "$OUTPUT_FILE_MAP"

CONST_PROTOCOLS_JSON="$OBJ_DIR/const-protocols.json"
cat > "$CONST_PROTOCOLS_JSON" <<'JSON'
[
  "AppEntity",
  "AppEnum",
  "AppIntent",
  "AppIntentsPackage",
  "AppShortcutProviding",
  "AppShortcutsProvider",
  "EntityQuery",
  "IntentValueQuery",
  "SetValueIntent"
]
JSON

xcrun --sdk "$SDK_NAME" swiftc \
  -sdk "$SDK_PATH" \
  -target "$TARGET" \
  -module-name OctopusLiveActivity \
  -parse-as-library \
  -application-extension \
  -O \
  -const-gather-protocols-list "$CONST_PROTOCOLS_JSON" \
  -emit-const-values \
  -output-file-map "$OUTPUT_FILE_MAP" \
  -Xlinker -e -Xlinker _NSExtensionMain \
  -framework Foundation \
  -framework SwiftUI \
  -framework WidgetKit \
  -framework ActivityKit \
  -framework AppIntents \
  -o "$APPEX_DIR/OctopusLiveActivity" \
  "${EXT_SOURCES[@]}"

# 3. Extract AppIntents metadata bundle (Metadata.appintents) required by iOS 18+ Control Center
METADATA_PROCESSOR="$TOOLCHAIN_DIR/usr/bin/appintentsmetadataprocessor"
if [ -x "$METADATA_PROCESSOR" ]; then
  XCODE_BUILD_VER="$(xcodebuild -version 2>/dev/null | awk '/Build version/ { print $3; exit }' || echo "16A242d")"
  rm -rf "$APPEX_DIR/Metadata.appintents"

  "$METADATA_PROCESSOR" \
    --output "$APPEX_DIR" \
    --toolchain-dir "$TOOLCHAIN_DIR" \
    --module-name OctopusLiveActivity \
    --sdk-root "$SDK_PATH" \
    --xcode-version "$XCODE_BUILD_VER" \
    --platform-family "$PLATFORM_FAMILY" \
    --deployment-target 16.2 \
    --target-triple "$TARGET" \
    --source-file-list "$SOURCE_LIST" \
    --swift-const-vals-list "$CONST_LIST" \
    --deployment-aware-processing \
    --no-app-shortcuts-localization \
    --force
fi

cp "$SCRIPT_DIR/ExtensionInfo.plist" "$APPEX_DIR/Info.plist"
codesign --force --sign - "$APPEX_DIR" >/dev/null 2>&1 || true

echo "Built iOS Widgets & Control Center ($RID): $OUT_DIR/libOctopusLiveActivityBridge.a + $APPEX_DIR"
