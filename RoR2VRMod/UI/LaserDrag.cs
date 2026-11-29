using RoR2;
using UnityEngine;
using UnityEngine.UI;

namespace VRMod
{
    /// <summary>
    /// 2.27.43 (user): with Hands in menus, point the laser at a slider or a scroll bar, pull the trigger
    /// and move the hand while holding it - the slider / scroll bar follows the laser until release.
    /// </summary>
    internal static class LaserDrag
    {
        private static Slider slider;
        private static Scrollbar scrollbar;
        private static bool wasHeld;

        internal static bool Dragging => slider || scrollbar;

        internal static void Init()
        {
            RoR2Application.onUpdate += Tick;
        }

        private static void Tick()
        {
            bool held = GazeSelect.LaserActive && GazeSelect.LaserTriggerHeld;
            if (!held)
            {
                if (Dragging) VRMod.StaticLogger.LogInfo($"[VR menu hands] Released '{(slider ? slider.name : scrollbar.name)}'.");
                slider = null; scrollbar = null; wasHeld = false;
                return;
            }

            HandController hand = MotionControls.GetHandBySide(GazeSelect.LaserLeft);
            if (!hand) return;
            Ray ray = hand.uiRay;

            if (!wasHeld)
            {
                wasHeld = true;
                Pick(ray);
                if (Dragging) VRMod.StaticLogger.LogInfo($"[VR menu hands] Dragging '{(slider ? slider.name : scrollbar.name)}' with the laser.");
            }

            if (slider) DragSlider(ray);
            else if (scrollbar) DragScrollbar(ray);
        }

        /// <summary>Nearest active, interactable slider / scroll bar whose rectangle the laser hits.</summary>
        private static void Pick(Ray ray)
        {
            float best = float.MaxValue;
            foreach (Slider s in Object.FindObjectsOfType<Slider>())
            {
                if (!s.IsActive() || !s.IsInteractable()) continue;
                if (Hit(s.transform as RectTransform, ray, 0.15f, out _, out float d) && d < best) { best = d; slider = s; scrollbar = null; }
            }
            foreach (Scrollbar s in Object.FindObjectsOfType<Scrollbar>())
            {
                if (!s.IsActive() || !s.IsInteractable()) continue;
                if (Hit(s.transform as RectTransform, ray, 0.15f, out _, out float d) && d < best) { best = d; scrollbar = s; slider = null; }
            }
        }

        /// <summary>Laser hit on the rect's plane; local point in rect space. pad = extra margin (fraction of size).</summary>
        private static bool Hit(RectTransform rt, Ray ray, float pad, out Vector2 local, out float dist)
        {
            local = Vector2.zero; dist = 0f;
            if (!rt) return false;
            Plane pl = new Plane(rt.forward, rt.position);
            if (!pl.Raycast(ray, out dist) || dist <= 0f) return false;
            Vector3 lp = rt.InverseTransformPoint(ray.GetPoint(dist));
            local = lp;
            Rect r = rt.rect;
            float px = r.width * pad, py = r.height * pad;
            return lp.x >= r.xMin - px && lp.x <= r.xMax + px && lp.y >= r.yMin - py && lp.y <= r.yMax + py;
        }

        private static float Along(RectTransform rt, Vector2 local, bool vertical, bool reversed)
        {
            Rect r = rt.rect;
            float t = vertical ? Mathf.InverseLerp(r.yMin, r.yMax, local.y) : Mathf.InverseLerp(r.xMin, r.xMax, local.x);
            return reversed ? 1f - t : t;
        }

        private static void DragSlider(Ray ray)
        {
            // Move along the area the handle travels in (handle's parent), else the slider itself.
            RectTransform area = slider.handleRect && slider.handleRect.parent is RectTransform hp ? hp : slider.transform as RectTransform;
            Plane pl = new Plane(area.forward, area.position);
            if (!pl.Raycast(ray, out float d)) return;
            Vector2 local = area.InverseTransformPoint(ray.GetPoint(d));
            bool vertical = slider.direction == Slider.Direction.BottomToTop || slider.direction == Slider.Direction.TopToBottom;
            bool reversed = slider.direction == Slider.Direction.RightToLeft || slider.direction == Slider.Direction.TopToBottom;
            float t = Along(area, local, vertical, reversed);
            float v = Mathf.Lerp(slider.minValue, slider.maxValue, t);
            if (slider.wholeNumbers) v = Mathf.Round(v);
            if (!Mathf.Approximately(v, slider.value)) slider.value = v;
        }

        private static void DragScrollbar(Ray ray)
        {
            RectTransform area = scrollbar.handleRect && scrollbar.handleRect.parent is RectTransform hp ? hp : scrollbar.transform as RectTransform;
            Plane pl = new Plane(area.forward, area.position);
            if (!pl.Raycast(ray, out float d)) return;
            Vector2 local = area.InverseTransformPoint(ray.GetPoint(d));
            bool vertical = scrollbar.direction == Scrollbar.Direction.BottomToTop || scrollbar.direction == Scrollbar.Direction.TopToBottom;
            bool reversed = scrollbar.direction == Scrollbar.Direction.RightToLeft || scrollbar.direction == Scrollbar.Direction.TopToBottom;
            float t = Along(area, local, vertical, reversed);
            // The handle's centre follows the laser: map so the handle stays inside the track.
            float size = Mathf.Clamp01(scrollbar.size);
            float v = size >= 1f ? 0f : Mathf.Clamp01((t - size * 0.5f) / (1f - size));
            if (!Mathf.Approximately(v, scrollbar.value)) scrollbar.value = v;
            // 2.27.62 (user: dragging the scroll bar "freaks out"): the game's HGScrollRectHelper keeps
            // SmoothDamping the list toward its own target - move that target with the drag, as the edge
            // scroll does, so the two stop fighting.
            ScrollRect sr = scrollbar.GetComponentInParent<ScrollRect>();
            RoR2.UI.HGScrollRectHelper helper = sr ? sr.GetComponent<RoR2.UI.HGScrollRectHelper>() : null;
            if (helper && sr.vertical) { helper.idealVerticalNormalizedPosition = sr.verticalNormalizedPosition; helper.scrollbarVelocity = 0f; }
        }
    }
}
