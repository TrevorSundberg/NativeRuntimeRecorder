#include "mkvmuxer/mkvmuxer.h"
#include "mkvmuxer/mkvwriter.h"
#include <algorithm>
#include <array>
#include <cstdint>
#include <cstdio>
#include <deque>
#include <memory>
#include <opus/opus.h>
#include <string>
#include <vector>
#include "packet-buffer.h"
#include <vpx/vp8cx.h>
#include <vpx/vpx_encoder.h>
#ifdef _WIN32
#include <share.h>
#endif

#ifdef _WIN32
#define API extern "C" __declspec(dllexport)
#else
#define API extern "C" __attribute__((visibility("default")))
#endif

// UTF-8 paths and 64-bit offsets also on MinGW/Windows. Upstream sources remain unmodified.
class FileWriter : public mkvmuxer::IMkvWriter {
  FILE *file = nullptr;

public:
  // Uploads use fixed parts. Part one holds mutable container headers; once a
  // later part is advertised as sealed its bytes never change, even when finalizing.
  static constexpr int64_t PartSize = 8 * 1024 * 1024;
  int64_t cluster_start = 0, sealed = 0;
  ~FileWriter() override {
    if (file)
      fclose(file);
  }
  bool Open(const char *path) {
#ifdef _WIN32
    const auto wide = Widen(path);
    file = wide.empty() ? nullptr : _wfsopen(wide.c_str(), L"wb", _SH_DENYWR);
#else
    file = fopen(path, "wb");
#endif
    return file != nullptr;
  }
  bool Close() {
    FILE *value = file;
    file = nullptr;
    return fclose(value) == 0;
  }
  mkvmuxer::int32 Write(const void *bytes, mkvmuxer::uint32 size) override {
    const auto position = Position();
    if (position < sealed && position + size > PartSize) return -1;
    return fwrite(bytes, 1, size, file) == size ? 0 : -1;
  }
  bool Seal() {
    if (fflush(file) != 0) return false;
    sealed = cluster_start / PartSize * PartSize;
    return true;
  }
  mkvmuxer::int64 Position() const override {
#ifdef _WIN32
    return _ftelli64(file);
#else
    return ftello(file);
#endif
  }
  mkvmuxer::int32 Position(mkvmuxer::int64 offset) override {
#ifdef _WIN32
    return _fseeki64(file, offset, SEEK_SET);
#else
    return fseeko(file, offset, SEEK_SET);
#endif
  }
  bool Seekable() const override { return true; }
  void ElementStartNotify(mkvmuxer::uint64 id, mkvmuxer::int64 position) override {
    if (id == 0x1F43B675) cluster_start = position;
  }
};

// The same muxer packages saved snapshots and a growing manual recording.
// A depth export holds only the depth video, with the same timestamps as the color video.
struct RecordingExport {
  FileWriter writer;
  mkvmuxer::Segment segment;
  uint64_t start = 0, audio_start = 0, next_video = 0, next_audio = 0;
  bool initialized = false, depth = false;
  std::string path;
  bool Init(const RecordingSnapshot &s, const char *output, bool depth_video = false);
  bool Append(const RecordingSnapshot &s);
  bool Finish(uint64_t end) {
    segment.set_duration(static_cast<double>(end - start) / 1000000);
    return segment.Finalize() && writer.Close();
  }
};

// One owner thread for codecs, muxer and file IO. No Unity calls or global sessions.
struct Packet {
  std::vector<uint8_t> bytes;
  uint64_t time;
  bool key;
};

// The optional depth video: one grayscale VP9 frame for each color frame, keyframes on the same frames, so a range
// cut at any color keyframe is a valid depth video too. Chroma is constant mid-gray, which costs almost no bits.
struct DepthEncoder {
  vpx_codec_ctx_t codec{};
  bool initialized = false;
  int width = 0, height = 0;
  std::vector<unsigned char> chroma;
  ~DepthEncoder() {
    if (initialized)
      vpx_codec_destroy(&codec);
  }
};

