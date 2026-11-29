using RoR2;
using RoR2.UI;
using UnityEngine;

namespace VRMod
{
    /// <summary>
    /// 2.27.60 (user): on the victory / death report, the menu-hands laser must click the arrows that
    /// page through the players' stats. Those arrows are the report's CarouselNavigationController
    /// left/right buttons; with Hands in menus the triggers' page-left/right is off (the trigger is the
    /// action button), so a trigger pull with the laser on an arrow pages directly, and that pull does
    /// not send the submit button (so it can never press Continue by accident).
    /// </summary>
    internal static class ReportArrows
    {
        private static bool prevHeld, consumedPress;
        private static GameEndReportPanelController report;
        private static float nextFind;

        /// <summary>Called from Controllers while the laser is active, before the submit button is
        /// written. True = this trigger pull belongs to an arrow; do not send submit.</summary>
        internal static bool HandleLaser()
        {
            bool held = GazeSelect.LaserTriggerHeld;
            bool down = held && !prevHeld;
            prevHeld = held;
            if (!held) { consumedPress = false; return false; }
            if (!down) return consumedPress;

            if (!report || !report.isActiveAndEnabled)
            {
                if (Time.unscaledTime < nextFind) return false;
                nextFind = Time.unscaledTime + 0.5f;
                report = Object.FindObjectOfType<GameEndReportPanelController>();
            }
            if (!report || !report.isActiveAndEnabled || !report.playerNavigationController) return false;

            HandController hand = MotionControls.GetHandBySide(GazeSelect.LaserLeft);
            if (!hand) return false;
            Ray ray = hand.uiRay;
            CarouselNavigationController nav = report.playerNavigationController;

            if (Hit(nav.leftButton, ray))
            {
                nav.NavigatePreviousPage();
                consumedPress = true;
                VRMod.StaticLogger.LogInfo("[VR report] Laser: previous player.");
            }
            else if (Hit(nav.rightButton, ray))
            {
                nav.NavigateNextPage();
                consumedPress = true;
                VRMod.StaticLogger.LogInfo("[VR report] Laser: next player.");
            }
            return consumedPress;
        }

        private static bool Hit(MPButton button, Ray ray)
        {
            if (!button || !button.isActiveAndEnabled) return false;
            RectTransform rt = button.transform as RectTransform;
            if (!rt) return false;
            Plane pl = new Plane(rt.forward, rt.position);
            if (!pl.Raycast(ray, out float d) || d <= 0f) return false;
            Vector3 lp = rt.InverseTransformPoint(ray.GetPoint(d));
            Rect r = rt.rect;
            // A little margin: the arrows are small targets for a laser.
            float px = r.width * 0.25f, py = r.height * 0.25f;
            return lp.x >= r.xMin - px && lp.x <= r.xMax + px && lp.y >= r.yMin - py && lp.y <= r.yMax + py;
        }
    }
}
