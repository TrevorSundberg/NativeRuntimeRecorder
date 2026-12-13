using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NativeRuntimeRecorder
{
    /// <summary>Reads the metadata tags of a WebM recording, such as those set with <see cref="ScreenRecorder.Tags"/>.</summary>
    public static class RecordingTags
    {
        const uint Segment = 0x18538067, Tags = 0x1254C367, Tag = 0x7373, SimpleTag = 0x67C8, TagName = 0x45A3, TagString = 0x4487, Cluster = 0x1F43B675;
        const int HeaderBytes = 256 * 1024;

        /// <summary>The recording's tags, in file order. Reads only the file header, where the tags precede the first
        /// frame, so it is cheap for large files and works while a recording is still being written. Empty when the
        /// file has no tags or is not WebM.</summary>
        public static List<KeyValuePair<string, string>> Read(string path)
        {
            var head = new byte[HeaderBytes];
            var length = 0;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                for (int read; length < head.Length && (read = stream.Read(head, length, head.Length - length)) > 0;) length += read;
            var tags = new List<KeyValuePair<string, string>>();
            Walk(head, 0, length, tags);
            return tags;
        }

        static void Walk(byte[] data, int at, int end, List<KeyValuePair<string, string>> tags)
        {
            while (Element(data, ref at, end, out var id, out var size))
            {
                var stop = size < 0 || size > end - at ? end : at + (int)size;
                if (id == Cluster) return;
                if (id == Segment || id == Tags || id == Tag) Walk(data, at, stop, tags);
                else if (id == SimpleTag) ReadSimpleTag(data, at, stop, tags);
                at = stop;
            }
        }

        static void ReadSimpleTag(byte[] data, int at, int end, List<KeyValuePair<string, string>> tags)
        {
            string name = null, value = "";
            while (Element(data, ref at, end, out var id, out var size))
            {
                var stop = size < 0 || size > end - at ? end : at + (int)size;
                if (id == TagName) name = Encoding.UTF8.GetString(data, at, stop - at);
                else if (id == TagString) value = Encoding.UTF8.GetString(data, at, stop - at);
                at = stop;
            }
            if (name != null) tags.Add(new KeyValuePair<string, string>(name, value));
        }

        // An EBML element header: a 1–4 byte ID and a 1–8 byte size, where all ones means unknown (-1).
        static bool Element(byte[] data, ref int at, int end, out uint id, out long size)
        {
            id = 0; size = 0;
            var width = Width(data, at, end, 4);
            if (width == 0) return false;
            for (var i = 0; i < width; ++i) id = id << 8 | data[at + i];
            at += width;
            width = Width(data, at, end, 8);
            if (width == 0) return false;
            long value = data[at] & (0xFF >> width);
            var unknown = value == 0xFF >> width;
            for (var i = 1; i < width; ++i) { value = value << 8 | data[at + i]; unknown &= data[at + i] == 0xFF; }
            at += width;
            size = unknown ? -1 : value;
            return true;
        }

        static int Width(byte[] data, int at, int end, int maximum)
        {
            if (at >= end) return 0;
            var width = 1;
            while (width <= maximum && (data[at] & 0x80 >> (width - 1)) == 0) ++width;
            return width > maximum || width > end - at ? 0 : width;
        }
    }
}