struct Recorder {
  FileWriter writer;
  std::string path, temp_directory;
  std::deque<std::shared_ptr<PacketChunk>> chunks;
  uint64_t retain_from = 0, window = 120000000000ULL;
  int fps, preskip = 0;
  bool force_keyframe = false;
  vpx_codec_ctx_t video{};
  bool video_initialized = false;
  OpusEncoder *audio = nullptr;
  uint64_t video_track = 0, audio_track = 0;
  uint64_t video_watermark = 0, audio_watermark = 0, audio_samples = 0;
  int width, height;
  std::deque<Packet> video_packets, audio_packets, depth_packets;
  std::unique_ptr<DepthEncoder> depth;
  std::string error;
  std::unique_ptr<RecordingExport> exporting, depth_exporting;
  uint64_t export_from = 0;
  std::vector<std::pair<std::string, std::string>> tags, depth_tags;
  std::array<unsigned char, 4000> opus_packet{};

  ~Recorder() {
    if (audio)
      opus_encoder_destroy(audio);
    if (video_initialized)
      vpx_codec_destroy(&video);
  }
  bool Fail(const char *message) {
    error = message;
    return false;
  }
  bool Flush(bool all = false) {
    const uint64_t limit = all ? UINT64_MAX : std::min(video_watermark, audio_watermark);
    std::deque<Packet> *queues[] = {&audio_packets, &video_packets, &depth_packets};
    while (true) {
      // Earliest first; at equal times color precedes depth and audio, so a chunk starts on its color keyframe.
      int track = -1;
      for (int candidate : {VideoTrack, DepthTrack, AudioTrack})
        if (!queues[candidate]->empty() && (track < 0 || queues[candidate]->front().time < queues[track]->front().time))
          track = candidate;
      if (track < 0)
        break;
      auto &queue = *queues[track];
      auto &packet = queue.front();
      if (packet.time > limit)
        break;
      if (chunks.empty() || (track == VideoTrack && packet.key && packet.time > chunks.back()->start))
        chunks.push_back(std::make_shared<PacketChunk>(packet.time, temp_directory));
      if (!chunks.back()->Append(packet.bytes.data(), static_cast<uint32_t>(packet.bytes.size()), packet.time, static_cast<uint8_t>(track), packet.key))
        return Fail("Recording buffer write failed (check disk space and temporary directory permissions).");
      queue.pop_front();
      const uint64_t recent = video_watermark != UINT64_MAX && video_watermark > window ? video_watermark - window : 0;
      const uint64_t keep = std::min(recent, retain_from);
      // Keep one preceding keyframe chunk for decoder/audio preroll.
      while (chunks.size() > 2 && chunks[2]->start < keep) chunks.pop_front();
    }
    return true;
  }
};

API int nrr_version() { return 5; }

// Compression settings, mirrored by the managed NativeSettings struct.
struct EncoderSettings {
  int rate_control;     // 0 constant bitrate, 1 variable bitrate, 2 constrained quality
  int quality;          // 0-63 quantizer target for constrained quality (lower is better)
  int min_quantizer;    // 0-63
  int max_quantizer;    // 0-63
  int speed;            // libvpx realtime cpu-used, 5 (better) to 9 (fastest)
  int keyframe_ms;      // maximum keyframe interval
  int audio_kbps;       // 6-510
  int audio_complexity; // 0-10
};

