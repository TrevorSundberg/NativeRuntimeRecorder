// A minimal WebM (Matroska) reader for one video track: enough to feed WebCodecs. Reads the whole file from memory.

export interface WebMFrame {
  /** Presentation time in seconds. */
  time: number;
  /** Presentation time in microseconds, as WebCodecs timestamps. */
  timestamp: number;
  key: boolean;
  data: Uint8Array;
}

export interface WebMVideo {
  codec: string;
  width: number;
  height: number;
  duration: number;
  tags: Map<string, string>;
  frames: WebMFrame[];
}

const enum Id {
  Segment = 0x18538067, Info = 0x1549a966, TimecodeScale = 0x2ad7b1, Duration = 0x4489,
  Tracks = 0x1654ae6b, TrackEntry = 0xae, TrackNumber = 0xd7, TrackType = 0x83, CodecId = 0x86, Video = 0xe0,
  PixelWidth = 0xb0, PixelHeight = 0xba,
  Cluster = 0x1f43b675, Timecode = 0xe7, SimpleBlock = 0xa3, BlockGroup = 0xa0, Block = 0xa1, ReferenceBlock = 0xfb,
  Tags = 0x1254c367, Tag = 0x7373, SimpleTag = 0x67c8, TagName = 0x45a3, TagString = 0x4487,
}

// Elements that only appear at the top of a segment: an unknown-size cluster ends where one begins.
const topLevel = new Set<number>([Id.Cluster, Id.Tracks, Id.Info, Id.Tags, 0x1c53bb6b /* Cues */, 0x114d9b74 /* SeekHead */, 0x1941a469 /* Attachments */, 0x1043a770 /* Chapters */]);

class Reader {
  constructor(readonly bytes: Uint8Array, public position = 0) {}

  /** An element ID, with its length marker kept. */
  id(): number {
    const first = this.bytes[this.position];
    const length = first >= 0x80 ? 1 : first >= 0x40 ? 2 : first >= 0x20 ? 3 : first >= 0x10 ? 4 : 0;
    if (length === 0 || this.position + length > this.bytes.length) throw new Error("Invalid WebM element ID.");
    let value = 0;
    for (let i = 0; i < length; ++i) value = value * 256 + this.bytes[this.position++];
    return value;
  }

  /** A size or other variable-length integer; -1 for the reserved "unknown size". */
  vint(): number {
    const first = this.bytes[this.position];
    let length = 1, mask = 0x80;
    while (length <= 8 && !(first & mask)) { ++length; mask >>= 1; }
    if (length > 8 || this.position + length > this.bytes.length) throw new Error("Invalid WebM size.");
    let value = first & (mask - 1), unknown = value === mask - 1;
    for (let i = 1; i < length; ++i) {
      const byte = this.bytes[this.position + i];
      unknown &&= byte === 0xff;
      value = value * 256 + byte;
    }
    this.position += length;
    return unknown ? -1 : value;
  }

  unsigned(size: number): number {
    let value = 0;
    for (let i = 0; i < size; ++i) value = value * 256 + this.bytes[this.position + i];
    return value;
  }

  float(size: number): number {
    const view = new DataView(this.bytes.buffer, this.bytes.byteOffset + this.position, size);
    return size === 4 ? view.getFloat32(0) : size === 8 ? view.getFloat64(0) : 0;
  }

  text(size: number): string {
    let end = this.position + size;
    while (end > this.position && this.bytes[end - 1] === 0) --end;
    return new TextDecoder().decode(this.bytes.subarray(this.position, end));
  }
}

