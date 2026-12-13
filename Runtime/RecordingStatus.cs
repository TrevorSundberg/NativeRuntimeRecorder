using System;
using System.IO;

namespace NativeRuntimeRecorder
{
    /// <summary>
    /// Display helper for a recording indicator: the elapsed time while recording, then a
    /// "Saved"/"failed" message that fades out. It draws nothing itself; read it each frame.
    /// </summary>
    public sealed class RecordingStatus
    {
        public enum Kind { Hidden, Recording, Saved, Error }
        double shownAt;
        long lastEncoded, recordingStart;
        bool errorShown;
        public Kind State { get; private set; }
        /// <summary>Whole seconds recorded by the current manual recording.</summary>
        public int Seconds { get; private set; }
        /// <summary>"Recording 01:23", "Saved clip.webm", "Recording failed", or null when hidden.</summary>
        public string Text { get; private set; }
        /// <summary>1 while shown; smoothly fades to 0 after a saved (6 s) or error (10 s) message.</summary>
        public float Opacity { get; private set; }

        internal void Begin()
        {
            errorShown = false;
            recordingStart = lastEncoded;
            Seconds = -1;
            State = Kind.Recording;
            Text = "Recording";
            Opacity = 1;
        }

        internal void ShowSaved(string path, double now)
        {
            errorShown = false;
            shownAt = now;
            Text = $"Saved {Path.GetFileName(path)}";
            State = Kind.Saved;
            Opacity = 1;
        }

        internal void ShowError(double now)
        {
            if (errorShown) return;
            errorShown = true;
            shownAt = now;
            Text = "Recording failed";
            State = Kind.Error;
            Opacity = 1;
        }

        internal void Update(RecordingSession session, double now)
        {
            if (session != null && session.Finished && session.Error != null) ShowError(now);
            UpdateProgress(session != null && session.ManualRecording, session?.EncodedMicroseconds ?? 0, now);
        }

        internal void UpdateProgress(bool active, long encodedMicroseconds, double now)
        {
            if (encodedMicroseconds < lastEncoded) recordingStart = 0;
            lastEncoded = encodedMicroseconds;
            if (State is Kind.Saved or Kind.Error)
            {
                var duration = State == Kind.Error ? 10 : 6;
                var fade = (float)Math.Clamp((duration - (now - shownAt)) / 1.5, 0, 1);
                Opacity = fade * fade * (3 - 2 * fade);
                if (Opacity > 0) return;
            }
            var state = active ? Kind.Recording : Kind.Hidden;
            var seconds = (int)Math.Max(0, (encodedMicroseconds - recordingStart) / 1000000);
            if (state != State || active && seconds != Seconds)
                Text = active ? $"Recording {seconds / 60:00}:{seconds % 60:00}" : null;
            State = state;
            Seconds = seconds;
            Opacity = state == Kind.Hidden ? 0 : 1;
        }
    }
}