API Recorder *nrr_create(const char *path, const char *temp_directory, int width, int height, int fps, int kbps, int threads,
                         const EncoderSettings *settings) {
  auto r = std::make_unique<Recorder>();
  r->width = width;
  r->height = height;
  const auto &s = *settings;
  if (width < 16 || height < 16 || width > 16384 || height > 16384 || fps < 1 || kbps < 1 || threads < 1 ||
      s.rate_control < 0 || s.rate_control > 2 || s.quality < 0 || s.quality > 63 || s.min_quantizer < 0 ||
      s.max_quantizer > 63 || s.min_quantizer > s.max_quantizer || s.speed < 5 || s.speed > 9 || s.keyframe_ms < 100 ||
      s.audio_kbps < 6 || s.audio_kbps > 510 || s.audio_complexity < 0 || s.audio_complexity > 10)
    return nullptr;
  r->path = path;
  r->temp_directory = temp_directory;
  r->fps = fps;
  if (!r->writer.Open(path)) return nullptr;
  int status;
  r->audio = opus_encoder_create(48000, 2, OPUS_APPLICATION_AUDIO, &status);
  if (status != OPUS_OK) return nullptr;
  opus_encoder_ctl(r->audio, OPUS_SET_BITRATE(s.audio_kbps * 1000));
  opus_encoder_ctl(r->audio, OPUS_SET_COMPLEXITY(s.audio_complexity));
  opus_encoder_ctl(r->audio, OPUS_GET_LOOKAHEAD(&r->preskip));
  vpx_codec_enc_cfg_t cfg;
  if (vpx_codec_enc_config_default(vpx_codec_vp9_cx(), &cfg, 0) != VPX_CODEC_OK)
    return nullptr;
  cfg.g_w = width;
  cfg.g_h = height;
  cfg.g_threads = threads;
  cfg.g_timebase.num = 1;
  cfg.g_timebase.den = 1000000;
  cfg.g_lag_in_frames = 0;
  // Constrained quality treats the bitrate as a ceiling.
  cfg.rc_end_usage = s.rate_control == 0 ? VPX_CBR : s.rate_control == 1 ? VPX_VBR : VPX_CQ;
  cfg.rc_target_bitrate = kbps;
  cfg.rc_min_quantizer = s.min_quantizer;
  cfg.rc_max_quantizer = s.max_quantizer;
  if (s.rate_control == 0) {
    cfg.rc_undershoot_pct = 5;
    cfg.rc_overshoot_pct = 5;
    cfg.rc_buf_initial_sz = 250;
    cfg.rc_buf_optimal_sz = 250;
    cfg.rc_buf_sz = 500;
  }
  cfg.rc_dropframe_thresh = 0;
  cfg.kf_max_dist = std::max(1, static_cast<int>(static_cast<int64_t>(fps) * s.keyframe_ms / 1000));
  if (vpx_codec_enc_init(&r->video, vpx_codec_vp9_cx(), &cfg, 0) != VPX_CODEC_OK)
    return nullptr;
  r->video_initialized = true;
  if (vpx_codec_control(&r->video, VP8E_SET_CPUUSED, s.speed) != VPX_CODEC_OK)
    return nullptr;
  if (s.rate_control == 2 && vpx_codec_control(&r->video, VP8E_SET_CQ_LEVEL, s.quality) != VPX_CODEC_OK)
    return nullptr;
  if (vpx_codec_control(&r->video, VP9E_SET_ROW_MT, 1) != VPX_CODEC_OK)
    return nullptr;
  if (vpx_codec_control(&r->video, VP9E_SET_TILE_COLUMNS, 1) != VPX_CODEC_OK)
    return nullptr;
  if (vpx_codec_control(&r->video, VP9E_SET_COLOR_SPACE, VPX_CS_BT_709) != VPX_CODEC_OK)
    return nullptr;
  return r.release();
}

API const char *nrr_error(Recorder *r) { return r->error.c_str(); }

// Adds the depth video. Call once, before the first frame. Depth keyframes follow the color video's, so the depth
// encoder never places its own.
API int nrr_depth(Recorder *r, int width, int height, int kbps, int threads, const EncoderSettings *settings) {
  const auto &s = *settings;
  if (r->depth || r->video_watermark || width < 16 || height < 16 || width > 16384 || height > 16384 || kbps < 1 || threads < 1)
    return r->Fail("Invalid depth video settings.");
  auto depth = std::make_unique<DepthEncoder>();
  depth->width = width;
  depth->height = height;
  vpx_codec_enc_cfg_t cfg;
  if (vpx_codec_enc_config_default(vpx_codec_vp9_cx(), &cfg, 0) != VPX_CODEC_OK)
    return r->Fail("Could not configure the depth encoder.");
  cfg.g_w = width;
  cfg.g_h = height;
  cfg.g_threads = threads;
  cfg.g_timebase.num = 1;
  cfg.g_timebase.den = 1000000;
  cfg.g_lag_in_frames = 0;
  // Always constant bitrate, tuned for screen content below: VBR and CQ add keyframes at scene changes, and plain
  // realtime CBR starves a frame that jumps (16 to 176 across a flat wall), then skips its blocks as static once the
  // picture holds still, so the depth stays wrong for seconds. Screen tuning corrects such flat regions at once.
  cfg.rc_end_usage = VPX_CBR;
  cfg.rc_target_bitrate = kbps;
  cfg.rc_min_quantizer = s.min_quantizer;
  cfg.rc_max_quantizer = s.max_quantizer;
  cfg.rc_dropframe_thresh = 0;
  cfg.kf_mode = VPX_KF_DISABLED;
  if (vpx_codec_enc_init(&depth->codec, vpx_codec_vp9_cx(), &cfg, 0) != VPX_CODEC_OK)
    return r->Fail("Could not create the depth encoder.");
  depth->initialized = true;
  if (vpx_codec_control(&depth->codec, VP8E_SET_CPUUSED, s.speed) != VPX_CODEC_OK ||
      vpx_codec_control(&depth->codec, VP9E_SET_ROW_MT, 1) != VPX_CODEC_OK ||
      vpx_codec_control(&depth->codec, VP9E_SET_TUNE_CONTENT, VP9E_CONTENT_SCREEN) != VPX_CODEC_OK ||
      vpx_codec_control(&depth->codec, VP9E_SET_COLOR_SPACE, VPX_CS_BT_709) != VPX_CODEC_OK)
    return r->Fail("Could not configure the depth encoder.");
  depth->chroma.assign(static_cast<size_t>(((width + 7) & ~7) / 2) * (((height + 1) & ~1) / 2), 128);
  r->depth = std::move(depth);
  return 1;
}

