using System;
using System.Runtime.CompilerServices;
using BepInEx.Configuration;
using PerfectRandom.Sulfur.Core;
using UnityEngine;
using UnityEngine.InputSystem;
using SULFURTogether.Logging;

namespace SULFURTogether.PlayerInput
{
    /// <summary>
    /// PAD-1: the gamepad half of the mod's own "hold to ..." prompts. A prompt keeps its keyboard key from
    /// the .cfg; on a gamepad it uses the button the player has bound to the game's Interact action, so a rebind, Steam
    /// Input and every pad layout follow the game.
    ///
    /// <para>Interact counts here only while a GAMEPAD drives it: on the keyboard the .cfg key stays the one key, also for
    /// a player who moved it away from E. The game disables its on-foot controls in the inventory, a dialogue, the pause
    /// menu and cinematics, where the button means something else; a hold ends there and needs a new press afterwards.</para>
    ///
    /// <para>Each read sits in its own non-inlined method behind a guard, so a game update that moves one of these types
    /// costs the gamepad and leaves the keyboard key working. "Not there yet" (no level, no player) is no error.</para>
    /// </summary>
    internal static class InteractButton
    {
        /// <summary>The gamepad's Interact button is down.</summary>
        public static bool PadHeld()
        {
            try { return ReadPadHeld(); }
            catch (Exception ex) { TickGuard.Report("InteractButton.Read", ex); return false; }
        }

        /// <summary>The gamepad's Interact button went down this frame and is still down.</summary>
        public static bool PadPressedThisFrame()
        {
            try { return ReadPadPressed(); }
            catch (Exception ex) { TickGuard.Report("InteractButton.Read", ex); return false; }
        }

        /// <summary>The game is listening to Interact (false in menus, dialogues and cinematics).</summary>
        public static bool Listening()
        {
            try { return ReadListening(); }
            catch (Exception ex) { TickGuard.Report("InteractButton.Read", ex); return false; }
        }

        /// <summary>A .cfg key is held. Without a keyboard device BepInEx would throw on every read.</summary>
        public static bool KeyHeld(KeyboardShortcut key) => CanRead(key) && key.IsPressed();

        /// <summary>A .cfg key went down this frame.</summary>
        public static bool KeyDown(KeyboardShortcut key) => CanRead(key) && key.IsDown();

        /// <summary>Rich text that draws the gamepad's Interact button, or null while the player is on keyboard and mouse
        /// (the caller then names its .cfg key). See <see cref="PadGlyph.For"/>.</summary>
        public static string? Glyph()
        {
            try { return PadGlyph.For(Interact()); }
            catch (Exception ex) { TickGuard.Report("InteractButton.Glyph", ex); return null; }
        }

        // ------------------------------------------------------------------------------------------------ reads

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static InputAction? Interact()
        {
            var gm = StaticInstance<GameManager>.Instance;
            return gm == null ? null : gm.InputActions?.OnFoot.Interact;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool ReadPadHeld()
        {
            InputAction? interact = Interact();
            return interact != null && interact.IsPressed() && interact.activeControl?.device is Gamepad;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool ReadPadPressed()
        {
            InputAction? interact = Interact();
            return interact != null && interact.WasPerformedThisFrame() && ReadPadHeld();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool ReadListening()
        {
            InputAction? interact = Interact();
            return interact != null && interact.enabled;
        }

        private static bool CanRead(KeyboardShortcut key)
        {
            if (key.MainKey >= KeyCode.Mouse0) return true; // a mouse button
            try { return HasKeyboard(); }
            catch (Exception ex) { TickGuard.Report("InteractButton.Keyboard", ex); return true; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool HasKeyboard() => Keyboard.current != null;
    }
}
