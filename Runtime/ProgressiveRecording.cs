using System.Collections.Generic;
using System.Threading;

namespace NativeRuntimeRecorder
{
    /// <summary>
    /// A manual recording that is written while it records. The file grows at <see cref="PartialPath"/> and is renamed to
    /// <see cref="Path"/> when complete. Bytes below <see cref="SealedBytes"/> (a multiple of <see cref="PartSize"/>, excluding
    /// the first part, whose headers are rewritten when finalizing) never change, so they can be uploaded before recording ends.
    /// </summary>
    public sealed class ProgressiveRecording
    {
        public const int PartSize = 8 * 1024 * 1024;
        public string Path { get; }
        public string PartialPath => Path + ".partial";
        internal long SealedBytes;
        internal volatile bool Completed;
        internal volatile string Error;

        /// <summary>The metadata tags written into the file.</summary>
        public IReadOnlyList<KeyValuePair<string, string>> Tags { get; }

        /// <summary>The depth video written beside it (see <see cref="DepthVideo"/>), or null. It is complete when <see cref="IsCompleted"/> is.</summary>
        public string DepthPath { get; }

        internal ProgressiveRecording(string path, IReadOnlyList<KeyValuePair<string, string>> tags, string depthPath = null)
        {
            Path = path;
            Tags = tags;
            DepthPath = depthPath;
        }

        /// <summary>Bytes of <see cref="PartialPath"/> that are final. Any thread.</summary>
        public long Sealed => Interlocked.Read(ref SealedBytes);
        /// <summary>The file was finalized and renamed to <see cref="Path"/>. Any thread.</summary>
        public bool IsCompleted => Completed;
        /// <summary>The encoder failed; the recording will not complete. Any thread.</summary>
        public string FailedError => Error;
    }
}
