namespace NativeRuntimeRecorder
{
    /// <summary>
    /// Shows recording state. <see cref="Present"/> runs once per rendered frame after the recorder captured it,
    /// so anything drawn directly there never appears in the video. Assign your own implementation to
    /// <see cref="ScreenRecorder.Indicator"/> (or the Editor's SceneViewRecorder.Indicator) to use your UI, or null to hide it.
    /// </summary>
    public interface IRecordingIndicator
    {
        void Present(RecordingStatus status);
    }
}
