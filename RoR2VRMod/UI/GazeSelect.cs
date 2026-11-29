using System.Collections.Generic;
using RoR2;
using RoR2.UI;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace VRMod
{
    /// <summary>
    /// "Gaze selection" (VR tab, off by default; 2.27.0, user request): look at a button and press A.
    ///
    /// While a menu is open (pause, main menu, settings, lobby...) or a picker is open in a run (item /
    /// Command / scrapper / drone pickers), the control in the middle of your view becomes the selected
    /// one, exactly as if the stick had moved the highlight there - so A (submit), the selection frame and
    /// the picker item hints all work unchanged. A white dot marks the centre of your view.
    ///
    /// 2.27.3: no dwell (user); the current selection is kept while the gaze stays on it (no flip-flop
    /// clicks); gaze-made selections never scroll a list (stick scrolling unchanged).
    /// 2.27.2 (user: "it tries to scroll when I look down or up"; "no floating text"):
    /// - Controls scrolled out of a list's visible area still have their rectangles in place, so looking
    ///   just above/below a list hit them, selecting them scrolled the list, which put another hidden one
    ///   under the gaze... Now a control only counts if the gaze point AND the control's centre lie inside
    ///   every mask (visible area) above it, and the gaze has to rest on it for DwellSeconds first.
    /// - Floating text: a panel just below the dot shows the name and description of what you look at
    ///   (picker items, anything with a game tooltip), and - while the scoreboard is open (hold Y) - of the
    ///   item and equipment icons in every player's row.
    /// Selection never touches the HUD during play; the scoreboard only gets the floating text.
    /// </summary>
    internal class GazeSelect : MonoBehaviour
    {
        private enum Kind : byte { Skip, Menu, Picker }


        private static readonly Dictionary<Selectable, Kind> kinds = new Dictionary<Selectable, Kind>();
        private static readonly Dictionary<MPButton, PickupIndex> pickerButtons = new Dictionary<MPButton, PickupIndex>();
        private static readonly List<TooltipProvider> scoreboardIcons = new List<TooltipProvider>();
        private static readonly Dictionary<MPButton, DroneIndex> droneButtons = new Dictionary<MPButton, DroneIndex>();
        private static readonly List<TooltipProvider> wristIcons = new List<TooltipProvider>();
        private static float wristRefresh;
        private static float scoreboardRefresh;
        private static readonly List<TooltipProvider> reportIcons = new List<TooltipProvider>();
        private static float reportRefresh, reportLookup;
        private static GameEndReportPanelController report;
        private static bool loggedReport;
        private static bool loggedFirst, loggedScoreboard, loggedWrist;
        private const float StickyMargin = 0.15f, MinChangeInterval = 0.12f;
        private static float lastChange = -10f;
        private static float focusDist = 1.5f; // 2.27.9: dot + text are drawn at the depth of what you look at
        private static int changes;
        private static float nextChangeReport;
        private static readonly List<string> changeLog = new List<string>();

        private static GameObject gazeSelected; // what gaze selected last (scrolling is suppressed while it stays selected)
        private GameObject dot;
        private GameObject textRoot;
        private TextMeshProUGUI text;
        private float nextCachePrune;

        // 2.27.13 diagnostic (user: gaze lands on the right control but flickers select/deselect): log who
        // else changes the selection while gaze selection is on, with the caller stack (first 60 per launch).
        private static bool settingByGaze;
        private static int foreignLogs;

        // menu-hands branch: the laser pointer reuses all of gaze selection's menu logic, with the
        // dominant hand's ray instead of the head ray, and the dominant trigger as well as A to click.
        // 2.27.60 (user): no menu hands / laser until the game has finished its first load.
        internal static bool LaserActive => !ModConfig.GazeSelection.Value && RoR2Application.loadFinished && !HandController.IntroLoaded && (Utils.isUsingUI || MenuPickerTracker.AnyOpen || VRKeyboard.IsOpen) && MotionControls.HandsReady; // 2.27.65: laser also on the VR keyboard
        internal static bool SelectOn => ModConfig.GazeSelection.Value || LaserActive;
        internal static Vector3 LaserHitPoint => lastRay.GetPoint(focusDist);
        internal static float LaserHitDistance => focusDist;

        // 2.27.67: what the laser points at (set each frame by the selection pass). The trigger only sends
        // submit when the laser is on the currently selected control - never to a stale selection.
        private static GameObject laserPointed;
        private static int laserPointedFrame = -10;
        internal static bool LaserOnSelection
        {
            get
            {
                if (!LaserActive || !laserPointed || Time.frameCount - laserPointedFrame > 2) return false;
                LocalUser u = LocalUserManager.GetFirstLocalUser();
                MPEventSystem es = u != null ? u.eventSystem : null;
                return es && es.currentSelectedGameObject == laserPointed;
            }
        }
        private static Ray PointerRay(Camera cam) => LaserActive ? MotionControls.GetHandBySide(LaserLeft).uiRay : new Ray(cam.transform.position, cam.transform.forward);

        // 2.27.42 (user): either hand can point. The laser starts on the RIGHT hand; pulling the other
        // hand's trigger moves the laser there (that pull only switches, it doesn't click). The trigger
        // of the hand holding the laser is the action button (sent as UISubmit = A, so every menu reacts
        // exactly as it does to A).
        internal static bool LaserLeft { get; private set; }
        internal static bool LaserTriggerHeld { get; private set; }
        private static bool prevTrigL, prevTrigR, swallowUntilRelease;
        private static int laserHandFrame = -1;
        internal static void UpdateLaserHand()
        {
            if (laserHandFrame == Time.frameCount) return;
            laserHandFrame = Time.frameCount;
            bool l = TriggerDown(UnityEngine.XR.XRNode.LeftHand), r = TriggerDown(UnityEngine.XR.XRNode.RightHand);
            if (!LaserActive) { prevTrigL = l; prevTrigR = r; LaserTriggerHeld = false; swallowUntilRelease = false; return; }
            if (l && !prevTrigL && !LaserLeft) { LaserLeft = true; swallowUntilRelease = true; VRMod.StaticLogger.LogInfo("[VR menu hands] Laser moved to the LEFT hand."); }
            else if (r && !prevTrigR && LaserLeft) { LaserLeft = false; swallowUntilRelease = true; VRMod.StaticLogger.LogInfo("[VR menu hands] Laser moved to the RIGHT hand."); }
            prevTrigL = l; prevTrigR = r;
            bool held = LaserLeft ? l : r;
            if (!held) swallowUntilRelease = false;
            LaserTriggerHeld = held && !swallowUntilRelease;
        }
        // 2.27.62 (2.27.61 log: a held trigger dropped a scroll-bar grab ~12 times in a row): press above
        // 60 %, release only below 35 %, so a trigger held near the threshold no longer flickers.
        private static bool trigLatchL, trigLatchR;
        private static bool TriggerDown(UnityEngine.XR.XRNode node)
        {
            UnityEngine.XR.InputDevice d = UnityEngine.XR.InputDevices.GetDeviceAtXRNode(node);
            float v = 0f;
            bool ok = d.isValid && d.TryGetFeatureValue(UnityEngine.XR.CommonUsages.trigger, out v);
            ref bool latch = ref (node == UnityEngine.XR.XRNode.LeftHand ? ref trigLatchL : ref trigLatchR);
            if (!ok) latch = false;
            else if (latch) { if (v < 0.35f) latch = false; }
            else if (v > 0.6f) latch = true;
            return latch;
        }
        private static bool ClickHeld()
        {
            UnityEngine.XR.InputDevice r = UnityEngine.XR.InputDevices.GetDeviceAtXRNode(UnityEngine.XR.XRNode.RightHand);
            bool a = r.isValid && r.TryGetFeatureValue(UnityEngine.XR.CommonUsages.primaryButton, out bool av) && av;
            if (!a && LaserActive) { UpdateLaserHand(); a = LaserTriggerHeld; }
            return a;
        }

        internal static void Init()
        {
            On.RoR2.UI.HGButton.OnPointerExit += (orig, self, ev) => { if (hovered && self.gameObject == hovered.gameObject && !gazeExiting) return; orig(self, ev); };
            On.RoR2.UI.RuleChoiceController.OnClick += (orig, self) => { lastRuleClickFrame = Time.frameCount; orig(self); };
            RoR2.RoR2Application.onUpdate += EdgeScroll;
            // 2.27.14 (2.27.13 log): the flicker was MPEventSystem.ValidateCurrentSelectedGameobject - every
            // frame with gamepad input it clears a selected MPButton whose navigation mode is None (settings
            // header tabs, some rows; the game switches those with bumpers, not by selecting them). Gaze
            // re-selected 0.12 s later -> select/deselect loop. Keep a selection that gaze made.
            On.RoR2.UI.MPEventSystem.ValidateCurrentSelectedGameobject += (orig, self) =>
            {
                GameObject cur = self.currentSelectedGameObject;
                if (SelectOn && cur && cur == gazeSelected)
                {
                    RoR2.UI.MPButton b = cur.GetComponent<RoR2.UI.MPButton>();
                    if (b && b.CanBeSelected()) { self.currentSelectedButton = b; return; }
                }
                orig(self);
            };
            On.RoR2.UI.PickupPickerPanel.SetPickupOptions += (orig, self, options) =>
            {
                orig(self, options);
                try
                {
                    if (options == null || self.buttonAllocator == null) return;
                    var buttons = self.buttonAllocator.elements;
                    for (int i = 0; i < buttons.Count && i < options.Length; i++)
                        if (buttons[i]) pickerButtons[buttons[i]] = options[i].pickup.pickupIndex;
                }
                catch (System.Exception e) { VRMod.StaticLogger.LogWarning("[VR gaze] picker map: " + e.Message); }
            };

            // 2.27.7: Drone Scrapper picker buttons -> drone (for the floating text).
            On.RoR2.DroneScrapperPickerPanel.SetPickupOptions += (orig, self, options) =>
            {
                orig(self, options);
                try
                {
                    if (options == null || self.buttonAllocator == null) return;
                    var buttons = self.buttonAllocator.elements;
                    for (int i = 0; i < buttons.Count && i < options.Length; i++)
                        if (buttons[i]) droneButtons[buttons[i]] = options[i].droneIndex;
                }
                catch (System.Exception e) { VRMod.StaticLogger.LogWarning("[VR gaze] drone scrapper map: " + e.Message); }
            };

            // 2.27.3 (user): looking at a list must never scroll it - the stick does that. Lists scroll to
            // the selected control (ScrollToSelection every frame, HGScrollRectHelper.ScrollToShowMe on
            // select). While the current selection is the one gaze made, both are skipped; as soon as the
            // stick moves the selection elsewhere, they work as before.
            On.RoR2.UI.ScrollToSelection.Update += (orig, self) => { if (!SuppressScroll) orig(self); };
            On.RoR2.UI.HGScrollRectHelper.ScrollToShowMe += (orig, self, button) => { if (!SuppressScroll) orig(self, button); };

            var go = new GameObject("VRMod GazeSelect");
            DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            go.AddComponent<GazeSelect>();
        }

        private void LateUpdate()
        {
            bool active = false;
            Camera cam = null;
            string title = null, body = null;
            try { active = Tick(out cam, out title, out body); }
            catch (System.Exception e) { VRMod.StaticLogger.LogWarning("[VR gaze] " + e.Message); }
            ShowDot(active, cam);
            ShowText(active ? title : null, active ? body : null, cam);

            if (Time.unscaledTime > nextCachePrune)
            {
                nextCachePrune = Time.unscaledTime + 10f;
                var deadS = new List<Selectable>();
                foreach (var k in kinds.Keys) if (!k) deadS.Add(k);
                foreach (var k in deadS) kinds.Remove(k);
                var deadB = new List<MPButton>();
                foreach (var k in pickerButtons.Keys) if (!k) deadB.Add(k);
                foreach (var k in deadB) pickerButtons.Remove(k);
            }
        }

        private bool Tick(out Camera cam, out string title, out string body)
        {
            cam = null; title = null; body = null;
            // 2.27.45 (user: dragging a slider selected something else): no selection changes while dragging.
            bool gazeOn = SelectOn && !LaserDrag.Dragging, hints = ModConfig.ItemHints.Value;
            if (!gazeOn) gazeSelected = null;
            if (!gazeOn && !hints) return false;
            CameraRigController rig = Utils.localCameraRig;
            if (!rig || !rig.uiCam) return false;
            cam = rig.uiCam;
            lastCam = cam;

            LocalUser user = LocalUserManager.GetFirstLocalUser();
            MPEventSystem es = user != null ? user.eventSystem : null;
            Ray ray = PointerRay(cam);
            if (gazeOn && VRKeyboard.IsOpen)
            {
                // 2.27.27: keep the A edge state current while typing - otherwise the A that presses DONE is
                // seen as a new press by the menu code the moment the keyboard closes, and clicks what gaze is on.
                UnityEngine.XR.InputDevice kr = UnityEngine.XR.InputDevices.GetDeviceAtXRNode(UnityEngine.XR.XRNode.RightHand);
                prevA = kr.isValid && kr.TryGetFeatureValue(UnityEngine.XR.CommonUsages.primaryButton, out bool ka) && ka;
                prevAForRay = prevA;
                RectTransform key = VRKeyboard.GazeAt(ray);
                if (key) PlaneDepth(key, ray);
                return true;
            }

            // Scoreboard (hold Y; pinned to the world while open, see SmoothHUD): floating text for every
            // player's item / equipment icons. 2.27.7: with Item hints on (or gaze selection).
            HUD hud = LocalHud(rig);
            if (hud && hud.scoreboardPanel && hud.scoreboardPanel.activeInHierarchy)
            {
                TooltipProvider tp = IconUnderGaze(scoreboardIcons, ref scoreboardRefresh, hud.scoreboardPanel.transform, ray);
                PlaneDepth(hud.scoreboardPanel.transform as RectTransform, ray);
                if (tp)
                {
                    title = Safe(() => tp.titleText); body = Safe(() => tp.bodyText);
                    if (!loggedScoreboard) { loggedScoreboard = true; VRMod.StaticLogger.LogInfo($"[VR gaze] Scoreboard: looking at '{title}'."); }
                }
                return true;
            }

            // 2.27.23 (user): the victory / death report's item icons (any player's page), with hints or gaze on.
            if (Time.unscaledTime > reportLookup) { reportLookup = Time.unscaledTime + 0.5f; report = Object.FindObjectOfType<GameEndReportPanelController>(); }
            if (report && report.isActiveAndEnabled)
            {
                TooltipProvider tp = IconUnderGaze(reportIcons, ref reportRefresh, report.transform, ray);
                if (tp)
                {
                    PlaneDepth(tp.transform as RectTransform, ray);
                    title = Safe(() => tp.titleText); body = Safe(() => tp.bodyText);
                    if (!loggedReport) { loggedReport = true; VRMod.StaticLogger.LogInfo($"[VR gaze] Run report: looking at '{title}'."); }
                    return true;
                }
            }

            // 2.27.7: items on the left wrist, with Item hints on, during play.
            if (hints && !Utils.isUsingUI && UIFixes.WristInventory && UIFixes.WristInventory.gameObject.activeInHierarchy)
            {
                TooltipProvider tp = IconUnderGaze(wristIcons, ref wristRefresh, UIFixes.WristInventory, ray);
                if (tp)
                {
                    PlaneDepth(tp.transform as RectTransform, ray);
                    title = Safe(() => tp.titleText); body = Safe(() => tp.bodyText);
                    if (!loggedWrist) { loggedWrist = true; VRMod.StaticLogger.LogInfo($"[VR gaze] Wrist: looking at '{title}'."); }
                    return true;
                }
            }

            if (!gazeOn) return false;

            if (!es) return false;
            bool inMenu = Utils.isUsingUI;

            Selectable best = null;
            float bestDist = float.MaxValue, bestArea = float.MaxValue;
            bool anyCandidate = false;

            ruleUnderGaze = null; ruleDist = float.MaxValue; lastRay = ray; ruleButtonUnderGaze = null;
            Selectable[] all = Selectable.allSelectablesArray;
            for (int i = 0; i < all.Length; i++)
            {
                Selectable s = all[i];
                if (!s || !s.isActiveAndEnabled || !s.IsInteractable()) continue;
                // 2.27.15 (2.27.14 log: 60x 'Edit Category' cleared by ValidateCurrentSelectedGameobject):
                // the game deselects an MPButton whose requiredTopLayer isn't on top (CanBeSelected false),
                // e.g. controls behind an open popout - don't gaze-select those.
                if (s is RoR2.UI.MPButton mpb && !mpb.CanBeSelected())
                {
                    // 2.27.21 (2.27.20 log: the difficulty 'Button' under 'Choice (Difficulty.Normal)' is rejected because
                    // the game says its layer isn't on top, so gaze can never select it): remember a rule button under
                    // the gaze so A can vote for it directly.
                    if (mpb.isActiveAndEnabled && mpb.transform.parent && mpb.transform.parent.GetComponent<RoR2.UI.RuleChoiceController>() is RoR2.UI.RuleChoiceController urc
                        && Hit(mpb.transform as RectTransform, ray, out float ud, out Vector3 up2) && InsideMasks(mpb.transform as RectTransform, up2) && ud < ruleDist)
                    { ruleUnderGaze = urc; ruleDist = ud; ruleButtonUnderGaze = mpb; }
                    continue;
                }
                if (s is Scrollbar) continue; // 2.27.19: the edge zone is for scrolling, not for selecting the bar
                Kind k = KindOf(s);
                if (k == Kind.Skip) continue;
                if (k == Kind.Menu && !inMenu) continue;
                anyCandidate = true;

                RectTransform rt = s.transform as RectTransform;
                if (!Hit(rt, ray, out float d, out Vector3 point)) continue;
                if (!InsideMasks(rt, point) || !InsideMasks(rt, rt.TransformPoint(rt.rect.center))) continue;
                Rect r = rt.rect;
                float area = r.width * r.height * rt.lossyScale.x * rt.lossyScale.y;
                if (d < bestDist - 0.01f || (Mathf.Abs(d - bestDist) <= 0.01f && area < bestArea))
                {
                    best = s; bestDist = d; bestArea = area;
                }
            }

            // The previous gaze selection stays while the gaze is still on it, so two neighbouring /
            // overlapping controls don't swap every frame (each swap plays the hover click). 2.27.4: only a
            // selection GAZE made is kept this way (2.27.3 also kept selections made by the game - e.g. a
            // big panel button - so nothing else could ever be gaze-selected), and a clearly smaller
            // control inside it (a button in a row) still takes over.
            // 2.27.5: the 2.27.4 log showed up to 589 selection changes in 10 s in the lobby (rule choices,
            // survivor / loadout icons): selecting changes the layout or neighbours overlap, so the gaze
            // point flipped between controls every frame - each flip is a hover click. Now the gaze
            // selection stays while the gaze point is within its rectangle grown by StickyMargin, unless the
            // new candidate is a control INSIDE it (a button in a row); and gaze changes the selection at most
            // once per MinChangeInterval (the first change after looking at something new is immediate).
            // 2.27.67 (user, Bindings tab: pointing at the scroll bar clicked an old highlighted row, and the
            // highlight stayed when pointing away): with the laser, a laser-made selection is cleared as soon as
            // the laser is on nothing selectable.
            if (LaserActive && !best && es.currentSelectedGameObject && es.currentSelectedGameObject == gazeSelected)
            {
                settingByGaze = true;
                try { es.SetSelectedGameObject(null); } finally { settingByGaze = false; }
                gazeSelected = null;
            }

            GameObject cur = es.currentSelectedGameObject;
            if (best && cur && cur != best.gameObject && cur == gazeSelected && !best.transform.IsChildOf(cur.transform))
            {
                Selectable curSel = cur.GetComponent<Selectable>();
                RectTransform crt = cur.transform as RectTransform;
                if (curSel && curSel.isActiveAndEnabled && curSel.IsInteractable() && HitWithMargin(crt, ray, StickyMargin))
                {
                    // 2.27.8: never hold on to a control that is much bigger than the one under the gaze.
                    // 2.27.5-2.27.7 did: in the Command picker the background ("BG", a selectable covering
                    // the whole panel) got selected once when looking between buttons and then kept the
                    // selection forever, because the gaze is always inside it - no item could be chosen.
                    Rect cr = crt.rect;
                    float curArea = cr.width * cr.height * crt.lossyScale.x * crt.lossyScale.y;
                    if (bestArea >= curArea * 0.5f) best = curSel;
                }
            }
            if (best && cur != best.gameObject && Time.unscaledTime - lastChange < MinChangeInterval) best = cur ? cur.GetComponent<Selectable>() : best;

            if (LaserActive) { laserPointed = best ? best.gameObject : null; laserPointedFrame = Time.frameCount; }

            if (best && es.currentSelectedGameObject != best.gameObject)
            {
                // 2.27.16: gazeSelected is set BEFORE selecting - HGButton.OnSelect (inside SetSelectedGameObject)
                // runs SettingsAddon's ScrollToShowMe, and SuppressScroll only knew the selection was gaze-made
                // after it returned, so every gaze selection near the edge scrolled the list.
                gazeSelected = best.gameObject;
                settingByGaze = true;
                try { es.SetSelectedGameObject(best.gameObject); } finally { settingByGaze = false; }
                lastChange = Time.unscaledTime;
                changes++;
                if (changeLog.Count < 6 && !changeLog.Contains(best.name)) changeLog.Add(best.name);
                if (!loggedFirst)
                {
                    loggedFirst = true;
                    VRMod.StaticLogger.LogInfo($"[VR gaze] Gaze selection active - first selection '{best.name}'.");
                }
            }

            // 2.27.22 (user: no amber box on difficulty): those buttons can't be selected, so show the game's
            // hover highlight on them with pointer enter / exit events, as a mouse hover does.
            RoR2.UI.MPButton hoverNow = ruleButtonUnderGaze && (!best || ruleDist <= DistOf(best, ray)) ? ruleButtonUnderGaze : null;
            if (hoverNow != hovered)
            {
                var ped = new UnityEngine.EventSystems.PointerEventData(es);
                if (hovered) { gazeExiting = true; try { UnityEngine.EventSystems.ExecuteEvents.Execute(hovered.gameObject, ped, UnityEngine.EventSystems.ExecuteEvents.pointerExitHandler); } finally { gazeExiting = false; } }
                if (hoverNow) UnityEngine.EventSystems.ExecuteEvents.Execute(hoverNow.gameObject, ped, UnityEngine.EventSystems.ExecuteEvents.pointerEnterHandler);
                hovered = hoverNow;
            }
            // 2.27.23 (user: amber box "fires briefly and disappears"): the input module sends its own pointer
            // exit (no real pointer is over it); keep the button's hover state on while gazed at.
            if (hovered) hovered.GetComponent<HGButton>()?.SetHovering();
            if (best) { TextFor(best, out title, out body); PlaneDepth(best.transform as RectTransform, ray); }
            LobbyADiagnostic(es, best);
            return anyCandidate;
        }

        private static HUD LocalHud(CameraRigController rig)
        {
            foreach (HUD h in HUD.readOnlyInstanceList)
                if (h && h.cameraRigController == rig) return h;
            return null;
        }

        private static TooltipProvider IconUnderGaze(List<TooltipProvider> cache, ref float refreshAt, Transform root, Ray ray)
        {
            if (Time.unscaledTime > refreshAt)
            {
                refreshAt = Time.unscaledTime + 0.3f;
                cache.Clear();
                foreach (ItemIcon icon in root.GetComponentsInChildren<ItemIcon>(false))
                    if (icon.tooltipProvider) cache.Add(icon.tooltipProvider);
                foreach (EquipmentIcon icon in root.GetComponentsInChildren<EquipmentIcon>(false))
                    if (icon.tooltipProvider) cache.Add(icon.tooltipProvider);
            }
            TooltipProvider best = null; float bestDist = float.MaxValue;
            foreach (TooltipProvider tp in cache)
            {
                if (!tp || !tp.isActiveAndEnabled) continue;
                RectTransform rt = tp.transform as RectTransform;
                if (!Hit(rt, ray, out float d, out Vector3 point) || !InsideMasks(rt, point)) continue;
                if (d < bestDist) { best = tp; bestDist = d; }
            }
            return best;
        }

        private static RoR2.UI.CarouselController Carousel(GameObject go)
        {
            Transform t = go.transform;
            for (int i = 0; i < 3 && t; i++, t = t.parent)
            {
                RoR2.UI.CarouselController c = t.GetComponent<RoR2.UI.CarouselController>();
                if (c) return c;
            }
            return null;
        }

        private static void PlaneDepth(RectTransform rt, Ray ray)
        {
            if (!rt) return;
            Plane p = new Plane(rt.forward, rt.position);
            if (p.Raycast(ray, out float d) && d > 0f) focusDist = Mathf.Clamp(d, 0.25f, 30f);
        }

        // 2.27.9 diagnostic (user: in the lobby A does not click what gaze selected, only the triggers work):
        // for 2 minutes after entering the lobby, log what is selected each time A is pressed there.
        private static bool prevA, prevT;
        private static RoR2.UI.RuleChoiceController pendingRule;
        private static RoR2.UI.CarouselController pendingCar;
        private static int pendingCarIndex, pendingCarFrame;
        private static int pendingRuleFrame, lastRuleClickFrame = -10;
        private static int pendingAfter;
        private static GameObject pendingSel;
        private static float lobbyDiagUntil = -1f;
        private static int lobbyDiagCount;
        private static void LobbyADiagnostic(MPEventSystem es, Selectable underGaze)
        {
            // 2.27.12: all menus (user: header tabs and Host "Allow multiplayer pause" hard to click with gaze).
            if (lobbyDiagUntil < 0f) lobbyDiagUntil = Time.unscaledTime + 600f;
            bool a = ClickHeld();
            // 2.27.11 (2.27.10 log): lobby skill strips and rule choices have disableGamepadClick = true,
            // so the game ignores A (UISubmit) on them; vanilla only clicks them with the pointer (= the
            // triggers in VR). When gaze selected such a button, A clicks it like the pointer would.
            if (a && !prevA && ruleUnderGaze && ruleUnderGaze.choiceDef != null && (!underGaze || ruleDist <= DistOf(underGaze, lastRay)))
            {
                bool cv = ruleUnderGaze.canVote;
                ruleUnderGaze.canVote = true;
                try { ruleUnderGaze.OnClick(); } finally { ruleUnderGaze.canVote = cv; }
                VRMod.StaticLogger.LogInfo($"[VR gaze] A voted '{ruleUnderGaze.choiceDef.globalName}' (rule button the game won't let gaze select).");
            }
            else if (a && !prevA)
            {
                GameObject gsel = es ? es.currentSelectedGameObject : null;
                RoR2.UI.MPButton gmp = gsel && gsel == gazeSelected ? gsel.GetComponent<RoR2.UI.MPButton>() : null;
                // 2.27.15 (user): change a rule straight from its icon in the lobby summary grid (DLC,
                // artifacts, difficulty) without opening the category. Those icons are display-only
                // RuleChoiceControllers (A/InvokeClick did nothing in the 2.27.14 log); run the game's own
                // vote code (RuleChoiceController.OnClick) on them in cycle mode = next choice, like the
                // expanded panel's buttons do.
                // 2.27.16 (log: A on 'Button < Choice (Difficulty.Hard)' never reached RuleChoiceController.OnClick,
                // the trigger did): for a rule button inside a choice, vote via OnClick next frame if the game didn't.
                // 2.27.18: no "A voted" line ever appeared for difficulty - look for the choice controller on the
                // control itself or up to 2 parents (not the summary grid, handled below), and log what was found.
                RoR2.UI.RuleChoiceController prc = null;
                if (gsel && gsel == gazeSelected && !(gsel.transform.parent && gsel.transform.parent.name == "VoteResultGridContainer"))
                {
                    Transform tr = gsel.transform;
                    for (int i = 0; i < 3 && tr && !prc; i++, tr = tr.parent) prc = tr.GetComponent<RoR2.UI.RuleChoiceController>();
                    if (prc) { pendingRule = prc; pendingRuleFrame = Time.frameCount; }
                }
                // 2.27.19 (user: A no longer ticks check boxes): remember the check box value; if A hasn't changed
                // it 2 frames later, toggle it like the pointer click does.
                if (gsel && gsel == gazeSelected && Carousel(gsel) is RoR2.UI.CarouselController bc && bc.choices != null && bc.choices.Length == 2)
                { pendingCar = bc; pendingCarIndex = bc.selectionIndex; pendingCarFrame = Time.frameCount; }
                RoR2.UI.RuleChoiceController rc = gmp ? gsel.GetComponent<RoR2.UI.RuleChoiceController>() : null;
                if (rc && gsel.transform.parent && gsel.transform.parent.name == "VoteResultGridContainer" && rc.choiceDef != null)
                {
                    bool cv = rc.canVote, cy = rc.cycleThroughOptions;
                    rc.canVote = true; rc.cycleThroughOptions = true;
                    try { rc.OnClick(); } finally { rc.canVote = cv; rc.cycleThroughOptions = cy; }
                    VRMod.StaticLogger.LogInfo($"[VR gaze] A changed rule '{rc.choiceDef.ruleDef.globalName}' from its summary icon (was {rc.choiceDef.tooltipNameToken}).");
                }
                else if (gmp && gmp.disableGamepadClick && gmp.IsInteractable() && !RoR2.UI.MPButton.isIgnore && Carousel(gsel) is RoR2.UI.CarouselController car && car.choices != null && car.choices.Length > 2)
                {
                    // 2.27.17 (2.27.16 log: A on Host-menu rows LobbyVisibility / GameMode "clicked" but those rows
                    // have no click action - they are carousels the game changes with the stick). A = next value, wrapping.
                    int n = car.choices.Length;
                    car.MoveCarousel(car.selectionIndex >= n - 1 ? -(n - 1) : 1);
                    VRMod.StaticLogger.LogInfo($"[VR gaze] A stepped '{gsel.name}' to choice {car.selectionIndex + 1}/{n}.");
                }
                else if (gmp && gmp.disableGamepadClick && gmp.IsInteractable() && !RoR2.UI.MPButton.isIgnore)
                {
                    VRMod.StaticLogger.LogInfo($"[VR gaze] A clicked '{gsel.name}' (game ignores A on it; gaze-selected).");
                    gmp.InvokeClick();
                }
            }
            if (pendingCar && Time.frameCount >= pendingCarFrame + 2)
            {
                if (pendingCar.selectionIndex == pendingCarIndex && pendingCar.choices != null && pendingCar.choices.Length == 2)
                {
                    pendingCar.BoolCarousel();
                    VRMod.StaticLogger.LogInfo($"[VR gaze] A toggled check box '{pendingCar.name}' to {pendingCar.selectionIndex} (the game's own click did not change it).");
                }
                pendingCar = null;
            }
            if (pendingRule && Time.frameCount >= pendingRuleFrame + 2)
            {
                if (lastRuleClickFrame < pendingRuleFrame)
                {
                    bool cv = pendingRule.canVote;
                    pendingRule.canVote = true; // OnClick returns at once when canVote is false
                    try { pendingRule.OnClick(); } finally { pendingRule.canVote = cv; }
                    VRMod.StaticLogger.LogInfo($"[VR gaze] A voted '{(pendingRule.choiceDef != null ? pendingRule.choiceDef.globalName : "?")}' (the game's own click did not; canVote was {cv}).");
                }
                pendingRule = null;
            }
            prevA = a;
        }

        private static bool Hit(RectTransform rt, Ray ray, out float d, out Vector3 point)
        {
            d = 0f; point = Vector3.zero;
            if (!rt) return false;
            Plane p = new Plane(rt.forward, rt.position);
            if (!p.Raycast(ray, out d) || d <= 0f) return false;
            point = ray.GetPoint(d);
            Vector3 local = rt.InverseTransformPoint(point);
            return rt.rect.Contains(new Vector2(local.x, local.y));
        }

        private static bool HitWithMargin(RectTransform rt, Ray ray, float margin)
        {
            if (!rt) return false;
            Plane p = new Plane(rt.forward, rt.position);
            if (!p.Raycast(ray, out float d) || d <= 0f) return false;
            Vector3 local = rt.InverseTransformPoint(ray.GetPoint(d));
            Rect r = rt.rect;
            float mx = r.width * margin, my = r.height * margin;
            return local.x >= r.xMin - mx && local.x <= r.xMax + mx && local.y >= r.yMin - my && local.y <= r.yMax + my;
        }

        /// <summary>True if the world point lies inside every enabled mask (RectMask2D / Mask) above rt.</summary>
        private static bool InsideMasks(RectTransform rt, Vector3 worldPoint)
        {
            for (Transform t = rt.parent; t; t = t.parent)
            {
                RectTransform m = t as RectTransform;
                if (!m) continue;
                RectMask2D rm = m.GetComponent<RectMask2D>();
                Mask mk = rm ? null : m.GetComponent<Mask>();
                if ((rm && rm.isActiveAndEnabled) || (mk && mk.isActiveAndEnabled))
                {
                    Vector3 local = m.InverseTransformPoint(worldPoint);
                    if (!m.rect.Contains(new Vector2(local.x, local.y))) return false;
                }
                Canvas c = t.GetComponent<Canvas>();
                if (c && c.isRootCanvas) break;
            }
            return true;
        }

        private static Kind KindOf(Selectable s)
        {
            if (kinds.TryGetValue(s, out Kind k)) return k;
            k = Kind.Skip;
            Canvas c = s.GetComponentInParent<Canvas>();
            Canvas root = c ? c.rootCanvas : null;
            if (root && root.renderMode == RenderMode.WorldSpace)
            {
                if (s.GetComponentInParent<PickupPickerPanel>() || s.GetComponentInParent<RemoteOperationDronePickerPanel>() || s.GetComponentInParent<DroneScrapperPickerPanel>()) k = Kind.Picker;
                else if (s.GetComponentInParent<HUD>()) k = Kind.Skip; // in-run HUD: never gaze-selected
                else k = Kind.Menu;
                kinds[s] = k; // only cache once the canvas is in world space (menus are moved there a frame late)
            }
            return k;
        }

        private static void TextFor(Selectable s, out string title, out string body)
        {
            title = null; body = null;
            MPButton b = s as MPButton;
            if (b && pickerButtons.TryGetValue(b, out PickupIndex pi))
            {
                PickupText(pi, out title, out body);
                if (!string.IsNullOrEmpty(title)) return;
            }
            if (b && droneButtons.TryGetValue(b, out DroneIndex di))
            {
                DroneDef dd = DroneCatalog.GetDroneDef(di);
                if (dd != null)
                {
                    title = Language.GetString(dd.nameToken);
                    string desc = !string.IsNullOrEmpty(dd.descriptionToken) && !Language.IsTokenInvalid(dd.descriptionToken) ? dd.descriptionToken : dd.pickupToken;
                    if (!string.IsNullOrEmpty(desc)) body = Language.GetString(desc);
                    if (!string.IsNullOrEmpty(title)) return;
                }
            }
            TooltipProvider tp = s.GetComponent<TooltipProvider>();
            if (!tp) tp = s.GetComponentInChildren<TooltipProvider>();
            if (tp && tp.tooltipIsAvailable) { title = Safe(() => tp.titleText); body = Safe(() => tp.bodyText); }
        }

        private static void PickupText(PickupIndex index, out string title, out string body)
        {
            title = null; body = null;
            PickupDef def = PickupCatalog.GetPickupDef(index);
            if (def == null) return;
            if (def.itemIndex != ItemIndex.None)
            {
                ItemDef item = ItemCatalog.GetItemDef(def.itemIndex);
                if (item != null)
                {
                    title = Language.GetString(item.nameToken);
                    body = Language.GetString(Language.IsTokenInvalid(item.descriptionToken) ? item.pickupToken : item.descriptionToken);
                }
            }
            else if (def.equipmentIndex != EquipmentIndex.None)
            {
                EquipmentDef eq = EquipmentCatalog.GetEquipmentDef(def.equipmentIndex);
                if (eq != null)
                {
                    title = Language.GetString(eq.nameToken);
                    body = Language.GetString(Language.IsTokenInvalid(eq.descriptionToken) ? eq.pickupToken : eq.descriptionToken);
                }
            }
            else if (!string.IsNullOrEmpty(def.nameToken)) title = Language.GetString(def.nameToken);
        }

        // 2.27.16 (user): with gaze selection a list only scrolls when the gaze is in its top or bottom
        // 15%, faster the closer to the edge (up to ~0.8 viewport heights per second).
        private static Camera lastCam;
        private const float EdgeZone = 0.15f, EdgeSpeed = 0.8f;
        private static RoR2.UI.RuleChoiceController ruleUnderGaze;
        private static RoR2.UI.MPButton ruleButtonUnderGaze, hovered;
        private static bool gazeExiting;
        internal static RoR2.UI.MPButton HoveredRuleButton => SelectOn && hovered && hovered.isActiveAndEnabled ? hovered : null;
        private static float ruleDist = float.MaxValue;
        private static Ray lastRay;
        private static float DistOf(Selectable s, Ray ray)
        {
            RectTransform rt = s ? s.transform as RectTransform : null;
            return rt && Hit(rt, ray, out float d, out Vector3 p) ? d : float.MaxValue;
        }

        // 2.27.21 diagnostic: edge scroll steps (every 0.5 s while scrolling): position when this step began vs.
        // where the previous step left it - shows if something moves the list back between frames.
        private static float lastEdgeLog, lastEdgeAfter = -1f;
        private static ScrollRect lastEdgeRect;

        private static bool prevAForRay;
        private static bool RightAJustPressed()
        {
            bool a = ClickHeld();
            bool down = a && !prevAForRay; prevAForRay = a;
            return down;
        }

        // 2.27.20 diagnostic (user: edge scroll "tries to scroll down but snaps back up"): log who else moves a
        // list's content while gaze edge scrolling is active (first 40 per launch).
        private static float edgeScrollingUntil;
        private static int scrollLogs;
        private static bool inEdgeScroll;

        private static float stickUntil;
        private static bool StickActive()
        {
            for (int h = 0; h < 2; h++)
            {
                UnityEngine.XR.InputDevice dv = UnityEngine.XR.InputDevices.GetDeviceAtXRNode(h == 0 ? UnityEngine.XR.XRNode.LeftHand : UnityEngine.XR.XRNode.RightHand);
                if (dv.isValid && dv.TryGetFeatureValue(UnityEngine.XR.CommonUsages.primary2DAxis, out Vector2 v) && v.magnitude > 0.5f) stickUntil = Time.unscaledTime + 1f;
            }
            return Time.unscaledTime < stickUntil;
        }

        private static void EdgeScroll()
        {
            if (LaserDrag.Dragging || !SelectOn || !gazeSelected || !gazeSelected.activeInHierarchy || !Utils.isUsingUI) return;
            UnityEngine.Camera cam = lastCam;
            if (!cam) return;
            ScrollRect sr = gazeSelected.GetComponentInParent<ScrollRect>();
            if (!sr || !sr.vertical || !sr.content) return;
            RectTransform vp = sr.viewport ? sr.viewport : sr.transform as RectTransform;
            Ray ray = PointerRay(cam);
            Plane pl = new Plane(vp.forward, vp.position);
            if (!pl.Raycast(ray, out float d)) return;
            Vector3 local = vp.InverseTransformPoint(ray.GetPoint(d));
            Rect r = vp.rect;
            if (local.x < r.xMin || local.x > r.xMax) return;
            float t = Mathf.InverseLerp(r.yMin, r.yMax, local.y); // 0 bottom .. 1 top
            float dir = 0f;
            if (t > 1f - EdgeZone && t <= 1f) dir = (t - (1f - EdgeZone)) / EdgeZone;
            else if (t < EdgeZone && t >= 0f) dir = -(EdgeZone - t) / EdgeZone;
            if (dir == 0f) return;
            float overflow = sr.content.rect.height - r.height;
            if (overflow <= 1f) return;
            float step = dir * EdgeSpeed * r.height / overflow * Time.unscaledDeltaTime;
            edgeScrollingUntil = Time.unscaledTime + 1f;
            inEdgeScroll = true;
            float beforeStep = sr.verticalNormalizedPosition;
            try
            {
                sr.verticalNormalizedPosition = Mathf.Clamp01(sr.verticalNormalizedPosition + step);
                // 2.27.22 (2.27.21 log: each frame the list went back ~0.02): with gamepad input the game's
                // HGScrollRectHelper.Update SmoothDamps the list toward its own idealVerticalNormalizedPosition.
                // Move that target along with the gaze scroll.
                RoR2.UI.HGScrollRectHelper helper = sr.GetComponent<RoR2.UI.HGScrollRectHelper>();
                if (helper) { helper.idealVerticalNormalizedPosition = sr.verticalNormalizedPosition; helper.scrollbarVelocity = 0f; }
            }
            finally { inEdgeScroll = false; }
            lastEdgeRect = sr; lastEdgeAfter = sr.verticalNormalizedPosition;
        }

        internal static bool SuppressScroll
        {
            get
            {
                // 2.27.19: with gaze selection on, only the gaze edge zones scroll a list. The game's
                // scroll-to-selection pulled the list back to the selected row while edge scrolling.
                return SelectOn;
#pragma warning disable CS0162
                if (!gazeSelected || !SelectOn) return false;
                LocalUser u = LocalUserManager.GetFirstLocalUser();
                return u != null && u.eventSystem && u.eventSystem.currentSelectedGameObject == gazeSelected;
            }
        }

        private static string Safe(System.Func<string> f) { try { return f(); } catch { return null; } }

        // ---- dot + floating text --------------------------------------------------------------

        private static Material OnTop(Material baseMat, string name)
        {
            if (!baseMat) return null;
            Material m = new Material(baseMat) { name = name };
            m.SetInt("unity_GUIZTestMode", (int)UnityEngine.Rendering.CompareFunction.Always);
            m.renderQueue = 5000;
            return m;
        }

        private void ShowDot(bool show, Camera cam)
        {
            if (!show || !cam)
            {
                if (dot && dot.activeSelf) dot.SetActive(false);
                return;
            }
            if (!dot || dot.transform.parent != cam.transform) BuildDot(cam);
            if (LaserActive)
            {
                // Laser: the dot sits where the laser meets the menu, facing the viewer.
                Vector3 hp = LaserHitPoint;
                dot.transform.position = hp;
                dot.transform.rotation = Quaternion.LookRotation(hp - cam.transform.position, cam.transform.up);
                float dd = Vector3.Distance(cam.transform.position, hp);
                dot.transform.localScale = Vector3.one * (0.001f * dd / 1.5f);
            }
            else
            {
                dot.transform.localPosition = new Vector3(0f, 0f, focusDist);
                dot.transform.localRotation = Quaternion.identity;
                dot.transform.localScale = Vector3.one * (0.001f * focusDist / 1.5f);
            }
            if (!dot.activeSelf) dot.SetActive(true);
        }

        private static GameObject NewCanvas(string name, Camera cam, Vector3 localPos, float scale)
        {
            var root = new GameObject(name);
            root.layer = LayerIndex.ui.intVal;
            root.transform.SetParent(cam.transform, false);
            root.transform.localPosition = localPos;
            root.transform.localRotation = Quaternion.identity;
            root.transform.localScale = Vector3.one * scale;
            Canvas canvas = root.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.worldCamera = cam;
            canvas.overrideSorting = true;
            canvas.sortingOrder = 32000;
            return root;
        }

        private void BuildDot(Camera cam)
        {
            if (dot) Destroy(dot);
            dot = NewCanvas("VRMod GazeDot", cam, new Vector3(0f, 0f, 1.5f), 0.001f);
            var img = new GameObject("Dot").AddComponent<Image>();
            img.gameObject.layer = LayerIndex.ui.intVal;
            img.transform.SetParent(dot.transform, false);
            img.raycastTarget = false;
            img.color = Color.white;
            img.sprite = DotSprite(); // 2.27.8: the built-in Knob sprite is not in this game's build (log error)
            img.rectTransform.sizeDelta = new Vector2(12f, 12f);
            Material m = OnTop(Canvas.GetDefaultCanvasMaterial(), "VR gaze dot (on top)");
            if (m) img.material = m;
        }

        private static Sprite dotSprite;
        private static Sprite DotSprite()
        {
            if (dotSprite) return dotSprite;
            const int n = 32;
            var tex = new Texture2D(n, n, TextureFormat.RGBA32, false) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            float r = n / 2f;
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    float d = Mathf.Sqrt((x + 0.5f - r) * (x + 0.5f - r) + (y + 0.5f - r) * (y + 0.5f - r));
                    tex.SetPixel(x, y, new Color(1f, 1f, 1f, Mathf.Clamp01(r - d)));
                }
            tex.Apply();
            dotSprite = Sprite.Create(tex, new Rect(0, 0, n, n), new Vector2(0.5f, 0.5f));
            return dotSprite;
        }

        private void ShowText(string title, string body, Camera cam)
        {
            if ((string.IsNullOrEmpty(title) && string.IsNullOrEmpty(body)) || !cam)
            {
                if (textRoot && textRoot.activeSelf) textRoot.SetActive(false);
                return;
            }
            if (!textRoot || textRoot.transform.parent != cam.transform) BuildText(cam);
            // Same depth as the dot (and the thing looked at), same apparent size at any depth.
            float k = focusDist / 1.4f;
            textRoot.transform.localPosition = new Vector3(0f, -0.16f * k, focusDist);
            textRoot.transform.localScale = Vector3.one * (0.0008f * k);
            string s = string.IsNullOrEmpty(title) ? "" : "<b><size=125%>" + title + "</size></b>";
            if (!string.IsNullOrEmpty(body)) s += (s.Length > 0 ? "\n" : "") + body;
            if (text.text != s) text.text = s;
            if (!textRoot.activeSelf) textRoot.SetActive(true);
        }

        private void BuildText(Camera cam)
        {
            if (textRoot) Destroy(textRoot);
            // 1.4 m ahead, a little below the dot; 0.56 m wide.
            textRoot = NewCanvas("VRMod GazeText", cam, new Vector3(0f, -0.16f, 1.4f), 0.0008f);
            RectTransform rootRt = textRoot.GetComponent<RectTransform>();
            float sz = ModConfig.GazeTextSize.Value / 34f; // panel scales with the font (860x380 at 34)
            rootRt.sizeDelta = new Vector2(860f * sz, 380f * sz);
            rootRt.pivot = new Vector2(0.5f, 1f);

            var bg = new GameObject("Background").AddComponent<Image>();
            bg.gameObject.layer = LayerIndex.ui.intVal;
            bg.transform.SetParent(textRoot.transform, false);
            bg.raycastTarget = false;
            bg.color = new Color(0f, 0f, 0f, ModConfig.GazeTextBackgroundOpacity.Value);
            RectTransform bgRt = bg.rectTransform;
            bgRt.anchorMin = Vector2.zero; bgRt.anchorMax = Vector2.one; bgRt.offsetMin = bgRt.offsetMax = Vector2.zero;
            Material bm = OnTop(Canvas.GetDefaultCanvasMaterial(), "VR gaze text bg (on top)");
            if (bm) bg.material = bm;

            text = new GameObject("Text").AddComponent<TextMeshProUGUI>();
            text.gameObject.layer = LayerIndex.ui.intVal;
            text.transform.SetParent(textRoot.transform, false);
            text.raycastTarget = false;
            text.fontSize = ModConfig.GazeTextSize.Value;
            text.enableWordWrapping = true;
            text.overflowMode = TextOverflowModes.Ellipsis;
            text.alignment = TextAlignmentOptions.TopLeft;
            text.color = new Color(0.95f, 0.92f, 0.85f, 1f);
            RectTransform tRt = text.rectTransform;
            tRt.anchorMin = Vector2.zero; tRt.anchorMax = Vector2.one;
            tRt.offsetMin = new Vector2(16f, 12f); tRt.offsetMax = new Vector2(-16f, -12f);
            try
            {
                Material tm = new Material(text.fontSharedMaterial) { name = "VR gaze text (on top)" };
                tm.SetInt("unity_GUIZTestMode", (int)UnityEngine.Rendering.CompareFunction.Always);
                tm.renderQueue = 5001;
                text.fontMaterial = tm;
            }
            catch { }
        }
    }
}

namespace VRMod
{
    internal static class HGButtonGazeExt
    {
        internal static void SetHovering(this RoR2.UI.HGButton b) { if (b) b.hovering = true; }
    }
}