static bool Collect(vpx_codec_ctx_t *codec, std::deque<Packet> &packets, bool &key) {
  vpx_codec_iter_t iter = nullptr;
  while (const vpx_codec_cx_pkt_t *pkt = vpx_codec_get_cx_data(codec, &iter)) {
    if (pkt->kind != VPX_CODEC_CX_FRAME_PKT)
      continue;
    auto *bytes = static_cast<uint8_t *>(pkt->data.frame.buf);
    const bool packet_key = (pkt->data.frame.flags & VPX_FRAME_IS_KEY) != 0;
    packets.push_back({std::vector<uint8_t>(bytes, bytes + pkt->data.frame.sz), static_cast<uint64_t>(pkt->data.frame.pts) * 1000, packet_key});
    key |= packet_key;
  }
  return true;
}

// depth: the frame's depth plane (luma only, padded like the color frame), required once nrr_depth was called.
API int nrr_video(Recorder *r, unsigned char *i420, int64_t microseconds, int duration_us, unsigned char *depth) {
  vpx_image_t image;
  // Frames arrive padded to whole conversion tiles (width to 8, height to 2); only the real size is encoded.
  vpx_img_wrap(&image, VPX_IMG_FMT_I420, (r->width + 7) & ~7, (r->height + 1) & ~1, 1, i420);
  vpx_img_set_rect(&image, 0, 0, r->width, r->height);
  if (vpx_codec_encode(&r->video, &image, microseconds, duration_us, r->force_keyframe ? VPX_EFLAG_FORCE_KF : 0, VPX_DL_REALTIME) != VPX_CODEC_OK)
    return r->Fail(vpx_codec_error(&r->video));
  r->force_keyframe = false;
  bool key = false;
  Collect(&r->video, r->video_packets, key);
  if (r->depth) {
    if (!depth)
      return r->Fail("The depth frame is missing.");
    auto &d = *r->depth;
    vpx_image_t plane;
    vpx_img_wrap(&plane, VPX_IMG_FMT_I420, (d.width + 7) & ~7, (d.height + 1) & ~1, 1, depth);
    vpx_img_set_rect(&plane, 0, 0, d.width, d.height);
    // Only the luma plane is supplied; set_rect derives chroma pointers, so replace them afterwards.
    plane.planes[VPX_PLANE_U] = plane.planes[VPX_PLANE_V] = d.chroma.data();
    plane.stride[VPX_PLANE_U] = plane.stride[VPX_PLANE_V] = ((d.width + 7) & ~7) / 2;
    if (vpx_codec_encode(&d.codec, &plane, microseconds, duration_us, key ? VPX_EFLAG_FORCE_KF : 0, VPX_DL_REALTIME) != VPX_CODEC_OK)
      return r->Fail(vpx_codec_error(&d.codec));
    bool depth_key = false;
    Collect(&d.codec, r->depth_packets, depth_key);
    // Every color keyframe must be a depth keyframe (cuts start there); an extra depth keyframe is harmless.
    if (key && !depth_key)
      return r->Fail("The depth video's keyframes no longer match the color video's.");
  }
  r->video_watermark = static_cast<uint64_t>(microseconds) * 1000;
  return r->Flush();
}

