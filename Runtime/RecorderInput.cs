using UnityEngine;

namespace NativeRuntimeRecorder
{
    /// <summary>Modifier keys a hotkey needs. A hotkey fires only when exactly these modifiers are held.</summary>
    [System.Flags]
    public enum HotkeyModifiers { None = 0, Control = 1, Shift = 2, Alt = 4, Command = 8 }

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

        internal static bool HotkeyDown(KeyCode key, HotkeyModifiers modifiers) => KeyDown(key) && HeldModifiers() == modifiers;

        static HotkeyModifiers HeldModifiers()
        {
#if NRR_REWIRED || REWIRED
            if (Rewired.ReInput.isReady)
            {
                var keys = Rewired.ReInput.controllers.Keyboard;
                return Modifiers(keys.GetKey(KeyCode.LeftControl) || keys.GetKey(KeyCode.RightControl), keys.GetKey(KeyCode.LeftShift) || keys.GetKey(KeyCode.RightShift),
                    keys.GetKey(KeyCode.LeftAlt) || keys.GetKey(KeyCode.RightAlt), keys.GetKey(KeyCode.LeftCommand) || keys.GetKey(KeyCode.RightCommand));
            }
#endif
#if NRR_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
            var keyboard = UnityEngine.InputSystem.Keyboard.current;
            return keyboard == null ? HotkeyModifiers.None : Modifiers(keyboard.ctrlKey.isPressed, keyboard.shiftKey.isPressed, keyboard.altKey.isPressed,
                keyboard.leftMetaKey.isPressed || keyboard.rightMetaKey.isPressed);
#elif ENABLE_LEGACY_INPUT_MANAGER
            return Modifiers(Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl), Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift),
                Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt), Input.GetKey(KeyCode.LeftCommand) || Input.GetKey(KeyCode.RightCommand));
#else
            return HotkeyModifiers.None;
#endif
        }

        static HotkeyModifiers Modifiers(bool control, bool shift, bool alt, bool command) =>
            (control ? HotkeyModifiers.Control : 0) | (shift ? HotkeyModifiers.Shift : 0) | (alt ? HotkeyModifiers.Alt : 0) | (command ? HotkeyModifiers.Command : 0);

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
