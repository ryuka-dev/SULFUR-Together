using System;
using System.Runtime.CompilerServices;
using PerfectRandom.Sulfur.Core;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.InputSystem.LowLevel;
using SULFURTogether.Logging;

namespace SULFURTogether.PlayerInput
{
    /// <summary>
    /// VOTE-2: the gamepad button that says no to a session vote. A vote can come up anywhere, so it has to be one that
    /// nothing else has the player holding:
    ///  - on foot, the one bound to the game's Inspect weapon action (D-pad down by default);
    ///  - in a menu, the inventory, a dialogue or a loading screen, the left stick's press. There the D-pad is held to
    ///    scroll; on foot the stick may be held to sprint.
    /// The button itself is read, not an action: the game has its on-foot actions switched off in those screens.
    /// </summary>
    internal static class DeclineButton
    {
        /// <summary><paramref name="isStick"/> says which of the two buttons it is at the moment: a hold on one is no hold on
        /// the other.</summary>
        public static bool PadHeld(out bool isStick)
        {
            isStick = false;
            try { return ReadPadHeld(out isStick); }
            catch (Exception ex) { TickGuard.Report("DeclineButton.Read", ex); return false; }
        }

        /// <summary>See <see cref="PadGlyph.For"/>.</summary>
        public static string? Glyph()
        {
            try
            {
                InputAction? inspect = Inspect();
                return inspect != null ? PadGlyph.For(inspect) : PadGlyph.For(MenuButton);
            }
            catch (Exception ex) { TickGuard.Report("DeclineButton.Glyph", ex); return null; }
        }

        private const GamepadButton MenuButton = GamepadButton.LeftStick;

        /// <summary>The on-foot button's action, or null while it is the stick's turn: off foot, or on a pad the player took
        /// the action off.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static InputAction? Inspect()
        {
            var gm = StaticInstance<GameManager>.Instance;
            var actions = gm == null ? null : gm.InputActions;
            if (actions == null || !actions.OnFoot.enabled) return null;
            InputAction inspect = actions.OnFoot.InspectWeapon;
            foreach (InputControl control in inspect.controls)
                if (control.device is Gamepad) return inspect;
            return null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool ReadPadHeld(out bool isStick)
        {
            InputAction? inspect = Inspect();
            isStick = inspect == null;
            if (inspect == null)
            {
                foreach (Gamepad pad in Gamepad.all)
                    if (pad[MenuButton].isPressed) return true;
                return false;
            }
            foreach (InputControl control in inspect.controls)
                if (control.device is Gamepad && control is ButtonControl button && button.isPressed) return true;
            return false;
        }
    }
}
