using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using UnityEngine;

namespace NativeRuntimeRecorder
{
    // One worker owns file IO and VP9/Opus decoding. The main thread uploads retained
    // planes; Unity's audio thread only consumes a bounded PCM ring, never file IO.
    internal sealed class WebMPlayback : IDisposable
    {
        const string Library = RecordingSession.NativeLibrary;
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr nrr_playback_open([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
            out int status, out int width, out int height, out double duration, out int audio, StringBuilder error, int capacity);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] static extern int nrr_playback_frame(IntPtr decoder, double time, IntPtr pixels);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] static extern void nrr_playback_seek(IntPtr decoder);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] static extern int nrr_playback_audio(IntPtr decoder, long start, [Out] float[] stereo, int frames);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr nrr_playback_error(IntPtr decoder);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] static extern void nrr_playback_close(IntPtr decoder);

        readonly object gate = new();
        readonly object audioGate = new();
        readonly Thread worker;
        readonly string path, depthPath;
        readonly float[] ring = new float[131072], audioBlock = new float[4096];
        int read, write, count, generation, completedGeneration = -1;
        bool stopping, requested = true, frameReady;
        double requestedTime;
        byte[] pixels, depthPixels;
        GCHandle pinned, depthPinned;
        IntPtr pointer, depthPointer;
        internal int Width { get; private set; }
        internal int Height { get; private set; }
        internal double Duration { get; private set; }
        internal bool HasAudio { get; private set; }
        // The depth video opened beside the recording (same frames and timestamps); its frames decode with the color frames.
        internal bool HasDepth { get => hasDepth; private set => hasDepth = value; }
        volatile bool hasDepth;
        internal int DepthWidth { get; private set; }
        // The farthest depth the uploaded depth frame records (0 far to 1 near), or -1 if it records none (blanked).
        internal float DepthFarthest { get; private set; } = -1;
        internal int DepthHeight { get; private set; }
        internal volatile string DepthError;
        internal volatile bool Ready, Unsupported;
        internal volatile string Error;
        internal int AudioUnderruns { get; private set; }

        internal WebMPlayback(string path, string depthPath = null)
        {
            this.path = path; this.depthPath = depthPath;
            worker = new Thread(Run) { IsBackground = true, Name = "WebM playback", Priority = System.Threading.ThreadPriority.BelowNormal };
            worker.Start();
        }
        internal void Request(double time)
        {
            lock (gate) { requestedTime = time; requested = true; Monitor.Pulse(gate); }
        }
        internal void Seek(double time)
        {
            lock (gate) { ++generation; Ready = false; frameReady = false; requestedTime = time; requested = true; Monitor.Pulse(gate); }
        }
        internal bool Upload(Texture2D y, Texture2D u, Texture2D v, Texture2D depth = null)
        {
            lock (gate)
            {
                if (!frameReady || completedGeneration != generation) return false;
                var luma = Width * Height;
                var chroma = ((Width + 1) / 2) * ((Height + 1) / 2);
                y.LoadRawTextureData(pointer, luma); u.LoadRawTextureData(pointer + luma, chroma); v.LoadRawTextureData(pointer + luma + chroma, chroma);
                y.Apply(false, false); u.Apply(false, false); v.Apply(false, false);
                // Only the depth luma is used; its chroma is constant.
                if (HasDepth && depth != null)
                {
                    depth.LoadRawTextureData(depthPointer, DepthWidth * DepthHeight); depth.Apply(false, false);
                    DepthFarthest = Farthest(depthPointer, DepthWidth, DepthHeight);
                }
                frameReady = false;
                return true;
            }
        }
        // As the web player does: every other pixel of every other row, luma 32 (far) to 235 (near), 16 where none was recorded.
        static unsafe float Farthest(IntPtr plane, int width, int height)
        {
            var bytes = (byte*)plane;
            var lowest = 256;
            for (var y = 0; y < height; y += 2)
                for (int i = y * width, end = i + width; i < end; i += 2) { int luma = bytes[i]; if (luma >= 24 && luma < lowest) lowest = luma; }
            return lowest > 255 ? -1 : Mathf.Clamp01((lowest - 32) / 203f);
        }
        internal void ReadAudio(float[] data)
        {
            lock (audioGate)
            {
                var length = Math.Min(count, data.Length);
                var first = Math.Min(length, ring.Length - read);
                Array.Copy(ring, read, data, 0, first);
                Array.Copy(ring, 0, data, first, length - first);
                read = (read + length) % ring.Length; count -= length;
                if (length < data.Length) { Array.Clear(data, length, data.Length - length); ++AudioUnderruns; }
            }
        }
        void Run()
        {
            IntPtr decoder = IntPtr.Zero, depthDecoder = IntPtr.Zero;
            try
            {
                var error = new StringBuilder(512);
                decoder = nrr_playback_open(path, out var status, out var width, out var height, out var duration, out var audio, error, error.Capacity);
                if (status == 2) { Unsupported = true; return; }
                if (decoder == IntPtr.Zero) throw new InvalidOperationException(error.ToString());
                if (depthPath != null)
                {
                    // A missing or unreadable depth video only loses 3D; the recording still plays.
                    depthDecoder = nrr_playback_open(depthPath, out var depthStatus, out var depthWidth, out var depthHeight, out _, out _, error, error.Capacity);
                    if (depthDecoder == IntPtr.Zero || depthStatus != 1) DepthError = depthStatus == 2 ? "The depth video is not VP9." : error.ToString();
                    else
                    {
                        DepthWidth = depthWidth; DepthHeight = depthHeight;
                        depthPixels = new byte[depthWidth * depthHeight + ((depthWidth + 1) / 2) * ((depthHeight + 1) / 2) * 2];
                        depthPinned = GCHandle.Alloc(depthPixels, GCHandleType.Pinned); depthPointer = depthPinned.AddrOfPinnedObject();
                        HasDepth = true;
                    }
                }
                Width = width; Height = height; Duration = duration; HasAudio = audio != 0;
                pixels = new byte[width * height + ((width + 1) / 2) * ((height + 1) / 2) * 2];
                pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned); pointer = pinned.AddrOfPinnedObject();
                long audioSample = 0;
                var currentGeneration = -1;
                while (true)
                {
                    double time; int nextGeneration; bool decodeFrame;
                    lock (gate)
                    {
                        while (!stopping && !requested) Monitor.Wait(gate);
                        if (stopping) return;
                        requested = false; time = requestedTime; nextGeneration = generation; decodeFrame = !frameReady;
                        if (nextGeneration != currentGeneration) decodeFrame = true;
                    }
                    if (currentGeneration != nextGeneration)
                    {
                        currentGeneration = nextGeneration; audioSample = (long)(time * 48000);
                        nrr_playback_seek(decoder);
                        if (HasDepth) nrr_playback_seek(depthDecoder);
                        lock (audioGate) { read = write = count = 0; }
                    }
                    // Upload owns the same frame buffer only while frameReady is true.
                    var frame = decodeFrame ? nrr_playback_frame(decoder, time, pointer) : 2;
                    if (frame == 0) throw new InvalidOperationException(Marshal.PtrToStringAnsi(nrr_playback_error(decoder)));
                    // Both videos share timestamps, so the same time selects the matching depth frame.
                    if (frame == 1 && HasDepth && nrr_playback_frame(depthDecoder, time, depthPointer) == 0)
                    {
                        DepthError = Marshal.PtrToStringAnsi(nrr_playback_error(depthDecoder));
                        HasDepth = false;
                    }
                    if (HasAudio)
                        while (true)
                        {
                            lock (audioGate) if (count >= 48000) break; // Half a second ahead, fixed memory.
                            lock (gate) if (stopping || generation != currentGeneration) break;
                            if (nrr_playback_audio(decoder, audioSample, audioBlock, audioBlock.Length / 2) == 0)
                                throw new InvalidOperationException(Marshal.PtrToStringAnsi(nrr_playback_error(decoder)));
                            audioSample += audioBlock.Length / 2;
                            lock (audioGate)
                            {
                                var first = Math.Min(audioBlock.Length, ring.Length - write);
                                Array.Copy(audioBlock, 0, ring, write, first);
                                Array.Copy(audioBlock, first, ring, 0, audioBlock.Length - first);
                                write = (write + audioBlock.Length) % ring.Length; count += audioBlock.Length;
                            }
                        }
                    lock (gate)
                        if (generation == currentGeneration)
                        {
                            if (frame == 1) frameReady = true;
                            completedGeneration = currentGeneration; Ready = true;
                        }
                }
            }
            catch (Exception error) { Error = error.Message; }
            finally
            {
                if (decoder != IntPtr.Zero) nrr_playback_close(decoder);
                if (depthDecoder != IntPtr.Zero) nrr_playback_close(depthDecoder);
            }
        }
        public void Dispose()
        {
            lock (gate) { stopping = true; Monitor.Pulse(gate); }
            worker.Join();
            if (pinned.IsAllocated) pinned.Free();
            if (depthPinned.IsAllocated) depthPinned.Free();
        }
    }
}
