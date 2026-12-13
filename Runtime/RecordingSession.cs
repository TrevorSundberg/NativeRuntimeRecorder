using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine.Rendering;

namespace NativeRuntimeRecorder
{
    // Main thread produces ordered GPU requests; the audio thread writes a bounded SPSC ring.
    // Only the worker calls the codec and filesystem. Buffers remain owned until readback AND encoding finish.
    internal sealed class RecordingSession : IDisposable
    {
        // Bits for each pixel of each frame, so the bitrate follows the recorded size and frame rate and quality is the
        // same at any resolution. 0.21 is about 13 Mbit/s for a two-megapixel screen at 30 fps.
        internal const float DefaultVideoBitsPerPixel = .21f;

        internal static int Kbps(float bitsPerPixel, int width, int height, int frameRate)
        {
            // 12 bits per pixel is the uncompressed I420 image.
            if (!(bitsPerPixel > 0 && bitsPerPixel <= 12))
                throw new ArgumentOutOfRangeException(nameof(bitsPerPixel), "Use more than 0 and at most 12 video bits per pixel.");
            return Math.Max(1, (int)Math.Round(bitsPerPixel * ((double)width * height * frameRate) / 1000));
        }
        internal const int DefaultRecentSeconds = 120;
        internal const int DefaultMinimumFrameRate = 20;
#if UNITY_EDITOR || UNITY_STANDALONE_WIN || UNITY_STANDALONE_OSX || UNITY_STANDALONE_LINUX || UNITY_ANDROID || UNITY_IOS
        internal static readonly bool PlatformSupported = true;
#else
        internal static readonly bool PlatformSupported = false;
#endif
#if UNITY_IOS && !UNITY_EDITOR
        internal const string NativeLibrary = "__Internal";
#else
        internal const string NativeLibrary = "native_runtime_recorder";
#endif
        [DllImport(NativeLibrary, CallingConvention = CallingConvention.Cdecl)] static extern int nrr_version();
        [DllImport(NativeLibrary, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr nrr_create([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string tempDirectory, int width, int height, int fps, int kbps, int threads, ref EncoderSettings settings);
        [DllImport(NativeLibrary, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr nrr_error(IntPtr recorder);
        [DllImport(NativeLibrary, CallingConvention = CallingConvention.Cdecl)] static extern int nrr_video(IntPtr recorder, IntPtr pixels, long microseconds, int duration, IntPtr depth);
        [DllImport(NativeLibrary, CallingConvention = CallingConvention.Cdecl)] static extern int nrr_depth(IntPtr recorder, int width, int height, int kbps, int threads, ref EncoderSettings settings);
        [DllImport(NativeLibrary, CallingConvention = CallingConvention.Cdecl)] static extern int nrr_depth_tag(IntPtr recorder, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
        [DllImport(NativeLibrary, CallingConvention = CallingConvention.Cdecl)] static extern int nrr_audio(IntPtr recorder, [In] float[] stereo);
        [DllImport(NativeLibrary, CallingConvention = CallingConvention.Cdecl)] static extern int nrr_finish(IntPtr recorder);
        [DllImport(NativeLibrary, CallingConvention = CallingConvention.Cdecl)] static extern void nrr_end_video(IntPtr recorder);
        [DllImport(NativeLibrary, CallingConvention = CallingConvention.Cdecl)] static extern void nrr_destroy(IntPtr recorder);
        [DllImport(NativeLibrary, CallingConvention = CallingConvention.Cdecl)] static extern void nrr_retain(IntPtr recorder, ulong from, int seconds);
        [DllImport(NativeLibrary, CallingConvention = CallingConvention.Cdecl)] static extern ulong nrr_buffer_bytes(IntPtr recorder);
        [DllImport(NativeLibrary, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr nrr_snapshot(IntPtr recorder, ulong from, ulong end);
        [DllImport(NativeLibrary, CallingConvention = CallingConvention.Cdecl)] static extern int nrr_export(IntPtr snapshot, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string depthPath);
        [DllImport(NativeLibrary, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr nrr_snapshot_error(IntPtr snapshot);
        [DllImport(NativeLibrary, CallingConvention = CallingConvention.Cdecl)] static extern void nrr_snapshot_destroy(IntPtr snapshot);
        [DllImport(NativeLibrary, CallingConvention = CallingConvention.Cdecl)] static extern int nrr_stream_begin(IntPtr recorder, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string depthPath, ulong from);
        [DllImport(NativeLibrary, CallingConvention = CallingConvention.Cdecl)] static extern long nrr_stream_update(IntPtr recorder, ulong end, int finish);
        [DllImport(NativeLibrary, CallingConvention = CallingConvention.Cdecl)] static extern int nrr_tag(IntPtr recorder, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

        internal static void ValidateNativeVersion()
        {
            if (nrr_version() != 5) throw new InvalidOperationException("Native Runtime Recorder plugin version mismatch.");
        }

        internal sealed class Frame
        {
            internal NativeArray<byte> Pixels;
            internal IntPtr Pointer;
            internal long Timestamp;
            internal int State; // 0 free, 1 GPU, 2 ready, 3 readback failed
            internal AsyncGPUReadbackRequest Request;
            internal readonly Action<AsyncGPUReadbackRequest> Completed;

            internal unsafe Frame(int size)
            {
                Pixels = new NativeArray<byte>(size, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                Pointer = (IntPtr)NativeArrayUnsafeUtility.GetUnsafePtr(Pixels);
                Completed = request => Volatile.Write(ref State, request.hasError ? 3 : 2);
            }
        }

        const int AudioCapacity = 1 << 18; // 5.4 seconds at 48kHz, stereo; fixed memory.
        internal readonly Frame[] Frames = new Frame[4];
        internal readonly string Path;
        internal readonly double StartDspTime;
        internal readonly int SampleRate;
        // Stopping: a stop was requested, so nothing new starts. CaptureEnded: capture and encoding have ended. A session
        // stopped before its first frame keeps capturing until it has one, so every recording is a playable file.
        internal volatile bool Ready, Stopping, CaptureEnded, Finished;
        const long MaximumStopWaitMicroseconds = 2000000;
        int audioPackets;
        internal string Error;
        internal int CapturedFrames, EncodedFrames, DroppedFrames, SkippedFrames, AudioOverruns, ReadbackErrors;
        internal int AudioClockCorrections;
        internal long CapturedAudioSamples;
        internal double EncodeMilliseconds, MaxEncodeMilliseconds;
        internal long LastVideoTimestamp;
        internal long EncodedMicroseconds;
        internal long StopTimestamp;
        internal long BufferedBytes;
        internal readonly bool Rolling;
        internal volatile bool ManualRecording;
        internal int PendingExports;
        internal readonly ConcurrentQueue<SaveResult> Saved = new();
        internal readonly struct SaveResult
        {
            internal readonly string Path, Error;
            internal SaveResult(string path, string error) { Path = path; Error = error; }
        }
        readonly struct Command
        {
            internal readonly string Path;
            internal readonly int Kind; // 0 begin, 1 end, 2 recent
            internal readonly ProgressiveRecording Recording;
            internal Command(int kind, string path, ProgressiveRecording recording = null) { Kind = kind; Path = path; Recording = recording; }
        }
        readonly ConcurrentQueue<Command> commands = new();
        readonly BlockingCollection<(IntPtr snapshot, string path)> exports = new(4);
        readonly Thread exporter;
        readonly int recentSeconds;
        string manualPath;
        ProgressiveRecording manualRecording;
        readonly KeyValuePair<string, string>[] tags;
        readonly EncoderSettings encoding;
        long manualStart;
        long nextExportUpdate;
        // Audio rings are reused across sessions, so starting a recording allocates no managed memory. The reader only
        // consumes slots this session's writer filled, so stale contents are harmless.
        static readonly Stack<(float[] samples, long[] indices)> AudioRings = new();
        readonly float[] audio;
        readonly long[] audioIndices;
        // Opus packets hold 20 ms: 960 stereo samples at 48 kHz.
        const int OpusFrameSamples = 960;
        internal readonly float[] opus = new float[OpusFrameSamples * 2];
        readonly Thread worker;
        readonly string tempDirectory;
        readonly int width, height, fps, bitrate, threads;
        // The depth video, or null. ColorBytes: where its plane starts in each frame buffer.
        internal readonly DepthFormat Depth;
        internal readonly int ColorBytes;
        readonly long startTicks = Stopwatch.GetTimestamp();
        internal long audioWritten;
        long audioRead;
        long audioEndIndex;
        double audioClockOffset;
        int submitted, consumed;
        int opusSamples;
        readonly long MaximumFrameMicroseconds;
        const int JoinSamples = 240; // 5 ms at 48 kHz; soften cuts without changing pitch.
        long sourceVideoTimestamp = -1;
        // The video timeline in output frames: each frame advances it by its time since the last, cut to one frame at the
        // minimum frame rate after a stall and at least a whole frame. Frames start at whole frames of it, on the 1/fps grid,
        // so nothing that assumes the nominal rate (FFmpeg among them) sees two frames round to the same slot.
        double timelineFrames;
        internal long videoTimestamp, audioTimelineSamples;
        internal int joinRemaining;
        internal float lastLeft;
        float joinLeft, joinRight, lastRight;
        long sourceIndex = -1;
        long nextSourceIndex = -1;
        float left, right, nextLeft, nextRight;

        internal double Elapsed => (Stopwatch.GetTimestamp() - startTicks) / (double)Stopwatch.Frequency;

        // A rolling session keeps recentSeconds of history and records manual ranges from it;
        // otherwise the whole session is written to path when it stops.
        internal RecordingSession(string path, string tempDirectory, int width, int height, int fps, int bitrate, int threads, int sampleRate, double dspTime,
            bool rolling = false, int recentSeconds = DefaultRecentSeconds, KeyValuePair<string, string>[] tags = null, int minimumFrameRate = DefaultMinimumFrameRate,
            EncoderSettings? encoding = null, DepthFormat depth = null)
        {
            this.encoding = encoding ?? EncoderSettings.Default;
            lock (AudioRings) (audio, audioIndices) = AudioRings.Count > 0 ? AudioRings.Pop() : (new float[AudioCapacity * 2], new long[AudioCapacity]);
            // Stalls longer than one frame at minimumFrameRate are cut from the video and audio together.
            MaximumFrameMicroseconds = 1000000 / minimumFrameRate;
            Rolling = rolling; this.recentSeconds = recentSeconds; this.tags = tags ?? Array.Empty<KeyValuePair<string, string>>();
            Path = path; this.tempDirectory = tempDirectory;
            this.width = width; this.height = height; this.fps = fps; this.bitrate = bitrate; this.threads = threads;
            // Only rolling buffers record depth: whole-session files (the Scene view) are color only.
            Depth = rolling ? depth : null;
            SampleRate = sampleRate; StartDspTime = dspTime;
            // The depth plane follows the color planes in the same readback.
            ColorBytes = RecordingCapture.FrameBytes(width, height);
            var depthBytes = Depth != null ? RecordingCapture.DepthBytes(Depth.Width, Depth.Height) : 0;
            for (var i = 0; i < Frames.Length; ++i) Frames[i] = new Frame(ColorBytes + depthBytes);
            worker = new Thread(Encode) { IsBackground = true, Name = "Video recording", Priority = ThreadPriority.BelowNormal };
            exporter = new Thread(Export) { IsBackground = true, Name = "Video export", Priority = ThreadPriority.BelowNormal };
            exporter.Start();
            worker.Start();
        }

        internal ProgressiveRecording BeginRecording(string path)
        {
            if (!Rolling || ManualRecording || Stopping || Finished || Volatile.Read(ref PendingExports) >= 3) return null;
            ManualRecording = true;
            var recording = new ProgressiveRecording(path, tags, Depth != null ? DepthVideo.PathFor(path) : null);
            commands.Enqueue(new Command(0, path, recording));
            return recording;
        }

        internal void EndRecording()
        {
            if (!ManualRecording) return;
            ManualRecording = false;
            Interlocked.Increment(ref PendingExports);
            commands.Enqueue(new Command(1, null));
        }

        internal bool SaveRecent(string path)
        {
            if (!Rolling || Stopping || Finished || EncodedFrames == 0 || Volatile.Read(ref PendingExports) >= 3) return false;
            Interlocked.Increment(ref PendingExports);
            commands.Enqueue(new Command(2, path));
            return true;
        }

        void QueueExport(IntPtr encoder, string path, long start)
        {
            var snapshot = nrr_snapshot(encoder, (ulong)Math.Max(0, start), (ulong)Interlocked.Read(ref EncodedMicroseconds));
            if (snapshot != IntPtr.Zero && exports.TryAdd((snapshot, path))) return;
            var error = snapshot == IntPtr.Zero ? Marshal.PtrToStringAnsi(nrr_error(encoder)) : "Three video exports are already pending; try again shortly.";
            if (snapshot != IntPtr.Zero) nrr_snapshot_destroy(snapshot);
            Saved.Enqueue(new SaveResult(path, error));
            Interlocked.Decrement(ref PendingExports);
        }

        void ProcessCommands(IntPtr encoder)
        {
            // Ending or saving needs a keyframe and its audio in the buffer; a new buffer has them within a frame or two.
            while (commands.TryPeek(out var command) && (command.Kind == 0 || EncodedFrames > 0 && audioPackets > 0))
            {
                commands.TryDequeue(out command);
                if (command.Kind == 0)
                {
                    manualPath = command.Path;
                    manualRecording = command.Recording;
                    manualStart = Interlocked.Read(ref EncodedMicroseconds);
                    nrr_retain(encoder, (ulong)manualStart, recentSeconds);
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(manualPath));
                    Check(nrr_stream_begin(encoder, manualPath + ".partial", Depth != null ? DepthVideo.PathFor(manualPath) + ".partial" : null, (ulong)manualStart), encoder);
                    nextExportUpdate = manualStart + 1000000;
                }
                else if (command.Kind == 1)
                {
                    try { FinishManual(encoder); }
                    finally { Interlocked.Decrement(ref PendingExports); }
                    manualPath = null; manualRecording = null;
                    nrr_retain(encoder, ulong.MaxValue, recentSeconds);
                }
                else QueueExport(encoder, command.Path, Interlocked.Read(ref EncodedMicroseconds) - recentSeconds * 1000000L);
            }
        }

        void UpdateManual(IntPtr encoder, bool finish)
        {
            var end = Interlocked.Read(ref EncodedMicroseconds);
            var sealedBytes = nrr_stream_update(encoder, (ulong)end, finish ? 1 : 0);
            if (sealedBytes < 0) throw new IOException(Marshal.PtrToStringAnsi(nrr_error(encoder)));
            Interlocked.Exchange(ref manualRecording.SealedBytes, sealedBytes);
            nextExportUpdate = end + 1000000;
        }

        void FinishManual(IntPtr encoder)
        {
            UpdateManual(encoder, true);
            Publish(manualPath);
            manualRecording.Completed = true;
            Saved.Enqueue(new SaveResult(manualPath, null));
        }

        // Gives a finished recording its name. Its depth video appears first, so the recording is never seen without it. An
        // existing recording is never replaced, but a depth video already at the name whose recording is gone belongs to
        // no recording: it would block this one, or be taken for this one's depth when it has none, so it goes.
        void Publish(string path)
        {
            if (File.Exists(path)) throw new IOException("A recording already exists at " + path);
            var depth = DepthVideo.PathFor(path);
            if (File.Exists(depth)) File.Delete(depth);
            if (Depth != null) File.Move(depth + ".partial", depth);
            File.Move(path + ".partial", path);
        }

        void Export()
        {
            foreach (var job in exports.GetConsumingEnumerable())
            {
                string error = null;
                try
                {
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(job.path));
                    if (nrr_export(job.snapshot, job.path + ".partial", Depth != null ? DepthVideo.PathFor(job.path) + ".partial" : null) == 0) throw new IOException(Marshal.PtrToStringAnsi(nrr_snapshot_error(job.snapshot)));
                    Publish(job.path);
                }
                catch (Exception exception) { error = exception.Message; }
                finally { nrr_snapshot_destroy(job.snapshot); }
                Saved.Enqueue(new SaveResult(job.path, error));
                Interlocked.Decrement(ref PendingExports);
            }
        }

        internal Frame AcquireFrame(long timestamp)
        {
            var frame = Frames[submitted % Frames.Length];
            if (Volatile.Read(ref frame.State) != 0) { ++DroppedFrames; return null; }
            frame.Timestamp = timestamp;
            Volatile.Write(ref frame.State, 1);
            Interlocked.Increment(ref submitted);
            ++CapturedFrames;
            LastVideoTimestamp = timestamp;
            return frame;
        }

        internal void PushAudio(float[] data, int channels, double dspTime)
            => PushAudioAt(data, channels, dspTime, SampleRate, Elapsed);

        // The DSP clock can stop on focus/audio suspension and restart on device changes.
        // Keep the recording on its monotonic video timeline; normalize changed device
        // rates into the session's fixed-rate ring without allocating on the audio thread.
        internal void PushAudioAt(float[] data, int channels, double dspTime, int inputRate, double elapsed)
        {
            if (CaptureEnded || Finished) return;
            var inputCount = data.Length / channels;
            var duration = inputCount / (double)inputRate;
            var time = dspTime - StartDspTime + audioClockOffset;
            if (Math.Abs(time - elapsed) > Math.Max(.1, duration * 2))
            {
                audioClockOffset += elapsed - time;
                time = elapsed;
                Interlocked.Increment(ref AudioClockCorrections);
            }
            var position = time * SampleRate;
            var start = Math.Max(audioEndIndex, (long)Math.Round(position));
            var end = (long)Math.Round(position + duration * SampleRate);
            var count = end - start;
            if (count <= 0) return; // A listener handover can deliver overlapping mix blocks.
            var write = audioWritten;
            if (write + count - Volatile.Read(ref audioRead) > AudioCapacity) { Interlocked.Increment(ref AudioOverruns); return; }
            for (var i = 0; i < count; ++i)
            {
                var slot = (int)((write + i) & (AudioCapacity - 1));
                audioIndices[slot] = start + i;
                var sample = Math.Clamp((start + i - position) * inputRate / SampleRate, 0, inputCount - 1);
                var index = (int)sample;
                Mix(data, channels, index, out var l, out var r);
                Mix(data, channels, Math.Min(index + 1, inputCount - 1), out var nextL, out var nextR);
                var fraction = (float)(sample - index);
                audio[slot * 2] = l + (nextL - l) * fraction;
                audio[slot * 2 + 1] = r + (nextR - r) * fraction;
            }
            Volatile.Write(ref audioWritten, write + count);
            Volatile.Write(ref audioEndIndex, end);
            Interlocked.Add(ref CapturedAudioSamples, count);
        }

        static void Mix(float[] data, int channels, int index, out float l, out float r)
        {
            var offset = index * channels;
            l = data[offset]; r = channels == 1 ? l : data[offset + 1];
            if (channels <= 2) return;
            // Preserve centre/surround content when Unity uses multichannel output.
            var centre = data[offset + 2] * .7071068f;
            l += centre; r += centre;
            for (var c = 4; c < channels; ++c)
                if ((c & 1) == 0) l += data[offset + c] * .7071068f;
                else r += data[offset + c] * .7071068f;
            l = Math.Clamp(l, -1, 1); r = Math.Clamp(r, -1, 1);
        }

        internal void ReadSample(long index, out float l, out float r)
        {
            var read = audioRead;
            var written = Volatile.Read(ref audioWritten);
            while (read < written && audioIndices[(int)(read & (AudioCapacity - 1))] < index) ++read;
            var slot = (int)(read & (AudioCapacity - 1));
            if (read < written && audioIndices[slot] == index)
            {
                l = audio[slot * 2]; r = audio[slot * 2 + 1]; ++read;
            }
            else { l = 0; r = 0; }
            Volatile.Write(ref audioRead, read);
        }

        internal long AudioReadyUntil(long videoMicroseconds, double elapsed) =>
            Math.Min(videoMicroseconds, Math.Max(Volatile.Read(ref audioEndIndex) * 1000000 / SampleRate,
                (long)((elapsed - .1) * 1000000)));

        // Audio follows the same edits as video: retain each frame's beginning, discard its stalled remainder.
        void EncodeAudioInterval(IntPtr encoder, long sourceStart, long outputEnd, bool final = false)
        {
            var end = outputEnd * 48000 / 1000000;
            var start = audioTimelineSamples;
            var sourceEnd = sourceStart + (end - start) * 1000000 / 48000;
            while (!CaptureEnded && AudioReadyUntil(sourceEnd, Elapsed) < sourceEnd) Thread.Sleep(1);
            for (; audioTimelineSamples < end; ++audioTimelineSamples)
            {
                var source = sourceStart * (double)SampleRate / 1000000
                    + (audioTimelineSamples - start) * (double)SampleRate / 48000;
                var index = (long)source;
                if (sourceIndex != index)
                {
                    if (nextSourceIndex == index) { left = nextLeft; right = nextRight; }
                    else ReadSample(index, out left, out right);
                    sourceIndex = index;
                }
                var fraction = (float)(source - index);
                if (fraction > 0 && nextSourceIndex != index + 1)
                {
                    ReadSample(index + 1, out nextLeft, out nextRight);
                    nextSourceIndex = index + 1;
                }
                var l = fraction == 0 ? left : left + (nextLeft - left) * fraction;
                var r = fraction == 0 ? right : right + (nextRight - right) * fraction;
                if (joinRemaining > 0)
                {
                    var blend = 1f - (float)--joinRemaining / JoinSamples;
                    blend *= blend * (3 - 2 * blend);
                    l = joinLeft + (l - joinLeft) * blend;
                    r = joinRight + (r - joinRight) * blend;
                }
                var edgeSamples = final ? Math.Min(audioTimelineSamples, end - audioTimelineSamples - 1) : audioTimelineSamples;
                if (edgeSamples < JoinSamples)
                {
                    var gain = (float)edgeSamples / (JoinSamples - 1);
                    gain *= gain * (3 - 2 * gain);
                    l *= gain; r *= gain;
                }
                lastLeft = l; lastRight = r;
                opus[opusSamples * 2] = l; opus[opusSamples * 2 + 1] = r;
                if (++opusSamples == OpusFrameSamples)
                {
                    Check(nrr_audio(encoder, opus), encoder);
                    ++audioPackets;
                    opusSamples = 0;
                }
            }
        }

        long FrameTime(double frames) => (long)Math.Round(frames, MidpointRounding.AwayFromZero) * 1000000L / fps;

        // Output frames for a time between source frames: whole frames when it is one (capture times are whole frames
        // rounded to microseconds), cut to one frame at the minimum frame rate, and at least one.
        double TimelineSteps(long microseconds)
        {
            var frames = Math.Min(microseconds, MaximumFrameMicroseconds) * (double)fps / 1000000;
            if (Math.Abs(frames - Math.Round(frames)) < .001) frames = Math.Round(frames);
            return Math.Max(1, frames);
        }

        void AdvanceTimeline(IntPtr encoder, long timestamp)
        {
            if (sourceVideoTimestamp >= 0)
            {
                var delta = Math.Max(1, timestamp - sourceVideoTimestamp);
                timelineFrames += TimelineSteps(delta);
                videoTimestamp = FrameTime(timelineFrames);
                EncodeAudioInterval(encoder, sourceVideoTimestamp, videoTimestamp);
                // Do not splice ordinary timestamp rounding: only cuts larger than
                // one output sample need a join.
                if (delta > MaximumFrameMicroseconds + 1000000 / 48000)
                {
                    joinLeft = lastLeft; joinRight = lastRight; joinRemaining = JoinSamples;
                    sourceIndex = nextSourceIndex = -1;
                }
            }
            sourceVideoTimestamp = timestamp;
        }

        static void Check(int result, IntPtr encoder)
        {
            if (result == 0) throw new IOException(Marshal.PtrToStringAnsi(nrr_error(encoder)));
        }

        void Encode()
        {
            IntPtr encoder = IntPtr.Zero;
            var temporaryPath = Path + ".partial";
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path));
                Directory.CreateDirectory(tempDirectory);
                var settings = encoding;
                encoder = nrr_create(temporaryPath, tempDirectory, width, height, fps, bitrate, threads, ref settings);
                if (encoder == IntPtr.Zero) throw new IOException("Could not create the WebM encoder or recording file.");
                foreach (var tag in tags) Check(nrr_tag(encoder, tag.Key, tag.Value), encoder);
                if (Depth != null)
                {
                    // Depth is a quarter of the pixels or fewer: half the color encoder's threads are ample.
                    Check(nrr_depth(encoder, Depth.Width, Depth.Height, Depth.Kbps, Math.Max(1, threads / 2), ref settings), encoder);
                    foreach (var tag in Depth.Tags) Check(nrr_depth_tag(encoder, tag.Key, tag.Value), encoder);
                }
                if (Rolling) nrr_retain(encoder, ulong.MaxValue, recentSeconds);
                Ready = true;
                while (true)
                {
                    ProcessCommands(encoder);
                    if (consumed == Volatile.Read(ref submitted))
                    {
                        if (Stopping && !CaptureEnded && (EncodedFrames > 0 || Elapsed * 1000000 - StopTimestamp >= MaximumStopWaitMicroseconds)) CaptureEnded = true;
                        if (CaptureEnded) break;
                        Thread.Sleep(1);
                        continue;
                    }
                    var frame = Frames[consumed % Frames.Length];
                    var state = Volatile.Read(ref frame.State);
                    if (state == 1) { Thread.Sleep(1); continue; }
                    if (state == 3) { ++ReadbackErrors; }
                    else
                    {
                        var begin = Stopwatch.GetTimestamp();
                        AdvanceTimeline(encoder, frame.Timestamp);
                        Check(nrr_video(encoder, frame.Pointer, videoTimestamp, (int)Math.Min(MaximumFrameMicroseconds, 1000000 / fps),
                            Depth != null ? frame.Pointer + ColorBytes : IntPtr.Zero), encoder);
                        var elapsed = (Stopwatch.GetTimestamp() - begin) * 1000.0 / Stopwatch.Frequency;
                        EncodeMilliseconds += elapsed;
                        MaxEncodeMilliseconds = Math.Max(MaxEncodeMilliseconds, elapsed);
                        Interlocked.Increment(ref EncodedFrames);
                        if (Stopping) CaptureEnded = true;
                        Interlocked.Exchange(ref EncodedMicroseconds, FrameTime(timelineFrames + 1));
                        Interlocked.Exchange(ref BufferedBytes, (long)nrr_buffer_bytes(encoder));
                        if (manualPath != null && EncodedMicroseconds >= nextExportUpdate) UpdateManual(encoder, false);
                    }
                    Volatile.Write(ref frame.State, 0);
                    ++consumed;
                }
                if (EncodedFrames == 0 && !Rolling) throw new IOException("No GPU frames were captured; the partial recording was preserved.");
                if (EncodedFrames == 0 && manualPath != null) throw new IOException("No frames were captured before the recording stopped.");
                nrr_end_video(encoder);
                var end = FrameTime(timelineFrames + TimelineSteps(Math.Max(1000000 / fps, StopTimestamp - sourceVideoTimestamp)));
                EncodeAudioInterval(encoder, sourceVideoTimestamp, end, true);
                if (opusSamples > 0)
                {
                    Array.Clear(opus, opusSamples * 2, opus.Length - opusSamples * 2);
                    Check(nrr_audio(encoder, opus), encoder);
                    ++audioPackets;
                }
                Interlocked.Exchange(ref EncodedMicroseconds, end);
                // An end or save requested while the buffer was still empty runs now that it has content.
                ProcessCommands(encoder);
                if (Rolling && manualPath != null)
                {
                    FinishManual(encoder);
                    manualPath = null; manualRecording = null;
                    nrr_retain(encoder, ulong.MaxValue, recentSeconds);
                }
                Check(nrr_finish(encoder), encoder);
                nrr_destroy(encoder);
                encoder = IntPtr.Zero;
                if (Rolling) File.Delete(temporaryPath);
                else File.Move(temporaryPath, Path);
            }
            catch (Exception exception)
            {
                // Surface the failure to the caller; preserve partial data for diagnosis/recovery.
                Error = exception.Message;
                if (manualRecording != null) manualRecording.Error = exception.Message;
            }
            finally
            {
                if (encoder != IntPtr.Zero) nrr_destroy(encoder);
                exports.CompleteAdding();
                exporter.Join();
                Finished = true;
            }
        }

        internal void Stop()
        {
            if (Stopping) return;
            StopTimestamp = (long)(Elapsed * 1000000);
            Stopping = true;
            // Otherwise the encoder ends capture once the first frame is encoded (or after a short wait).
            Interlocked.MemoryBarrier();
            if (Volatile.Read(ref EncodedFrames) > 0) CaptureEnded = true;
        }

        internal bool ReadbacksComplete
        {
            get { foreach (var frame in Frames) if (Volatile.Read(ref frame.State) == 1) return false; return true; }
        }

        public void Dispose()
        {
            Stop();
            CaptureEnded = true;
            // Only teardown uses a wait. A normal stop drains asynchronously while gameplay continues.
            foreach (var frame in Frames)
                if (Volatile.Read(ref frame.State) == 1) frame.Request.WaitForCompletion();
            worker.Join();
            exports.Dispose();
            foreach (var frame in Frames) frame.Pixels.Dispose();
            lock (AudioRings) AudioRings.Push((audio, audioIndices));
        }
    }
}
