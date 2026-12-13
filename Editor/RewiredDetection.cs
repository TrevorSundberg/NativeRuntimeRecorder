#if !NRR_REWIRED && !REWIRED
using UnityEditor;
using UnityEngine;

namespace NativeRuntimeRecorder.Editor
{
    // Rewired ships as DLLs rather than a package, so the assembly definition cannot detect it; point out the define once a session.
    [InitializeOnLoad]
    static class RewiredDetection
    {
        static RewiredDetection()
        {
            if (SessionState.GetBool("NativeRuntimeRecorder.RewiredHint", false) || System.Type.GetType("Rewired.ReInput, Rewired_Core") == null) return;
            SessionState.SetBool("NativeRuntimeRecorder.RewiredHint", true);
            Debug.Log("Native Runtime Recorder: Rewired found. Add NRR_REWIRED to Player > Scripting Define Symbols to read recorder hotkeys and the cursor through Rewired.");
        }
    }
}
#endif
