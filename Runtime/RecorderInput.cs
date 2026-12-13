using System.Collections.Generic;
using UnityEngine;

namespace NativeRuntimeRecorder
{
    /// <summary>Modifier keys a hotkey needs. A hotkey fires only when exactly these modifiers are held.</summary>
    [System.Flags]
    public enum HotkeyModifiers { None = 0, Control = 1, Shift = 2, Alt = 4, Command = 8 }

    // One caller's view of a hotkey: it reports each press exactly once, however the game updates its input.
    sealed class Hotkey
    {
        RecorderInput.Watch watch;
        int generation = -1;
        long seen;

        // True once for each press of key with exactly these modifiers held. Call it every frame from Update.
        internal bool Down(KeyCode key, HotkeyModifiers modifiers)
        {
            if (key == KeyCode.None) return false;
            if (generation != RecorderInput.Generation || watch.Key != key || watch.Modifiers != modifiers)
            {
                watch = RecorderInput.Track(key, modifiers);
                generation = RecorderInput.Generation;
                seen = watch.Presses;
            }
            RecorderInput.PollFrame();
            if (watch.Presses == seen) return false;
            seen = watch.Presses;
            // A press made while the caller was not checking, for example while its component was disabled, is stale.
            return Time.frameCount - watch.Frame <= 1;
        }
    }

    // The recorder's only input: hotkeys and the pointer for the cursor overlay. Hotkeys use Rewired when NRR_REWIRED (or
    // REWIRED) is defined and Rewired's keyboard is ready and enabled, then the Input System package, then the legacy
    // Input Manager. Each source is read where it updates, so presses are neither missed nor repeated in any update mode:
    // the Input System's dynamic, fixed or manual updates, and Rewired's Update, FixedUpdate or OnGUI loops or manual
    // updating. The pointer comes from the Input System or the Input Manager, which are current in every mode.
    static class RecorderInput
    {
        internal sealed class Watch
        {
            internal KeyCode Key;
            internal HotkeyModifiers Modifiers;
            // Presses so far, and the frame of the last one.
            internal long Presses;
            internal int Frame = -2;
            // Rewired: this press's down was already seen, so it counts once however long its input frame lasts.
            internal bool Held;
        }

        static readonly List<Watch> watches = new();
        static int polledFrame = -1;
        static bool installed;
        // Changes when Play Mode starts without a domain reload, so hotkeys drop watches from the previous session.
        internal static int Generation { get; private set; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
#if NRR_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
            UnityEngine.InputSystem.InputSystem.onAfterUpdate -= AfterInputUpdate;
#endif
            watches.Clear();
            polledFrame = -1;
            installed = false;
            ++Generation;
        }

        internal static Watch Track(KeyCode key, HotkeyModifiers modifiers)
        {
            foreach (var existing in watches)
                if (existing.Key == key && existing.Modifiers == modifiers) return existing;
            var watch = new Watch { Key = key, Modifiers = modifiers };
            watches.Add(watch);
            Install();
            return watch;
        }

        static void Install()
        {
            if (installed || !Application.isPlaying) return;
            installed = true;
#if UNITY_EDITOR && !NRR_REWIRED && !REWIRED
            // Rewired ships as DLLs rather than a package, so the assembly definition cannot detect it.
            if (System.Type.GetType("Rewired.ReInput, Rewired_Core") != null)
                Debug.Log("Native Runtime Recorder: Rewired found. Add NRR_REWIRED to Player > Scripting Define Symbols to read recorder hotkeys through Rewired.");
#endif
#if NRR_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
            UnityEngine.InputSystem.InputSystem.onAfterUpdate += AfterInputUpdate;
#endif
#if NRR_REWIRED || REWIRED
            var host = new GameObject("Native Runtime Recorder input") { hideFlags = HideFlags.HideInHierarchy };
            Object.DontDestroyOnLoad(host);
            host.AddComponent<RewiredFixedPoller>();
            guiPoller = host.AddComponent<RewiredGuiPoller>();
            guiPoller.enabled = false;
#endif
        }

        // At most one press a frame, so a source read several times in a frame cannot repeat one.
        static void Press(Watch watch)
        {
            if (watch.Frame == Time.frameCount) return;
            ++watch.Presses;
            watch.Frame = Time.frameCount;
        }

        // Reads the sources that update once a frame: the Input Manager, and Rewired updating in Update or manually.
        internal static void PollFrame()
        {
            if (polledFrame == Time.frameCount) return;
            polledFrame = Time.frameCount;
#if NRR_REWIRED || REWIRED
            var keyboard = RewiredKeyboard();
            var loop = keyboard != null ? RewiredLoop() : Loop.None;
            if (guiPoller != null) guiPoller.enabled = loop == Loop.OnGUI;
            if (keyboard != null)
            {
                if (loop == Loop.Update) PollRewired(keyboard);
                return;
            }
#endif
#if !(NRR_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM) && ENABLE_LEGACY_INPUT_MANAGER
            var held = Modifiers(Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl), Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift),
                Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt), Input.GetKey(KeyCode.LeftCommand) || Input.GetKey(KeyCode.RightCommand));
            foreach (var watch in watches)
                if (Input.GetKeyDown(watch.Key) && held == watch.Modifiers) Press(watch);
#endif
        }

        static HotkeyModifiers Modifiers(bool control, bool shift, bool alt, bool command) =>
            (control ? HotkeyModifiers.Control : 0) | (shift ? HotkeyModifiers.Shift : 0) | (alt ? HotkeyModifiers.Alt : 0) | (command ? HotkeyModifiers.Command : 0);

