cmake_minimum_required(VERSION 3.20)
project(NativeRuntimeRecorder LANGUAGES C CXX)
set(CMAKE_C_STANDARD 11)
set(CMAKE_CXX_STANDARD 17)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)
set(CMAKE_C_VISIBILITY_PRESET hidden)
set(CMAKE_CXX_VISIBILITY_PRESET hidden)
set(CMAKE_VISIBILITY_INLINES_HIDDEN ON)

# iOS links plugins statically into the player; build.sh merges the codec archives into it.
option(NRR_STATIC "Build a static library" OFF)
set(CODEC_PREFIX "" CACHE PATH "Install prefix of the static libvpx and libopus builds")
set(WEBM_SOURCE "" CACHE PATH "libwebm source directory")

if(NRR_STATIC)
    set(library_type STATIC)
else()
    set(library_type SHARED)
endif()
add_library(native_runtime_recorder ${library_type} recorder.cpp playback.cpp
    "${WEBM_SOURCE}/mkvmuxer/mkvmuxer.cc"
    "${WEBM_SOURCE}/mkvmuxer/mkvmuxerutil.cc"
    "${WEBM_SOURCE}/mkvmuxer/mkvwriter.cc"
    "${WEBM_SOURCE}/mkvparser/mkvparser.cc")
target_include_directories(native_runtime_recorder PRIVATE "${CODEC_PREFIX}/include" "${WEBM_SOURCE}")
find_package(Threads REQUIRED)
target_link_libraries(native_runtime_recorder PRIVATE "${CODEC_PREFIX}/lib/libvpx.a" "${CODEC_PREFIX}/lib/libopus.a" Threads::Threads)

if(MINGW)
    set_target_properties(native_runtime_recorder PROPERTIES PREFIX "")
    target_link_options(native_runtime_recorder PRIVATE -static -static-libgcc -static-libstdc++)
elseif(NOT APPLE)
    # Bind codec symbols inside the plugin: the host process may already export another libvpx/libopus.
    target_link_options(native_runtime_recorder PRIVATE -Wl,--exclude-libs,ALL -Wl,-Bsymbolic)
    if(ANDROID)
        # Android 15+ devices may use 16 KB pages.
        target_link_options(native_runtime_recorder PRIVATE -Wl,-z,max-page-size=16384)
    else()
        target_link_options(native_runtime_recorder PRIVATE -static-libgcc -static-libstdc++)
        target_link_libraries(native_runtime_recorder PRIVATE m)
    endif()
endif()
install(TARGETS native_runtime_recorder RUNTIME DESTINATION . LIBRARY DESTINATION . ARCHIVE DESTINATION .)
