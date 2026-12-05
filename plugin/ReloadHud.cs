using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using BepInEx.Configuration;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace BdxQol
{
    // Small animated status card in a screen corner for live mod reloads (replaces BDX's blocking modal):
    //   detected -> reloading (BDX rescans folders) -> applying (rebuilding what's on screen) -> done / failed.
    // Look = the bd2-viewer "Glass" theme: frosted dark glass (real blur via the game's own LeTai
    // TranslucentImage when a blur source exists, a darker tint otherwise), white gradient sheen, 1px edge +
    // top highlight, soft layered shadow, rounded accent icon tile (indigo busy / teal done / rose failed),
    // thin progress bar. All shapes are drawn into textures here, so nothing depends on game sprite names.
    internal static class ReloadHud
    {
        enum Phase { Hidden, Detected, Loading, Applying, Done, Failed }
        public enum Corner { TopRight, TopLeft, BottomRight, BottomLeft }

        static ConfigEntry<bool> enabled, blurCfg;
        static ConfigEntry<Corner> corner;
        static ConfigEntry<float> offsetY, holdSeconds, scaleCfg, minScaleCfg;
        static CanvasScaler scaler;
        static ConfigEntry<KeyboardShortcut> previewKey;
        static float demoAt = -1f;
        static int demoStep;

        static Phase phase = Phase.Hidden;
        static string title = "", sub = "", count = "";
        static float shownAt = -10f, phaseAt, hideAt = float.MaxValue, leaveAt = -1f;
        static int detectSignal;
        static bool textDirty;

        // viewer Glass palette
        static readonly Color text = new Color32(0xE8, 0xEA, 0xF0, 0xFF);
        static readonly Color dim = new Color32(0xE8, 0xEA, 0xF0, 0xA8);
        static readonly Color faint = new Color32(0xFF, 0xFF, 0xFF, 0x8C);
        static readonly Color indigo = new Color32(0x63, 0x66, 0xF1, 0xFF);
        static readonly Color teal = new Color32(0x16, 0xCD, 0xBE, 0xFF);
        static readonly Color rose = new Color32(0xF4, 0x3F, 0x5E, 0xFF);

        // card geometry in 1080p canvas units
        const float SlideTime = 0.32f, W = 330f, H = 64f, R = 18f, Margin = 16f, ShadowPad = 44f;
        const float IconX = 12f, IconSize = 38f, TextX = 62f;

        // ---------- ui objects ----------
        static GameObject root;
        static RectTransform card, glyphRt, fillRt, barRt, tileRt;
        static CanvasGroup group;
        static Image shadow, panel, tile, tileGlow, glyph, barBack, fill;
        static TextMeshProUGUI titleTmp, subTmp, countTmp;
        static Sprite sprGlass, sprTint, sprMask, sprShadow, sprTile, sprGlow, sprPill, sprRefresh, sprCheck, sprBang;
        static GameObject blurGo;
        static bool blurOn;
        static float lastResolve = -100f;
        static bool fontsOk;

        internal static void Init(ConfigFile cfg)
        {
            const string sec = "Live Reload HUD";
            enabled = cfg.Bind(sec, "Show reload status", true, "Small animated card in a screen corner showing what a live mod reload is doing.");
            corner = cfg.Bind(sec, "Corner", Corner.TopRight, "Screen corner for the card.");
            offsetY = cfg.Bind(sec, "Vertical offset", 0.11f, new ConfigDescription("Distance from the top/bottom edge, as a fraction of screen height (clears the game's top bar).", new AcceptableValueRange<float>(0f, 0.5f)));
            holdSeconds = cfg.Bind(sec, "Done message seconds", 2.5f, new ConfigDescription("How long the result stays before sliding out.", new AcceptableValueRange<float>(0.5f, 10f)));
            scaleCfg = cfg.Bind(sec, "Scale", 1f, new ConfigDescription("Card size multiplier.", new AcceptableValueRange<float>(0.5f, 2f)));
            minScaleCfg = cfg.Bind(sec, "Minimum scale", 0.7f, new ConfigDescription("Smallest automatic size in small windows, so the text stays readable (1 = 1080p size).", new AcceptableValueRange<float>(0.3f, 1.5f)));
            blurCfg = cfg.Bind(sec, "Frosted blur", true, "Blur what is behind the card (uses the game's own TranslucentImage blur). Off = plain dark glass.");
            previewKey = cfg.Bind(sec, "Preview key", new KeyboardShortcut(KeyCode.F10), "Play a demo of the card (all phases) to check position and size.");
        }

        // ---------- state API (main thread unless noted) ----------

        /// <summary>Watcher thread: something changed in the mods folder.</summary>
        internal static void SignalDetect() => Interlocked.Exchange(ref detectSignal, 1);
        internal static bool ConsumeDetect() => Interlocked.Exchange(ref detectSignal, 0) == 1;

        internal static void Detected()
        {
            if (phase == Phase.Detected || phase == Phase.Loading || phase == Phase.Applying) return;
            Set(Phase.Detected, "Mod changes detected", "Waiting for files to settle…");
        }

        internal static void Loading(int folders) =>
            Set(Phase.Loading, "Reloading mods", folders > 0 ? $"Scanning {folders} changed folder{(folders == 1 ? "" : "s")}…" : "Scanning mod folders…");

        internal static void Applying(string folder, int index, int total) =>
            Set(Phase.Applying, "Applying", folder == null ? "Restoring original" : ModName(folder), total > 0 ? $"{index} / {total}" : "");

        internal static void Done(string summary)
        {
            Set(Phase.Done, "Mods updated", summary);
            hideAt = Time.unscaledTime + holdSeconds.Value;
        }

        internal static void Failed(string why)
        {
            Set(Phase.Failed, "Reload problem", why);
            hideAt = Time.unscaledTime + holdSeconds.Value * 2f;
        }

        static void Set(Phase p, string t, string s, string c = "")
        {
            float now = Time.unscaledTime;
            if (phase == Phase.Hidden || leaveAt >= 0f) { shownAt = now; leaveAt = -1f; }
            if (p != phase) phaseAt = now;
            phase = p; title = t; sub = s; count = c;
            hideAt = float.MaxValue;
            textDirty = true;
        }

        /// <summary>"FinixMM/Eclipse - Beach Vacation (Cutscene) [mr.miagi] - V2 ~d17ea1ef" -> "Eclipse - Beach Vacation (Cutscene) [mr.miagi] - V2"</summary>
        internal static string ModName(string folder)
        {
            string n = Path.GetFileName(folder.TrimEnd('\\', '/'));
            n = Regex.Replace(n, @"\s~[0-9a-f]{8}$", "");
            int i = n.LastIndexOf(" » ", StringComparison.Ordinal);
            return i >= 0 ? n.Substring(i + 3) : n;
        }

        // ---------- per frame ----------

        internal static void Tick()
        {
            if (previewKey.Value.IsDown()) { demoAt = Time.unscaledTime; demoStep = 0; }
            if (demoAt >= 0f)
            {
                float t = Time.unscaledTime - demoAt;
                if (demoStep == 0) { demoStep = 1; Set(Phase.Detected, "Mod changes detected", "Waiting for files to settle…"); }
                else if (demoStep == 1 && t > 1.6f) { demoStep = 2; Loading(1); }
                else if (demoStep == 2 && t > 3.0f) { demoStep = 3; Applying("FinixMM/Eclipse - Beach Vacation (Cutscene) [mr.miagi] - V2 ~d17ea1ef", 1, 1); }
                else if (demoStep == 3 && t > 4.4f) { demoStep = 4; demoAt = -1f; Done("Swapped to Eclipse - Beach Vacation (Cutscene) [mr.miagi] - V2 · 1 on screen"); }
            }

            try { Animate(); }
            catch (Exception e)
            {
                Plugin.Log.LogError($"[ReloadHud] {e}");
                phase = Phase.Hidden;
                if (root != null) root.SetActive(false);
            }
        }

        static float EaseOut(float t) { t = Mathf.Clamp01(t); return 1f - (1f - t) * (1f - t) * (1f - t); }
        static float EaseIn(float t) { t = Mathf.Clamp01(t); return t * t * t; }
        static Color WithA(Color c, float a) => new Color(c.r, c.g, c.b, c.a * a);

        static void Animate()
        {
            if (phase == Phase.Hidden || !enabled.Value)
            {
                if (root != null && root.activeSelf) root.SetActive(false);
                return;
            }
            float now = Time.unscaledTime;
            if (leaveAt < 0f && now >= hideAt) leaveAt = now;
            float slide = EaseOut((now - shownAt) / SlideTime);
            if (leaveAt >= 0f)
            {
                float t = (now - leaveAt) / SlideTime;
                if (t >= 1f) { phase = Phase.Hidden; leaveAt = -1f; root?.SetActive(false); return; }
                slide = 1f - EaseIn(t);
            }

            Ensure();
            if (!root.activeSelf) root.SetActive(true);
            if (now - lastResolve > 2f) Resolve();

            // placement: slide in from the screen edge
            bool right = corner.Value == Corner.TopRight || corner.Value == Corner.BottomRight;
            bool top = corner.Value == Corner.TopRight || corner.Value == Corner.TopLeft;
            var a = new Vector2(right ? 1f : 0f, top ? 1f : 0f);
            card.anchorMin = card.anchorMax = card.pivot = a;
            float k = ApplyScale();
            float hidden = W + Margin + 40f;
            float x = (right ? -Margin : Margin) + (right ? 1f : -1f) * hidden * (1f - slide);
            float y = (top ? -1f : 1f) * Screen.height * offsetY.Value / k;
            card.anchoredPosition = new Vector2(x, y);
            group.alpha = Mathf.Clamp01(slide * 1.25f);

            Color c = phase == Phase.Done ? teal : phase == Phase.Failed ? rose : indigo;
            bool busy = phase != Phase.Done && phase != Phase.Failed;
            float since = now - phaseAt;

            if (textDirty)
            {
                textDirty = false;
                titleTmp.text = title;
                subTmp.text = sub;
                countTmp.text = count;
                // keep the title clear of the counter
                var tr = titleTmp.rectTransform;
                tr.sizeDelta = new Vector2(W - TextX - 16f - (count.Length > 0 ? 44f : 0f), tr.sizeDelta.y);
                glyph.sprite = busy ? sprRefresh : phase == Phase.Done ? sprCheck : sprBang;
            }

            // text fades/rises in per phase
            float ta = Mathf.Clamp01(since / 0.18f + 0.25f);
            titleTmp.color = WithA(text, ta);
            countTmp.color = WithA(faint, ta);
            subTmp.color = WithA(dim, ta);
            var subRt = subTmp.rectTransform;
            subRt.anchoredPosition = new Vector2(subRt.anchoredPosition.x, -33f + 3f * (1f - EaseOut(since / 0.25f)));

            // icon tile: colour cross-fades between phases, refresh glyph spins while busy, check / ! pops
            float blend = EaseOut(since / 0.25f);
            Color tc = Color.Lerp(tile.color, c, blend);
            tile.color = tc;
            tileGlow.color = WithA(tc, 0.75f);
            if (busy)
            {
                glyphRt.localRotation = Quaternion.Euler(0, 0, -now * 280f);
                glyphRt.localScale = Vector3.one;
            }
            else
            {
                glyphRt.localRotation = Quaternion.identity;
                float pop = since < 0.32f ? 1f + 0.25f * Mathf.Sin(since / 0.32f * Mathf.PI) : 1f;
                glyphRt.localScale = Vector3.one * Mathf.Lerp(0.5f, 1f, EaseOut(since / 0.14f)) * pop;
            }

            // bar: indeterminate sweep while busy, draining timer when finished
            float bw = barRt.rect.width;
            fill.color = tc;
            if (busy)
            {
                float seg = bw * 0.3f, p = EaseOut((now * 0.8f) % 1f);
                fillRt.anchoredPosition = new Vector2(-seg + (bw + seg) * p, 0f);
                fillRt.sizeDelta = new Vector2(seg, fillRt.sizeDelta.y);
            }
            else
            {
                float left = hideAt == float.MaxValue ? 1f : Mathf.Clamp01((hideAt - now) / (hideAt - phaseAt));
                fillRt.anchoredPosition = Vector2.zero;
                fillRt.sizeDelta = new Vector2(bw * left, fillRt.sizeDelta.y);
            }
        }

        /// <summary>Canvas scale for the current window: the card is designed at 1080p and follows the tighter side
        /// (a narrow or portrait window shrinks it by width, a short one by height), never below "Minimum scale",
        /// times the user's "Scale", and always narrow enough to fit the window. Returns screen px per canvas unit.</summary>
        static float ApplyScale()
        {
            float sw = Mathf.Max(Screen.width, 1), sh = Mathf.Max(Screen.height, 1);
            float k = Mathf.Max(Mathf.Min(sw / 1920f, sh / 1080f), minScaleCfg.Value) * scaleCfg.Value;
            k = Mathf.Min(k, sw * 0.92f / (W + 2f * Margin));
            if (Mathf.Abs(scaler.scaleFactor - k) > 0.0001f) scaler.scaleFactor = k;
            card.localScale = Vector3.one;
            return k;
        }

        // ---------- construction ----------

        static RectTransform Rt(string name, Transform parent)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.layer = 5; // UI
            var rt = (RectTransform)go.transform;
            rt.SetParent(parent, false);
            return rt;
        }

        static RectTransform Place(RectTransform rt, Vector2 anchor, Vector2 pivot, Vector2 pos, Vector2 size)
        {
            rt.anchorMin = rt.anchorMax = anchor;
            rt.pivot = pivot;
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;
            return rt;
        }

        static RectTransform Fill(RectTransform rt, float l, float b, float r, float t)
        {
            rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one;
            rt.offsetMin = new Vector2(l, b); rt.offsetMax = new Vector2(r, t);
            return rt;
        }

        static Image Img(RectTransform rt, Sprite s, Image.Type type = Image.Type.Simple)
        {
            var i = rt.gameObject.AddComponent<Image>();
            i.raycastTarget = false;
            i.sprite = s;
            i.type = type;
            return i;
        }

        static void Ensure()
        {
            if (root != null) return;
            BuildSprites();

            root = new GameObject("BdxQol.ReloadHud");
            UnityEngine.Object.DontDestroyOnLoad(root);
            var canvas = root.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 32000;
            canvas.additionalShaderChannels |= AdditionalCanvasShaderChannels.TexCoord1; // TranslucentImage reads uv1
            scaler = root.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ConstantPixelSize; // factor set per frame by ApplyScale()

            card = Place(Rt("Card", root.transform), Vector2.one, Vector2.one, Vector2.zero, new Vector2(W, H));
            group = card.gameObject.AddComponent<CanvasGroup>();
            group.blocksRaycasts = false;
            group.interactable = false;

            shadow = Img(Fill(Rt("Shadow", card), -ShadowPad, -ShadowPad, ShadowPad, ShadowPad), sprShadow);
            blurGo = Fill(Rt("Blur", card), 0, 0, 0, 0).gameObject; // TranslucentImage goes here when available
            panel = Img(Fill(Rt("Glass", card), 0, 0, 0, 0), sprTint);

            // icon tile with a soft coloured glow under it
            tileRt = Place(Rt("Tile", card), new Vector2(0f, 0.5f), new Vector2(0f, 0.5f), new Vector2(IconX, 0f), new Vector2(IconSize, IconSize));
            var gl = Place(Rt("TileGlow", card), new Vector2(0f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(IconX + IconSize / 2f, -5f), new Vector2(IconSize + 28f, IconSize + 28f));
            gl.SetSiblingIndex(tileRt.GetSiblingIndex());
            tileGlow = Img(gl, sprGlow);
            tile = Img(tileRt, sprTile);
            tile.color = indigo;
            glyphRt = Place(Rt("Glyph", tileRt), new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), Vector2.zero, new Vector2(20f, 20f));
            glyph = Img(glyphRt, sprRefresh);

            titleTmp = Text("Title", new Vector2(TextX, -12f), 20f, 16f, TextAlignmentOptions.MidlineLeft);
            countTmp = Text("Count", new Vector2(TextX, -12f), 20f, 12.5f, TextAlignmentOptions.MidlineRight);
            subTmp = Text("Sub", new Vector2(TextX, -33f), 17f, 12.5f, TextAlignmentOptions.MidlineLeft);

            // thin bar along the bottom
            barRt = Place(Rt("Bar", card), Vector2.zero, Vector2.zero, new Vector2(TextX, 7f), new Vector2(W - TextX - 16f, 3f));
            barBack = Img(barRt, sprPill, Image.Type.Sliced);
            barBack.color = new Color(1f, 1f, 1f, 0.10f);
            barRt.gameObject.AddComponent<RectMask2D>();
            fillRt = Place(Rt("Fill", barRt), new Vector2(0f, 0.5f), new Vector2(0f, 0.5f), Vector2.zero, new Vector2(0f, 3f));
            fill = Img(fillRt, sprPill, Image.Type.Sliced);

            Resolve();
            root.SetActive(false);
        }

        static TextMeshProUGUI Text(string name, Vector2 pos, float h, float size, TextAlignmentOptions align)
        {
            var rt = Place(Rt(name, card), new Vector2(0f, 1f), new Vector2(0f, 1f), pos, new Vector2(W - pos.x - 16f, h));
            var t = rt.gameObject.AddComponent<TextMeshProUGUI>();
            t.raycastTarget = false;
            t.fontSize = size;
            t.enableWordWrapping = false;
            t.overflowMode = TextOverflowModes.Ellipsis;
            t.alignment = align;
            t.richText = false;
            return t;
        }

        // ---------- fonts + blur (re-resolved every 2 s while visible; scenes come and go) ----------

        static void Resolve()
        {
            lastResolve = Time.unscaledTime;
            if (!fontsOk)
            {
                var all = Resources.FindObjectsOfTypeAll<TMP_FontAsset>().Where(f => f != null).ToArray();
                TMP_FontAsset Pick(params string[] names) => names.Select(n => all.Where(f => f.name == n)
                    .OrderByDescending(f => f.glyphTable?.Count ?? 0).FirstOrDefault()).FirstOrDefault(f => f != null);
                var head = Pick("SCDream6 SDF", "SCDream5 SDF", "SCDream7 SDF", "SCDreamExtraBold", "SCDream4 SDF");
                var body = Pick("SCDream4 SDF", "SCDream5 SDF", "SCDream3 SDF", "SCDreamExtraBold");
                if (head != null) { titleTmp.font = head; countTmp.font = body ?? head; }
                if (body != null) subTmp.font = body;
                fontsOk = head != null && body != null;
                if (fontsOk) Plugin.Log.LogInfo($"[ReloadHud] fonts: {head.name} / {body.name}");
            }

            bool want = blurCfg.Value;
            bool ok = false;
            if (want)
            {
                try { ok = GlassBlur.Attach(blurGo, sprMask); }
                catch (Exception e) { blurCfg.Value = false; Plugin.Log.LogWarning($"[ReloadHud] blur disabled: {e.GetType().Name}: {e.Message}"); }
            }
            else
            {
                try { GlassBlur.Detach(blurGo); } catch { }
            }
            if (ok != blurOn) Plugin.Log.LogInfo(ok ? $"[ReloadHud] frosted blur on ({GlassBlur.Describe()})" : "[ReloadHud] frosted blur unavailable here, using dark glass");
            blurOn = ok;
            panel.sprite = ok ? sprGlass : sprTint;
        }

        // ---------- procedural sprites ----------

        const int SS = 2; // supersampling of card-sized textures

        static void BuildSprites()
        {
            int w = (int)W * SS, h = (int)H * SS;
            float r = R * SS;
            sprGlass = Make(Panel(w, h, r, 0.52f));
            sprTint = Make(Panel(w, h, r, 0.72f));
            sprMask = Make(Shape(w, h, r, (d, x, y) => Color.white));
            sprShadow = Make(Shadow());
            sprTile = Make(Tile());
            sprGlow = Make(Glow());
            sprPill = Make(Pill(), new Vector4(3, 0, 3, 0));
            sprRefresh = Make(Glyph(GlyphRefresh));
            sprCheck = Make(Glyph(GlyphCheck));
            sprBang = Make(Glyph(GlyphBang));
        }

        static Sprite Make(Texture2D t, Vector4 border = default)
        {
            var s = UnityEngine.Sprite.Create(t, new Rect(0, 0, t.width, t.height), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, border);
            s.hideFlags = HideFlags.HideAndDontSave;
            return s;
        }

        static Texture2D Tex(int w, int h)
        {
            var t = new Texture2D(w, h, TextureFormat.RGBA32, false) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            t.hideFlags = HideFlags.HideAndDontSave;
            return t;
        }

        /// <summary>Signed distance (px) to a rounded rect of half size (bx,by) centred at the origin.</summary>
        static float RoundRect(float px, float py, float bx, float by, float r)
        {
            float qx = Mathf.Abs(px) - bx + r, qy = Mathf.Abs(py) - by + r;
            float ox = Mathf.Max(qx, 0f), oy = Mathf.Max(qy, 0f);
            return Mathf.Sqrt(ox * ox + oy * oy) + Mathf.Min(Mathf.Max(qx, qy), 0f) - r;
        }

        /// <summary>Texture of a w×h rounded rect; f(dist, x, yFromTop) gives the colour inside, edges anti-aliased.</summary>
        static Texture2D Shape(int w, int h, float r, Func<float, float, float, Color> f)
        {
            var t = Tex(w, h);
            var px = new Color[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    float cx = x + 0.5f - w / 2f, cy = y + 0.5f - h / 2f;
                    float d = RoundRect(cx, cy, w / 2f, h / 2f, r);
                    float cov = Mathf.Clamp01(0.5f - d);
                    if (cov <= 0f) { px[y * w + x] = Color.clear; continue; }
                    var c = f(d, x + 0.5f, h - (y + 0.5f));
                    c.a *= cov;
                    px[y * w + x] = c;
                }
            t.SetPixels(px);
            t.Apply(false, false);
            return t;
        }

        static Color Over(Color top, Color under)
        {
            float a = top.a + under.a * (1f - top.a);
            if (a <= 0f) return Color.clear;
            Color c = (top * top.a + under * under.a * (1f - top.a)) / a;
            c.a = a;
            return c;
        }

        /// <summary>Viewer glass: tint + 155° white sheen + 1px 14% edge + 24% top highlight.</summary>
        static Texture2D Panel(int w, int h, float r, float tintA)
        {
            var tint = new Color(13f / 255f, 15f / 255f, 23f / 255f, tintA);
            float ang = 155f * Mathf.Deg2Rad;
            float dx = Mathf.Sin(ang), dy = -Mathf.Cos(ang); // CSS angle, y down
            float len = Mathf.Abs(w * dx) + Mathf.Abs(h * dy);
            return Shape(w, h, r, (d, x, yTop) =>
            {
                float t = ((x - w / 2f) * dx + (yTop - h / 2f) * dy) / len + 0.5f;
                float g = t < 0.42f ? Mathf.Lerp(0.14f, 0.05f, t / 0.42f) : Mathf.Lerp(0.05f, 0.02f, (t - 0.42f) / 0.58f);
                var c = Over(new Color(1, 1, 1, g), tint);
                if (d > -SS) c = Over(new Color(1, 1, 1, 0.14f), c);                        // 1px edge
                else if (yTop < SS * 2f) c = Over(new Color(1, 1, 1, 0.24f * (1f - (yTop - SS) / SS)), c); // top highlight
                return c;
            });
        }

        static float Erfc(float x)
        {
            // Abramowitz-Stegun 7.1.26
            float z = Mathf.Abs(x), t = 1f / (1f + 0.3275911f * z);
            float y = t * (0.254829592f + t * (-0.284496736f + t * (1.421413741f + t * (-1.453152027f + t * 1.061405429f)))) * Mathf.Exp(-z * z);
            return x >= 0f ? y : 2f - y;
        }

        /// <summary>Soft layered drop shadow (0 12 36 -10 .5, 0 3 10 -3 .35), cut out under the card.</summary>
        static Texture2D Shadow()
        {
            int w = (int)(W + 2 * ShadowPad), h = (int)(H + 2 * ShadowPad);
            var t = Tex(w, h);
            var px = new Color[w * h];
            float Layer(float cx, float cy, float oy, float blur, float spread, float a)
            {
                float d = RoundRect(cx, cy + oy, W / 2f + spread, H / 2f + spread, Mathf.Max(R + spread, 0f));
                return a * 0.5f * Erfc(d / (blur / 2f * 1.41421f));
            }
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    float cx = x + 0.5f - w / 2f, cy = y + 0.5f - h / 2f; // y up; shadows go down => +oy
                    float a1 = Layer(cx, cy, 12f, 36f, -10f, 0.5f), a2 = Layer(cx, cy, 3f, 10f, -3f, 0.35f);
                    float a = 1f - (1f - a1) * (1f - a2);
                    float inside = Mathf.Clamp01(0.5f - RoundRect(cx, cy, W / 2f, H / 2f, R));
                    px[y * w + x] = new Color(0, 0, 0, a * (1f - inside));
                }
            t.SetPixels(px);
            t.Apply(false, false);
            return t;
        }

        /// <summary>White rounded tile, vertical 92%→70% (tinted with the phase colour) + top highlight.</summary>
        static Texture2D Tile()
        {
            int s = (int)IconSize * SS;
            return Shape(s, s, 12f * SS, (d, x, yTop) =>
            {
                float v = Mathf.Lerp(1f, 0.76f, yTop / s);
                var c = new Color(1, 1, 1, v);
                if (yTop < SS * 1.5f && d < -SS) c = new Color(1, 1, 1, 1f);
                return c;
            });
        }

        static Texture2D Glow()
        {
            int s = 66;
            var t = Tex(s, s);
            var px = new Color[s * s];
            for (int y = 0; y < s; y++)
                for (int x = 0; x < s; x++)
                {
                    float d = RoundRect(x + 0.5f - s / 2f, y + 0.5f - s / 2f, 13f, 13f, 9f);
                    px[y * s + x] = new Color(1, 1, 1, 0.5f * Erfc(d / (8f * 1.41421f)));
                }
            t.SetPixels(px);
            t.Apply(false, false);
            return t;
        }

        static Texture2D Pill()
        {
            int w = 12, h = 6;
            return Shape(w, h, 3f, (d, x, y) => Color.white);
        }

        // ---------- glyphs: strokes in a 24-unit viewbox (y down), 2.4 wide, round caps ----------

        static float Seg(float px, float py, float ax, float ay, float bx, float by)
        {
            float vx = bx - ax, vy = by - ay, wx = px - ax, wy = py - ay;
            float t = Mathf.Clamp01((wx * vx + wy * vy) / (vx * vx + vy * vy + 1e-6f));
            float ex = wx - vx * t, ey = wy - vy * t;
            return Mathf.Sqrt(ex * ex + ey * ey);
        }

        static float GlyphRefresh(float x, float y)
        {
            // arc r=9 around (12,12) from 0° clockwise to 312° (gap at the top right), arrow head at the gap
            float dx = x - 12f, dy = y - 12f;
            float ang = Mathf.Atan2(dy, dx) * Mathf.Rad2Deg; if (ang < 0f) ang += 360f;
            float arc = ang <= 312f ? Mathf.Abs(Mathf.Sqrt(dx * dx + dy * dy) - 9f)
                : Mathf.Min(Mathf.Sqrt((x - 21f) * (x - 21f) + (y - 12f) * (y - 12f)), Mathf.Sqrt((x - 18.02f) * (x - 18.02f) + (y - 5.31f) * (y - 5.31f)));
            float d = Mathf.Min(arc, Seg(x, y, 18.02f, 5.31f, 21f, 8f));
            d = Mathf.Min(d, Seg(x, y, 21f, 3f, 21f, 8f));
            return Mathf.Min(d, Seg(x, y, 21f, 8f, 16f, 8f));
        }

        static float GlyphCheck(float x, float y) => Mathf.Min(Seg(x, y, 5f, 12.5f, 9.5f, 17f), Seg(x, y, 9.5f, 17f, 19f, 7.5f));

        static float GlyphBang(float x, float y) => Mathf.Min(Seg(x, y, 12f, 6.5f, 12f, 13f), Seg(x, y, 12f, 17.3f, 12f, 17.3f) - 0.25f);

        static Texture2D Glyph(Func<float, float, float> dist)
        {
            const int s = 64;
            const float u = s / 24f, half = 1.2f;
            var t = Tex(s, s);
            var px = new Color[s * s];
            for (int y = 0; y < s; y++)
                for (int x = 0; x < s; x++)
                {
                    float vx = (x + 0.5f) / u, vy = (s - (y + 0.5f)) / u; // viewbox, y down
                    float d = (dist(vx, vy) - half) * u;
                    px[y * s + x] = new Color(1, 1, 1, Mathf.Clamp01(0.5f - d));
                }
            t.SetPixels(px);
            t.Apply(false, false);
            return t;
        }
    }

    /// <summary>Real frosted blur through the game's LeTai TranslucentImage. Kept in its own class so a missing
    /// or changed LeTai assembly only disables the blur (the type load fails inside the caller's try).</summary>
    internal static class GlassBlur
    {
        static LeTai.Asset.TranslucentImage.TranslucentImage img;
        static Material mat;

        static LeTai.Asset.TranslucentImage.TranslucentImageSource FindSource()
        {
            var cam = Camera.main;
            if (cam != null)
            {
                var s = cam.GetComponent<LeTai.Asset.TranslucentImage.TranslucentImageSource>();
                if (s != null && s.isActiveAndEnabled) return s;
            }
            return Resources.FindObjectsOfTypeAll<LeTai.Asset.TranslucentImage.TranslucentImageSource>()
                .Where(s => s != null && s.isActiveAndEnabled && s.gameObject.scene.IsValid())
                .OrderByDescending(s => s.GetComponent<Camera>()?.depth ?? -999f)
                .FirstOrDefault();
        }

        static Material FindMaterial()
        {
            if (mat != null) return mat;
            var shader = Resources.FindObjectsOfTypeAll<Shader>().FirstOrDefault(s => s != null && s.name == "UI/TranslucentImage");
            if (shader == null) return null;
            var src = Resources.FindObjectsOfTypeAll<Material>().FirstOrDefault(m => m != null && m.shader == shader);
            mat = src != null ? new Material(src) : new Material(shader);
            mat.hideFlags = HideFlags.HideAndDontSave;
            mat.name = "BdxQol Glass";
            return mat;
        }

        internal static bool Attach(GameObject host, Sprite mask)
        {
            var source = FindSource();
            var m = source != null ? FindMaterial() : null;
            if (source == null || m == null)
            {
                if (img != null) img.enabled = false;
                return false;
            }
            if (img == null)
            {
                img = host.AddComponent<LeTai.Asset.TranslucentImage.TranslucentImage>();
                img.raycastTarget = false;
                img.sprite = mask;
                img.type = UnityEngine.UI.Image.Type.Simple;
                img.color = Color.white;
                img.material = m;
                img.spriteBlending = 0f;
                img.vibrancy = 1.6f;
                img.brightness = 0f;
                img.flatten = 0.05f;
            }
            img.enabled = true;
            if (img.source != source) img.source = source;
            return true;
        }

        internal static void Detach(GameObject host)
        {
            if (img != null) img.enabled = false;
        }

        internal static string Describe() => img?.source != null ? $"source on '{img.source.name}', downsample {img.source.Downsample}" : "no source";
    }
}
