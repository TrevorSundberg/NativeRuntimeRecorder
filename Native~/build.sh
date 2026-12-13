#!/usr/bin/env bash
# Builds the native plugin for one target and installs it into Runtime/Plugins.
# Downloads pinned, unmodified libvpx, Opus and libwebm sources into the build directory.
#
#   windows-x64 windows-arm64      MinGW-w64 (llvm-mingw for ARM64), Linux/WSL host
#   linux-x64                      Linux host (see linux.Dockerfile for the glibc baseline)
#   android-arm64-v8a android-armeabi-v7a android-x86_64   ANDROID_NDK_HOME, Linux/macOS host
#   macos                          universal arm64 + x86_64 dylib, macOS host
#   ios-arm64                      static library, macOS host
set -euo pipefail
target=${1:?"Usage: $0 <windows-x64|windows-arm64|linux-x64|android-arm64-v8a|android-armeabi-v7a|android-x86_64|macos|ios-arm64>"}
root=$(cd "$(dirname "$0")/.." && pwd)
native="$root/Native~"
build=${NRR_BUILD_DIR:-"$native/build"}
jobs=${NRR_BUILD_JOBS:-$(getconf _NPROCESSORS_ONLN)}
plugins=${NRR_PLUGINS_DIR:-"$root/Runtime/Plugins"}

fetch() {
    local name=$1 url=$2
    if [[ ! -d "$build/src/$name" ]]; then
        mkdir -p "$build/src/$name"
        curl -fsSL --retry 3 "$url" | tar -xz --strip-components=1 -C "$build/src/$name"
    fi
}
fetch vpx https://github.com/webmproject/libvpx/archive/refs/tags/v1.15.2.tar.gz
opus_version=1.5.2
fetch opus "https://github.com/xiph/opus/archive/refs/tags/v${opus_version}.tar.gz"
fetch webm https://github.com/webmproject/libwebm/archive/6184f4484a826724b5293837134ab9492261b941.tar.gz

# Builds libvpx, Opus and the plugin for one architecture into $work/plugin.
compile() {
    local work="$build/$1" prefix="$build/$1/codecs"
    mkdir -p "$work/vpx"
    (cd "$work/vpx"
        "$build/src/vpx/configure" "${vpx_args[@]}" --disable-examples --disable-tools --disable-docs \
            --disable-unit-tests --disable-vp8 --disable-vp9-decoder --enable-pic --prefix="$prefix"
        make -j "$jobs"
        make install)
    cmake -S "$build/src/opus" -B "$work/opus" -G Ninja "${cmake_args[@]}" -DCMAKE_INSTALL_PREFIX="$prefix" \
        -DOPUS_PACKAGE_VERSION="$opus_version" -DOPUS_BUILD_TESTING=OFF -DOPUS_BUILD_PROGRAMS=OFF -DBUILD_SHARED_LIBS=OFF
    cmake --build "$work/opus" --parallel "$jobs"
    cmake --install "$work/opus"
    cmake -S "$native" -B "$work/project" -G Ninja "${cmake_args[@]}" -DCMAKE_INSTALL_PREFIX="$work/plugin" \
        -DCODEC_PREFIX="$prefix" -DWEBM_SOURCE="$build/src/webm"
    cmake --build "$work/project" --parallel "$jobs"
    cmake --install "$work/project" --strip
}

