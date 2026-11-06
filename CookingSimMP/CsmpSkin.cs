using System;
using TMPro;
using UnityEngine;

namespace CookingSimMP
{
    // v0.13.1: one look for every CSMP window, banner and plain button, styled after Cooking Simulator's menus:
    // gold rounded buttons with dark brown text, dark blue panels with a gold edge, a cream text box, and the
    // game's own menu font once CSMP has seen it (CsmpMenu hands it over from the main menu's button).
    //
    // The textures are drawn in code, so nothing depends on the game's sprites. Use the styles from OnGUI only.
    internal static class CsmpSkin
    {
        private static readonly Color Ink = new Color32(0x3A, 0x24, 0x10, 0xFF);          // Button text.
        private static readonly Color Paper = new Color32(0xF7, 0xEE, 0xD8, 0xFF);        // Text on panels.
        private static readonly Color GoldTop = new Color32(0xFB, 0xCF, 0x55, 0xFF);
        private static readonly Color GoldBottom = new Color32(0xE8, 0xA2, 0x22, 0xFF);
        private static readonly Color GoldEdge = new Color32(0xB9, 0x74, 0x10, 0xFF);
        private static readonly Color PanelTop = new Color32(0x2F, 0x35, 0x4A, 0xF7);
        private static readonly Color PanelBottom = new Color32(0x1E, 0x22, 0x31, 0xF7);
        private static readonly Color PanelEdge = new Color32(0xE2, 0xA6, 0x3B, 0xFF);

        private static Font _font;
        private static bool _built;
        private static Texture2D _check;    // Any of our textures; if it's gone (unloaded), build again.

        public static GUIStyle Window;      // Popup background.
        public static GUIStyle Title;       // Popup heading.
        public static GUIStyle Label;       // Popup text.
        public static GUIStyle Big;         // Large text on a panel (the host's Steam ID).
        public static GUIStyle Button;      // Gold button.
        public static GUIStyle Tab;         // Steam | Direct IP; gold when selected (GUILayout.Toggle).
        public static GUIStyle Field;       // Text box.
        public static GUIStyle Overlay;     // "Game paused by host" and other centred panels with text.
        public static GUIStyle Banner;      // Short notices at the top of the screen.

        // The game's menu font, taken from one of its TextMesh Pro labels (the main menu's buttons).
        public static void OfferFont(TMP_Text text)
        {
            if (_font != null || text == null)
                return;
            try
            {
                TMP_FontAsset asset = text.font;
                if (asset == null)
                    return;
                Font font = asset.sourceFontFile;
                if (font == null)
                {
                    // The font asset may not keep its source font in a build; look for a font with the same name.
                    string wanted = asset.name.Replace(" SDF", "").Replace("SDF", "").Trim();
                    foreach (Font candidate in Resources.FindObjectsOfTypeAll<Font>())
                    {
                        if (candidate != null && wanted.Length > 0 &&
                            candidate.name.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            font = candidate;
                            break;
                        }
                    }
                }
                if (font == null)
                    return;
                _font = font;
                _built = false;
                Debug.Log($"[CookingSimMP] [Menu] CSMP windows use the game's font '{font.name}'.");
            }
            catch (Exception)
            {
                // Keep the default font.
            }
        }

        public static void Ensure()
        {
            if (_built && _check != null)
                return;
            _built = true;

            Texture2D gold = Rounded(GoldTop, GoldBottom, GoldEdge, 2, 10);
            Texture2D goldHover = Rounded(Lighter(GoldTop, 0.12f), Lighter(GoldBottom, 0.12f), GoldEdge, 2, 10);
            Texture2D goldDown = Rounded(GoldBottom, Darker(GoldBottom, 0.12f), GoldEdge, 2, 10);
            Texture2D muted = Rounded(new Color32(0x6E, 0x5C, 0x3B, 0xFF), new Color32(0x55, 0x46, 0x2C, 0xFF), new Color32(0x3B, 0x2F, 0x1C, 0xFF), 2, 10);
            Texture2D mutedHover = Rounded(new Color32(0x82, 0x6D, 0x47, 0xFF), new Color32(0x66, 0x54, 0x36, 0xFF), new Color32(0x3B, 0x2F, 0x1C, 0xFF), 2, 10);
            Texture2D panel = Rounded(PanelTop, PanelBottom, PanelEdge, 3, 14);
            Texture2D field = Rounded(new Color32(0xFB, 0xF3, 0xDF, 0xFF), new Color32(0xF1, 0xE4, 0xC2, 0xFF), GoldEdge, 2, 6);
            Texture2D fieldFocus = Rounded(new Color32(0xFF, 0xFA, 0xEB, 0xFF), new Color32(0xF6, 0xEA, 0xCB, 0xFF), new Color32(0xF2, 0xB2, 0x2E, 0xFF), 3, 6);
            _check = panel;

            Window = new GUIStyle(GUI.skin.box) { border = new RectOffset(18, 18, 18, 18), padding = new RectOffset(20, 20, 16, 16) };
            Window.normal.background = panel;
            Window.normal.textColor = Paper;

            Title = new GUIStyle(GUI.skin.label) { fontSize = 28, fontStyle = FontStyle.Bold, wordWrap = true, alignment = TextAnchor.MiddleLeft };
            SetText(Title, new Color32(0xFB, 0xCF, 0x55, 0xFF));

            Label = new GUIStyle(GUI.skin.label) { fontSize = 19, wordWrap = true };
            SetText(Label, Paper);

            Big = new GUIStyle(Label) { fontSize = 26, fontStyle = FontStyle.Bold, wordWrap = false };
            SetText(Big, Color.white);

            Button = new GUIStyle(GUI.skin.button)
            {
                fontSize = 20,
                fontStyle = FontStyle.Bold,
                fixedHeight = 42f,
                border = new RectOffset(14, 14, 14, 14),
                padding = new RectOffset(14, 14, 6, 6),
                alignment = TextAnchor.MiddleCenter,
                wordWrap = false,
            };
            Skin(Button, gold, goldHover, goldDown, Ink);

            Tab = new GUIStyle(Button);
            Skin(Tab, muted, mutedHover, goldDown, Paper);
            Tab.onNormal.background = gold;
            Tab.onHover.background = goldHover;
            Tab.onActive.background = goldDown;
            Tab.onFocused.background = gold;
            Tab.onNormal.textColor = Ink;
            Tab.onHover.textColor = Ink;
            Tab.onActive.textColor = Ink;
            Tab.onFocused.textColor = Ink;

            Field = new GUIStyle(GUI.skin.textField) { fontSize = 22, border = new RectOffset(8, 8, 8, 8), padding = new RectOffset(10, 10, 8, 8), fixedHeight = 42f };
            Field.normal.background = field;
            Field.hover.background = field;
            Field.focused.background = fieldFocus;
            Field.active.background = fieldFocus;
            Field.onNormal.background = fieldFocus;
            Field.onFocused.background = fieldFocus;
            SetText(Field, Ink);

            Overlay = new GUIStyle(Window) { alignment = TextAnchor.MiddleCenter, fontSize = 24, wordWrap = true, padding = new RectOffset(24, 24, 18, 18) };
            SetText(Overlay, Paper);

            Banner = new GUIStyle(Overlay) { fontSize = 21, padding = new RectOffset(18, 18, 10, 10) };

            // Never cut letters off at a box's edge (the game's font has tall ascenders).
            foreach (GUIStyle style in new[] { Title, Label, Big, Overlay, Banner })
                style.clipping = TextClipping.Overflow;

            if (_font != null)
            {
                foreach (GUIStyle style in new[] { Window, Title, Label, Big, Button, Tab, Field, Overlay, Banner })
                    style.font = _font;
            }
        }

