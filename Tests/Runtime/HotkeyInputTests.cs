#if NRR_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
using System.Collections;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.TestTools;

namespace NativeRuntimeRecorder.Tests
{
    // Hotkeys must report each press exactly once whether the game processes Input System events in Update, in
    // FixedUpdate (with fixed steps slower or faster than frames) or manually.
    public sealed class HotkeyInputTests
    {
        sealed class Counter : MonoBehaviour
        {
            readonly Hotkey plain = new(), control = new(), other = new();
            internal int Plain, Control, Other;

            void Update()
            {
                if (plain.Down(KeyCode.F9, HotkeyModifiers.None)) ++Plain;
                if (control.Down(KeyCode.F9, HotkeyModifiers.Control)) ++Control;
                if (other.Down(KeyCode.Alpha1, HotkeyModifiers.None)) ++Other;
            }
        }

        InputSettings original, settings;
        Keyboard keyboard;
        float fixedStep;
        GameObject host;
        LogGuard log;

        [SetUp]
        public void SetUp()
        {
            log = new LogGuard();
            original = InputSystem.settings;
            fixedStep = Time.fixedDeltaTime;
        }

        [TearDown]
        public void TearDown()
        {
            Object.Destroy(host);
            InputSystem.settings = original;
            Object.Destroy(settings);
            Time.fixedDeltaTime = fixedStep;
            InputSystem.RemoveDevice(keyboard);
            log.AssertClean();
        }

        [UnityTest]
        public IEnumerator EachPressCountsOnceInEveryUpdateMode([Values] InputSettings.UpdateMode mode, [Values(0.002f, 0.1f)] float step)
        {
            settings = ScriptableObject.CreateInstance<InputSettings>();
            settings.updateMode = mode;
            settings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
            settings.editorInputBehaviorInPlayMode = InputSettings.EditorInputBehaviorInPlayMode.AllDeviceInputAlwaysGoesToGameView;
            InputSystem.settings = settings;
            // Added after the settings, so the device stays enabled while the Editor window is in the background.
            keyboard = InputSystem.AddDevice<Keyboard>();
            InputSystem.EnableDevice(keyboard);
            keyboard.MakeCurrent();
            Time.fixedDeltaTime = step;
            host = new GameObject("Hotkeys");
            var counter = host.AddComponent<Counter>();
            yield return Hold(mode);
            // Two plain presses, then one with Control held: each is held across several frames and fixed steps.
            foreach (var keys in new[] { new[] { Key.F9 }, new[] { Key.F9 }, new[] { Key.LeftCtrl, Key.F9 } })
            {
                InputSystem.QueueStateEvent(keyboard, new KeyboardState(keys));
                yield return Hold(mode);
                InputSystem.QueueStateEvent(keyboard, new KeyboardState());
                yield return Hold(mode);
            }
            Assert.That((counter.Plain, counter.Control, counter.Other), Is.EqualTo((2, 1, 0)), $"{mode}, fixed step {step}");
        }

        // Several frames and at least two fixed steps, updating input each frame in manual mode (after Update, as a game
        // that updates input late would).
        static IEnumerator Hold(InputSettings.UpdateMode mode)
        {
            for (var frame = 0; frame < 6; ++frame)
            {
                if (mode == InputSettings.UpdateMode.ProcessEventsManually) InputSystem.Update();
                yield return null;
            }
            for (var step = 0; step < 3; ++step) yield return new WaitForFixedUpdate();
            if (mode == InputSettings.UpdateMode.ProcessEventsManually) InputSystem.Update();
            yield return null;
            yield return null;
        }
    }
}
#endif