cmake_args=(-DCMAKE_BUILD_TYPE=Release -DCMAKE_POSITION_INDEPENDENT_CODE=ON)
vpx_args=()
unset CROSS
case "$target" in
    windows-x64|windows-arm64)
        if [[ $target == windows-x64 ]]; then
            export CROSS=x86_64-w64-mingw32-; vpx_args+=(--target=x86_64-win64-gcc); processor=AMD64; output=Windows/x86_64
        else
            export CROSS=aarch64-w64-mingw32-; vpx_args+=(--target=arm64-win64-gcc); processor=aarch64; output=Windows/ARM64
            # Every Windows ARM64 CPU has NEON; Opus has no MinGW runtime detection for it.
            cmake_args+=(-DOPUS_MAY_HAVE_NEON=OFF -DOPUS_PRESUME_NEON=ON)
        fi
        cmake_args+=(-DCMAKE_SYSTEM_NAME=Windows -DCMAKE_SYSTEM_PROCESSOR=$processor
            -DCMAKE_C_COMPILER=${CROSS}gcc -DCMAKE_CXX_COMPILER=${CROSS}g++)
        compile "$target"
        library=native_runtime_recorder.dll
        ;;
    linux-x64)
        vpx_args+=(--target=x86_64-linux-gcc)
        compile "$target"
        output=Linux/x86_64; library=libnative_runtime_recorder.so
        ;;
    android-*)
        abi=${target#android-}
        ndk=${ANDROID_NDK_HOME:?"Set ANDROID_NDK_HOME"}
        bin=$(echo "$ndk"/toolchains/llvm/prebuilt/*/bin)
        case "$abi" in
            arm64-v8a) triple=aarch64-linux-android; vpx_args+=(--target=arm64-android-gcc) ;;
            armeabi-v7a) triple=armv7a-linux-androideabi; vpx_args+=(--target=armv7-android-gcc) ;;
            x86_64) triple=x86_64-linux-android; vpx_args+=(--target=x86_64-android-gcc) ;;
            *) echo "Unknown Android ABI: $abi" >&2; exit 1 ;;
        esac
        export CC="$bin/${triple}21-clang" CXX="$bin/${triple}21-clang++" AR="$bin/llvm-ar" NM="$bin/llvm-nm" \
            RANLIB="$bin/llvm-ranlib" STRIP="$bin/llvm-strip" LD="$bin/${triple}21-clang++"
        # libvpx assembles Arm sources with clang; x86 sources use NASM.
        [[ $abi == x86_64 ]] || export AS="$CC"
        cmake_args+=(-DCMAKE_TOOLCHAIN_FILE="$ndk/build/cmake/android.toolchain.cmake" -DANDROID_ABI="$abi"
            -DANDROID_PLATFORM=android-21 -DANDROID_STL=c++_static)
        compile "$target"
        output=Android/$abi; library=libnative_runtime_recorder.so
        ;;
    macos)
        for arch in arm64 x86_64; do
            vpx_args=(--target=$arch-darwin20-gcc)
            cmake_args=(-DCMAKE_BUILD_TYPE=Release -DCMAKE_POSITION_INDEPENDENT_CODE=ON -DCMAKE_OSX_ARCHITECTURES=$arch -DCMAKE_OSX_DEPLOYMENT_TARGET=11.0)
            compile "macos-$arch"
        done
        mkdir -p "$build/macos/plugin"
        lipo -create -output "$build/macos/plugin/libnative_runtime_recorder.dylib" \
            "$build"/macos-{arm64,x86_64}/plugin/libnative_runtime_recorder.dylib
        output=macOS; library=libnative_runtime_recorder.dylib
        ;;
    ios-arm64)
        vpx_args+=(--target=arm64-darwin-gcc --extra-cflags=-miphoneos-version-min=13.0)
        cmake_args+=(-DCMAKE_SYSTEM_NAME=iOS -DCMAKE_OSX_ARCHITECTURES=arm64 -DCMAKE_OSX_DEPLOYMENT_TARGET=13.0 -DNRR_STATIC=ON)
        compile "$target"
        # Unity links iOS plugins statically: ship one archive containing the codecs.
        libtool -static -o "$build/$target/libnative_runtime_recorder.a" "$build/$target/plugin/libnative_runtime_recorder.a" \
            "$build/$target/codecs/lib/libvpx.a" "$build/$target/codecs/lib/libopus.a"
        mv "$build/$target/libnative_runtime_recorder.a" "$build/$target/plugin/"
        output=iOS; library=libnative_runtime_recorder.a
        ;;
    *) echo "Unknown target: $target" >&2; exit 1 ;;
esac

mkdir -p "$plugins/$output"
cp "$build/$target/plugin/$library" "$plugins/$output/$library"
mkdir -p "$root/Licenses"
cp "$build/src/vpx/LICENSE" "$root/Licenses/libvpx-LICENSE.txt"
cp "$build/src/vpx/PATENTS" "$root/Licenses/libvpx-PATENTS.txt"
cp "$build/src/opus/COPYING" "$root/Licenses/opus-COPYING.txt"
cp "$build/src/opus/LICENSE_PLEASE_READ.txt" "$root/Licenses/opus-LICENSE_PLEASE_READ.txt"
cp "$build/src/webm/LICENSE.TXT" "$root/Licenses/libwebm-LICENSE.txt"
cp "$build/src/webm/PATENTS.TXT" "$root/Licenses/libwebm-PATENTS.txt"
echo "Installed $plugins/$output/$library"
