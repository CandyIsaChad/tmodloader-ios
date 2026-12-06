#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
WORK_DIR="${WORK_DIR:-$ROOT_DIR/deps-ios/coreclr-build}"
RUNTIME_DIR="$WORK_DIR/runtime"
OUT_DIR="$ROOT_DIR/coreclr-ios-arm64-txm"
ARCHIVE_PATH="$ROOT_DIR/coreclr-ios-arm64-txm.tar.gz"
BUILD_MODE="${BUILD_MODE:-full}"

RUNTIME_COMMIT="6d574553e558082e62acb45eec182efb57f44762"

rm -rf "$RUNTIME_DIR" "$OUT_DIR" "$ARCHIVE_PATH"
mkdir -p "$RUNTIME_DIR" "$OUT_DIR/native" "$OUT_DIR/include" "$OUT_DIR/managed"

if [ "$BUILD_MODE" = "corelib_only" ] || [ "$BUILD_MODE" = "native_only" ]; then
    echo "==> Downloading existing coreclr-ios-arm64-txm.tar.gz from release coreclr-ios-txm..."
    gh release download coreclr-ios-txm --pattern coreclr-ios-arm64-txm.tar.gz --dir "$ROOT_DIR" --clobber
    tar -C "$ROOT_DIR" -xzf "$ARCHIVE_PATH"
    rm -f "$ARCHIVE_PATH"
fi

echo "==> Fetching dotnet/runtime @ $RUNTIME_COMMIT..."
git -C "$RUNTIME_DIR" init
git -C "$RUNTIME_DIR" remote add origin https://github.com/dotnet/runtime.git
git -C "$RUNTIME_DIR" fetch --depth 1 origin "$RUNTIME_COMMIT"
git -C "$RUNTIME_DIR" checkout FETCH_HEAD

echo "==> Applying CoreCLR TXM split-W^X patches..."
python3 "$ROOT_DIR/scripts/patch-coreclr-txm.py" "$RUNTIME_DIR"

CORECLR_BIN_DIR="$RUNTIME_DIR/artifacts/bin/coreclr/ios.arm64.Release"

if [ "$BUILD_MODE" = "corelib_only" ]; then
    echo "==> Building clr.corelib only for ios-arm64 (Release, dynamiccodecompiled=true)..."
    (
        cd "$RUNTIME_DIR"
        ./build.sh clr.corelib -os ios -arch arm64 -cross -c Release --dynamiccodecompiled true /p:FeatureInterpreter=false
    )
elif [ "$BUILD_MODE" = "native_only" ]; then
    echo "==> Building clr.native only for ios-arm64 (Release, dynamiccodecompiled=true)..."
    (
        cd "$RUNTIME_DIR"
        ./build.sh clr.native -os ios -arch arm64 -cross -c Release --dynamiccodecompiled true -cmakeargs "-DFEATURE_INTERPRETER=0" /p:FeatureInterpreter=false
    )

    echo "==> Updating native CoreCLR artifacts in $OUT_DIR..."
    cp "$RUNTIME_DIR/src/coreclr/hosts/inc/coreclrhost.h" "$OUT_DIR/include/"
    if [ -d "$CORECLR_BIN_DIR" ]; then
        find "$CORECLR_BIN_DIR" -maxdepth 2 \( -name "*.dylib" -o -name "*.a" \) -exec cp -P {} "$OUT_DIR/native/" \;
    fi
else
    echo "==> Building CoreCLR + RyuJIT + BCL for ios-arm64 (Release, dynamiccodecompiled=true)..."
    (
        cd "$RUNTIME_DIR"
        ./build.sh clr.native+clr.corelib+libs -os ios -arch arm64 -cross -c Release --dynamiccodecompiled true -cmakeargs "-DFEATURE_INTERPRETER=0" /p:FeatureInterpreter=false
    )

    echo "==> Collecting native & BCL artifacts into $OUT_DIR..."
    cp "$RUNTIME_DIR/src/coreclr/hosts/inc/coreclrhost.h" "$OUT_DIR/include/"

    if [ -d "$CORECLR_BIN_DIR" ]; then
        find "$CORECLR_BIN_DIR" -maxdepth 2 \( -name "*.dylib" -o -name "*.a" \) -exec cp -P {} "$OUT_DIR/native/" \;
    fi

    find "$RUNTIME_DIR/artifacts/bin/native" -maxdepth 4 \( -name "libSystem.*.dylib" -o -name "libSystem.*.a" -o -name "libbrotli*.a" -o -name "libz*.a" \) ! -name "*.Aot.a" -exec cp -P {} "$OUT_DIR/native/" \; 2>/dev/null || true

    while IFS= read -r dll; do
        base="$(basename "$dll")"
        if [ ! -f "$OUT_DIR/managed/$base" ]; then
            cp "$dll" "$OUT_DIR/managed/"
        fi
    done < <(find "$RUNTIME_DIR/artifacts/bin/runtime" -maxdepth 3 -name "*.dll" 2>/dev/null)
fi

if [ -f "$CORECLR_BIN_DIR/IL/System.Private.CoreLib.dll" ]; then
    cp "$CORECLR_BIN_DIR/IL/System.Private.CoreLib.dll" "$OUT_DIR/managed/System.Private.CoreLib.dll"
elif [ -f "$CORECLR_BIN_DIR/System.Private.CoreLib.dll" ]; then
    cp "$CORECLR_BIN_DIR/System.Private.CoreLib.dll" "$OUT_DIR/managed/System.Private.CoreLib.dll"
fi

if [ ! -f "$OUT_DIR/native/libcoreclr.dylib" ]; then
    echo "ERROR: libcoreclr.dylib was not found under $OUT_DIR/native/" >&2
    exit 1
fi

if ! nm -gU "$OUT_DIR/native/libcoreclr.dylib" | grep -q coreclr_txm_set_jit_pool; then
    echo "ERROR: coreclr_txm_set_jit_pool export missing from libcoreclr.dylib" >&2
    exit 1
fi

if [ ! -f "$OUT_DIR/managed/System.Private.CoreLib.dll" ]; then
    echo "ERROR: System.Private.CoreLib.dll was not found under $CORECLR_BIN_DIR" >&2
    exit 1
fi

echo "==> System.Private.CoreLib.dll:"
ls -lh "$OUT_DIR/managed/System.Private.CoreLib.dll"
echo "==> Native manifest:"
ls -lh "$OUT_DIR/native/"
echo "==> Managed DLL count: $(find "$OUT_DIR/managed" -name '*.dll' | wc -l)"

tar -C "$ROOT_DIR" -czf "$ARCHIVE_PATH" coreclr-ios-arm64-txm
ls -lh "$ARCHIVE_PATH"
