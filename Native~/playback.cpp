// WebM VP9/Opus decoder for in-game playback of recordings, using the encoder's libvpx/Opus.
// Each instance belongs to one managed decode worker. Only packet indexes are retained;
// compressed data is read on demand and decoded frames/audio buffers have fixed bounds.
#include "mkvparser/mkvparser.h"
#include <vpx/vp8dx.h>
#include <vpx/vpx_decoder.h>
#include <opus/opus.h>
#include <algorithm>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <memory>
#include <string>
#include <vector>
#ifdef _WIN32
#include <windows.h>
#define API extern "C" __declspec(dllexport)
#else
#define API extern "C" __attribute__((visibility("default")))
#endif

class PlaybackFile : public mkvparser::IMkvReader {
  FILE *file = nullptr;
  long long length = 0;
public:
  ~PlaybackFile() override { if (file) fclose(file); }
  bool Open(const char *path) {
#ifdef _WIN32
    int count = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, path, -1, nullptr, 0);
    if (!count) return false;
    std::vector<wchar_t> wide(count);
    MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, path, -1, wide.data(), count);
    file = _wfopen(wide.data(), L"rb");
    if (!file) return false;
    _fseeki64(file, 0, SEEK_END); length = _ftelli64(file);
#else
    file = fopen(path, "rb");
    if (!file) return false;
    fseeko(file, 0, SEEK_END); length = ftello(file);
#endif
    return length > 0;
  }
  int Length(long long *total, long long *available) override { *total = *available = length; return 0; }
  int Read(long long pos, long size, unsigned char *out) override {
    if (pos < 0 || size < 0 || pos > length || size > length - pos) return -1;
#ifdef _WIN32
    if (_fseeki64(file, pos, SEEK_SET)) return -1;
#else
    if (fseeko(file, pos, SEEK_SET)) return -1;
#endif
    return fread(out, 1, size, file) == static_cast<size_t>(size) ? 0 : -1;
  }
};

