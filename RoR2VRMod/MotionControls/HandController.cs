using RoR2;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.XR;

namespace VRMod
{
    public class HandController : MonoBehaviour
    {
        [SerializeField]
        private LineRenderer ray;

        [SerializeField]
        private Hand pointerHand;

        [SerializeField]
        internal HandHUD smallHud;

        [SerializeField]
        internal HandHUD watchHud;

        public Animator animator => currentHand.animator;

        public Ray aimRay
        {
            get
            {
                return new Ray(muzzle.position, muzzle.forward);
            }
        }

        public CharacterModel.RendererInfo[] rendererInfos => currentHand.rendererInfos;

        internal Ray uiRay
        {
            get
            {
                return new Ray(LaserOrigin, LaserDir);
            }
        }

        // 2.27.45 (user: the laser's pivot is too low and the angle slider didn't work): the menu laser
        // starts at the controller itself plus an offset, with its own rotation - tuned in
        // VRMod.HandTuning.cfg, section "Character - MenuHands" (MenuHands_AcolyteReaper_Laser*), re-read
        // live. Frame = the controller: X right, Y up, Z forward. The left hand mirrors the right.
        private Vector3 LaserOrigin => uiHand.transform.TransformPoint(MenuHands.LaserPos(xrNode == XRNode.LeftHand));
        private Vector3 LaserDir => uiHand.transform.rotation * (MenuHands.LaserRot(xrNode == XRNode.LeftHand) * Vector3.forward);

        public Transform muzzle => currentHand.currentMuzzle.transform;

        internal Hand currentHand { get; private set; }

        internal XRNode xrNode;

        internal HandController oppositeHand;

        internal bool hasAimableEquipment;

        internal bool hasAimableHeresySkill;

        internal bool stabilisePosition;

        private Hand uiHand;

        // menu-hands branch: Acolyte Reaper hand shown in menus (MenuHands.cs), child of uiHand.
        private Hand menuHand;
        private GameObject menuHandVisual;
        private Transform menuHandAdjust;
        private static Hand rightMenuHand;
        private Transform[] mirrorSrc, mirrorDst;
        private Transform mirrorSrcRoot;
        private static bool rightMenuVisualReady;
        private float nextMenuHandTry;
        private bool menuHandPlaceLogged;

        private bool _uiMode;

        private Vector3 lastPosition;

        private Quaternion lastRotation;

        // In UI mode the ray is never shown (menus are gamepad-driven, no laser pointer).
        // menu-hands branch: in menus the laser is back (dominant hand only), see GazeSelect.LaserActive.
        private bool rayActive => uiMode ? (GazeSelect.LaserActive && (xrNode == XRNode.LeftHand) == GazeSelect.LaserLeft) : (currentHand.useRay || hasAimableHeresySkill || (hasAimableEquipment && MotionControls.currentBody?.equipmentSlot?.stock > 0));

        internal bool uiMode
        {
            get { return _uiMode; }
            set
            {
                if (_uiMode == value) return;

                _uiMode = value;

                if (ModConfig.RuntimeHandsDebug.Value) VRMod.StaticLogger.LogInfo($"[VR hands] {(xrNode == XRNode.LeftHand ? "Left" : "Right")} hand UI mode = {_uiMode} ({Utils.UIModeReason()}).");

                if (_uiMode)
                {
                    // Menus are gamepad-driven now: hide the gameplay hand while in UI, and do NOT
                    // show the UI pointer hand or its ray (the pointer model is what kept spawning
                    // far away, and point-and-click is no longer used).
                    ray.gameObject.layer = LayerIndex.ui.intVal;
                    ray.sortingOrder = 999;
                    Utils.SetLayerRecursive(currentHand.gameObject, LayerIndex.noDraw.intVal);
                    // Menu hands: the Reaper hand when it is baked, otherwise the sphere/cylinder pointer.
                    // 2.27.37: no hands in menus while gaze selection is on.
                    uiHand.gameObject.SetActive(MenuHandsWanted);
                    menuHandPlaceLogged = false;
                    ray.gameObject.SetActive(false);
                }
                else
                {
                    ray.gameObject.layer = 0;
                    ray.sortingOrder = 0;
                    Utils.SetLayerRecursive(currentHand.gameObject, 0);
                    uiHand.gameObject.SetActive(false);
                    UpdateRayColor();
                }
            }
        }

