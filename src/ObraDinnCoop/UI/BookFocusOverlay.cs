using System;
using System.Collections.Generic;
using ObraDinnCoop.Net;
using ObraDinnCoop.Sync;
using UnityEngine;
using UnityEngine.UI;

namespace ObraDinnCoop.UI
{
    /// <summary>
    /// Native 1-bit Logbook overlay rendered directly inside the Book's 800x450 Canvas so it
    /// passes through OneBit with the player's active monitor palette, zero aspect-ratio drift,
    /// and zero 1-frame scroll lag (updated in LateUpdate).
    /// Displays:
    ///   - Subtle corner-bracket reticle + partner tag around the portrait / manifest row / map pin
    ///     your partner is currently inspecting or editing.
    ///   - Animated pulsing corner-bracket reticle when either player pings a portrait / entry (G / L3).
    ///   - Crisp stepped pixel-art up/down scroll chevrons when the target is scrolled off-screen
    ///     on tall scrollable views (Ship Sketch, Crew Manifest, Deck Plan, Voyage Chart).
    /// </summary>
    public static class BookFocusOverlay
    {
        private const float CanvasHalfW = 400f;
        private const float CanvasHalfH = 225f;
        private const float EdgeMarginX = 10f;
        private const float EdgeMarginY = 8f;

        private sealed class CornerVisual
        {
            public RectTransform HOuter;
            public RectTransform HInner;
            public RectTransform VOuter;
            public RectTransform VInner;
        }

        private sealed class MarkerVisual
        {
            public GameObject Root;
            public GameObject BracketsRoot;
            public CornerVisual[] Corners = new CornerVisual[4]; // 0=TL, 1=TR, 2=BL, 3=BR

            public GameObject TagRoot;
            public RectTransform TagRt;
            public RectTransform TagOuterRt;
            public RectTransform TagInnerRt;
            public RectTransform TagFillRt;
            public Text TagText;

            public GameObject ArrowUpRoot;
            public GameObject ArrowDownRoot;
            public RectTransform ArrowUpRt;
            public RectTransform ArrowDownRt;

            public bool Visible;
            public bool IsOffscreen;
            public Rect LastCanvasRect;
            public string LastTag = string.Empty;
        }

        private static Book _attachedBook;
        private static GameObject _overlayRootGo;
        private static RectTransform _overlayRootRt;
        private static MarkerVisual _focusMarker;
        private static MarkerVisual _pingMarker;
        private static bool _suppressedForCapture;
        private static readonly Vector3[] _corners = new Vector3[4];

        public static void SetSuppressedForCapture(bool suppressed)
        {
            _suppressedForCapture = suppressed;
            if (_overlayRootGo != null)
            {
                _overlayRootGo.SetActive(!suppressed);
            }
        }

        public static void Shutdown()
        {
            DestroyOverlay();
            _attachedBook = null;
            _suppressedForCapture = false;
        }

        public static bool IsActivePingVisibleOnScreen()
        {
            return _pingMarker != null && _pingMarker.Visible && !_pingMarker.IsOffscreen;
        }

        public static Dictionary<string, object> GetDebugState()
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["attached"] = _attachedBook != null && _overlayRootGo != null;
            d["focusVisible"] = _focusMarker != null && _focusMarker.Visible;
            d["focusOffscreen"] = _focusMarker != null && _focusMarker.IsOffscreen;
            d["focusTag"] = _focusMarker != null ? (_focusMarker.LastTag ?? string.Empty) : string.Empty;
            d["pingVisible"] = _pingMarker != null && _pingMarker.Visible;
            d["pingOffscreen"] = _pingMarker != null && _pingMarker.IsOffscreen;
            d["pingTag"] = _pingMarker != null ? (_pingMarker.LastTag ?? string.Empty) : string.Empty;
            if (_focusMarker != null && _focusMarker.Visible)
            {
                d["focusRect"] = RectToDict(_focusMarker.LastCanvasRect);
            }
            if (_pingMarker != null && _pingMarker.Visible)
            {
                d["pingRect"] = RectToDict(_pingMarker.LastCanvasRect);
            }
            return d;
        }

