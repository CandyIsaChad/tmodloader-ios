#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DEPS_DIR="$ROOT_DIR/deps-ios"
SRC_DIR="$DEPS_DIR/src"
BUILD_DIR="$DEPS_DIR/build"
INSTALL_DIR="$DEPS_DIR/install"

SDL3_TAG="release-3.4.22"
FNA3D_COMMIT="05bf025e5bec5cc9aa8eeee5298c37c8cb10ac7d"

mkdir -p "$SRC_DIR" "$BUILD_DIR" "$INSTALL_DIR/include" "$INSTALL_DIR/lib"

echo "==> Building SDL3 ($SDL3_TAG) for ios-arm64..."
if [ ! -d "$SRC_DIR/SDL" ]; then
    git clone --depth 1 --branch "$SDL3_TAG" https://github.com/libsdl-org/SDL.git "$SRC_DIR/SDL"
fi

cmake -S "$SRC_DIR/SDL" -B "$BUILD_DIR/SDL" -G Ninja \
    -DCMAKE_SYSTEM_NAME=iOS \
    -DCMAKE_OSX_SYSROOT=iphoneos \
    -DCMAKE_OSX_ARCHITECTURES=arm64 \
    -DCMAKE_OSX_DEPLOYMENT_TARGET=16.0 \
    -DCMAKE_BUILD_TYPE=Release \
    -DSDL_SHARED=OFF \
    -DSDL_STATIC=ON \
    -DSDL_OPENGLES=OFF \
    -DSDL_TESTS=OFF \
    -DSDL_TEST_LIBRARY=OFF \
    -DSDL_EXAMPLES=OFF \
    -DCMAKE_INSTALL_PREFIX="$INSTALL_DIR"

cmake --build "$BUILD_DIR/SDL"
cmake --install "$BUILD_DIR/SDL"

echo "==> Building FNA3D ($FNA3D_COMMIT) for ios-arm64..."
if [ ! -d "$SRC_DIR/FNA3D" ]; then
    git clone https://github.com/FNA-XNA/FNA3D.git "$SRC_DIR/FNA3D"
fi
git -C "$SRC_DIR/FNA3D" checkout "$FNA3D_COMMIT"
git -C "$SRC_DIR/FNA3D" submodule update --init --recursive

python3 - "$SRC_DIR/FNA3D/CMakeLists.txt" << 'PYEOF'
import pathlib, sys

p = pathlib.Path(sys.argv[1])
txt = p.read_text()

txt = txt.replace(
    "\tset(CMAKE_OSX_DEPLOYMENT_TARGET 10.9)\n",
    "\tif(NOT IOS)\n\t\tset(CMAKE_OSX_DEPLOYMENT_TARGET 10.9)\n\tendif()\n",
)
txt = txt.replace(
    "add_definitions(\n\t-DFNA3D_DRIVER_OPENGL\n)",
    "if(NOT IOS)\n\tadd_definitions(\n\t\t-DFNA3D_DRIVER_OPENGL\n\t)\nendif()",
)
txt = txt.replace(
    "\tsrc/FNA3D_Driver_OpenGL.c\n",
    "",
)
p.write_text(txt)
PYEOF

cmake -S "$SRC_DIR/FNA3D" -B "$BUILD_DIR/FNA3D" -G Ninja \
    -DCMAKE_SYSTEM_NAME=iOS \
    -DCMAKE_OSX_SYSROOT=iphoneos \
    -DCMAKE_OSX_ARCHITECTURES=arm64 \
    -DCMAKE_OSX_DEPLOYMENT_TARGET=16.0 \
    -DCMAKE_BUILD_TYPE=Release \
    -DBUILD_SHARED_LIBS=OFF \
    -DBUILD_SDL3=ON \
    -DSDL3_INCLUDE_DIRS="$INSTALL_DIR/include" \
    -DSDL3_LIBRARIES="$INSTALL_DIR/lib/libSDL3.a"

cmake --build "$BUILD_DIR/FNA3D"

cp "$BUILD_DIR/FNA3D/libFNA3D.a" "$INSTALL_DIR/lib/libFNA3D.a"
cp "$BUILD_DIR/FNA3D/libmojoshader.a" "$INSTALL_DIR/lib/libmojoshader.a"
cp "$SRC_DIR/FNA3D/include/FNA3D.h" "$INSTALL_DIR/include/FNA3D.h"
cp "$SRC_DIR/FNA3D/include/FNA3D_Image.h" "$INSTALL_DIR/include/FNA3D_Image.h"

echo "==> Done! Installed headers and static libs in $INSTALL_DIR"
ls -lh "$INSTALL_DIR/lib"