        private List<GameObject> handPrefabs;

        private InputDevice inputDevice;

        /// <summary>
        /// Corrective rotation that reconciles the OpenXR grip pose (which the TrackedPoseDriver
        /// feeds this object) with the orientation the SteamVR-era hand models were authored for.
        /// Without it the hands/aim point ~90 degrees up. Applied in the tracked (parent) frame so
        /// it rotates the model and its muzzle together, keeping the aim ray aligned with the
        /// visible hand. Tunable via ModConfig.ControllerAngleOffset.
        /// </summary>
        internal static Quaternion PoseCorrection => Quaternion.Euler(ModConfig.ControllerAngleOffset.Value, 0f, 0f);

        private void Awake()
        {
            SetCurrentHand(pointerHand);

            uiHand = Object.Instantiate(pointerHand.gameObject).GetComponent<Hand>();
            uiHand.gameObject.SetLayerRecursive(LayerIndex.ui.intVal);
            uiHand.useRay = false;
            uiHand.gameObject.SetActive(false);

            ray.material.color = ModConfig.RayColor;

            lastPosition = Vector3.zero;
            lastRotation = Quaternion.identity;
        }

        private void OnEnable()
        {
            if (uiMode && MenuHandsWanted && uiHand && !uiHand.isActiveAndEnabled)
                uiHand.gameObject.SetActive(true);
        }

        private void OnDisable()
        {
            if (uiHand && uiHand.isActiveAndEnabled)
                uiHand.gameObject.SetActive(false);
        }

        private void Start()
        {
            Application.onBeforeRender += PlaceLaserBeforeRender;
            if (uiHand)
                uiHand.gameObject.name = string.Format("UI Hand ({0})", xrNode == XRNode.LeftHand ? "Left" : "Right");
        }

        private void OnDestroy()
        {
            if(uiHand)
                Destroy(uiHand.gameObject);
            // 2.27.42 (user: several sets of hands after returning to the main menu): the menu hand
            // objects outlive scene changes, so they must go with the controller that owns them.
            if (menuHandAdjust) Destroy(menuHandAdjust.gameObject);
            if (xrNode == XRNode.RightHand) { rightMenuHand = null; rightMenuVisualReady = false; }
            Application.onBeforeRender -= PlaceLaserBeforeRender;
        }

        private void Update()
        {
            // 2.27.39: pickers in a run count as menus for the menu hands (only when Hands in menus is on).
            uiMode = Utils.isUsingUI || (MenuHandsWanted && MenuPickerTracker.AnyOpen);

            // The camera's parent lives inside the VR rig, which is SCALED to the character. The
            // pose driver writes this hand's LOCAL transform every frame, so the hand must be placed
            // into that parent in local space (worldPositionStays=false). A world-preserving SetParent
            // multiplied a stale world offset by the rig's scale/rotation, which is what put the hands
            // far behind you / in the sky after a recenter or menu change.
            if (transform.parent != Camera.main.transform.parent)
                transform.SetParent(Camera.main.transform.parent, false);

            // HandControllers are spawned with no parent, so local == world here. Apply the same
            // pose correction as the gameplay hand so the UI pointer ray also points forward.
            uiHand.transform.position = transform.position;
            uiHand.transform.rotation = transform.rotation * PoseCorrection;

            if (uiMode) { PlaceLaserSource(); ModConfig.ReloadRuntimeHandConfig(); }
            if (uiMode && MenuHandsWanted) MenuHandsCamera.Ensure();

            if (uiMode && uiHand.gameObject.activeSelf != MenuHandsWanted) uiHand.gameObject.SetActive(MenuHandsWanted);
            bool showVisual = uiMode && MenuHandsWanted;
            if (showVisual) UpdateMenuHand();
            if (menuHandAdjust && menuHandAdjust.gameObject.activeSelf != (showVisual && menuHandVisual)) menuHandAdjust.gameObject.SetActive(showVisual && menuHandVisual);
        }

