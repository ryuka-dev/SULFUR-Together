using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace SULFURTogether.UI.RunStatsOverlay
{
    /// <summary>
    /// RS-9: the line under the cards that says which of them are in view and to which side there are more. Shown only when
    /// not all of them fit. Arrows and digits, so it reads the same in every language and names no device's button.
    /// </summary>
    internal sealed class RunStatsPageLine
    {
        private static readonly Color PlateColor = new Color(0.085f, 0.065f, 0.050f, 0.90f); // the cards' body
        private static readonly Color TextColor  = new Color(0.99f, 0.97f, 0.94f, 1f);       // the cards' values

        private readonly GameObject _root;
        private readonly TextMeshProUGUI _text, _left, _right;

        public RunStatsPageLine(Transform parent, Vector2 topCenter)
        {
            _root = new GameObject("Page", typeof(RectTransform), typeof(Image));
            _root.transform.SetParent(parent, false);
            var rect = (RectTransform)_root.transform;
            rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 0.5f);
            rect.pivot = new Vector2(0.5f, 1f);
            rect.anchoredPosition = topCenter;
            rect.sizeDelta = new Vector2(230f, 44f);
            var plate = _root.GetComponent<Image>();
            plate.color = PlateColor;
            plate.raycastTarget = false;

            _text = AddText("Text", 0f, 150f);
            _right = AddText("Right", 92f, 30f);
            _right.text = ">";
            _left = AddText("Left", -92f, 30f);
            _left.text = ">";
            _left.rectTransform.localScale = new Vector3(-1f, 1f, 1f); // one sign for both: the font may lack the other
            _root.SetActive(false);
        }

        public void SetFont(TMP_FontAsset font) => _text.font = _left.font = _right.font = font;

        public void Show(int first, int last, int total)
        {
            _text.text = $"{first}-{last} / {total}";
            _left.enabled = first > 1;
            _right.enabled = last < total;
            _root.SetActive(true);
        }

        public void Hide() => _root.SetActive(false);

        private TextMeshProUGUI AddText(string name, float x, float width)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(TextMeshProUGUI));
            go.transform.SetParent(_root.transform, false);
            var rect = (RectTransform)go.transform;
            rect.anchoredPosition = new Vector2(x, 0f);
            rect.sizeDelta = new Vector2(width, 40f);
            var text = go.GetComponent<TextMeshProUGUI>();
            text.fontSize = 28f;
            text.alignment = TextAlignmentOptions.Center;
            text.textWrappingMode = TextWrappingModes.NoWrap;
            text.color = TextColor;
            text.raycastTarget = false;
            return text;
        }
    }
}
