using RoR2;
using UnityEngine;

namespace VRMod
{
    /// <summary>
    /// Menu hands (menu-hands branch): in the main menu, lobby, pause menu and pickers the old
    /// mod showed a pointer hand (sphere + cylinder). This shows the Acolyte's REAPER-form hands
    /// instead, baked with the runtime-hand baker from a private copy of the Acolyte model that
    /// is kept far below the world on the no-draw layer (never the player's own body).
    /// Tuning: config section for <see cref="ConfigName"/> in VRMod.HandTuning.cfg, like any
    /// runtime-hand character.
    /// </summary>
    internal static class MenuHands
    {
        internal const string ConfigName = "MenuHands_AcolyteReaper";

        private static GameObject source;
        private static Transform hiddenForm;
        private static bool failed;
        private static float nextLog;
        private static int attempts;

        /// <summary>The Acolyte model copy in its Reaper form, created on first use. Null while
        /// the body catalog is not ready or the model could not be prepared.</summary>
        private static Transform Source()
        {
            if (source) return source.transform;
            if (failed) return null;

            GameObject bodyPrefab = BodyCatalog.FindBodyPrefab("AcolyteBody");
            if (!bodyPrefab) return null; // catalog not ready yet - try again later

            ModelLocator ml = bodyPrefab.GetComponent<ModelLocator>();
            AcolyteBodySwapController swap = bodyPrefab.GetComponent<AcolyteBodySwapController>();
            if (!ml || !ml.modelTransform || !swap || !swap.reaperModel || !swap.acolyteModel)
            {
                failed = true;
                VRMod.StaticLogger.LogWarning($"[VR menu hands] AcolyteBody prefab has no usable model / Reaper form (modelLocator={(bool)ml}, model={(ml && ml.modelTransform)}, swap={(bool)swap}) - menu hands stay hidden.");
                return null;
            }

            string reaperPath = PathFrom(ml.modelTransform, swap.reaperModel.transform);
            string acolytePath = PathFrom(ml.modelTransform, swap.acolyteModel.transform);
            if (reaperPath == null || acolytePath == null)
            {
                failed = true;
                VRMod.StaticLogger.LogWarning("[VR menu hands] Reaper / Acolyte form objects are not inside the model - menu hands stay hidden.");
                return null;
            }

            source = Object.Instantiate(ml.modelTransform.gameObject, new Vector3(0f, -5000f, 0f), Quaternion.identity);
            source.name = "VRMenuHandsSource (Acolyte Reaper)";
            Object.DontDestroyOnLoad(source);
            Utils.SetLayerRecursive(source, LayerIndex.noDraw.intVal);
            // 2.27.41 (2.27.40 log: AimAnimator NullReferenceException every frame from this copy, it has no body):
            foreach (AimAnimator aa in source.GetComponentsInChildren<AimAnimator>(true)) aa.enabled = false;

            Transform reaper = source.transform.Find(reaperPath);
            hiddenForm = source.transform.Find(acolytePath);
            if (reaper) reaper.gameObject.SetActive(true);
            if (hiddenForm) hiddenForm.gameObject.SetActive(false);

            // 2.27.36 (2.27.35 log: every Reaper renderer had sharedMesh NULL): ModelSkinController.Start
            // only applies the skin when the model belongs to a CharacterBody, which this copy does not.
            // 2.27.38: 2.27.36 called ApplySkin, which spins ApplySkinAsync on the main thread until its
            // Addressables loads finish - at startup they never did and the game froze. Run the same
            // coroutine normally instead (unload type 2, as Start uses for non-player models); TryBuild
            // keeps retrying until the meshes are in.
            ModelSkinController skins = source.GetComponent<ModelSkinController>();
            if (skins && skins.skins != null && skins.skins.Length > 0)
            {
                try
                {
                    skins.StartCoroutine(ApplyThenFix(skins, reaper));
                    VRMod.StaticLogger.LogInfo($"[VR menu hands] Loading default skin '{(skins.skins[0] ? skins.skins[0].name : "?")}' onto the model copy.");
                }
                catch (System.Exception e) { VRMod.StaticLogger.LogWarning("[VR menu hands] Starting the skin load on the model copy failed: " + e.Message); }
            }
            else VRMod.StaticLogger.LogWarning("[VR menu hands] The model copy has no skins - menu hands will use the pointer.");

            VRMod.StaticLogger.LogInfo($"[VR menu hands] Acolyte model copy created ('{ml.modelTransform.name}', Reaper form '{reaperPath}', hidden '{acolytePath}').");
            return source.transform;
        }