        // 2.27.42 (user: laser flickers/moves in menus): the laser was placed in Update, but the UI
        // camera only takes its final head pose right before rendering, so the beam lagged/jumped
        // against the menus. Re-place it (and redraw the beam) in Application.onBeforeRender too.
        private void PlaceLaserBeforeRender()
        {
            if (!this || !uiMode || !uiHand || !GazeSelect.LaserActive) return;
            inBeforeRender = true;
            try { PlaceLaserSource(); } finally { inBeforeRender = false; }
            if (ray && ray.gameObject.activeSelf)
            {
                ray.transform.position = LaserOrigin;
                ray.SetPosition(1, ray.transform.InverseTransformPoint(LaserOrigin + LaserDir * GazeSelect.LaserHitDistance));
            }
        }

        private void PlaceLaserSource()
        {
            // 2.27.41: the laser source (uiHand) lives in the UI camera's space, so it lines up with the
            // menus. Placed from the XR devices directly (hand relative to the head), not from the rig
            // transforms - in 2.27.40 the rig-based mapping put the hands ~3 m off in the main menu.
            {
                CameraRigController rig = Utils.localCameraRig;
                Camera uiCam = rig ? rig.uiCam : null;
                Camera sceneCam = rig ? rig.sceneCam : Camera.main;
                InputDevice head = InputDevices.GetDeviceAtXRNode(XRNode.CenterEye);
                InputDevice hand = InputDevices.GetDeviceAtXRNode(xrNode);
                if (uiCam && sceneCam && uiCam != sceneCam
                    && head.TryGetFeatureValue(CommonUsages.devicePosition, out Vector3 hp) && head.TryGetFeatureValue(CommonUsages.deviceRotation, out Quaternion hr)
                    && hand.TryGetFeatureValue(CommonUsages.devicePosition, out Vector3 cp) && hand.TryGetFeatureValue(CommonUsages.deviceRotation, out Quaternion cr))
                {
                    Transform uc = uiCam.transform;
                    Vector3 rel = Quaternion.Inverse(hr) * (cp - hp);
                    uiHand.transform.position = uc.position + uc.rotation * rel;
                    // 2.27.42: rotation from the same XR samples as the position (mixing the scene camera's
                    // render-time pose with the controller's Update-time pose made the beam swing). The
                    // controller angle offset = this transform's local rotation vs the raw device rotation,
                    // measured in Update when both are from the same sample.
                    if (!inBeforeRender) controllerLocalOffset = Quaternion.Inverse(cr) * transform.localRotation;
                    uiHand.transform.rotation = uc.rotation * (Quaternion.Inverse(hr) * cr * controllerLocalOffset * PoseCorrection);
                }
            }
        }

        private Quaternion controllerLocalOffset = Quaternion.identity;
        private bool inBeforeRender;

        private const float MenuHandSize = 0.57f, MenuHandTilt = 0f, MenuHandTurn = -36f, MenuHandRoll = 0f;

        // 2.27.60 (user): the menu hands must not spawn in while the game first loads.
        private static bool MenuHandsWanted => !ModConfig.GazeSelection.Value && RoR2Application.loadFinished && !IntroLoaded;
        // 2.27.62 (2.27.61 log): loading finishes PARTWAY through the intro, so the hands were built and shown
        // for the rest of it (then lost in the intro's camera swap = the half-second flash). No menu hands
        // while the intro scene is loaded.
        internal static bool IntroLoaded
        {
            get
            {
                UnityEngine.SceneManagement.Scene sc = UnityEngine.SceneManagement.SceneManager.GetSceneByName("intro");
                return sc.IsValid() && sc.isLoaded;
            }
        }

