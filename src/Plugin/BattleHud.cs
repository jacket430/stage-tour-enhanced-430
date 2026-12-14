using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace StageTourEnhanced
{
    /// Battle overlay, drawn on each player's own highway:
    ///  - above the highway: name, health bar, and the attacks you're holding
    ///  - under the frets: "LEFTY FLIP READY - press STAR POWER" while you have an attack
    ///  - middle of the highway: big warning for what's hitting you, with a meter (time left / whammy / taps)
    ///  - Broken String: a big X on the broken fret with the taps left
    ///  - pop-ups when you get an attack, fire one, or get hit
    /// Falls back to panels across the top of the screen if a highway can't be located.
    internal static class BattleHud
    {
        private sealed class Panel
        {
            public RectTransform Header, Prompt, Warning, Lane, Popup;
            public UnityEngine.UI.Image Fill, WarnFill;
            public GameObject WarnBar;
            public TMPro.TextMeshProUGUI Name, Held, PromptText, WarnText, LaneX, LaneTaps, PopupText;
        }

        private static GameObject _root;
        private static RectTransform _rootRect;
        private static TMPro.TMP_FontAsset _font;
        private static readonly List<Panel> _panels = new();
        private static TMPro.TextMeshProUGUI _banner, _event;
        private static float _bannerUntil, _eventUntil;
        private static string _pendingBanner; private static float _pendingBannerFor;
        private static readonly Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<Vector3> _corners = new(4);

        public static void Start() { Stop(); }

        public static void Stop()
        {
            if (_root != null) UnityEngine.Object.Destroy(_root);
            _root = null; _banner = null; _event = null; _panels.Clear();
            _targets.Clear();
        }

        public static void Banner(string text, float seconds)
        {
            if (_banner == null) { _pendingBanner = text; _pendingBannerFor = seconds; return; }
            _banner.text = text;
            _bannerUntil = Time.unscaledTime + seconds;
        }

        public static void Event(string text)
        {
            CoopNet.Log("battle: " + text);
            if (_event == null) return;
            _event.text = text;
            _eventUntil = Time.unscaledTime + 3f;
        }

        private static readonly Color[] GuitarColors = { new(0.2f, 0.85f, 0.25f), new(0.95f, 0.2f, 0.2f), new(1f, 0.85f, 0.15f), new(0.2f, 0.5f, 1f), new(1f, 0.55f, 0.1f) };
        private static readonly Color[] DrumColors = { new(1f, 0.55f, 0.1f), new(0.95f, 0.2f, 0.2f), new(1f, 0.85f, 0.15f), new(0.2f, 0.5f, 1f), new(0.2f, 0.85f, 0.25f) };

        public static Color LaneColor(Battle.Fighter f, int lane)
        {
            var c = f.Drums ? DrumColors : GuitarColors;
            return lane >= 0 && lane < c.Length ? c[lane] : Color.white;
        }

        public static void Update(List<Battle.Fighter> fighters, bool suddenDeath, bool hidden = false)
        {
            if (!Ensure(fighters.Count)) return;
            // Out of the way of the pause menu.
            if (_root.activeSelf == hidden) _root.SetActive(!hidden);
            if (hidden) return;
            float now = Time.unscaledTime, st = Battle.SongNow;
            if (_pendingBanner != null) { var b = _pendingBanner; _pendingBanner = null; Banner(b, _pendingBannerFor); }
            _banner.gameObject.SetActive(now < _bannerUntil);
            _event.gameObject.SetActive(now < _eventUntil && fighters.Count > 0 && !Located(fighters[0]));

            for (int i = 0; i < fighters.Count && i < _panels.Count; i++)
            {
                var f = fighters[i]; var p = _panels[i];
                var layout = Layout(f, i, fighters.Count);
                float w = Mathf.Clamp(layout.width, 300f, 760f);
                float pulse = 0.75f + 0.25f * Mathf.Sin(now * 8f);

                // Header above the highway: name, health, held attacks.
                Place(p.Header, layout.top + new Vector2(0, 12), w);
                p.Name.text = f.Out ? $"<color=#FF6060>{f.Name}  OUT</color>" : (suddenDeath ? $"{f.Name}  <color=#FF6060>SUDDEN DEATH</color>" : f.Name);
                p.Fill.rectTransform.anchorMax = new Vector2(Mathf.Clamp01(f.Health), 1f);
                p.Fill.color = f.Health > 0.5f ? new Color(0.35f, 0.9f, 0.35f) : f.Health > 0.25f ? new Color(1f, 0.8f, 0.2f) : new Color(1f, 0.3f, 0.25f) * (0.7f + 0.3f * pulse);
                p.Held.text = f.Held.Count == 0 ? "<color=#999999>finish a Stage Power phrase to get an attack</color>"
                    : "Attacks: " + string.Join("  ", f.Held.Select((a, k) => k == 0 ? $"<color=#FFD24A><b>{Battle.Pretty(a)}</b></color>" : $"<color=#CCCCCC>{Battle.Pretty(a)}</color>"));

                // Under the frets: fire prompt.
                bool ready = f.Held.Count > 0 && !f.Out;
                p.Prompt.gameObject.SetActive(ready);
                if (ready)
                {
                    Place(p.Prompt, layout.strike - new Vector2(0, 70), w);
                    p.PromptText.text = $"<color=#FFD24A><b>{Battle.Pretty(f.Held[0]).ToUpperInvariant()}</b> READY</color>\n<size=75%>press <b>STAR POWER</b> to attack</size>";
                    p.PromptText.alpha = pulse;
                }

                // Middle of the highway: what's hitting you.
                string warn = null; float meter = -1f; Color warnColor = new(1f, 0.35f, 0.3f);
                if (f.BrokenLane >= 0) { warn = $"{Battle.LaneName(f, f.BrokenLane)} STRING BROKEN!\n<size=70%>tap {Battle.LaneName(f, f.BrokenLane)} {5 - f.BrokenTaps}x to fix it</size>"; meter = f.BrokenTaps / 5f; warnColor = LaneColor(f, f.BrokenLane); }
                else if (f.WhammyActive) { warn = "WHAMMY!\n<size=70%>work the whammy bar to shake it off</size>"; meter = Mathf.Clamp01(f.WhammyProgress / 4.5f); warnColor = new Color(0.75f, 0.45f, 1f); }
                else if (st < f.DrainUntil) { warn = "DEATH DRAIN!"; meter = (f.DrainUntil - st) / 6f; }
                else if (st < f.AmpUntil) { warn = "AMP OVERLOAD!"; meter = (f.AmpUntil - st) / 6f; warnColor = new Color(1f, 0.6f, 0.15f); }
                else if (st < f.LeftyUntil) { warn = "LEFTY FLIP!"; meter = (f.LeftyUntil - st) / 7f; warnColor = new Color(0.4f, 0.8f, 1f); }
                p.Warning.gameObject.SetActive(warn != null);
                if (warn != null)
                {
                    Place(p.Warning, Vector2.Lerp(layout.strike, layout.top, 0.5f), w);
                    p.WarnText.text = $"<b>{warn}</b>";
                    p.WarnText.color = warnColor;
                    p.WarnBar.SetActive(meter >= 0f);
                    p.WarnFill.rectTransform.anchorMax = new Vector2(Mathf.Clamp01(meter), 1f);
                    p.WarnFill.color = warnColor;
                }

                // Broken String: X over the broken fret.
                p.Lane.gameObject.SetActive(f.BrokenLane >= 0);
                if (f.BrokenLane >= 0)
                {
                    var at = LanePoint(f, f.BrokenLane, out var lanePt) ? lanePt : layout.strike;
                    Place(p.Lane, at + new Vector2(0, 40), 160);
                    p.LaneX.color = LaneColor(f, f.BrokenLane) * pulse + new Color(0, 0, 0, 1);
                    p.LaneTaps.text = $"TAP {5 - f.BrokenTaps}";
                }

                // Pop-up that rises and fades.
                float age = now - f.PopupAt;
                p.Popup.gameObject.SetActive(age < 2.2f && f.Popup != null);
                if (age < 2.2f && f.Popup != null)
                {
                    Place(p.Popup, layout.top + new Vector2(0, -70 + age * 30f), w + 160);
                    p.PopupText.text = $"<b>{f.Popup}</b>";
                    var c = f.PopupColor; c.a = age < 1.4f ? 1f : 1f - (age - 1.4f) / 0.8f;
                    p.PopupText.color = c;
                    p.PopupText.transform.localScale = Vector3.one * (age < 0.15f ? 1.4f - age * 2.6f : 1f);
                }
            }
        }

        // where things go on screen

        private struct Spot { public Vector2 strike, top; public float width; }

        private static bool Located(Battle.Fighter f) => ScreenOf(f, f.Controller.Highway?._strikelineContainer?.position, out _);

        private static Spot Layout(Battle.Fighter f, int i, int count)
        {
            i = f.Slot; count = f.Slots;
            var size = _rootRect.rect.size;
            var spot = new Spot
            {
                strike = new Vector2((i + 0.5f) / count * size.x - size.x / 2, -size.y * 0.25f),
                top = new Vector2((i + 0.5f) / count * size.x - size.x / 2, size.y / 2 - 150),
                width = size.x / count - 60,
            };
            try
            {
                var hw = f.Controller.Highway;
                if (hw == null) return spot;
                if (!ScreenOf(f, hw._strikelineContainer != null ? hw._strikelineContainer.position : hw.transform.position, out var strike)) return spot;
                spot.strike = strike;
                // Width from the outer frets, top from the highway picture's top edge.
                spot.width = size.x / count * 0.6f;
                if (LanePoint(f, f.Drums ? 1 : 0, out var l) && LanePoint(f, 4, out var r)) spot.width = Mathf.Max(spot.width, Mathf.Abs(r.x - l.x) * 1.1f);
                float topY = ImageTop(f, out var t) ? t : size.y / 2;
                // The far end of the highway sits a bit under halfway up the picture.
                spot.top = new Vector2(strike.x, Mathf.Lerp(strike.y, topY, 0.47f));
            }
            catch { }
            return spot;
        }


        private static bool LanePoint(Battle.Fighter f, int lane, out Vector2 pt)
        {
            pt = default;
            try
            {
                var fa = f.Controller.Highway?._FretArray_k__BackingField;
                if (fa == null) return false;
                var frets = (fa._leftyFlip ? fa._leftyFrets : fa._rightyFrets).Frets;
                if (frets == null || lane < 0 || lane >= frets.Length || frets[lane] == null) return false;
                return ScreenOf(f, frets[lane].transform.position, out pt);
            }
            catch { return false; }
        }

        private static readonly Dictionary<IntPtr, RebirthClient.Common.Rendering.CameraTargetTexture> _targets = new();

        private static RebirthClient.Common.Rendering.CameraTargetTexture TargetFor(Camera cam)
        {
            if (_targets.TryGetValue(cam.Pointer, out var known) && known != null) return known;
            var found = FindTarget(cam);
            _targets[cam.Pointer] = found;
            return found;
        }

        private static RebirthClient.Common.Rendering.CameraTargetTexture FindTarget(Camera cam)
        {
            var gm = GameScene.Gameplay;
            var main = gm?._playerTrackImage;
            if (main != null && cam.targetTexture != null && main._renderTexture != null && main._renderTexture.Pointer == cam.targetTexture.Pointer) return main;
            foreach (var t in UnityEngine.Object.FindObjectsOfType<RebirthClient.Common.Rendering.CameraTargetTexture>())
                if (t != null && t._renderTexture != null && cam.targetTexture != null && t._renderTexture.Pointer == cam.targetTexture.Pointer) return t;
            return main;
        }

        // World position on a highway -> position on our overlay.
        private static bool ScreenOf(Battle.Fighter f, Vector3? world, out Vector2 local)
        {
            local = default;
            if (world == null || _rootRect == null) return false;
            var cam = f.Controller.Highway?._Camera_k__BackingField?._Camera_k__BackingField;
            if (cam == null) return false;
            var v = cam.WorldToViewportPoint(world.Value);
            if (v.z < 0) return false;
            Vector2 screen;
            float screenLeft = 0, screenRight = Screen.width;
            if (cam.targetTexture == null) screen = new Vector2(v.x * Screen.width, v.y * Screen.height);
            else
            {
                var target = TargetFor(cam);
                var img = target?._image;
                if (img == null) return false;
                img.rectTransform.GetWorldCorners(_corners);
                var canvas = img.canvas;
                Camera ccam = canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay ? canvas.worldCamera : null;
                var bl = RectTransformUtility.WorldToScreenPoint(ccam, _corners[0]);
                var tr = RectTransformUtility.WorldToScreenPoint(ccam, _corners[2]);
                var uv = img.uvRect;
                float u = uv.width != 0 ? (v.x - uv.x) / uv.width : v.x, w = uv.height != 0 ? (v.y - uv.y) / uv.height : v.y;
                screen = new Vector2(Mathf.Lerp(bl.x, tr.x, u), Mathf.Lerp(bl.y, tr.y, w));
                screenLeft = bl.x; screenRight = tr.x;
            }
            // Each highway is drawn as if centred, then shifted into its slot when rendered:
            // move the point by the same amount (slot centre minus screen centre).
            float slotW = (screenRight - screenLeft) / f.Slots;
            screen.x += screenLeft + slotW * (f.Slot + 0.5f) - (screenLeft + screenRight) / 2f;
            return RectTransformUtility.ScreenPointToLocalPointInRectangle(_rootRect, screen, null, out local);
        }

        private static bool ImageTop(Battle.Fighter f, out float y)
        {
            y = 0;
            var cam = f.Controller.Highway?._Camera_k__BackingField?._Camera_k__BackingField;
            if (cam == null) return false;
            float sy;
            if (cam.targetTexture == null) sy = Screen.height;
            else
            {
                var img = TargetFor(cam)?._image;
                if (img == null) return false;
                img.rectTransform.GetWorldCorners(_corners);
                var canvas = img.canvas;
                Camera ccam = canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay ? canvas.worldCamera : null;
                sy = RectTransformUtility.WorldToScreenPoint(ccam, _corners[1]).y;
            }
            if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(_rootRect, new Vector2(Screen.width / 2f, Mathf.Min(sy, Screen.height)), null, out var local)) return false;
            y = local.y;
            return true;
        }

        private static void Place(RectTransform rt, Vector2 pos, float width)
        {
            rt.anchoredPosition = pos;
            rt.sizeDelta = new Vector2(width, rt.sizeDelta.y);
        }

        // building the UI

        private static TMPro.TextMeshProUGUI Text(Transform parent, string name, float size, Vector2 anchorMin, Vector2 anchorMax, Vector2 offMin, Vector2 offMax, TMPro.TextAlignmentOptions align)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var t = go.AddComponent<TMPro.TextMeshProUGUI>();
            t.font = _font; t.fontSize = size; t.color = Color.white; t.alignment = align; t.raycastTarget = false; t.richText = true;
            t.enableWordWrapping = false;
            t.outlineWidth = 0.2f; t.outlineColor = new Color32(0, 0, 0, 255);
            var rt = t.rectTransform;
            rt.anchorMin = anchorMin; rt.anchorMax = anchorMax; rt.offsetMin = offMin; rt.offsetMax = offMax;
            return t;
        }

        private static RectTransform Box(Transform parent, string name, float height, float alpha, Vector2 pivot)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var img = go.AddComponent<UnityEngine.UI.Image>();
            img.color = new Color(0, 0, 0, alpha); img.raycastTarget = false;
            var rt = img.rectTransform;
            rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = pivot;
            rt.sizeDelta = new Vector2(400, height);
            return rt;
        }

        private static UnityEngine.UI.Image Bar(Transform parent, Vector2 offMin, Vector2 offMax, out GameObject barGo)
        {
            barGo = new GameObject("Bar");
            barGo.transform.SetParent(parent, false);
            var bg = barGo.AddComponent<UnityEngine.UI.Image>();
            bg.color = new Color(0.12f, 0.12f, 0.12f, 0.95f); bg.raycastTarget = false;
            var brt = bg.rectTransform;
            brt.anchorMin = new Vector2(0, 0); brt.anchorMax = new Vector2(1, 0); brt.offsetMin = offMin; brt.offsetMax = offMax;
            var fill = new GameObject("Fill");
            fill.transform.SetParent(barGo.transform, false);
            var f = fill.AddComponent<UnityEngine.UI.Image>();
            f.raycastTarget = false;
            var frt = f.rectTransform;
            frt.anchorMin = Vector2.zero; frt.anchorMax = new Vector2(0.6f, 1); frt.offsetMin = Vector2.zero; frt.offsetMax = Vector2.zero;
            return f;
        }

        private static bool Ensure(int count)
        {
            if (_root != null && _panels.Count == count) return true;
            if (_root != null) Stop();
            if (_font == null)
                foreach (var t in UnityEngine.Object.FindObjectsOfType<TMPro.TextMeshProUGUI>())
                    if (t != null && t.font != null) { _font = t.font; break; }
            if (_font == null) return false;

            _root = new GameObject("STE Battle HUD");
            var canvas = _root.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 29000;
            var scaler = _root.AddComponent<UnityEngine.UI.CanvasScaler>();
            scaler.uiScaleMode = UnityEngine.UI.CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920, 1080);
            scaler.matchWidthOrHeight = 1f;
            _rootRect = _root.GetComponent<RectTransform>();

            for (int i = 0; i < count; i++)
            {
                var p = new Panel();
                // header: name + health + held attacks
                p.Header = Box(_root.transform, "Header" + i, 104, 0.65f, new Vector2(0.5f, 0f));
                p.Name = Text(p.Header, "Name", 30, new Vector2(0, 1), new Vector2(1, 1), new Vector2(12, -38), new Vector2(-12, -2), TMPro.TextAlignmentOptions.Left);
                p.Fill = Bar(p.Header, new Vector2(12, 42), new Vector2(-12, 64), out _);
                p.Held = Text(p.Header, "Held", 22, new Vector2(0, 0), new Vector2(1, 0), new Vector2(12, 6), new Vector2(-12, 38), TMPro.TextAlignmentOptions.Left);

                // fire prompt under the frets
                p.Prompt = Box(_root.transform, "Prompt" + i, 78, 0.7f, new Vector2(0.5f, 1f));
                p.PromptText = Text(p.Prompt, "Text", 32, Vector2.zero, Vector2.one, new Vector2(8, 4), new Vector2(-8, -4), TMPro.TextAlignmentOptions.Center);
                p.Prompt.gameObject.SetActive(false);

                // warning in the middle of the highway
                p.Warning = Box(_root.transform, "Warning" + i, 120, 0.55f, new Vector2(0.5f, 0.5f));
                p.WarnText = Text(p.Warning, "Text", 46, new Vector2(0, 0), new Vector2(1, 1), new Vector2(8, 26), new Vector2(-8, -4), TMPro.TextAlignmentOptions.Center);
                p.WarnFill = Bar(p.Warning, new Vector2(30, 8), new Vector2(-30, 22), out p.WarnBar);
                p.Warning.gameObject.SetActive(false);

                // broken fret marker
                p.Lane = Box(_root.transform, "Lane" + i, 150, 0f, new Vector2(0.5f, 0f));
                p.LaneX = Text(p.Lane, "X", 120, new Vector2(0, 0.3f), new Vector2(1, 1), Vector2.zero, Vector2.zero, TMPro.TextAlignmentOptions.Center);
                p.LaneX.text = "<b>X</b>";
                p.LaneTaps = Text(p.Lane, "Taps", 30, new Vector2(0, 0), new Vector2(1, 0.3f), Vector2.zero, Vector2.zero, TMPro.TextAlignmentOptions.Center);
                p.Lane.gameObject.SetActive(false);

                // pop-up
                p.Popup = Box(_root.transform, "Popup" + i, 70, 0f, new Vector2(0.5f, 0.5f));
                p.PopupText = Text(p.Popup, "Text", 52, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero, TMPro.TextAlignmentOptions.Center);
                p.Popup.gameObject.SetActive(false);

                _panels.Add(p);
            }

            _banner = Text(_root.transform, "Banner", 110, new Vector2(0, 0.5f), new Vector2(1, 0.5f), new Vector2(0, -20), new Vector2(0, 130), TMPro.TextAlignmentOptions.Center);
            _banner.fontStyle = TMPro.FontStyles.Bold;
            _banner.color = new Color(1f, 0.85f, 0.25f);
            _banner.gameObject.SetActive(false);
            _event = Text(_root.transform, "Event", 34, new Vector2(0, 1), new Vector2(1, 1), new Vector2(0, -60), new Vector2(0, -10), TMPro.TextAlignmentOptions.Center);
            _event.gameObject.SetActive(false);
            return true;
        }
    }
}
