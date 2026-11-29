using RoR2;
using UnityEngine;

namespace VRMod
{
    /// <summary>
    /// 2.27.43 (user: menu hands are partly/fully hidden behind menus). The scene camera draws first and
    /// the UI camera draws the menus over everything. The menu hands get their own unused layer and a
    /// camera that copies the scene camera (same lighting path) but draws only that layer, after the UI
    /// camera, clearing depth only - so the hands are always in front of the menus.
    /// </summary>
    internal static class MenuHandsCamera
    {
        private static int layer = -1;
        private static Camera cam;
        private static Camera attachedTo;
        private static int lastWanted = -10;
        private static bool hooked;

        // Off whenever no menu hand asked for it this frame or the last one (no extra camera pass in play).
        private static void LateCheck()
        {
            if (cam) { bool on = Time.frameCount - lastWanted <= 1; if (cam.enabled != on) cam.enabled = on; }
        }

        // 2.27.44 (2.27.43 log: "Using unused layer 0" - every RoR2 layer has a name, so the fallback picked
        // the DEFAULT layer and the hands camera redrew the whole environment over the menus). Now: a layer
        // that neither the scene camera nor the UI camera draws, is not noDraw, and has no renderer on it.
        // None found -> -1: no hands camera, hands stay on the default layer (behind menus, but safe).
        internal static int Layer => layer;
        private static bool layerChosen;

        private static void ChooseLayer(Camera scene, Camera ui)
        {
            layerChosen = true;
            layer = -1;
            bool[] used = new bool[32];
            foreach (Renderer r in Object.FindObjectsOfType<Renderer>()) used[r.gameObject.layer] = true;
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            for (int i = 31; i >= 1; i--)
            {
                int bit = 1 << i;
                bool sceneDraws = (scene.cullingMask & bit) != 0, uiDraws = (ui.cullingMask & bit) != 0;
                sb.Append($" {i}:{LayerMask.LayerToName(i)}{(sceneDraws ? "S" : "")}{(uiDraws ? "U" : "")}{(used[i] ? "R" : "")}");
                if (layer < 0 && !sceneDraws && !uiDraws && !used[i] && i != LayerIndex.noDraw.intVal) layer = i;
            }
            VRMod.StaticLogger.LogInfo($"[VR menu hands] Layers (S=scene cam draws, U=UI cam draws, R=has renderers):{sb}");
            VRMod.StaticLogger.LogInfo(layer >= 0 ? $"[VR menu hands] Menu hands layer {layer} ('{LayerMask.LayerToName(layer)}')." : "[VR menu hands] No free layer - menu hands stay on the default layer (no hands camera).");
        }

        /// <summary>Layer for the menu hand objects: the free layer, or 0 when there is none / not chosen yet.</summary>
        internal static int HandLayer => layer >= 0 ? layer : 0;

        internal static void Ensure()
        {
            CameraRigController rig = Utils.localCameraRig;
            Camera scene = rig ? rig.sceneCam : null;
            Camera ui = rig ? rig.uiCam : null;
            if (!scene || !ui) return;
            lastWanted = Time.frameCount;
            if (!hooked) { hooked = true; RoR2Application.onLateUpdate += LateCheck; }
            if (!layerChosen) ChooseLayer(scene, ui);
            if (layer < 0) return;
            int bit = 1 << layer;
            if (cam && attachedTo == scene) { cam.depth = ui.depth + 1f; return; }
            if (cam) Object.Destroy(cam.gameObject);

            GameObject go = new GameObject("VRMod MenuHandsCamera");
            go.transform.SetParent(scene.transform, false);
            cam = go.AddComponent<Camera>();
            cam.CopyFrom(scene);
            go.transform.localPosition = Vector3.zero;
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;
            cam.cullingMask = bit;
            cam.clearFlags = CameraClearFlags.Depth;
            cam.depth = ui.depth + 1f;
            cam.stereoTargetEye = scene.stereoTargetEye;
            attachedTo = scene;
            VRMod.StaticLogger.LogInfo($"[VR menu hands] Hands camera added (scene depth {scene.depth}, UI depth {ui.depth}, hands depth {cam.depth}, path {cam.actualRenderingPath}).");
        }
    }
}
