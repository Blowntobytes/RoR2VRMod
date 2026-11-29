using RoR2;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.XR;

namespace VRMod
{
    /// <summary>
    /// 2.27.62 (user): with the menu laser on a list that scrolls, the thumbstick of the hand holding the
    /// laser scrolls that list up/down. While it does, that stick's input is kept from the game, so the
    /// stick does not also move the menu selection.
    /// </summary>
    internal static class LaserStickScroll
    {
        private const float Deadzone = 0.25f;
        private const float ViewportsPerSecond = 1.5f; // at full stick
        private static ScrollRect[] candidates = new ScrollRect[0];
        private static float nextRefresh;
        private static ScrollRect lastLogged;

        /// <summary>Called from Controllers while the laser is active. True = the laser hand's stick is
        /// scrolling a list this frame; the caller then zeroes that stick for the game.</summary>
        internal static bool Tick()
        {
            HandController hand = MotionControls.GetHandBySide(GazeSelect.LaserLeft);
            if (!hand) return false;
            InputDevice dev = InputDevices.GetDeviceAtXRNode(GazeSelect.LaserLeft ? XRNode.LeftHand : XRNode.RightHand);
            if (!dev.isValid || !dev.TryGetFeatureValue(CommonUsages.primary2DAxis, out Vector2 stick)) return false;

            ScrollRect sr = UnderLaser(hand.uiRay);
            if (!sr) return false;
            if (Mathf.Abs(stick.y) < Deadzone) return true; // pointing at a list: the stick belongs to scrolling

            RectTransform vp = sr.viewport ? sr.viewport : sr.transform as RectTransform;
            float overflow = sr.content.rect.height - vp.rect.height;
            if (overflow <= 1f) return true;
            float amount = (Mathf.Abs(stick.y) - Deadzone) / (1f - Deadzone) * Mathf.Sign(stick.y);
            float step = amount * ViewportsPerSecond * vp.rect.height / overflow * Time.unscaledDeltaTime;
            sr.verticalNormalizedPosition = Mathf.Clamp01(sr.verticalNormalizedPosition + step);
            // Keep the game's scroll smoother on the same target (same as the edge scroll / drag).
            RoR2.UI.HGScrollRectHelper helper = sr.GetComponent<RoR2.UI.HGScrollRectHelper>();
            if (helper) { helper.idealVerticalNormalizedPosition = sr.verticalNormalizedPosition; helper.scrollbarVelocity = 0f; }
            if (sr != lastLogged) { lastLogged = sr; VRMod.StaticLogger.LogInfo($"[VR menu hands] Stick scrolling '{sr.name}'."); }
            return true;
        }

        /// <summary>The scrollable (vertical, overflowing) list whose viewport the laser hits; nearest wins.</summary>
        private static ScrollRect UnderLaser(Ray ray)
        {
            if (Time.unscaledTime >= nextRefresh)
            {
                nextRefresh = Time.unscaledTime + 0.5f;
                candidates = Object.FindObjectsOfType<ScrollRect>();
            }
            ScrollRect best = null;
            float bestD = float.MaxValue;
            foreach (ScrollRect sr in candidates)
            {
                if (!sr || !sr.isActiveAndEnabled || !sr.vertical || !sr.content) continue;
                RectTransform vp = sr.viewport ? sr.viewport : sr.transform as RectTransform;
                if (!vp || sr.content.rect.height - vp.rect.height <= 1f) continue;
                Plane pl = new Plane(vp.forward, vp.position);
                if (!pl.Raycast(ray, out float d) || d <= 0f || d >= bestD) continue;
                Vector3 lp = vp.InverseTransformPoint(ray.GetPoint(d));
                Rect r = vp.rect;
                if (lp.x < r.xMin || lp.x > r.xMax || lp.y < r.yMin || lp.y > r.yMax) continue;
                best = sr; bestD = d;
            }
            return best;
        }
    }
}