        // A panel (or overlay) with text, drawn once: the textures are opaque enough to read over the kitchen.
        public static void Panel(Rect rect, string text, GUIStyle style)
        {
            Ensure();
            GUI.Box(rect, text, style ?? Overlay);
        }

        // v0.13.1: a panel in the middle of the screen, as tall as its text needs (fixed heights cut the text off
        // with the game's font).
        public static void CenteredPanel(string text, float width = 640f)
        {
            Ensure();
            float height = Mathf.Max(120f, Overlay.CalcHeight(new GUIContent(text ?? ""), width) + 16f);
            var rect = new Rect(Screen.width / 2f - width / 2f, Screen.height / 2f - height / 2f, width, height);
            GUI.Box(rect, text, Overlay);
        }

        private static void SetText(GUIStyle style, Color color)
        {
            style.normal.textColor = color;
            style.hover.textColor = color;
            style.active.textColor = color;
            style.focused.textColor = color;
            style.onNormal.textColor = color;
            style.onHover.textColor = color;
            style.onActive.textColor = color;
            style.onFocused.textColor = color;
        }

        private static void Skin(GUIStyle style, Texture2D normal, Texture2D hover, Texture2D down, Color text)
        {
            style.normal.background = normal;
            style.hover.background = hover;
            style.active.background = down;
            style.focused.background = normal;
            style.onNormal.background = normal;
            style.onHover.background = hover;
            style.onActive.background = down;
            style.onFocused.background = normal;
            SetText(style, text);
        }

        private static Color Lighter(Color c, float amount) => Color.Lerp(c, Color.white, amount);
        private static Color Darker(Color c, float amount) => Color.Lerp(c, Color.black, amount);

        // A rounded rectangle with a vertical gradient and an edge, for 9-slicing (border = radius + a few pixels).
        private static Texture2D Rounded(Color top, Color bottom, Color edge, int edgeWidth, int radius)
        {
            const int size = 48;
            var texture = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave,
            };
            var pixels = new Color[size * size];
            for (int y = 0; y < size; y++)
            {
                // Row 0 is the bottom in a texture.
                Color fill = Color.Lerp(bottom, top, y / (float)(size - 1));
                for (int x = 0; x < size; x++)
                {
                    float d = DistanceOutside(x + 0.5f, y + 0.5f, size, radius);   // < 0 inside, > 0 outside.
                    float alpha = Mathf.Clamp01(0.5f - d);                         // Soft edge.
                    Color c = d > -edgeWidth ? edge : fill;
                    c.a *= alpha;
                    pixels[y * size + x] = c;
                }
            }
            texture.SetPixels(pixels);
            texture.Apply(false, false);
            return texture;
        }

        // Signed distance from a point to the edge of a rounded square of the given size and corner radius.
        private static float DistanceOutside(float x, float y, int size, int radius)
        {
            float cx = Mathf.Clamp(x, radius, size - radius);
            float cy = Mathf.Clamp(y, radius, size - radius);
            float dx = x - cx;
            float dy = y - cy;
            if (dx == 0f && dy == 0f)
                return -Mathf.Min(Mathf.Min(x, size - x), Mathf.Min(y, size - y));
            return Mathf.Sqrt(dx * dx + dy * dy) - radius;
        }
    }
}