        private static System.Collections.IEnumerator ApplyThenFix(ModelSkinController skins, Transform reaper)
        {
            // Called by reflection: its unload-type enum lives in AsyncManagement.dll, which the build does not reference.
            System.Collections.IEnumerator apply = null;
            try
            {
                var mi = typeof(ModelSkinController).GetMethod("ApplySkinAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                var ps = mi != null ? mi.GetParameters() : null;
                if (ps != null && ps.Length == 2) apply = mi.Invoke(skins, new object[] { 0, System.Enum.ToObject(ps[1].ParameterType, 2) }) as System.Collections.IEnumerator;
            }
            catch (System.Exception e) { VRMod.StaticLogger.LogWarning("[VR menu hands] ApplySkinAsync call failed: " + e.Message); }
            if (apply == null) { VRMod.StaticLogger.LogWarning("[VR menu hands] ApplySkinAsync not available - menu hands will use the pointer."); yield break; }
            yield return apply;
            if (!source) yield break;
            if (reaper) reaper.gameObject.SetActive(true);
            if (hiddenForm) hiddenForm.gameObject.SetActive(false);
            Utils.SetLayerRecursive(source, LayerIndex.noDraw.intVal);
            VRMod.StaticLogger.LogInfo("[VR menu hands] Default skin loaded onto the model copy.");
        }

        /// <summary>2.27.40: visual-only copy of the baked right hand for the left controller (the
        /// caller mirrors it with a negative X scale). Behaviours are stripped, so nothing re-aligns it.</summary>
        internal static GameObject MirrorCopy(Hand right)
        {
            GameObject copy = Object.Instantiate(right.gameObject);
            copy.name = "VRMenuHand (left mirror)";
            foreach (MonoBehaviour mb in copy.GetComponentsInChildren<MonoBehaviour>(true)) Object.DestroyImmediate(mb);
            return copy;
        }

        // 2.27.45: menu laser offsets (HandTuning file; baked defaults otherwise). Right-hand values; left mirrors.
        private static BepInEx.Configuration.ConfigEntry<float> lpx, lpy, lpz, lrx, lry, lrz;
        private static void BindLaser()
        {
            if (lpx != null) return;
            const string n = " Frame = the controller (X right, Y up, Z forward); the left hand mirrors it. Live while playing.";
            lpx = ModConfig.BindRuntimeHand(ConfigName, "LaserPosX", 0f, "Menu laser start point, metres along X (right)." + n);
            lpy = ModConfig.BindRuntimeHand(ConfigName, "LaserPosY", 0f, "Menu laser start point, metres along Y (up)." + n);
            lpz = ModConfig.BindRuntimeHand(ConfigName, "LaserPosZ", 0f, "Menu laser start point, metres along Z (forward)." + n);
            lrx = ModConfig.BindRuntimeHand(ConfigName, "LaserRotX", 0f, "Menu laser rotation (degrees) around X: negative = aim higher." + n);
            lry = ModConfig.BindRuntimeHand(ConfigName, "LaserRotY", 0f, "Menu laser rotation (degrees) around Y: positive = aim further right." + n);
            lrz = ModConfig.BindRuntimeHand(ConfigName, "LaserRotZ", 0f, "Menu laser rotation (degrees) around Z (roll; only matters with an X/Y offset)." + n);
            ModConfig.FlushIfDirty();
        }
        internal static Vector3 LaserPos(bool left)
        {
            BindLaser();
            return new Vector3(left ? -lpx.Value : lpx.Value, lpy.Value, lpz.Value);
        }
        internal static Quaternion LaserRot(bool left)
        {
            BindLaser();
            Quaternion q = Quaternion.Euler(lrx.Value, lry.Value, lrz.Value);
            return left ? new Quaternion(q.x, -q.y, -q.z, q.w) : q;
        }

        private static string PathFrom(Transform root, Transform t)
        {
            if (t == root) return "";
            string path = t.name;
            for (Transform p = t.parent; p; p = p.parent)
            {
                if (p == root) return path;
                path = p.name + "/" + path;
            }
            return null;
        }

        /// <summary>Bakes one menu hand for this controller. Null while not ready (the caller
        /// retries; a skin may still be applying on the model copy).</summary>
        internal static Hand TryBuild(HandController controller)
        {
            Transform model = Source();
            if (!model) return null;
            if (attempts >= 60) return null;
            if (++attempts == 60) VRMod.StaticLogger.LogWarning("[VR menu hands] Reaper hand could not be baked after 60 tries - using the sphere/cylinder pointer.");

            Hand hand = RuntimeHands.TryBuildHand(controller, ConfigName, model, hiddenForm);
            if (!hand)
            {
                if (Time.unscaledTime >= nextLog)
                {
                    nextLog = Time.unscaledTime + 10f;
                    VRMod.StaticLogger.LogInfo("[VR menu hands] Reaper hand not baked yet - retrying.");
                }
                return null;
            }

            RuntimeHandAligner aligner = hand.GetComponentInChildren<RuntimeHandAligner>(true);
            if (aligner) aligner.menuHand = true;
            hand.useRay = false;
            VRMod.StaticLogger.LogInfo($"[VR menu hands] {(controller.xrNode == UnityEngine.XR.XRNode.LeftHand ? "Left" : "Right")} Reaper hand built ({hand.GetComponentsInChildren<MeshRenderer>(true).Length} renderer(s)).");
            return hand;
        }
    }
}