        private void UpdateMenuHand()
        {
            // 2.27.40 (user): only the RIGHT hand is baked; the left is an exact mirror of it.
            // 2.27.41: the hand mesh is drawn by the SCENE camera (default layer, real scene lighting - the
            // UI camera rendered it black), placed exactly where the gameplay hand would be (controller pose).
            bool isRight = xrNode == XRNode.RightHand;
            if (!menuHandVisual && Time.unscaledTime >= nextMenuHandTry)
            {
                nextMenuHandTry = Time.unscaledTime + 1f;
                GameObject visual = null;
                if (isRight)
                {
                    Hand built = menuHand ? menuHand : MenuHands.TryBuild(this);
                    if (built) { menuHand = built; rightMenuHand = built; visual = built.gameObject; }
                }
                else if (rightMenuHand && rightMenuVisualReady)
                {
                    visual = MenuHands.MirrorCopy(rightMenuHand);
                }
                if (visual)
                {
                    menuHandAdjust = new GameObject(isRight ? "VRMenuHand R" : "VRMenuHand L (mirror)").transform;
                    Object.DontDestroyOnLoad(menuHandAdjust.gameObject);
                    visual.transform.SetParent(menuHandAdjust, false);
                    visual.transform.localPosition = Vector3.zero;
                    visual.transform.localRotation = Quaternion.identity;
                    // 2.27.43 (user: hands must be in front of all menus): own layer, drawn by MenuHandsCamera after the UI camera.
                    Utils.SetLayerRecursive(menuHandAdjust.gameObject, MenuHandsCamera.HandLayer);
                    visual.SetActive(true);
                    foreach (Renderer r in visual.GetComponentsInChildren<Renderer>(true)) r.enabled = true;
                    menuHandVisual = visual;
                    if (isRight) rightMenuVisualReady = true;
                    // the sphere + cylinder stay hidden while a Reaper hand exists (laser source only)
                    foreach (Renderer r in uiHand.GetComponentsInChildren<Renderer>(true)) r.enabled = false;
                    VRMod.StaticLogger.LogInfo($"[VR menu hands] {(isRight ? "Right hand baked" : "Left hand = mirror of the right")} (scene layer).");
                }
            }

            if (menuHandAdjust)
            {
                // Exactly where the controller is (same pose as the gameplay hand).
                menuHandAdjust.position = transform.position;
                // 2.27.46 (user): size + rotation locked in from the user's tuning (size 0.57, turn -36); sliders removed.
                const float sc = MenuHandSize;
                Quaternion rot = Quaternion.Euler(MenuHandTilt, MenuHandTurn, MenuHandRoll);
                // Size + rotation options; the left mirrors them (X scale -1 = mirror across the controller's YZ plane).
                menuHandAdjust.rotation = transform.rotation * PoseCorrection * (isRight ? rot : new Quaternion(rot.x, -rot.y, -rot.z, rot.w));
                menuHandAdjust.localScale = new Vector3(isRight ? sc : -sc, sc, sc);
                if (!isRight && rightMenuHand && menuHandVisual)
                {
                    // 2.27.47 (user: mirrored hand twisted after death): the copy was only re-posed at its
                    // root; the right hand's parts keep being adjusted after the copy was taken. Copy the
                    // local pose (and mesh) of EVERY part from the right hand each frame. The parent's
                    // X scale -1 turns that into the exact mirror.
                    if (mirrorSrc == null || mirrorSrcRoot != rightMenuHand.transform)
                    {
                        mirrorSrcRoot = rightMenuHand.transform;
                        mirrorSrc = mirrorSrcRoot.GetComponentsInChildren<Transform>(true);
                        mirrorDst = menuHandVisual.GetComponentsInChildren<Transform>(true);
                        if (mirrorDst.Length != mirrorSrc.Length)
                            VRMod.StaticLogger.LogWarning($"[VR menu hands] Mirror copy has {mirrorDst.Length} parts, right hand {mirrorSrc.Length} - copying the matching ones.");
                    }
                    int n = Mathf.Min(mirrorSrc.Length, mirrorDst.Length);
                    for (int i = 0; i < n; i++)
                    {
                        Transform a = mirrorSrc[i], b = mirrorDst[i];
                        if (!a || !b) continue;
                        b.localPosition = a.localPosition;
                        b.localRotation = a.localRotation;
                        b.localScale = a.localScale;
                        if (b.gameObject.activeSelf != a.gameObject.activeSelf) b.gameObject.SetActive(a.gameObject.activeSelf);
                        MeshFilter fa = a.GetComponent<MeshFilter>(), fb = b.GetComponent<MeshFilter>();
                        if (fa && fb && fb.sharedMesh != fa.sharedMesh) fb.sharedMesh = fa.sharedMesh;
                    }
                }
            }

            // Diagnostic (once per menu entry): where the hand is relative to the camera that draws it.
            if (!menuHandPlaceLogged && Time.unscaledTime >= nextMenuHandTry)
            {
                menuHandPlaceLogged = true;
                CameraRigController rig = Utils.localCameraRig;
                Camera cam = rig ? rig.uiCam : null;
                Camera main = Camera.main;
                VRMod.StaticLogger.LogInfo($"[VR menu hands] {(xrNode == XRNode.LeftHand ? "Left" : "Right")} {(menuHandVisual ? "Reaper" : "pointer (sphere/cylinder)")} hand mesh at {(menuHandAdjust ? menuHandAdjust.position.ToString() + " active=" + menuHandAdjust.gameObject.activeInHierarchy : "none")}, laser source at {uiHand.transform.position}; " +
                    $"uiCam {(cam ? cam.transform.position.ToString() + " cullsUI=" + ((cam.cullingMask & LayerIndex.ui.mask.value) != 0) : "none")}; main cam {(main ? main.name + " " + main.transform.position + " cullsUI=" + ((main.cullingMask & LayerIndex.ui.mask.value) != 0) : "none")}.");
            }
        }

