using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using PerfectRandom.Sulfur.Core;
using TMPro;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using SULFURTogether.Logging;

namespace SULFURTogether.PlayerInput
{
    /// <summary>
    /// PAD-1/VOTE-2: how the mod's own texts draw a gamepad button, and whether the player is on a gamepad at all. Follows
    /// the game's own choice of icons, which changes with the last device used.
    /// </summary>
    internal static class PadGlyph
    {
        /// <summary>The last device the player used is a gamepad.</summary>
        public static bool PadInUse()
        {
            try { return ReadPadInUse(); }
            catch (Exception ex) { TickGuard.Report("PadGlyph.Device", ex); return false; }
        }

        /// <summary>
        /// Rich text that draws the button bound to <paramref name="action"/>, or null while the player is on keyboard and
        /// mouse. Cheap enough to ask every frame; the string changes when the pad or the binding does, which is what makes
        /// a visible TextMeshPro text redraw.
        /// </summary>
        public static string? For(InputAction? action)
        {
            if (action == null) return null;
            try { return Read(action); }
            catch (Exception ex) { TickGuard.Report("PadGlyph.Glyph", ex); return null; }
        }

        /// <summary>The same for a fixed button.</summary>
        public static string? For(GamepadButton button)
        {
            try { return InputIconsSwitcher.currentDevice is Gamepad pad ? Draw(pad[button].path, "", pad[button]) : null; }
            catch (Exception ex) { TickGuard.Report("PadGlyph.Glyph", ex); return null; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool ReadPadInUse() => InputIconsSwitcher.currentDevice is Gamepad;

        private sealed class Drawn
        {
            public InputControl? Control;      // what ControlCode was looked up for
            public string ControlCode = "";
            public string Code = "";           // what Text was made from, with Font
            public TMP_FontAsset? Font;
            public string Text = "";
        }

        private static readonly Dictionary<string, Drawn> _drawn = new Dictionary<string, Drawn>();

        // The game draws a button with a style tag such as <style=font/OnFoot/Interact>: the style holds the icon's code
        // point and the icon font of the current pad is a global fallback font. The tag alone is not enough for a text of
        // ours:
        //  - its characters stay the same when the pad or the binding changes, and TextMeshPro ignores an equal string (the
        //    game re-parses its own hints by hand, not ours);
        //  - the icon fonts share code points (Xbox A, PlayStation Cross and the keyboard's 2 are all U+E902), and a text
        //    font remembers the first fallback glyph it found for one;
        //  - the game has styles only for the actions its own hints name.
        // So the icon font is named in the text, next to the code point, which comes from the style or, for an action
        // without one, from the table the game fills the styles from.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string? Read(InputAction action)
        {
            if (!(InputIconsSwitcher.currentDevice is Gamepad pad)) return null;

            string name = action.actionMap?.name + "/" + action.name;
            string style = TMP_Settings.defaultStyleSheet?.GetStyle("Font/" + name)?.styleOpeningDefinition ?? "";
            return Draw(name, style, ControlOn(pad, action));
        }

        private static string? Draw(string name, string code, InputControl? control)
        {
            if (!_drawn.TryGetValue(name, out Drawn drawn)) _drawn[name] = drawn = new Drawn();

            if (!TryDecode(code, out char icon))
            {
                if (control == null) return null; // not bound on this pad
                if (!ReferenceEquals(control, drawn.Control))
                {
                    drawn.Control = control;
                    drawn.ControlCode = CodeFor(control);
                }
                code = drawn.ControlCode;
            }

            if (TryDecode(code, out icon))
            {
                TMP_FontAsset? font = FindIconFont(icon);
                if (font != null)
                {
                    if (!ReferenceEquals(font, drawn.Font) || code != drawn.Code)
                    {
                        MaterialReferenceManager.AddFontAsset(font); // what the <font> tag looks names up in
                        drawn.Font = font;
                        drawn.Code = code;
                        drawn.Text = $"<font=\"{font.name}\">{icon}</font>";
                    }
                    return drawn.Text;
                }
            }
            return control?.displayName; // no icon for it: its name
        }

        // The game looks every pad's controls up in the Xbox table first, whatever the pad; its icon fonts agree on the
        // code points.
        private static string CodeFor(InputControl control)
        {
            var switcher = StaticInstance<InputIconsSwitcher>.Instance;
            var mappings = switcher == null ? null : switcher.fontCodeMappings?.xboxMappings;
            if (mappings == null) return "";

            string path = "<Gamepad>/" + control.path.Substring(control.device.path.Length).TrimStart('/');
            string bind = InputControlPath.ToHumanReadableString(path, InputControlPath.HumanReadableStringOptions.OmitDevice).ToLower();
            foreach (var mapping in mappings)
                if (mapping.inputBind == bind) return mapping.fontCode ?? "";
            return "";
        }

        private static InputControl? ControlOn(Gamepad pad, InputAction action)
        {
            InputControl? other = null; // the game keeps naming a pad that was unplugged until the icons change
            foreach (InputControl control in action.controls)
            {
                if (control.device == pad) return control;
                if (other == null && control.device is Gamepad) other = control;
            }
            return other;
        }

        private static TMP_FontAsset? FindIconFont(char icon)
        {
            var fonts = TMP_Settings.fallbackFontAssets;
            if (fonts == null) return null;
            foreach (TMP_FontAsset font in fonts)
                if (font != null && font.HasCharacter(icon)) return font;
            return null;
        }

        // A code point is given as the character itself or as its escape, "\uE902".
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
    }
}
