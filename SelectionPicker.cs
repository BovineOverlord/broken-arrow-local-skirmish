using System;
using System.Collections.Generic;
using System.Reflection;
using Il2CppInterop.Runtime;
using Il2CppTMPro;
using MelonLoader;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace BALocalSkirmish
{
    // A click-to-open, scrollable list used instead of the old "<" / ">" cycling arrows.
    //
    // Built from plain uGUI objects (same technique as the rest of the setup menu):
    //   full-screen click catcher (click outside = close)
    //     frame > panel > header + viewport(RectMask2D, ScrollRect) > content > one Button per choice
    //                   + Scrollbar (only when the list does not fit)
    // It is parented to the setup menu's canvas, so DestroyUI() of the menu removes it too.
    internal sealed class SelectionPicker
    {
        const float ItemH = 30f, HeaderH = 30f, Pad = 2f, BarW = 14f, Margin = 10f, MaxPanelH = 460f;

        static readonly Vector2 Mid = new Vector2(0.5f, 0.5f);
        static readonly Vector2 TopLeft = new Vector2(0f, 1f);
        static readonly Vector2 LeftMid = new Vector2(0f, 0.5f);
        static readonly Vector2 Zero = new Vector2(0f, 0f);
        static readonly Vector2 One = new Vector2(1f, 1f);

        static readonly Color CShade = new Color(0f, 0f, 0f, 0.25f);
        static readonly Color CFrame = new Color(0.30f, 0.45f, 0.62f, 1f);
        static readonly Color CPanel = new Color(0.10f, 0.12f, 0.16f, 1f);
        static readonly Color CHeader = new Color(0.15f, 0.28f, 0.42f, 1f);
        static readonly Color CClear = new Color(1f, 1f, 1f, 0f);
        static readonly Color CItem = new Color(0.14f, 0.17f, 0.22f, 1f);
        static readonly Color CItemHover = new Color(0.25f, 0.35f, 0.50f, 1f);
        static readonly Color CItemPress = new Color(0.30f, 0.42f, 0.60f, 1f);
        static readonly Color CSel = new Color(0.18f, 0.36f, 0.56f, 1f);
        static readonly Color CSelHover = new Color(0.27f, 0.46f, 0.68f, 1f);
        static readonly Color CAccent = new Color(0.62f, 0.78f, 0.98f, 1f);
        static readonly Color CText = new Color(0.86f, 0.89f, 0.94f, 1f);
        static readonly Color CTextSel = new Color(1f, 1f, 1f, 1f);
        static readonly Color CTrack = new Color(0.06f, 0.07f, 0.09f, 1f);
        static readonly Color CHandle = new Color(0.38f, 0.52f, 0.70f, 1f);

        GameObject _go;
        RectTransform _content;
        float _maxScroll;
        bool _manualScroll;

        public bool IsOpen => _go != null;

        // anchorTop / anchorBottom: vertical extent of the row that was clicked, anchorX: left edge to align with.
        // All coordinates are relative to the centre of 'parent' (the menu canvas).
        public void Open(Transform parent, TMP_FontAsset font, string title, IList<string> items, int selected,
            Action<int> onPick, float anchorX, float anchorTop, float anchorBottom)
        {
            Close();
            if (parent == null || items == null || items.Count == 0) return;
            try
            {
                var parentRt = parent.GetComponent<RectTransform>();
                float sw = parentRt != null ? parentRt.rect.width : 0f;
                float sh = parentRt != null ? parentRt.rect.height : 0f;
                if (sw < 300f) sw = Screen.width;
                if (sh < 300f) sh = Screen.height;

                // ---- size ----
                int longest = 0;
                foreach (var s in items) if (s != null && s.Length > longest) longest = s.Length;
                float w = Mathf.Min(Mathf.Clamp(longest * 8.5f + 48f, 300f, 560f), sw - 2f * Margin);
                float contentH = items.Count * ItemH;
                float wantH = HeaderH + contentH + 2f * Pad;
                float h = Mathf.Min(wantH, Mathf.Min(MaxPanelH, sh - 2f * Margin));

                // ---- vertical placement: below the row if it fits, else above, else the roomier side ----
                float floor = -sh / 2f + Margin, ceil = sh / 2f - Margin;
                float below = anchorBottom - floor, above = ceil - anchorTop;
                float minH = HeaderH + 3f * ItemH + 2f * Pad;
                float top;
                if (h <= below) top = anchorBottom;
                else if (h <= above) top = anchorTop + h;
                else if (below >= above) { h = Mathf.Min(h, Mathf.Max(below, minH)); top = anchorBottom; }
                else { h = Mathf.Min(h, Mathf.Max(above, minH)); top = anchorTop + h; }
                if (top > ceil) top = ceil;                    // never leave the screen
                if (top - h < floor) top = floor + h;
                float left = Mathf.Clamp(anchorX, -sw / 2f + Margin, sw / 2f - Margin - w);
                float cx = left + w / 2f, cy = top - h / 2f;

                float viewH = h - HeaderH - 2f * Pad;
                bool scrolling = contentH > viewH + 0.5f;
                float viewW = w - 2f * Pad - (scrolling ? BarW : 0f);
                _maxScroll = scrolling ? contentH - viewH : 0f;

                // ---- click catcher ----
                _go = Img("BAPicker", parent, CShade, true);
                SetRect(_go, Zero, One, Mid, Zero, Zero);
                var cb = onPick;
                AddButton(_go, Close, CShade, CShade, CShade);

                // ---- frame, panel, header ----
                var frame = Img("Frame", _go.transform, CFrame, false);
                SetRect(frame, Mid, Mid, Mid, new Vector2(w + 4f, h + 4f), new Vector2(cx, cy));
                var panel = Img("Panel", _go.transform, CPanel, true);   // swallows clicks inside the panel
                SetRect(panel, Mid, Mid, Mid, new Vector2(w, h), new Vector2(cx, cy));
                var header = Img("Header", panel.transform, CHeader, false);
                SetRect(header, Mid, Mid, Mid, new Vector2(w, HeaderH), new Vector2(0f, h / 2f - HeaderH / 2f));
                var tl = Label(header.transform, font, $"{title}  ({items.Count})", 15, TextAlignmentOptions.MidlineLeft, CAccent);
                SetRect(tl.gameObject, LeftMid, LeftMid, LeftMid, new Vector2(w - 24f, HeaderH), new Vector2(12f, 0f));

                // ---- viewport + content ----
                var view = Img("Viewport", panel.transform, CClear, true);
                SetRect(view, Mid, Mid, Mid, new Vector2(viewW, viewH),
                    new Vector2(-w / 2f + Pad + viewW / 2f, h / 2f - HeaderH - viewH / 2f));
                view.AddComponent<RectMask2D>();
                var content = Img("Content", view.transform, CClear, true);
                _content = SetRect(content, TopLeft, TopLeft, TopLeft, new Vector2(viewW, contentH), Zero);

                for (int i = 0; i < items.Count; i++)
                {
                    int idx = i;
                    bool isSel = i == selected;
                    var item = Img("Item", content.transform, Color.white, true);
                    SetRect(item, TopLeft, TopLeft, TopLeft, new Vector2(viewW, ItemH), new Vector2(0f, -i * ItemH));
                    AddButton(item, () => { Close(); if (idx != selected) cb?.Invoke(idx); },
                        isSel ? CSel : CItem, isSel ? CSelHover : CItemHover, CItemPress);
                    if (isSel)
                    {
                        var accent = Img("Accent", item.transform, CAccent, false);
                        SetRect(accent, TopLeft, TopLeft, TopLeft, new Vector2(4f, ItemH), Zero);
                    }
                    var lb = Label(item.transform, font, items[i] ?? "?", 15, TextAlignmentOptions.MidlineLeft, isSel ? CTextSel : CText);
                    lb.overflowMode = TextOverflowModes.Ellipsis;
                    SetRect(lb.gameObject, LeftMid, LeftMid, LeftMid, new Vector2(viewW - 24f, ItemH), new Vector2(14f, 0f));
                }

                // ---- scrolling ----
                if (scrolling)
                {
                    float startY = selected >= 0
                        ? Mathf.Clamp(selected * ItemH + ItemH / 2f - viewH / 2f, 0f, _maxScroll) : 0f;
                    _content.anchoredPosition = new Vector2(0f, startY);

                    var barGo = Img("Scrollbar", panel.transform, CTrack, true);
                    SetRect(barGo, Mid, Mid, Mid, new Vector2(BarW - 2f, viewH),
                        new Vector2(w / 2f - Pad - (BarW - 2f) / 2f, h / 2f - HeaderH - viewH / 2f));
                    var handle = Img("Handle", barGo.transform, CHandle, true);
                    var handleRt = handle.GetComponent<RectTransform>();
                    handleRt.sizeDelta = Zero;
                    var bar = barGo.AddComponent<Scrollbar>();
                    bar.handleRect = handleRt;
                    bar.targetGraphic = handle.GetComponent<Image>();
                    bar.direction = Scrollbar.Direction.BottomToTop;

                    // Mouse wheel: read it ourselves when the legacy Input API is usable (works regardless of the
                    // game's UI input module); otherwise let the ScrollRect handle the wheel event itself.
                    _manualScroll = LegacyInputWorks();
                    var sr = view.AddComponent<ScrollRect>();
                    sr.content = _content;
                    sr.horizontal = false;
                    sr.vertical = true;
                    sr.movementType = ScrollRect.MovementType.Clamped;
                    sr.inertia = false;
                    sr.scrollSensitivity = _manualScroll ? 0f : 30f;
                    sr.verticalScrollbar = bar;
                    sr.verticalScrollbarVisibility = ScrollRect.ScrollbarVisibility.Permanent;
                }
            }
            catch (Exception e)
            {
                MelonLogger.Error("[LocalSkirmish] Selection panel failed to open: " + e);
                Close();
            }
        }

        public void Close()
        {
            var go = _go;
            _go = null; _content = null;
            if (go != null) { try { UnityEngine.Object.Destroy(go); } catch { } }
        }

        // Call every frame: ESC closes the panel, the mouse wheel scrolls it.
        public void Tick()
        {
            if (_go == null) return;
            if (EscPressed()) { Close(); return; }
            if (!_manualScroll || _content == null || _maxScroll <= 0f) return;
            float d = 0f;
            try { d = Input.mouseScrollDelta.y; } catch { _manualScroll = false; return; }
            if (d == 0f) return;
            var p = _content.anchoredPosition;
            p.y = Mathf.Clamp(p.y - d * ItemH * 2f, 0f, _maxScroll);
            _content.anchoredPosition = p;
        }

        // ---------- input helpers ----------
        static bool _legacyBroken;
        static bool LegacyInputWorks()
        {
            if (_legacyBroken) return false;
            try { var d = Input.mouseScrollDelta; return true; }
            catch { _legacyBroken = true; return false; }
        }

        static bool EscPressed()
        {
            if (!_legacyBroken)
            {
                try { if (Input.GetKeyDown(KeyCode.Escape)) return true; }
                catch { _legacyBroken = true; }
            }
            return NewInputEscape();
        }

        // The game may only enable the new Input System; find Keyboard.current.escapeKey by reflection.
        static Func<bool> _newEsc;
        static bool _newEscTried;
        static bool NewInputEscape()
        {
            if (!_newEscTried)
            {
                _newEscTried = true;
                try
                {
                    Type kb = null;
                    foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        try { kb = asm.GetType("UnityEngine.InputSystem.Keyboard", false); } catch { }
                        if (kb != null) break;
                    }
                    var cur = kb?.GetProperty("current", BindingFlags.Public | BindingFlags.Static);
                    var esc = kb?.GetProperty("escapeKey", BindingFlags.Public | BindingFlags.Instance);
                    var was = esc?.PropertyType.GetProperty("wasPressedThisFrame", BindingFlags.Public | BindingFlags.Instance);
                    if (cur != null && esc != null && was != null)
                        _newEsc = () =>
                        {
                            var k = cur.GetValue(null);
                            var key = k != null ? esc.GetValue(k) : null;
                            return key != null && (bool)was.GetValue(key);
                        };
                }
                catch { }
            }
            try { return _newEsc != null && _newEsc(); } catch { return false; }
        }

        // ---------- uGUI helpers ----------
        static GameObject Img(string name, Transform parent, Color col, bool raycast)
        {
            var go = new GameObject(name);
            var img = go.AddComponent<Image>();
            go.transform.SetParent(parent, false);
            img.color = col;
            img.raycastTarget = raycast;
            return go;
        }

        static RectTransform SetRect(GameObject go, Vector2 aMin, Vector2 aMax, Vector2 pivot, Vector2 size, Vector2 pos)
        {
            var rt = go.GetComponent<RectTransform>();
            rt.anchorMin = aMin; rt.anchorMax = aMax; rt.pivot = pivot;
            rt.sizeDelta = size; rt.anchoredPosition = pos;
            return rt;
        }

        static TextMeshProUGUI Label(Transform parent, TMP_FontAsset font, string s, int size, TextAlignmentOptions align, Color col)
        {
            var go = new GameObject("L");
            var t = go.AddComponent<TextMeshProUGUI>();
            go.transform.SetParent(parent, false);
            if (font != null) t.font = font;
            t.fontSize = size;
            t.alignment = align;
            t.color = col;
            t.richText = false;
            t.raycastTarget = false;
            t.enableWordWrapping = false;
            t.overflowMode = TextOverflowModes.Overflow;
            t.text = s;
            return t;
        }

        // The image keeps colour white; the Button's colour tint provides normal/hover/pressed looks.
        // targetGraphic must be set explicitly at runtime or no tint transition happens.
        static void AddButton(GameObject go, Action click, Color normal, Color hover, Color pressed)
        {
            var img = go.GetComponent<Image>();
            img.color = Color.white;
            var b = go.AddComponent<UnityEngine.UI.Button>();
            b.targetGraphic = img;
            var c = b.colors;
            c.normalColor = normal; c.highlightedColor = hover; c.pressedColor = pressed;
            c.selectedColor = normal; c.disabledColor = normal;
            c.colorMultiplier = 1f; c.fadeDuration = 0.05f;
            b.colors = c;
            b.onClick.AddListener(DelegateSupport.ConvertDelegate<UnityAction>(click));
        }
    }
}
