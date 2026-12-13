using UnityEngine;

namespace NativeRuntimeRecorder.Editor
{
    // Lets the recorder window edit SceneViewRecorder.Options with the standard property drawers.
    sealed class SceneViewOptionsHolder : ScriptableObject
    {
        public RecorderOptions Options = new();
    }
}
