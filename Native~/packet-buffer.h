#pragma once
#include <cstdio>
#include <cstdint>
#include <memory>
#include <mutex>
#include <string>
#include <utility>
#include <vector>
#ifdef _WIN32
#include <windows.h>
#else
#include <unistd.h>
#endif

#ifdef _WIN32
// UTF-8 paths on Windows; an empty result reports an invalid path.
inline std::wstring Widen(const char *path) {
  int count = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, path, -1, nullptr, 0);
  if (!count) return {};
  std::wstring wide(count, L'\0');
  MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, path, -1, &wide[0], count);
  return wide;
}
#endif

// Encoded bytes live in automatically deleted temporary files. Only packet indexes
// stay in RAM. Snapshots hold chunks alive while the encoder continues/evicts.
// Every track shares one timeline: the audio, the color video and its optional depth video.
enum Track : uint8_t { AudioTrack = 0, VideoTrack = 1, DepthTrack = 2 };

struct StoredPacket {
  uint64_t time;
  long offset;
  uint32_t size;
  uint8_t track;
  bool key;
};

struct PacketChunk {
#ifdef _WIN32
  HANDLE file = INVALID_HANDLE_VALUE;
#else
  FILE *file = nullptr;
#endif
  std::mutex mutex;
  std::vector<StoredPacket> packets;
  uint64_t start;
  long length = 0;
  // The caller supplies a writable directory: mobile sandboxes have no usable tmpfile() location.
  PacketChunk(uint64_t time, const std::string &directory) : start(time) {
    packets.reserve(200);
#ifdef _WIN32
    wchar_t path[MAX_PATH];
    const auto wide = Widen(directory.c_str());
    if (!wide.empty() && GetTempFileNameW(wide.c_str(), L"nrr", 0, path)) {
      file = CreateFileW(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_DELETE,
          nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_TEMPORARY | FILE_FLAG_DELETE_ON_CLOSE, nullptr);
      if (file == INVALID_HANDLE_VALUE) DeleteFileW(path);
    }
#else
    std::string path = directory + "/nrr-XXXXXX";
    const int descriptor = mkstemp(&path[0]);
    if (descriptor >= 0) {
      // Unlinked immediately: the OS deletes the data when the last handle closes.
      unlink(path.c_str());
      file = fdopen(descriptor, "w+b");
      if (!file) close(descriptor);
    }
#endif
  }
  ~PacketChunk() {
#ifdef _WIN32
    if (file != INVALID_HANDLE_VALUE) CloseHandle(file);
#else
    if (file) fclose(file);
#endif
  }
  bool Transfer(void *bytes, uint32_t size, long offset, bool write) {
#ifdef _WIN32
    LARGE_INTEGER position; position.QuadPart = offset;
    DWORD transferred = 0;
    if (file == INVALID_HANDLE_VALUE || !SetFilePointerEx(file, position, nullptr, FILE_BEGIN)) return false;
    return (write ? WriteFile(file, bytes, size, &transferred, nullptr) : ReadFile(file, bytes, size, &transferred, nullptr)) && transferred == size;
#else
    if (!file || fseek(file, offset, SEEK_SET)) return false;
    return (write ? fwrite(bytes, 1, size, file) : fread(bytes, 1, size, file)) == size;
#endif
  }
  bool Append(const uint8_t *bytes, uint32_t size, uint64_t time, uint8_t track, bool key) {
    std::lock_guard<std::mutex> guard(mutex);
    if (!Transfer(const_cast<uint8_t *>(bytes), size, length, true)) return false;
    packets.push_back({time, length, size, track, key});
    length += size;
    return true;
  }
  bool Read(const StoredPacket &packet, std::vector<uint8_t> &bytes) {
    std::lock_guard<std::mutex> guard(mutex);
    bytes.resize(packet.size);
    return Transfer(bytes.data(), packet.size, packet.offset, false);
  }
};

struct SnapshotChunk {
  std::shared_ptr<PacketChunk> source;
  // Copy the small index, never the payload; the last chunk may still be growing.
  std::vector<StoredPacket> packets;
};

struct RecordingSnapshot {
  std::vector<SnapshotChunk> chunks;
  uint64_t start = 0, audio_start = 0, end = 0;
  // A depth size of 0 means the recording has no depth video.
  int width, height, fps, preskip, depth_width = 0, depth_height = 0;
  std::vector<std::pair<std::string, std::string>> tags, depth_tags;
  std::string error;
};
