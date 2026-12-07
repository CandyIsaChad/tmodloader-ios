#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DEPS_DIR="$ROOT_DIR/deps-ios"
SRC_DIR="$DEPS_DIR/src"
BUILD_DIR="$DEPS_DIR/build"
INSTALL_DIR="$DEPS_DIR/install"

SDL3_TAG="release-3.4.22"
SDL2_COMPAT_TAG="release-2.32.74"
FNA3D_COMMIT="05bf025e5bec5cc9aa8eeee5298c37c8cb10ac7d"
FAUDIO_TAG="26.12"

rm -rf "$INSTALL_DIR/lib"
mkdir -p "$SRC_DIR" "$BUILD_DIR" "$INSTALL_DIR/include" "$INSTALL_DIR/lib"

fix_sdl3_dep_rpath() {
    local dylib="$1"
    local old_dep
    old_dep=$(otool -L "$dylib" | awk '/libSDL3/ {print $1; exit}')
    if [ -n "$old_dep" ] && [ "$old_dep" != "@rpath/libSDL3.dylib" ]; then
        install_name_tool -change "$old_dep" "@rpath/libSDL3.dylib" "$dylib"
    fi
}

echo "==> 1/4 Building SDL3 ($SDL3_TAG) shared dylib for ios-arm64..."
if [ ! -d "$SRC_DIR/SDL" ]; then
    git clone --depth 1 --branch "$SDL3_TAG" https://github.com/libsdl-org/SDL.git "$SRC_DIR/SDL"
fi

cmake -S "$SRC_DIR/SDL" -B "$BUILD_DIR/SDL" -G Ninja \
    -DCMAKE_SYSTEM_NAME=iOS \
    -DCMAKE_OSX_SYSROOT=iphoneos \
    -DCMAKE_OSX_ARCHITECTURES=arm64 \
    -DCMAKE_OSX_DEPLOYMENT_TARGET=16.0 \
    -DCMAKE_BUILD_TYPE=Release \
    -DCMAKE_INSTALL_NAME_DIR=@rpath \
    -DSDL_SHARED=ON \
    -DSDL_STATIC=OFF \
    -DSDL_OPENGLES=OFF \
    -DSDL_TESTS=OFF \
    -DSDL_TEST_LIBRARY=OFF \
    -DSDL_EXAMPLES=OFF \
    -DCMAKE_INSTALL_PREFIX="$INSTALL_DIR"

cmake --build "$BUILD_DIR/SDL"
cmake --install "$BUILD_DIR/SDL"

REAL_SDL3=$(find "$INSTALL_DIR/lib" "$BUILD_DIR/SDL" -maxdepth 2 -name "libSDL3*.dylib" -type f | head -n 1)
if [ -z "$REAL_SDL3" ]; then
    echo "ERROR: libSDL3 dylib not found after build" >&2
    exit 1
fi
cp "$REAL_SDL3" "$INSTALL_DIR/lib/libSDL3.dylib.tmp"
rm -f "$INSTALL_DIR/lib"/libSDL3*.dylib
mv "$INSTALL_DIR/lib/libSDL3.dylib.tmp" "$INSTALL_DIR/lib/libSDL3.dylib"
install_name_tool -id "@rpath/libSDL3.dylib" "$INSTALL_DIR/lib/libSDL3.dylib"

echo "==> 2/4 Building sdl2-compat ($SDL2_COMPAT_TAG) shared dylib for ios-arm64..."
if [ ! -d "$SRC_DIR/sdl2-compat" ]; then
    git clone --depth 1 --branch "$SDL2_COMPAT_TAG" https://github.com/libsdl-org/sdl2-compat.git "$SRC_DIR/sdl2-compat"
fi

python3 - "$SRC_DIR/sdl2-compat/CMakeLists.txt" "$SRC_DIR/sdl2-compat/src/sdl2_compat_objc.m" "$SRC_DIR/sdl2-compat/src/sdl2_protos.h" "$SRC_DIR/sdl2-compat/src/sdl3_syms.h" "$SRC_DIR/sdl2-compat/src/sdl2_compat.c" << 'PYEOF'
import pathlib, sys

cmake_path = pathlib.Path(sys.argv[1])
cmake_txt = cmake_path.read_text()
if '"-Wl,-framework,Foundation"' not in cmake_txt:
    if '"-Wl,-framework,AppKit"' not in cmake_txt:
        raise RuntimeError("AppKit link anchor not found in sdl2-compat CMakeLists.txt")
    cmake_txt = cmake_txt.replace(
        '"-Wl,-framework,AppKit"',
        '"-Wl,-framework,Foundation"',
        1,
    )
cmake_path.write_text(cmake_txt)

