using System;
using System.Runtime.CompilerServices;
using BepInEx.Configuration;
using PerfectRandom.Sulfur.Core;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using SULFURTogether.Logging;

namespace SULFURTogether.PlayerInput
{
    /// <summary>
    /// PAD-1: the gamepad half of the mod's own "hold to ..." prompts, and the only place that reads the Input System
    /// for them. A prompt keeps its keyboard key from the .cfg; on a gamepad it uses the button the player has bound to
    /// the game's Interact action, so a rebind, Steam Input and every pad layout follow the game.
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

        /// <summary>
        /// Rich text that draws the gamepad's Interact button, or null while the player is on keyboard and mouse (the
        /// caller then names its .cfg key). Cheap enough to ask every frame; the string changes when the pad or the
        /// binding does, which is what makes a visible TextMeshPro text redraw.
        /// </summary>
        public static string? PadGlyph()
        {
            try { return ReadPadGlyph(); }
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

        // ------------------------------------------------------------------------------------------------ glyph

        private const string InteractStyle = "Font/OnFoot/Interact";

        private static string _glyphCode = "";
        private static TMP_FontAsset? _glyphFont;
        private static string _glyphText = "";

        // The game draws a button with the style tag <style=font/OnFoot/Interact>: the style holds the icon's code point and
        // the icon font of the current pad is a global fallback font. The tag alone is not enough for a text of ours:
        //  - its characters stay the same when the pad or the binding changes, and TextMeshPro ignores an equal string (the
        //    game re-parses its own hints by hand, not ours);
        //  - the icon fonts share code points (Xbox A, PlayStation Cross and the keyboard's 2 are all U+E902), and a text
        //    font remembers the first fallback glyph it found for one.
        // So the icon font is named in the text, next to the code point the style holds.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string? ReadPadGlyph()
        {
            if (!(InputIconsSwitcher.currentDevice is Gamepad pad)) return null;

            string code = TMP_Settings.defaultStyleSheet?.GetStyle(InteractStyle)?.styleOpeningDefinition ?? "";
            if (TryDecode(code, out char icon))
            {
                TMP_FontAsset? font = FindIconFont(icon);
                if (font != null)
                {
                    if (!ReferenceEquals(font, _glyphFont) || code != _glyphCode)
                    {
                        MaterialReferenceManager.AddFontAsset(font); // what the <font> tag looks names up in
                        _glyphFont = font;
                        _glyphCode = code;
                        _glyphText = $"<font=\"{font.name}\">{icon}</font>";
                    }
                    return _glyphText;
                }
            }
            return ControlName(pad);
        }

        private static TMP_FontAsset? FindIconFont(char icon)
        {
            var fonts = TMP_Settings.fallbackFontAssets;
            if (fonts == null) return null;
            foreach (TMP_FontAsset font in fonts)
                if (font != null && font.HasCharacter(icon)) return font;
            return null;
        }

        // The style holds either the character or its escape, "\uE902".
        private static bool TryDecode(string code, out char icon)
        {
            icon = '\0';
            if (code.Length == 1) { icon = code[0]; return true; }
            if (code.Length != 6 || code[0] != '\\' || (code[1] != 'u' && code[1] != 'U')) return false;
            if (!ushort.TryParse(code.Substring(2), System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out ushort value)) return false;
            icon = (char)value;
            return true;
        }

        // No icon for the bound control: its name.
        private static string? ControlName(Gamepad pad)
        {
            InputAction? interact = Interact();
            if (interact == null) return null;
            foreach (InputControl control in interact.controls)
                if (control.device == pad) return control.displayName;
            return null;
        }
    }
}