#if NRR_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
        // KeyCode to Input System key, filled on first use: 0 unknown, -1 no equivalent.
        static readonly int[] Keys = new int[512];

        static int InputSystemKey(KeyCode key)
        {
            var index = (int)key;
            if (index >= Keys.Length) return -1;
            if (Keys[index] == 0)
            {
                // Input System names match KeyCode except digits, the keypad and Return.
                var name = key.ToString();
                name = name.StartsWith("Alpha") ? "Digit" + name.Substring(5) : name.StartsWith("Keypad") ? "Numpad" + name.Substring(6) : key == KeyCode.Return ? "Enter" : name;
                Keys[index] = System.Enum.TryParse<UnityEngine.InputSystem.Key>(name, out var mapped) ? (int)mapped : -1;
            }
            return Keys[index];
        }

        // Runs after every Input System update, whether the game processes input in Update, in FixedUpdate or manually,
        // so a press is seen exactly in the update that received it.
        static void AfterInputUpdate()
        {
            var type = UnityEngine.InputSystem.LowLevel.InputState.currentUpdateType;
            // Editor updates carry input for Editor windows rather than the game.
            if (type == UnityEngine.InputSystem.LowLevel.InputUpdateType.Editor || type == UnityEngine.InputSystem.LowLevel.InputUpdateType.BeforeRender) return;
#if NRR_REWIRED || REWIRED
            if (RewiredKeyboard() != null) return;
#endif
            var keyboard = UnityEngine.InputSystem.Keyboard.current;
            if (keyboard == null) return;
            var held = Modifiers(keyboard.ctrlKey.isPressed, keyboard.shiftKey.isPressed, keyboard.altKey.isPressed, keyboard.leftMetaKey.isPressed || keyboard.rightMetaKey.isPressed);
            foreach (var watch in watches)
            {
                var key = InputSystemKey(watch.Key);
                if (key > 0 && keyboard[(UnityEngine.InputSystem.Key)key].wasPressedThisFrame && held == watch.Modifiers) Press(watch);
            }
        }
#endif

#if NRR_REWIRED || REWIRED
        enum Loop { None, Update, FixedUpdate, OnGUI }
        static RewiredGuiPoller guiPoller;

        // Null when Rewired is not ready or its keyboard is disabled: disabled controllers report no input.
        static Rewired.Keyboard RewiredKeyboard()
        {
            if (!Rewired.ReInput.isReady) return null;
            var keyboard = Rewired.ReInput.controllers.Keyboard;
            return keyboard != null && keyboard.enabled ? keyboard : null;
        }

        // Rewired tracks button presses separately for each update loop it runs in, and not at all in other loops, so
        // read them in exactly one loop it updates. Manual updating tracks a single sequence of input frames, which
        // Rewired requires games to update before input is read in Update.
        static Loop RewiredLoop()
        {
            var configuration = Rewired.ReInput.configuration;
            if (configuration.updateMode == Rewired.Config.UpdateMode.Manual) return Loop.Update;
            var loops = configuration.updateLoop;
            return (loops & Rewired.Config.UpdateLoopSetting.Update) != 0 ? Loop.Update
                : (loops & Rewired.Config.UpdateLoopSetting.FixedUpdate) != 0 ? Loop.FixedUpdate
                : (loops & Rewired.Config.UpdateLoopSetting.OnGUI) != 0 ? Loop.OnGUI : Loop.None;
        }

        static void PollRewired(Rewired.Keyboard keyboard)
        {
            var held = Modifiers(keyboard.GetKey(KeyCode.LeftControl) || keyboard.GetKey(KeyCode.RightControl), keyboard.GetKey(KeyCode.LeftShift) || keyboard.GetKey(KeyCode.RightShift),
                keyboard.GetKey(KeyCode.LeftAlt) || keyboard.GetKey(KeyCode.RightAlt), keyboard.GetKey(KeyCode.LeftCommand) || keyboard.GetKey(KeyCode.RightCommand));
            foreach (var watch in watches)
            {
                var down = keyboard.GetKeyDown(watch.Key);
                // A key stays down for its whole input frame, which spans several Unity frames when the game updates
                // Rewired less often than it renders. Only a down marks the press as seen: a key can read as held
                // before the input frame that reports its down.
                if (down && !watch.Held && held == watch.Modifiers) Press(watch);
                watch.Held = down || watch.Held && keyboard.GetKey(watch.Key);
            }
        }

        // Runs after Rewired's own update in each fixed step.
        [DefaultExecutionOrder(32000)]
        sealed class RewiredFixedPoller : MonoBehaviour
        {
            void FixedUpdate()
            {
                var keyboard = RewiredKeyboard();
                if (keyboard != null && RewiredLoop() == Loop.FixedUpdate) PollRewired(keyboard);
            }
        }

        // Enabled only while Rewired updates in OnGUI alone, so other games pay nothing for IMGUI.
        sealed class RewiredGuiPoller : MonoBehaviour
        {
            void OnGUI()
            {
                var keyboard = RewiredKeyboard();
                if (keyboard != null && RewiredLoop() == Loop.OnGUI) PollRewired(keyboard);
            }
        }
#endif

        // Pointer position in screen pixels (bottom-left origin), or null without a mouse.
        internal static Vector2? PointerPosition()
        {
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