objc_path = pathlib.Path(sys.argv[2])
objc_txt = objc_path.read_text()
if "TARGET_OS_IPHONE" not in objc_txt:
    anchor = "#if defined(__APPLE__)"
    if anchor not in objc_txt:
        raise RuntimeError("__APPLE__ anchor not found in sdl2_compat_objc.m")
    ios_impl = """#if defined(__APPLE__)
#include <TargetConditionals.h>
#if TARGET_OS_IPHONE
#import <Foundation/Foundation.h>

#if __GNUC__ >= 4
#define SDL2_PRIVATE __attribute__((visibility("hidden")))
#else
#define SDL2_PRIVATE __private_extern__
#endif

SDL2_PRIVATE void SDL2Compat_NSLog(const char *prefix, const char *text)
{
    @autoreleasepool {
        NSString *nsText = text ? [NSString stringWithUTF8String:text] : @"";
        if (prefix && *prefix) {
            NSString *nsPrefix = [NSString stringWithUTF8String:prefix];
            NSLog(@"%@%@", nsPrefix, nsText);
        } else {
            NSLog(@"%@", nsText);
        }
    }
}

SDL2_PRIVATE void error_dialog(const char *errorMsg)
{
    @autoreleasepool {
        NSLog(@"[SDL2-compat Fatal] %s", errorMsg ? errorMsg : "(null)");
    }
}
#else
#include <Cocoa/Cocoa.h>"""
    objc_txt = objc_txt.replace(anchor + "\n#include <Cocoa/Cocoa.h>", ios_impl, 1)
    end_anchor = "#endif\n\n/* vi:"
    if end_anchor not in objc_txt:
        objc_txt = objc_txt.rstrip() + "\n#endif\n"
    else:
        objc_txt = objc_txt.replace(end_anchor, "#endif\n#endif\n\n/* vi:", 1)
    objc_path.write_text(objc_txt)

protos_path = pathlib.Path(sys.argv[3])
protos_txt = protos_path.read_text()
old_proto = "SDL2_PROTO(int,iPhoneSetAnimationCallback,(SDL_Window *a, int b, void (SDLCALL *c)(void *))"
new_proto = "SDL2_PROTO(int,iPhoneSetAnimationCallback,(SDL_Window *a, int b, void (SDLCALL *c)(void *), void *d))"
if new_proto not in protos_txt:
    if old_proto not in protos_txt:
        raise RuntimeError("iPhoneSetAnimationCallback anchor not found in sdl2_protos.h")
    protos_txt = protos_txt.replace(old_proto, new_proto, 1)
    protos_path.write_text(protos_txt)

syms_path = pathlib.Path(sys.argv[4])
syms_txt = syms_path.read_text()
old_sym = "SDL3_SYM(void,iPhoneSetEventPump,SetiOSEventPump,(bool a),(a),)"
new_sym = "SDL3_SYM(void,SetiOSEventPump,(bool a),(a),)"
if new_sym not in syms_txt:
    if old_sym not in syms_txt:
        raise RuntimeError("SetiOSEventPump anchor not found in sdl3_syms.h")
    syms_txt = syms_txt.replace(old_sym, new_sym, 1)
    syms_path.write_text(syms_txt)

compat_path = pathlib.Path(sys.argv[5])
compat_txt = compat_path.read_text()
old_gl = "#include <SDL3/SDL_opengl.h>\n#include <SDL3/SDL_opengl_glext.h>"
new_gl = """#ifdef SDL_PLATFORM_IOS
#ifndef GLAPIENTRY
#define GLAPIENTRY
#endif
typedef unsigned int GLenum;
typedef unsigned int GLuint;
#ifndef GL_TEXTURE0
#define GL_TEXTURE0 0x84C0
#define GL_TEXTURE1 0x84C1
#define GL_TEXTURE2 0x84C2
#endif
#ifndef GL_TEXTURE0_ARB
#define GL_TEXTURE0_ARB 0x84C0
#define GL_TEXTURE1_ARB 0x84C1
#define GL_TEXTURE2_ARB 0x84C2
#endif
#else
#include <SDL3/SDL_opengl.h>
#include <SDL3/SDL_opengl_glext.h>
#endif"""
if "#ifdef SDL_PLATFORM_IOS\n#ifndef GLAPIENTRY" not in compat_txt:
    if old_gl not in compat_txt:
        raise RuntimeError("SDL_opengl include anchor not found in sdl2_compat.c")
    compat_txt = compat_txt.replace(old_gl, new_gl, 1)
    compat_path.write_text(compat_txt)
PYEOF

cmake -S "$SRC_DIR/sdl2-compat" -B "$BUILD_DIR/sdl2-compat" -G Ninja \
    -DCMAKE_SYSTEM_NAME=iOS \
    -DCMAKE_OSX_SYSROOT=iphoneos \
    -DCMAKE_OSX_ARCHITECTURES=arm64 \
    -DCMAKE_OSX_DEPLOYMENT_TARGET=16.0 \
    -DCMAKE_BUILD_TYPE=Release \
    -DCMAKE_INSTALL_NAME_DIR=@rpath \
    -DSDL2COMPAT_TESTS=OFF \
    -DSDL2COMPAT_INSTALL=OFF \
    -DSDL2COMPAT_X11=OFF \
    -DSDL3_INCLUDE_DIRS="$INSTALL_DIR/include"