// Exactly 20ms stereo PCM at 48kHz. The managed worker resamples and fills missing audio with silence.
API int nrr_audio(Recorder *r, const float *stereo) {
  int size = opus_encode_float(r->audio, stereo, 960, r->opus_packet.data(), r->opus_packet.size());
  if (size < 0)
    return r->Fail(opus_strerror(size));
  if (opus_packet_get_nb_samples(r->opus_packet.data(), size, 48000) != 960)
    return r->Fail("Opus encoder returned an invalid packet duration.");
  const uint64_t time = r->audio_samples * 1000000000 / 48000;
  r->audio_packets.push_back({std::vector<uint8_t>(r->opus_packet.begin(), r->opus_packet.begin() + size), time, true});
  r->audio_samples += 960;
  r->audio_watermark = time;
  return r->Flush();
}

// All recorder calls are on its codec worker. A snapshot is independently owned
// and can be muxed on the export worker, even after the recorder is destroyed.
API void nrr_retain(Recorder *r, uint64_t from_us, int seconds) {
  if (from_us != UINT64_MAX && r->retain_from == UINT64_MAX) r->force_keyframe = true;
  r->retain_from = from_us == UINT64_MAX ? UINT64_MAX : from_us * 1000;
  r->window = static_cast<uint64_t>(seconds) * 1000000000;
}

API uint64_t nrr_buffer_bytes(Recorder *r) {
  uint64_t total = 0;
  for (const auto &chunk : r->chunks) total += chunk->length;
  return total;
}

API RecordingSnapshot *nrr_snapshot(Recorder *r, uint64_t from_us, uint64_t end_us) {
  auto snap = std::make_unique<RecordingSnapshot>();
  snap->width = r->width; snap->height = r->height; snap->fps = r->fps; snap->preskip = r->preskip;
  snap->tags = r->tags;
  if (r->depth) {
    snap->depth_width = r->depth->width; snap->depth_height = r->depth->height;
    snap->depth_tags = r->depth_tags;
  }
  snap->end = std::min(end_us * 1000, r->audio_samples * 1000000000 / 48000);
  bool found = false;
  // Start on the closest preceding keyframe, never on a dependent VP9 frame.
  for (const auto &chunk : r->chunks)
    for (const auto &p : chunk->packets)
      if (p.track == VideoTrack && p.key && p.time < snap->end && (!found || p.time <= from_us * 1000)) {
        snap->start = p.time; found = true;
      }
  if (!found) { r->Fail("No encoded frames are ready to save."); return nullptr; }
  snap->audio_start = snap->start > 80000000 ? (snap->start - 80000000) / 20000000 * 20000000 : 0;
  for (const auto &chunk : r->chunks) {
    SnapshotChunk saved{chunk, {}};
    for (const auto &p : chunk->packets)
      if (p.time >= (p.track != AudioTrack ? snap->start : snap->audio_start) && p.time < snap->end) saved.packets.push_back(p);
    if (!saved.packets.empty()) snap->chunks.push_back(std::move(saved));
  }
  return snap.release();
}

API const char *nrr_snapshot_error(RecordingSnapshot *s) { return s->error.c_str(); }
API void nrr_snapshot_destroy(RecordingSnapshot *s) { delete s; }

static bool AddTags(mkvmuxer::Segment &segment, const std::vector<std::pair<std::string, std::string>> &tags,
                    const std::vector<std::pair<std::string, std::string>> &extra) {
  if (tags.empty() && extra.empty()) return true;
  auto *tag = segment.AddTag();
  if (!tag) return false;
  for (const auto *list : {&tags, &extra})
    for (const auto &value : *list)
      if (!tag->add_simple_tag(value.first.c_str(), value.second.c_str())) return false;
  return true;
}