/** Reads a WebM's first video track. Throws on files it cannot read. */
export function readWebM(buffer: ArrayBuffer | Uint8Array): WebMVideo {
  const bytes = buffer instanceof Uint8Array ? buffer : new Uint8Array(buffer);
  const reader = new Reader(bytes);
  let scale = 1000000, duration = 0, track = -1, codec = "", width = 0, height = 0;
  const tags = new Map<string, string>();
  const blocks: { cluster: number; relative: number; key: boolean; data: Uint8Array; track: number }[] = [];

  // Visits each child element. visit returns false to stop before the element, or a position to continue from (after an
  // unknown-size element that ended early).
  function children(end: number, visit: (id: number, size: number, start: number, end: number) => boolean | number | void) {
    while (reader.position < end) {
      const start = reader.position, id = reader.id();
      let size = reader.vint();
      const bodyStart = reader.position;
      if (size < 0) size = end - bodyStart;
      const bodyEnd = Math.min(end, bodyStart + size);
      const result = visit(id, size, start, bodyEnd);
      if (result === false) { reader.position = start; return; }
      reader.position = typeof result === "number" ? result : bodyEnd;
    }
  }

  function block(clusterTime: number, end: number, simple: boolean, keyByGroup: boolean) {
    const number = reader.vint();
    const relative = ((bytes[reader.position] << 8) | bytes[reader.position + 1]) << 16 >> 16;
    const flags = bytes[reader.position + 2];
    reader.position += 3;
    if (flags & 0x06) throw new Error("Laced WebM video is not supported.");
    blocks.push({ cluster: clusterTime, relative, key: simple ? (flags & 0x80) !== 0 : keyByGroup, data: bytes.subarray(reader.position, end), track: number });
  }

  // The EBML header, then the segment.
  children(bytes.length, (id, _size, _start, end) => {
    if (id !== Id.Segment) return;
    children(end, (id, size, _start, end) => {
      if (id === Id.Info) {
        children(end, (id, size) => {
          if (id === Id.TimecodeScale) scale = reader.unsigned(size);
          else if (id === Id.Duration) duration = reader.float(size);
        });
      } else if (id === Id.Tracks) {
        children(end, (id, _size, _start, end) => {
          if (id !== Id.TrackEntry) return;
          let number = 0, type = 0, entryCodec = "", w = 0, h = 0;
          children(end, (id, size, _start, end) => {
            if (id === Id.TrackNumber) number = reader.unsigned(size);
            else if (id === Id.TrackType) type = reader.unsigned(size);
            else if (id === Id.CodecId) entryCodec = reader.text(size);
            else if (id === Id.Video) children(end, (id, size) => {
              if (id === Id.PixelWidth) w = reader.unsigned(size);
              else if (id === Id.PixelHeight) h = reader.unsigned(size);
            });
          });
          if (type === 1 && track < 0) { track = number; codec = entryCodec; width = w; height = h; }
        });
      } else if (id === Id.Cluster) {
        let time = 0;
        children(end, (id, size, _start, end) => {
          if (topLevel.has(id)) return false;
          if (id === Id.Timecode) time = reader.unsigned(size);
          else if (id === Id.SimpleBlock) block(time, end, true, false);
          else if (id === Id.BlockGroup) {
            let blockStart = -1, blockEnd = -1, referenced = false;
            children(end, (id, _size, start, end) => {
              if (id === Id.Block) { blockStart = start; blockEnd = end; }
              else if (id === Id.ReferenceBlock) referenced = true;
            });
            if (blockStart >= 0) {
              const after = reader.position;
              reader.position = blockStart; reader.id(); reader.vint();
              block(time, blockEnd, false, !referenced);
              reader.position = after;
            }
          }
        });
        // An unknown-size cluster ends at the next top-level element.
        if (reader.position < end) return reader.position;
      } else if (id === Id.Tags) {
        children(end, (id, _size, _start, end) => {
          if (id !== Id.Tag) return;
          children(end, (id, _size, _start, end) => {
            if (id !== Id.SimpleTag) return;
            let name = "", value = "";
            children(end, (id, size) => {
              if (id === Id.TagName) name = reader.text(size);
              else if (id === Id.TagString) value = reader.text(size);
            });
            if (name) tags.set(name, value);
          });
        });
      }
      void size;
      return undefined;
    });
  });

  if (track < 0) throw new Error("The WebM has no video track.");
  const frames: WebMFrame[] = [];
  for (const b of blocks) {
    if (b.track !== track) continue;
    const ticks = (b.cluster + b.relative) * scale;
    frames.push({ time: ticks / 1e9, timestamp: Math.round(ticks / 1000), key: b.key, data: b.data });
  }
  frames.sort((a, b) => a.timestamp - b.timestamp);
  if (frames.length === 0 || !frames[0].key) throw new Error("The WebM video does not start with a keyframe.");
  return { codec, width, height, duration: duration * scale / 1e9, tags, frames };
}