cmake --build "$BUILD_DIR/sdl2-compat" --target SDL2

REAL_SDL2=$(find "$BUILD_DIR/sdl2-compat" -maxdepth 2 -name "libSDL2*.dylib" -type f | head -n 1)
if [ -z "$REAL_SDL2" ]; then
    echo "ERROR: libSDL2 dylib not found after build" >&2
    exit 1
fi
cp "$REAL_SDL2" "$INSTALL_DIR/lib/libSDL2.dylib"
install_name_tool -id "@rpath/libSDL2.dylib" "$INSTALL_DIR/lib/libSDL2.dylib"

echo "==> 3/4 Building FNA3D ($FNA3D_COMMIT) shared dylib for ios-arm64..."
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
    -DCMAKE_INSTALL_NAME_DIR=@rpath \
    -DBUILD_SHARED_LIBS=ON \
    -DBUILD_SDL3=ON \
    -DSDL3_INCLUDE_DIRS="$INSTALL_DIR/include" \
    -DSDL3_LIBRARIES="$INSTALL_DIR/lib/libSDL3.dylib"

cmake --build "$BUILD_DIR/FNA3D"

REAL_FNA3D=$(find "$BUILD_DIR/FNA3D" -maxdepth 2 -name "libFNA3D*.dylib" -type f | head -n 1)
if [ -z "$REAL_FNA3D" ]; then
    echo "ERROR: libFNA3D dylib not found after build" >&2
    exit 1
fi
cp "$REAL_FNA3D" "$INSTALL_DIR/lib/libFNA3D.dylib"
install_name_tool -id "@rpath/libFNA3D.dylib" "$INSTALL_DIR/lib/libFNA3D.dylib"
fix_sdl3_dep_rpath "$INSTALL_DIR/lib/libFNA3D.dylib"
cp "$SRC_DIR/FNA3D/include/FNA3D.h" "$INSTALL_DIR/include/FNA3D.h"
cp "$SRC_DIR/FNA3D/include/FNA3D_Image.h" "$INSTALL_DIR/include/FNA3D_Image.h"

echo "==> 4/4 Building FAudio ($FAUDIO_TAG) shared dylib for ios-arm64..."
if [ ! -d "$SRC_DIR/FAudio" ]; then
    git clone --depth 1 --branch "$FAUDIO_TAG" https://github.com/FNA-XNA/FAudio.git "$SRC_DIR/FAudio"
fi

python3 - "$SRC_DIR/FAudio/CMakeLists.txt" << 'PYEOF'
import pathlib, sys

p = pathlib.Path(sys.argv[1])
txt = p.read_text()
txt = txt.replace(
    "\tset(CMAKE_OSX_DEPLOYMENT_TARGET 10.9)\n",
    "\tif(NOT IOS)\n\t\tset(CMAKE_OSX_DEPLOYMENT_TARGET 10.9)\n\tendif()\n",
)
p.write_text(txt)
PYEOF

cmake -S "$SRC_DIR/FAudio" -B "$BUILD_DIR/FAudio" -G Ninja \
    -DCMAKE_SYSTEM_NAME=iOS \
    -DCMAKE_OSX_SYSROOT=iphoneos \
    -DCMAKE_OSX_ARCHITECTURES=arm64 \
    -DCMAKE_OSX_DEPLOYMENT_TARGET=16.0 \
    -DCMAKE_BUILD_TYPE=Release \
    -DCMAKE_INSTALL_NAME_DIR=@rpath \
    -DBUILD_SHARED_LIBS=ON \
    -DBUILD_SDL3=ON \
    -DBUILD_UTILS=OFF \
    -DBUILD_TESTS=OFF \
    -DSDL3_INCLUDE_DIRS="$INSTALL_DIR/include" \
    -DSDL3_LIBRARIES="$INSTALL_DIR/lib/libSDL3.dylib"

cmake --build "$BUILD_DIR/FAudio"

REAL_FAUDIO=$(find "$BUILD_DIR/FAudio" -maxdepth 2 -name "libFAudio*.dylib" -type f | head -n 1)
if [ -z "$REAL_FAUDIO" ]; then
    echo "ERROR: libFAudio dylib not found after build" >&2
    exit 1
fi
cp "$REAL_FAUDIO" "$INSTALL_DIR/lib/libFAudio.dylib"
install_name_tool -id "@rpath/libFAudio.dylib" "$INSTALL_DIR/lib/libFAudio.dylib"
fix_sdl3_dep_rpath "$INSTALL_DIR/lib/libFAudio.dylib"

echo "==> Done! Installed headers and shared dylibs in $INSTALL_DIR:"
ls -lh "$INSTALL_DIR/lib"
otool -L "$INSTALL_DIR/lib/"*.dylib
