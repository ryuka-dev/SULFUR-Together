using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;

namespace SULFURTogether.PlayerInput
{
    /// <summary>The text field the player is typing in.</summary>
    internal static class TextEntry
    {
        /// <summary>The field being edited, or null. The EventSystem's selection is where a focused field always is.</summary>
        public static TMP_InputField? Focused()
        {
            EventSystem events = EventSystem.current;
            GameObject? selected = events != null ? events.currentSelectedGameObject : null;
            if (selected == null) return null;
            TMP_InputField? field = selected.GetComponent<TMP_InputField>();
            return field != null && field.isFocused ? field : null;
        }

        /// <summary>A field's rectangle in pixels from the top left of the game's window.</summary>
        public static RectInt ScreenRect(TMP_InputField field)
        {
            var corners = new Vector3[4]; // bottom left, top left, top right, bottom right
            ((RectTransform)field.transform).GetWorldCorners(corners);
            Canvas canvas = field.GetComponentInParent<Canvas>();
            Canvas? root = canvas != null ? canvas.rootCanvas : null;
            Camera? camera = root == null || root.renderMode == RenderMode.ScreenSpaceOverlay ? null : root.worldCamera;
            Vector2 min = RectTransformUtility.WorldToScreenPoint(camera, corners[0]);
            Vector2 max = RectTransformUtility.WorldToScreenPoint(camera, corners[2]);
            return new RectInt(Mathf.RoundToInt(min.x), Mathf.RoundToInt(Screen.height - max.y),
                Mathf.RoundToInt(max.x - min.x), Mathf.RoundToInt(max.y - min.y));
        }
    }
}