bool RecordingExport::Init(const RecordingSnapshot &s, const char *output, bool depth_video) {
  start = s.start; audio_start = s.audio_start; depth = depth_video;
  if (!writer.Open(output) || !segment.Init(&writer)) return false;
  segment.set_mode(mkvmuxer::Segment::kFile);
  segment.OutputCues(true);
  segment.GetSegmentInfo()->set_timecode_scale(1000000);
  segment.set_max_cluster_duration(2000000000ULL);
  segment.GetSegmentInfo()->set_writing_app("NativeRuntimeRecorder");
  // The depth video carries the recording's tags too (so a service can check its app), then its own.
  static const std::vector<std::pair<std::string, std::string>> none;
  if (!AddTags(segment, s.tags, depth ? s.depth_tags : none)) return false;
  const auto video_track = depth ? segment.AddVideoTrack(s.depth_width, s.depth_height, 1) : segment.AddVideoTrack(s.width, s.height, 1);
  auto *vt = static_cast<mkvmuxer::VideoTrack *>(segment.GetTrackByNumber(video_track));
  vt->set_codec_id("V_VP9"); vt->set_frame_rate(s.fps);
  mkvmuxer::Colour colour;
  colour.set_matrix_coefficients(1); colour.set_transfer_characteristics(1); colour.set_primaries(1); colour.set_range(1);
  vt->SetColour(colour);
  if (depth) { initialized = true; return true; }
  const auto audio_track = segment.AddAudioTrack(48000, 2, 2);
  auto *at = static_cast<mkvmuxer::AudioTrack *>(segment.GetTrackByNumber(audio_track));
  at->set_codec_id("A_OPUS");
  // Decode 80 ms of earlier Opus packets silently so cuts preserve decoder state.
  // CodecDelay subtracts this same offset from audio block presentation timestamps.
  const int preskip = s.preskip + static_cast<int>((s.start - s.audio_start) * 48000 / 1000000000);
  unsigned char head[19] = {'O','p','u','s','H','e','a','d',1,2,0,0,0x80,0xbb,0,0,0,0,0};
  head[10] = preskip & 255; head[11] = preskip >> 8;
  at->SetCodecPrivate(head, sizeof(head));
  at->set_codec_delay(static_cast<uint64_t>(preskip) * 1000000000 / 48000);
  at->set_seek_pre_roll(80000000);
  initialized = true;
  return true;
}

bool RecordingExport::Append(const RecordingSnapshot &s) {
  struct Entry { std::shared_ptr<PacketChunk> chunk; StoredPacket packet; uint64_t time; };
  std::vector<Entry> entries;
  for (const auto &chunk : s.chunks)
    for (const auto &p : chunk.packets)
      if ((p.track == DepthTrack) == depth)
        entries.push_back({chunk.source, p, p.time - (p.track != AudioTrack ? s.start : s.audio_start)});
  std::stable_sort(entries.begin(), entries.end(), [](const Entry &a, const Entry &b) { return a.time < b.time; });
  std::vector<uint8_t> bytes;
  for (const auto &entry : entries) {
    const auto &p = entry.packet;
    if (!entry.chunk->Read(p, bytes) || !segment.AddFrame(bytes.data(), bytes.size(), p.track == AudioTrack ? 2 : 1, entry.time, p.key))
      return false;
    (p.track != AudioTrack ? next_video : next_audio) = p.time + 1;
  }
  return writer.Seal();
}

// depth_path, when the recording has depth, receives the depth video; null skips it.
API int nrr_export(RecordingSnapshot *s, const char *path, const char *depth_path) {
  RecordingExport output;
  if (!output.Init(*s, path) || !output.Append(*s) || !output.Finish(s->end)) {
    s->error = "Recording export read/write/finalization failed (check disk space).";
    return 0;
  }
  if (depth_path && s->depth_width > 0) {
    RecordingExport depth;
    if (!depth.Init(*s, depth_path, true) || !depth.Append(*s) || !depth.Finish(s->end)) {
      s->error = "Depth video export read/write/finalization failed (check disk space).";
      return 0;
    }
  }
  return 1;
}

API int nrr_stream_begin(Recorder *r, const char *path, const char *depth_path, uint64_t from_us) {
  if (r->exporting) return r->Fail("A manual export is already active.");
  r->exporting = std::make_unique<RecordingExport>();
  r->exporting->path = path;
  if (depth_path && r->depth) {
    r->depth_exporting = std::make_unique<RecordingExport>();
    r->depth_exporting->path = depth_path;
  }
  r->export_from = from_us;
  return 1;
}

