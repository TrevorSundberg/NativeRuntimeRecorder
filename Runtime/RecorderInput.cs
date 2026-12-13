using UnityEngine;

namespace NativeRuntimeRecorder
{
    // The recorder's only input: hotkeys and the pointer for the cursor overlay. Uses Rewired when NRR_REWIRED (or REWIRED)
    // is defined and Rewired is ready, then the Input System package, then the legacy Input Manager.
    static class RecorderInput
    {
#if NRR_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
        // KeyCode to Input System key, filled on first use: 0 unknown, -1 no equivalent.
        static readonly int[] Keys = new int[512];
#endif

        internal static bool KeyDown(KeyCode key)
        {
            if (key == KeyCode.None) return false;
#if NRR_REWIRED || REWIRED
            if (Rewired.ReInput.isReady) return Rewired.ReInput.controllers.Keyboard.GetKeyDown(key);
#endif
#if NRR_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
            var keyboard = UnityEngine.InputSystem.Keyboard.current;
            var index = (int)key;
            if (keyboard == null || index >= Keys.Length) return false;
            if (Keys[index] == 0)
            {
                // Input System names match KeyCode except digits, the keypad and Return.
                var name = key.ToString();
                name = name.StartsWith("Alpha") ? "Digit" + name.Substring(5) : name.StartsWith("Keypad") ? "Numpad" + name.Substring(6) : key == KeyCode.Return ? "Enter" : name;
                Keys[index] = System.Enum.TryParse<UnityEngine.InputSystem.Key>(name, out var mapped) ? (int)mapped : -1;
            }
            return Keys[index] > 0 && keyboard[(UnityEngine.InputSystem.Key)Keys[index]].wasPressedThisFrame;
#elif ENABLE_LEGACY_INPUT_MANAGER
            return Input.GetKeyDown(key);
#else
            return false;
#endif
        }

        // Pointer position in screen pixels (bottom-left origin), or null without a mouse.
        internal static Vector2? PointerPosition()
        {
#if NRR_REWIRED || REWIRED
            if (Rewired.ReInput.isReady) return Rewired.ReInput.controllers.Mouse.screenPosition;
#endif
#if NRR_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
            var mouse = UnityEngine.InputSystem.Mouse.current;
            return mouse == null ? null : mouse.position.ReadValue();
#elif ENABLE_LEGACY_INPUT_MANAGER
            return Input.mousePresent ? Input.mousePosition : null;
#else
            return null;
#endif
        }
    }
}