        private void LateUpdate()
        {
            if (!currentHand) return;

            bool active = rayActive;

            if (ray.gameObject.activeSelf != active)
                ray.gameObject.SetActive(active);

            if (ray.gameObject.activeSelf)
            {
                ray.transform.position = uiMode ? LaserOrigin : muzzle.position;
                ray.SetPosition(1, ray.transform.InverseTransformPoint(uiMode ? LaserOrigin + LaserDir * GazeSelect.LaserHitDistance : GetRayHitPosition()));
            }
        }

        /// <summary>
        /// Returns the muzzle transform at the specified index.
        /// </summary>
        /// <param name="index">The index of the muzzle.</param>
        /// <returns>The chosen muzzle's transform.</returns>
        public Transform GetMuzzleByIndex(uint index)
        {
            return currentHand.muzzles[index].transform;
        }

        internal void SetCurrentHand(string bodyName)
        {
            foreach (GameObject handPrefab in handPrefabs)
            {
                Hand hand = handPrefab.GetComponent<Hand>();

                if (!hand)
                    continue;

                if (hand.bodyName == bodyName)
                {
                    Hand newHand = Instantiate(handPrefab, transform).GetComponent<Hand>();
                    SetCurrentHand(newHand);

                    return;
                }
            }

            // 2.20.0 EXPERIMENTAL: no authored hand prefab for this body - try building one at
            // runtime from the character's own arm mesh. Fully additive: on any failure the old
            // behavior (default pointer + warning) is kept.
            if (ModConfig.RuntimeHands.Value)
            {
                Hand runtimeHand = RuntimeHands.TryBuildHand(this, bodyName);

                if (runtimeHand)
                {
                    SetCurrentHand(runtimeHand);
                    return;
                }

                // The model's meshes may simply not be loaded yet (skins apply async) - retry
                // for a few seconds before settling for the default pointer.
                RuntimeHands.ScheduleRetry(this, bodyName);
            }

            VRMod.StaticLogger.LogWarning($"Could not find hand with name \'{bodyName}\'. This character is likely not VR supported and some abilities might not work as intended. Using default pointer.");
        }

        internal void SetPrefabs(List<GameObject> prefabs)
        {
            if (prefabs == null)
                return;

            handPrefabs = prefabs;
        }

        private void SetCurrentHand(Hand hand)
        {
            if (currentHand)
                Destroy(currentHand.gameObject);

            currentHand = hand;
            currentHand.gameObject.SetActive(true);

            // Reorient the model within the tracked hand so it (and its muzzle) points forward
            // instead of ~90 degrees up under OpenXR.
            currentHand.transform.localRotation = PoseCorrection * currentHand.transform.localRotation;

            ray.gameObject.SetActive(rayActive);
        }

        private Vector3 GetRayHitPosition()
        {
            if (!currentHand)
                return Vector3.zero;

            Ray ray = uiMode ? uiRay : aimRay;

            LayerMask mask = uiMode ? LayerIndex.ui.mask : LayerIndex.ragdoll.mask;

            RaycastHit hitInfo;
            if (Physics.Raycast(ray, out hitInfo, 300, mask))
            {
                return hitInfo.point;
            }

            return ray.origin + (ray.direction * 300);
        }

        internal void UpdateRayColor()
        {
            ray.material.color = ModConfig.RayColor;
        }
    }
}