// Returns the byte length of immutable upload parts of the color video (>= 0), or -1 on failure.
API int64_t nrr_stream_update(Recorder *r, uint64_t end_us, int finish) {
  auto &output = *r->exporting;
  auto *depth = r->depth_exporting.get();
  // Only consume packets already ordered into the backing chunks. Audio has
  // decoder preroll, so hold its tail until video reaches the same mux time.
  const auto end = finish ? std::min(end_us * 1000, r->audio_samples * 1000000000 / 48000)
      : std::min({end_us * 1000, r->video_watermark, r->audio_watermark});
  RecordingSnapshot s;
  if (!output.initialized) {
    std::unique_ptr<RecordingSnapshot> initial(nrr_snapshot(r, r->export_from, end / 1000));
    if (!initial) return -1;
    if (!output.Init(*initial, output.path.c_str())) { r->Fail("Could not open progressive recording."); return -1; }
    output.next_video = output.start;
    output.next_audio = output.audio_start;
    if (depth) {
      if (!depth->Init(*initial, depth->path.c_str(), true)) { r->Fail("Could not open progressive depth video."); return -1; }
      depth->next_video = depth->start;
    }
  }
  s.start = output.start; s.audio_start = output.audio_start; s.end = end;
  const auto audio_end = finish ? end : end - (s.start - s.audio_start);
  const auto next_depth = depth ? depth->next_video : UINT64_MAX;
  const auto from = std::min({output.next_video, output.next_audio, next_depth});
  size_t first = r->chunks.size();
  while (first > 0 && r->chunks[first - 1]->start > from) --first;
  if (first > 0) --first;
  for (size_t i = first; i < r->chunks.size(); ++i) {
    SnapshotChunk saved{r->chunks[i], {}};
    for (const auto &p : saved.source->packets) {
      const auto next = p.track == AudioTrack ? output.next_audio : p.track == VideoTrack ? output.next_video : next_depth;
      if (p.time >= next && p.time < (p.track == AudioTrack ? audio_end : end))
        saved.packets.push_back(p);
    }
    if (!saved.packets.empty()) s.chunks.push_back(std::move(saved));
  }
  if (!output.Append(s) || (depth && !depth->Append(s))) { r->Fail("Progressive recording write failed."); return -1; }
  const auto sealed = output.writer.sealed;
  // The growing WebM now owns earlier packets. Keep only the ordinary recent
  // history plus the small unexported tail, rather than two full long recordings.
  r->retain_from = std::min({output.next_video, output.next_audio, depth ? depth->next_video : UINT64_MAX});
  if (finish) {
    if (!output.Finish(end) || (depth && !depth->Finish(end))) { r->Fail("Progressive recording finalization failed."); return -1; }
    r->exporting.reset();
    r->depth_exporting.reset();
  }
  return sealed;
}

// Only rolling buffers record depth, so a whole-session export writes the color video alone.
API int nrr_finish(Recorder *r) {
  if (!r->Flush(true) || !r->writer.Close()) return r->Fail("Recording buffer finalization failed.");
  if (r->retain_from == 0) {
    std::unique_ptr<RecordingSnapshot> snap(nrr_snapshot(r, 0, UINT64_MAX / 1000));
    if (!snap || !nrr_export(snap.get(), r->path.c_str(), nullptr)) return r->Fail(snap ? snap->error.c_str() : "No frames to save.");
  }
  return 1;
}
// Metadata written into every later export (for example an app or build marker). Depth tags go only into the depth video.
API int nrr_tag(Recorder *r, const char *name, const char *value) {
  if (!name || !*name || !value) return r->Fail("Recording tags need a name and value.");
  r->tags.emplace_back(name, value);
  return 1;
}
API int nrr_depth_tag(Recorder *r, const char *name, const char *value) {
  if (!name || !*name || !value) return r->Fail("Recording tags need a name and value.");
  r->depth_tags.emplace_back(name, value);
  return 1;
}
API void nrr_end_video(Recorder *r) { r->video_watermark = UINT64_MAX; }
API void nrr_destroy(Recorder *r) { delete r; }