        private static Dictionary<string, object> RectToDict(Rect r)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["x"] = Math.Round(r.x, 1);
            d["y"] = Math.Round(r.y, 1);
            d["w"] = Math.Round(r.width, 1);
            d["h"] = Math.Round(r.height, 1);
            return d;
        }

        public static void LateTick()
        {
            if (_suppressedForCapture)
            {
                return;
            }

            Book active = null;
            try { active = Book.active; } catch { active = null; }
            if (active == null || !active.isActiveAndEnabled)
            {
                HideAllMarkers();
                return;
            }

            if (active.inAnim || active.inTutorial || !SessionManager.IsConnected)
            {
                HideAllMarkers();
                return;
            }

            if (!EnsureAttached(active))
            {
                return;
            }

            if (_overlayRootGo != null && !_overlayRootGo.activeSelf)
            {
                _overlayRootGo.SetActive(true);
            }

            float now = Time.realtimeSinceStartup;
            BookSync.ActiveBookPing ping = BookSync.GetActiveBookPingForDisplay();
            BookSync.BookFocusState partnerFocus = BookSync.PartnerFocus;

            bool pingShown = false;
            if (ping != null && ping.Kind != BookSync.FocusKindNone && ping.Kind != BookSync.FocusKindPage)
            {
                Rect targetRect;
                Rect viewRect;
                bool hasView;
                if (TryResolveTargetCanvasRect(active, ping.Kind, ping.TargetId, out targetRect, out viewRect, out hasView))
                {
                    float age = now - ping.CreatedRealTime;
                    bool blinkOff = age > (BookSync.BookPingLifetimeSeconds - 0.8f) && (Mathf.FloorToInt(now * 10f) % 2 == 1);
                    if (!blinkOff)
                    {
                        float pulse = 0.5f + 0.5f * Mathf.Sin(age * 9.5f);
                        string pingTag = ping.IsLocal
                            ? "PING"
                            : ("PING: " + ShortNick(ping.SenderNick));
                        RenderMarker(_pingMarker, targetRect, viewRect, hasView, pingTag, true, pulse);
                        pingShown = true;
                    }
                    else
                    {
                        HideMarker(_pingMarker);
                    }
                }
                else
                {
                    HideMarker(_pingMarker);
                }
            }
            else
            {
                HideMarker(_pingMarker);
            }

            // Suppress the calmer focus marker if the ping marker is already highlighting the same target.
            bool focusRedundant = pingShown && ping != null && partnerFocus != null
                && ping.Kind == partnerFocus.Kind
                && string.Equals(ping.TargetId, partnerFocus.TargetId, StringComparison.Ordinal);

            if (!focusRedundant && BookSync.PartnerBookOpen && partnerFocus != null
                && partnerFocus.Kind != BookSync.FocusKindNone && partnerFocus.Kind != BookSync.FocusKindPage)
            {
                Rect targetRect;
                Rect viewRect;
                bool hasView;
                if (TryResolveTargetCanvasRect(active, partnerFocus.Kind, partnerFocus.TargetId, out targetRect, out viewRect, out hasView))
                {
                    string nick = ShortNick(SessionManager.PeerNick);
                    string tag = partnerFocus.IsEditing ? (nick + " - Editing") : nick;
                    RenderMarker(_focusMarker, targetRect, viewRect, hasView, tag, false, 0f);
                }
                else
                {
                    HideMarker(_focusMarker);
                }
            }
            else
            {
                HideMarker(_focusMarker);
            }
        }

        private static string ShortNick(string raw)
        {
            string s = string.IsNullOrEmpty(raw) ? "Partner" : raw.Trim();
            if (s.Length > 12)
            {
                s = s.Substring(0, 12);
            }
            return s;
        }

        private static bool EnsureAttached(Book book)
        {
            if (_attachedBook == book && _overlayRootGo != null && _overlayRootRt != null && _focusMarker != null && _pingMarker != null)
            {
                return true;
            }

            DestroyOverlay();
            if (book == null || book.help == null || book.help.transform == null || book.help.transform.parent == null)
            {
                return false;
            }

            try
            {
                Transform canvasTransform = book.help.transform.parent;
                GameObject root = new GameObject("ObraDinnCoop_BookFocusOverlay");
                root.layer = canvasTransform.gameObject.layer;
                RectTransform rt = root.AddComponent<RectTransform>();
                rt.SetParent(canvasTransform, false);
                rt.anchorMin = Vector2.zero;
                rt.anchorMax = Vector2.one;
                rt.offsetMin = Vector2.zero;
                rt.offsetMax = Vector2.zero;
                rt.localScale = Vector3.one;

                // Sit above all PageTemplates and Popups, but strictly below MouseCursor and BookHelp.
                int targetSibling = book.help.transform.GetSiblingIndex();
                for (int i = 0; i < canvasTransform.childCount; i++)
                {
                    Transform ch = canvasTransform.GetChild(i);
                    if (ch == null || ch == rt) continue;
                    if (ch.GetComponent<MouseCursor>() != null || ch.GetComponentInChildren<MouseCursor>(true) != null)
                    {
                        if (i < targetSibling)
                        {
                            targetSibling = i;
                        }
                    }
                }
                rt.SetSiblingIndex(Mathf.Max(0, targetSibling));

                CanvasGroup cg = root.AddComponent<CanvasGroup>();
                cg.blocksRaycasts = false;
                cg.interactable = false;

                Font font = null;
                Material textMat = null;
                int fontSize = 15;
                if (book.baseTemplate != null)
                {
                    PageItem rh = book.baseTemplate.FindPageItem("runningheadl");
                    if (rh != null && rh.cache != null && rh.cache.textComponent != null)
                    {
                        Text rht = rh.cache.textComponent;
                        if (rht.font != null) font = rht.font;
                        if (rht.fontSize >= 13 && rht.fontSize <= 18) fontSize = rht.fontSize;
                        textMat = rht.material;
                    }
                }
                if (font == null && book.assets != null && book.assets.finalFont != null)
                {
                    font = book.assets.finalFont;
                }
                if (book.help.text != null)
                {
                    if (font == null) font = book.help.text.font;
                    if (textMat == null) textMat = book.help.text.material;
                    if (book.help.text.fontSize >= 13 && book.help.text.fontSize <= 18 && fontSize == 15)
                    {
                        fontSize = book.help.text.fontSize;
                    }
                }

                _attachedBook = book;
                _overlayRootGo = root;
                _overlayRootRt = rt;
                _focusMarker = CreateMarkerVisual(rt, "FocusMarker", font, textMat, fontSize, false);
                _pingMarker = CreateMarkerVisual(rt, "PingMarker", font, textMat, fontSize, true);
                HideAllMarkers();
                return true;
            }
            catch (Exception ex)
            {
                Plugin.LogWarning("BookFocusOverlay.EnsureAttached failed: " + ex.Message);
                DestroyOverlay();
                return false;
            }
        }

        private static void DestroyOverlay()
        {
            if (_overlayRootGo != null)
            {
                try { UnityEngine.Object.Destroy(_overlayRootGo); } catch { }
            }
            _overlayRootGo = null;
            _overlayRootRt = null;
            _focusMarker = null;
            _pingMarker = null;
            _attachedBook = null;
        }

        private static void HideAllMarkers()
        {
            HideMarker(_focusMarker);
            HideMarker(_pingMarker);
        }

        private static void HideMarker(MarkerVisual m)
        {
            if (m == null) return;
            m.Visible = false;
            m.IsOffscreen = false;
            if (m.Root != null && m.Root.activeSelf)
            {
                m.Root.SetActive(false);
            }
        }

        private static MarkerVisual CreateMarkerVisual(RectTransform parent, string name, Font font, Material textMat, int fontSize, bool isPing)
        {
            MarkerVisual m = new MarkerVisual();
            int layer = parent.gameObject.layer;

            GameObject root = new GameObject(name);
            root.layer = layer;
            RectTransform rootRt = root.AddComponent<RectTransform>();
            rootRt.SetParent(parent, false);
            rootRt.anchorMin = new Vector2(0.5f, 0.5f);
            rootRt.anchorMax = new Vector2(0.5f, 0.5f);
            rootRt.anchoredPosition = Vector2.zero;
            rootRt.sizeDelta = Vector2.zero;
            m.Root = root;

            GameObject bracketsGo = new GameObject("Brackets");
            bracketsGo.layer = layer;
            RectTransform bracketsRt = bracketsGo.AddComponent<RectTransform>();
            bracketsRt.SetParent(rootRt, false);
            bracketsRt.anchorMin = new Vector2(0.5f, 0.5f);
            bracketsRt.anchorMax = new Vector2(0.5f, 0.5f);
            bracketsRt.anchoredPosition = Vector2.zero;
            bracketsRt.sizeDelta = Vector2.zero;
            m.BracketsRoot = bracketsGo;

            // Create 4 L-shaped corners with dark backing + crisp 1-bit white inner stroke
            // so the reticle reads cleanly on white paper, dark shadows, and dithered portraits.
            for (int c = 0; c < 4; c++)
            {
                CornerVisual cv = new CornerVisual();
                cv.HOuter = CreateSolidBar(bracketsRt, "C" + c + "_HO", Color.black, layer);
                cv.VOuter = CreateSolidBar(bracketsRt, "C" + c + "_VO", Color.black, layer);
                cv.HInner = CreateSolidBar(bracketsRt, "C" + c + "_HI", Color.white, layer);
                cv.VInner = CreateSolidBar(bracketsRt, "C" + c + "_VI", Color.white, layer);
                m.Corners[c] = cv;
            }

            // Compact high-contrast 1-bit label tag (outer black border, white 1px frame, black fill, white serif text).
            GameObject tagGo = new GameObject("Tag");
            tagGo.layer = layer;
            RectTransform tagRt = tagGo.AddComponent<RectTransform>();
            tagRt.SetParent(rootRt, false);
            tagRt.anchorMin = new Vector2(0.5f, 0.5f);
            tagRt.anchorMax = new Vector2(0.5f, 0.5f);
            tagRt.pivot = new Vector2(0.5f, 0.5f);
            m.TagRoot = tagGo;
            m.TagRt = tagRt;

            m.TagOuterRt = CreateSolidBar(tagRt, "Outer", Color.black, layer);
            m.TagInnerRt = CreateSolidBar(tagRt, "Inner", Color.white, layer);
            m.TagFillRt = CreateSolidBar(tagRt, "Fill", isPing ? Color.white : Color.black, layer);

            GameObject txtGo = new GameObject("Text");
            txtGo.layer = layer;
            RectTransform txtRt = txtGo.AddComponent<RectTransform>();
            txtRt.SetParent(tagRt, false);
            txtRt.anchorMin = Vector2.zero;
            txtRt.anchorMax = Vector2.one;
            txtRt.offsetMin = Vector2.zero;
            txtRt.offsetMax = Vector2.zero;

            Text txt = txtGo.AddComponent<Text>();
            txt.raycastTarget = false;
            txt.alignment = TextAnchor.MiddleCenter;
            txt.horizontalOverflow = HorizontalWrapMode.Overflow;
            txt.verticalOverflow = VerticalWrapMode.Overflow;
            txt.resizeTextForBestFit = false;
            txt.fontSize = fontSize;
            txt.fontStyle = FontStyle.Normal;
            txt.color = isPing ? Color.black : Color.white;
            if (font != null) txt.font = font;
            if (textMat != null) txt.material = textMat;
            m.TagText = txt;

            // Stepped pixel-art up/down scroll arrows (no font-glyph dependency).
            m.ArrowUpRoot = CreateSteppedChevron(tagRt, "ArrowUp", true, layer, out m.ArrowUpRt);
            m.ArrowDownRoot = CreateSteppedChevron(tagRt, "ArrowDown", false, layer, out m.ArrowDownRt);
            m.ArrowUpRoot.SetActive(false);
            m.ArrowDownRoot.SetActive(false);

            root.SetActive(false);
            return m;
        }

        private static RectTransform CreateSolidBar(RectTransform parent, string name, Color color, int layer)
        {
            GameObject go = new GameObject(name);
            go.layer = layer;
            RectTransform rt = go.AddComponent<RectTransform>();
            rt.SetParent(parent, false);
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            Image img = go.AddComponent<Image>();
            img.color = color;
            img.raycastTarget = false;
            return rt;
        }

        private static GameObject CreateSteppedChevron(RectTransform parent, string name, bool pointUp, int layer, out RectTransform outRt)
        {
            GameObject go = new GameObject(name);
            go.layer = layer;
            RectTransform rt = go.AddComponent<RectTransform>();
            rt.SetParent(parent, false);
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.sizeDelta = new Vector2(11f, 6f);
            outRt = rt;

            // 3-step pixel triangle with dark 1px backing behind crisp white center.
            float dir = pointUp ? 1f : -1f;
            float[] widths = new float[] { 9f, 5f, 1f };
            for (int i = 0; i < 3; i++)
            {
                float y = dir * (-1f + i);
                RectTransform bg = CreateSolidBar(rt, "Bg" + i, Color.black, layer);
                bg.anchoredPosition = new Vector2(0f, y);
                bg.sizeDelta = new Vector2(widths[i] + 2f, 3f);
            }
            for (int i = 0; i < 3; i++)
            {
                float y = dir * (-1f + i);
                RectTransform fg = CreateSolidBar(rt, "Fg" + i, Color.white, layer);
                fg.anchoredPosition = new Vector2(0f, y);
                fg.sizeDelta = new Vector2(widths[i], 1f);
            }
            return go;
        }

        private static void RenderMarker(
            MarkerVisual m,
            Rect targetRect,
            Rect viewRect,
            bool hasView,
            string tagLabel,
            bool isPing,
            float pulse01)
        {
            if (m == null || m.Root == null)
            {
                return;
            }

            if (!m.Root.activeSelf)
            {
                m.Root.SetActive(true);
            }
            m.Visible = true;
            m.LastCanvasRect = targetRect;

            if (!string.Equals(m.LastTag, tagLabel, StringComparison.Ordinal))
            {
                m.LastTag = tagLabel ?? string.Empty;
                if (m.TagText != null)
                {
                    m.TagText.text = m.LastTag;
                }
            }

            // Compute compact crisp pill width from rendered text metrics.
            float textW = m.TagText != null ? Mathf.Ceil(m.TagText.preferredWidth) : (m.LastTag.Length * 7f);
            float tagW = Mathf.Clamp(textW + 14f, 34f, 200f);
            float tagH = m.TagText != null ? Mathf.Max(19f, m.TagText.fontSize + 5f) : 20f;

            // Determine visible viewport bounds in canvas space.
            Rect clip = hasView
                ? viewRect
                : new Rect(-CanvasHalfW + EdgeMarginX, -CanvasHalfH + EdgeMarginY, (CanvasHalfW - EdgeMarginX) * 2f, (CanvasHalfH - EdgeMarginY) * 2f);

            float centerY = targetRect.center.y;
            float centerX = targetRect.center.x;
            bool aboveView = centerY > clip.yMax - 4f;
            bool belowView = centerY < clip.yMin + 4f;

            if (aboveView || belowView)
            {
                m.IsOffscreen = true;
                if (m.BracketsRoot.activeSelf)
                {
                    m.BracketsRoot.SetActive(false);
                }

                float nudge = isPing ? Mathf.Round(pulse01 * 2f) : 0f;
                float clampedX = Mathf.Clamp(centerX, clip.xMin + tagW * 0.5f + 4f, clip.xMax - tagW * 0.5f - 4f);
                float halfTag = tagH * 0.5f;
                float clampedY = aboveView
                    ? Mathf.Min(CanvasHalfH - halfTag - 12f, clip.yMax - halfTag - 10f) - nudge
                    : Mathf.Max(-CanvasHalfH + halfTag + 12f, clip.yMin + halfTag + 10f) + nudge;

                PositionTag(m, new Vector2(Mathf.Round(clampedX), Mathf.Round(clampedY)), tagW, tagH);
                m.ArrowUpRoot.SetActive(aboveView);
                m.ArrowDownRoot.SetActive(belowView);
                if (aboveView)
                {
                    m.ArrowUpRt.anchoredPosition = new Vector2(0f, halfTag + 5f);
                }
                if (belowView)
                {
                    m.ArrowDownRt.anchoredPosition = new Vector2(0f, -(halfTag + 5f));
                }
                return;
            }

            // On-screen target: render crisp corner brackets + tucked tag.
            m.IsOffscreen = false;
            if (!m.BracketsRoot.activeSelf)
            {
                m.BracketsRoot.SetActive(true);
            }
            if (m.ArrowUpRoot.activeSelf) m.ArrowUpRoot.SetActive(false);
            if (m.ArrowDownRoot.activeSelf) m.ArrowDownRoot.SetActive(false);

            float pad = isPing ? (4f + Mathf.Round(pulse01 * 3f)) : 3f;
            float x0 = Mathf.Round(Mathf.Max(clip.xMin + 2f, targetRect.xMin - pad));
            float x1 = Mathf.Round(Mathf.Min(clip.xMax - 2f, targetRect.xMax + pad));
            float y0 = Mathf.Round(Mathf.Max(clip.yMin + 2f, targetRect.yMin - pad));
            float y1 = Mathf.Round(Mathf.Min(clip.yMax - 2f, targetRect.yMax + pad));

            float rw = Mathf.Max(8f, x1 - x0);
            float rh = Mathf.Max(8f, y1 - y0);
            float armX = Mathf.Round(Mathf.Clamp(rw * 0.28f, 6f, isPing ? 16f : 12f));
            float armY = Mathf.Round(Mathf.Clamp(rh * 0.28f, 5f, isPing ? 16f : 12f));
            float outerT = isPing ? 4f : 3f;
            float innerT = isPing ? 2f : 1f;

            // Corner 0: Top-Left (x0, y1)
            PlaceCorner(m.Corners[0], x0, y1, +1f, -1f, armX, armY, outerT, innerT);
            // Corner 1: Top-Right (x1, y1)
            PlaceCorner(m.Corners[1], x1, y1, -1f, -1f, armX, armY, outerT, innerT);
            // Corner 2: Bottom-Left (x0, y0)
            PlaceCorner(m.Corners[2], x0, y0, +1f, +1f, armX, armY, outerT, innerT);
            // Corner 3: Bottom-Right (x1, y0)
            PlaceCorner(m.Corners[3], x1, y0, -1f, +1f, armX, armY, outerT, innerT);

            // Tuck tag neatly above the bracket (or below if near the top edge of the canvas/viewport).
            float tagX = Mathf.Clamp((x0 + x1) * 0.5f, -CanvasHalfW + EdgeMarginX + tagW * 0.5f, CanvasHalfW - EdgeMarginX - tagW * 0.5f);
            float aboveY = y1 + tagH * 0.5f + 3f;
            float belowY = y0 - tagH * 0.5f - 3f;
            float tagY = (aboveY + tagH * 0.5f <= Mathf.Min(CanvasHalfH - EdgeMarginY, clip.yMax + 14f)) ? aboveY : belowY;
            tagY = Mathf.Clamp(tagY, -CanvasHalfH + EdgeMarginY + tagH * 0.5f, CanvasHalfH - EdgeMarginY - tagH * 0.5f);

            PositionTag(m, new Vector2(Mathf.Round(tagX), Mathf.Round(tagY)), tagW, tagH);
        }

        private static void PlaceCorner(
            CornerVisual c,
            float cx,
            float cy,
            float dirX,
            float dirY,
            float armX,
            float armY,
            float outerT,
            float innerT)
        {
            float hMidX = cx + dirX * (armX * 0.5f);
            float vMidY = cy + dirY * (armY * 0.5f);

            c.HOuter.anchoredPosition = new Vector2(hMidX, cy);
            c.HOuter.sizeDelta = new Vector2(armX + outerT, outerT);

            c.VOuter.anchoredPosition = new Vector2(cx, vMidY);
            c.VOuter.sizeDelta = new Vector2(outerT, armY + outerT);

            c.HInner.anchoredPosition = new Vector2(hMidX, cy);
            c.HInner.sizeDelta = new Vector2(armX + innerT, innerT);

            c.VInner.anchoredPosition = new Vector2(cx, vMidY);
            c.VInner.sizeDelta = new Vector2(innerT, armY + innerT);
        }

        private static void PositionTag(MarkerVisual m, Vector2 pos, float w, float h)
        {
            m.TagRt.anchoredPosition = pos;
            m.TagRt.sizeDelta = new Vector2(w, h);
            m.TagOuterRt.anchoredPosition = Vector2.zero;
            m.TagOuterRt.sizeDelta = new Vector2(w + 2f, h + 2f);
            m.TagInnerRt.anchoredPosition = Vector2.zero;
            m.TagInnerRt.sizeDelta = new Vector2(w, h);
            m.TagFillRt.anchoredPosition = Vector2.zero;
            m.TagFillRt.sizeDelta = new Vector2(Mathf.Max(2f, w - 2f), Mathf.Max(2f, h - 2f));
        }

        private static bool TryResolveTargetCanvasRect(
            Book book,
            byte kind,
            string targetId,
            out Rect canvasRect,
            out Rect viewRect,
            out bool hasViewRect)
        {
            canvasRect = new Rect();
            viewRect = new Rect();
            hasViewRect = false;

            if (book == null || _overlayRootRt == null || string.IsNullOrEmpty(targetId))
            {
                return false;
            }

            PageTemplate pt = null;
            try { pt = book.topActivePageTemplate; } catch { pt = null; }
            if (pt == null || !pt.isActiveAndEnabled)
            {
                return false;
            }

            // Never paint unrelated page markers over modal popups (ListPanel, MessagePanel, DefineTerm).
            Popup topPopup = book.topPopup;
            if (topPopup != null)
            {
                if (topPopup.name == "ChooseFace")
                {
                    string faceId = BookSync.ResolveSpoilerSafeFaceId(kind, targetId);
                    if (string.IsNullOrEmpty(faceId))
                    {
                        return false;
                    }
                    PageItem folioPi = pt.FindPageItem("folio-chooseface");
                    if (folioPi != null && folioPi.folio != null)
                    {
                        return TryResolveFolioPinRect(folioPi.folio, faceId, false, out canvasRect, out viewRect, out hasViewRect);
                    }
                    return false;
                }
                if (topPopup.name == "EditFate")
                {
                    string faceId = BookSync.ResolveSpoilerSafeFaceId(kind, targetId);
                    string editingFace = BookSync.GetLocalEditingFaceId();
                    if (!string.IsNullOrEmpty(faceId) && string.Equals(faceId, editingFace, StringComparison.Ordinal))
                    {
                        PageItem facePi = pt.FindPageItem("face");
                        if (facePi != null && facePi.gameObject.activeInHierarchy && facePi.rt != null)
                        {
                            return TryRectTransformToCanvasRect(facePi.rt, out canvasRect);
                        }
                    }
                    return false;
                }
                return false;
            }

            BookSpec.PageSpec ps = BookSync.GetCurrentLocalPageSpec();
            if (ps == null)
            {
                return false;
            }

            switch (pt.id)
            {
                case BookSpec.TemplateId.FolioSketch:
                {
                    string faceId = BookSync.ResolveSpoilerSafeFaceId(kind, targetId);
                    if (string.IsNullOrEmpty(faceId))
                    {
                        return false;
                    }
                    PageItem folioPi = pt.FindPageItem("folio-sketch");
                    if (folioPi != null && folioPi.folio != null)
                    {
                        return TryResolveFolioPinRect(folioPi.folio, faceId, false, out canvasRect, out viewRect, out hasViewRect);
                    }
                    return false;
                }

                case BookSpec.TemplateId.ScrollableManifest:
                {
                    string nameId = BookSync.ResolveSpoilerSafeManifestNameId(kind, targetId);
                    if (string.IsNullOrEmpty(nameId))
                    {
                        return false;
                    }
                    PageItem rowPi = BookSync.FindManifestRowItem(pt, nameId);
                    if (rowPi == null || !rowPi.gameObject.activeInHierarchy || rowPi.rt == null)
                    {
                        return false;
                    }
                    if (!TryRectTransformToCanvasRect(rowPi.rt, out canvasRect))
                    {
                        return false;
                    }
                    // Expand from the clickable fate-column cell across the full horizontal Crew Manifest row.
                    RectTransform parentRowRt = rowPi.rt.parent as RectTransform;
                    Rect parentRect;
                    if (parentRowRt != null && TryRectTransformToCanvasRect(parentRowRt, out parentRect)
                        && parentRect.width > canvasRect.width * 1.5f
                        && parentRect.height <= canvasRect.height * 2.0f)
                    {
                        canvasRect = new Rect(parentRect.xMin + 8f, canvasRect.yMin, Mathf.Max(20f, parentRect.width - 16f), canvasRect.height);
                    }
                    else
                    {
                        Scrollable sc = pt.GetComponentInChildren<Scrollable>(true);
                        Rect scrollRect;
                        if (sc != null && TryRectTransformToCanvasRect(sc.transform as RectTransform, out scrollRect) && scrollRect.width > canvasRect.width * 1.5f)
                        {
                            canvasRect = new Rect(scrollRect.xMin + 24f, canvasRect.yMin, Mathf.Max(20f, scrollRect.width - 48f), canvasRect.height);
                        }
                    }
                    // ScrollableManifest viewport is 360px tall centered vertically on the canvas.
                    viewRect = new Rect(-CanvasHalfW + EdgeMarginX, -180f, (CanvasHalfW - EdgeMarginX) * 2f, 360f);
                    hasViewRect = true;
                    return true;
                }

                case BookSpec.TemplateId.Death:
                {
                    if (!ps.revealed || ps.deathSpec == null)
                    {
                        return false;
                    }
                    string faceId = BookSync.ResolveSpoilerSafeFaceId(kind, targetId);
                    if (string.IsNullOrEmpty(faceId))
                    {
                        return false;
                    }
                    if (string.Equals(ps.deathSpec.crewId0, faceId, StringComparison.Ordinal))
                    {
                        RectTransform rt = FindFirstActivePageItemRt(pt, "main-crew1-faceborder0", "main-crew2-faceborder0", "main-crewother-faceborder0", "main-crew1-face0", "main-crew2-face0", "main-crewother-face0");
                        if (rt != null)
                        {
                            return TryRectTransformToCanvasRect(rt, out canvasRect);
                        }
                    }
                    else if (!string.IsNullOrEmpty(ps.deathSpec.crewId1) && string.Equals(ps.deathSpec.crewId1, faceId, StringComparison.Ordinal))
                    {
                        RectTransform rt = FindFirstActivePageItemRt(pt, "main-crew2-faceborder1", "main-crew2-face1");
                        if (rt != null)
                        {
                            return TryRectTransformToCanvasRect(rt, out canvasRect);
                        }
                    }
                    else
                    {
                        // Also check the Death page's embedded sketch thumbnail (only if the face is visible inside the thumbnail clip).
                        PageItem sketchPi = pt.FindPageItem("folio-sketch");
                        if (sketchPi != null && sketchPi.gameObject.activeInHierarchy && sketchPi.folio != null)
                        {
                            return TryResolveFolioPinRect(sketchPi.folio, faceId, true, out canvasRect, out viewRect, out hasViewRect);
                        }
                    }
                    return false;
                }

                case BookSpec.TemplateId.Disappear:
                case BookSpec.TemplateId.Disappear2:
                {
                    if (!ps.revealed || ps.chapterSpec == null || ps.chapterSpec.disappearCrewIds == null)
                    {
                        return false;
                    }
                    string faceId = BookSync.ResolveSpoilerSafeFaceId(kind, targetId);
                    if (string.IsNullOrEmpty(faceId))
                    {
                        return false;
                    }
                    for (int i = 0; i < ps.chapterSpec.disappearCrewIds.Length; i++)
                    {
                        if (string.Equals(ps.chapterSpec.disappearCrewIds[i], faceId, StringComparison.Ordinal))
                        {
                            RectTransform rt = FindFirstActivePageItemRt(pt, "disappear" + i + "-face", "disappear" + i + "-button");
                            if (rt != null)
                            {
                                return TryRectTransformToCanvasRect(rt, out canvasRect);
                            }
                        }
                    }
                    return false;
                }

                case BookSpec.TemplateId.FolioDeck:
                {
                    if (kind != BookSync.FocusKindMoment || SaveData.it == null)
                    {
                        return false;
                    }
                    SaveData.MomentDataRo md = SaveData.it.momentRo[targetId];
                    if (md == null || !md.visited)
                    {
                        return false;
                    }
                    PageItem folioPi = pt.FindPageItem("folio-deck");
                    if (folioPi != null && folioPi.folio != null)
                    {
                        return TryResolveFolioPinRect(folioPi.folio, targetId, false, out canvasRect, out viewRect, out hasViewRect);
                    }
                    return false;
                }

                case BookSpec.TemplateId.FolioChart:
                {
                    if (kind != BookSync.FocusKindChapter || SaveData.it == null)
                    {
                        return false;
                    }
                    bool chartRevealed = SaveData.it.HaveVisitedDisaster(targetId);
                    if (!chartRevealed)
                    {
                        SaveData.DisasterDataRo dd = SaveData.it.disasterRo[targetId];
                        chartRevealed = dd != null && dd.revealedChartInBook;
                    }
                    if (!chartRevealed)
                    {
                        return false;
                    }
                    PageItem folioPi = pt.FindPageItem("folio-chart");
                    if (folioPi != null && folioPi.folio != null)
                    {
                        return TryResolveFolioPinRect(folioPi.folio, targetId, false, out canvasRect, out viewRect, out hasViewRect);
                    }
                    return false;
                }
            }

            return false;
        }

        private static bool TryResolveFolioPinRect(
            Folio folio,
            string pinId,
            bool requireInsideView,
            out Rect canvasRect,
            out Rect viewRect,
            out bool hasViewRect)
        {
            canvasRect = new Rect();
            viewRect = new Rect();
            hasViewRect = false;

            if (folio == null || folio.pins == null || string.IsNullOrEmpty(pinId))
            {
                return false;
            }

            FolioPin match = null;
            for (int i = 0; i < folio.pins.Count; i++)
            {
                FolioPin pin = folio.pins[i];
                if (pin != null && pin.isActiveAndEnabled && pin.spec != null && string.Equals(pin.spec.id, pinId, StringComparison.Ordinal))
                {
                    match = pin;
                    break;
                }
            }
            if (match == null || match.rt == null)
            {
                return false;
            }

            if (!TryRectTransformToCanvasRect(match.rt, out canvasRect))
            {
                return false;
            }

            RectTransform holderRt = folio.transform.parent as RectTransform;
            if (holderRt != null && TryRectTransformToCanvasRect(holderRt, out viewRect))
            {
                hasViewRect = true;
                if (requireInsideView && !viewRect.Contains(canvasRect.center))
                {
                    return false;
                }
            }

            return true;
        }

        private static RectTransform FindFirstActivePageItemRt(PageTemplate pt, params string[] ids)
        {
            if (pt == null || ids == null) return null;
            for (int i = 0; i < ids.Length; i++)
            {
                PageItem pi = pt.FindPageItem(ids[i]);
                if (pi != null && pi.gameObject.activeInHierarchy && pi.rt != null)
                {
                    return pi.rt;
                }
            }
            return null;
        }

        private static bool TryRectTransformToCanvasRect(RectTransform rt, out Rect canvasRect)
        {
            canvasRect = new Rect();
            if (rt == null || _overlayRootRt == null)
            {
                return false;
            }
            rt.GetWorldCorners(_corners);
            Matrix4x4 w2l = _overlayRootRt.worldToLocalMatrix;
            Vector3 c0 = w2l.MultiplyPoint(_corners[0]);
            Vector3 c2 = w2l.MultiplyPoint(_corners[2]);
            float xMin = Mathf.Min(c0.x, c2.x);
            float xMax = Mathf.Max(c0.x, c2.x);
            float yMin = Mathf.Min(c0.y, c2.y);
            float yMax = Mathf.Max(c0.y, c2.y);
            float w = xMax - xMin;
            float h = yMax - yMin;
            if (w < 1f || h < 1f)
            {
                return false;
            }
            canvasRect = new Rect(xMin, yMin, w, h);
            return true;
        }
    }
}