struct VideoPacket { long long offset, sample; long size; bool key; };
struct Playback {
  PlaybackFile file;
  std::unique_ptr<mkvparser::Segment> segment;
  std::vector<VideoPacket> video, audio;
  std::vector<unsigned char> packet;
  vpx_codec_ctx_t codec{};
  bool initialized = false;
  OpusDecoder *opus = nullptr;
  float pcm[5760 * 2]{};
  int pcmFrames = 0, width = 0, height = 0, channels = 0;
  long long pcmStart = 0, nextAudioSample = -1;
  size_t audioIndex = 0;
  int videoIndex = -1;
  double duration = 0;
  std::string error;
  ~Playback() { if (initialized) vpx_codec_destroy(&codec); if (opus) opus_decoder_destroy(opus); }
  int Fail(const char *text) { error = text; return 0; }
  bool Read(const VideoPacket &p) {
    // Reject malformed packet lengths before allocating; recordings never approach this limit.
    if (p.size < 1 || p.size > 64 * 1024 * 1024) return Fail("Invalid WebM packet size.");
    packet.resize(p.size);
    return file.Read(p.offset, p.size, packet.data()) == 0 || Fail("Could not read WebM packet.");
  }
  bool Index(const mkvparser::Track *track, std::vector<VideoPacket> &result) {
    const mkvparser::BlockEntry *entry;
    if (track->GetFirst(entry) < 0) return Fail("Could not read WebM track.");
    while (entry && !entry->EOS()) {
      const auto *block = entry->GetBlock();
      if (block->GetFrameCount() != 1) return Fail("Laced VP9/Opus WebM packets are unsupported.");
      const auto &frame = block->GetFrame(0);
      long long sample = static_cast<long long>(std::llround(block->GetTime(entry->GetCluster()) * .000048));
      if (track->GetType() == 2) sample -= static_cast<long long>(std::llround(track->GetCodecDelay() * .000048));
      if (!result.empty() && sample < result.back().sample) return Fail("WebM track timestamps are not ordered.");
      result.push_back({frame.pos, sample, frame.len, block->IsKey()});
      if (track->GetNext(entry, entry) < 0) return Fail("Could not advance WebM track.");
    }
    return true;
  }
  // 1 = native VP9/Opus, 2 = another codec handled by Unity VideoPlayer, 0 = invalid file.
  int Open(const char *path) {
    if (!file.Open(path)) return Fail("Could not open WebM file.");
    long long position = 0;
    mkvparser::EBMLHeader header;
    if (header.Parse(&file, position) != 0) return Fail("Invalid WebM header.");
    mkvparser::Segment *raw = nullptr;
    if (mkvparser::Segment::CreateInstance(&file, position, raw) != 0) return Fail("Invalid WebM segment.");
    segment.reset(raw);
    if (segment->Load() < 0) return Fail("Could not load WebM segment.");
    const auto *tracks = segment->GetTracks();
    const mkvparser::Track *vt = nullptr, *at = nullptr;
    for (unsigned long i = 0; i < tracks->GetTracksCount(); ++i) {
      const auto *track = tracks->GetTrackByIndex(i);
      if (track->GetType() == 1 && !vt) vt = track;
      if (track->GetType() == 2 && !at) at = track;
    }
    if (!vt) return Fail("WebM has no video track.");
    if (strcmp(vt->GetCodecId(), "V_VP9") || (at && strcmp(at->GetCodecId(), "A_OPUS"))) return 2;
    const auto *v = static_cast<const mkvparser::VideoTrack *>(vt);
    width = static_cast<int>(v->GetWidth()); height = static_cast<int>(v->GetHeight());
    if (width < 1 || height < 1 || width > 8192 || height > 8192) return Fail("WebM dimensions are unsupported.");
    if (!Index(vt, video) || video.empty()) return Fail("WebM has no decodable frames.");
    if (at) {
      channels = static_cast<int>(static_cast<const mkvparser::AudioTrack *>(at)->GetChannels());
      if (channels != 1 && channels != 2) return Fail("WebM audio must be mono or stereo.");
      int status;
      opus = opus_decoder_create(48000, channels, &status);
      if (!opus || status != OPUS_OK || !Index(at, audio)) return Fail("Could not initialize Opus audio.");
      size_t size;
      const auto *head = at->GetCodecPrivate(size);
      if (!head || size < 19 || memcmp(head, "OpusHead", 8) || head[18] != 0) return Fail("Unsupported Opus channel mapping.");
      const int gain = static_cast<int16_t>(head[16] | (head[17] << 8));
      opus_decoder_ctl(opus, OPUS_SET_GAIN(gain));
    }
    duration = segment->GetInfo()->GetDuration() * 1e-9;
    if (!(duration > 0)) duration = (video.back().sample + 1600) / 48000.0;
    vpx_codec_dec_cfg_t config{}; config.threads = 2;
    if (vpx_codec_dec_init(&codec, vpx_codec_vp9_dx(), &config, 0) != VPX_CODEC_OK) return Fail("Could not initialize VP9 video.");
    initialized = true;
    return 1;
  }
  int Frame(double time, unsigned char *out) {
    const long long sample = static_cast<long long>(time * 48000);
    auto it = std::upper_bound(video.begin(), video.end(), sample, [](long long t, const VideoPacket &p) { return t < p.sample; });
    int target = std::max(0, static_cast<int>(it - video.begin()) - 1);
    if (target == videoIndex) return 2;
    if (target < videoIndex || videoIndex < 0 || video[target].sample - video[videoIndex].sample > 48000) {
      int key = target;
      while (key > 0 && !video[key].key) --key;
      // Keyframes fully reset VP9 references; no decoder recreation/allocation on seeks.
      videoIndex = key - 1;
    }
    vpx_image_t *image = nullptr;
    while (videoIndex < target) {
      if (!Read(video[++videoIndex])) return 0;
      if (vpx_codec_decode(&codec, packet.data(), static_cast<unsigned int>(packet.size()), nullptr, 0) != VPX_CODEC_OK)
        return Fail("VP9 frame decode failed.");
      vpx_codec_iter_t iter = nullptr;
      image = vpx_codec_get_frame(&codec, &iter);
    }
    if (!image || image->fmt != VPX_IMG_FMT_I420 || image->d_w != static_cast<unsigned int>(width) || image->d_h != static_cast<unsigned int>(height))
      return Fail("WebM must contain fixed-size, 8-bit I420 video.");
    for (int plane = 0; plane < 3; ++plane) {
      const int w = plane ? (width + 1) / 2 : width, h = plane ? (height + 1) / 2 : height;
      for (int y = 0; y < h; ++y) { memcpy(out, image->planes[plane] + y * image->stride[plane], w); out += w; }
    }
    return 1;
  }
  int Audio(long long start, float *out, int frames) {
    std::fill(out, out + frames * 2, 0.f);
    if (!opus || audio.empty()) return 1;
    if (start != nextAudioSample) {
      opus_decoder_ctl(opus, OPUS_RESET_STATE);
      const auto it = std::lower_bound(audio.begin(), audio.end(), start - 3840, [](const VideoPacket &p, long long t) { return p.sample < t; });
      audioIndex = static_cast<size_t>(it - audio.begin());
      if (audioIndex > 0) --audioIndex;
      pcmFrames = 0;
    }
    const auto end = start + frames;
    while (true) {
      if (pcmFrames == 0 || pcmStart + pcmFrames <= start) {
        if (audioIndex >= audio.size()) break;
        const auto &p = audio[audioIndex++];
        if (!Read(p)) return 0;
        pcmFrames = opus_decode_float(opus, packet.data(), static_cast<opus_int32>(packet.size()), pcm, 5760, 0);
        if (pcmFrames < 0) return Fail("Opus packet decode failed.");
        pcmStart = p.sample;
      }
      const auto first = std::max(start, pcmStart), last = std::min(end, pcmStart + pcmFrames);
      for (auto sample = first; sample < last; ++sample) {
        const auto source = (sample - pcmStart) * channels, dest = (sample - start) * 2;
        out[dest] = pcm[source]; out[dest + 1] = pcm[source + channels - 1];
      }
      if (pcmStart + pcmFrames >= end) break;
      pcmFrames = 0;
    }
    nextAudioSample = end;
    return 1;
  }
};

API Playback *nrr_playback_open(const char *path, int *status, int *width, int *height, double *duration, int *audio, char *error, int capacity) {
  auto p = std::make_unique<Playback>();
  *status = p->Open(path);
  if (*status != 1) { if (capacity > 0) snprintf(error, capacity, "%s", p->error.c_str()); return nullptr; }
  *width = p->width; *height = p->height; *duration = p->duration; *audio = p->opus != nullptr;
  return p.release();
}
API int nrr_playback_frame(Playback *p, double time, unsigned char *pixels) { return p->Frame(time, pixels); }
API void nrr_playback_seek(Playback *p) { p->videoIndex = -1; p->nextAudioSample = -1; }
API int nrr_playback_audio(Playback *p, long long start, float *stereo, int frames) { return p->Audio(start, stereo, frames); }
API const char *nrr_playback_error(Playback *p) { return p->error.c_str(); }
API void nrr_playback_close(Playback *p) { delete p; }
