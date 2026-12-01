using RoR2;
using UnityEngine;

namespace VRMod
{
    /// <summary>
    /// 1.1.3 (game update 2026-11-30): almost every survivor skill and equipment now aims with the new
    /// BaseState / EquipmentSlot.GetCameraAimRay(), which takes InputBankTest.GetAimRay and replaces its ray with
    /// the CAMERA ray (the headset in VR) - bypassing the mod's GetAimRay hooks that aim from the hands.
    /// For the local player these now return the mod's own GetAimRay (hand ray, muzzle at the hand),
    /// so every existing per-survivor aim / muzzle rule keeps working. The (string muzzle) overload is
    /// covered too: it would otherwise move the muzzle onto the hidden first-person model near the head.
    /// </summary>
    internal static class CameraAimRayFix
    {
        private static bool logged;

        internal static void Init()
        {
            On.EntityStates.BaseState.GetCameraAimRay += (orig, self) =>
            {
                if (!self.characterBody || !self.characterBody.IsLocalBody()) return orig(self);
                Log();
                return new InputBankTest.AimRayInfo(self.GetAimRay(), self.inputBank);
            };
            On.EntityStates.BaseState.GetCameraAimRay_string += (orig, self, muzzle) =>
            {
                if (!self.characterBody || !self.characterBody.IsLocalBody()) return orig(self, muzzle);
                return self.GetCameraAimRay();
            };
            On.RoR2.EquipmentSlot.GetCameraAimRay += (orig, self) =>
            {
                if (!self.characterBody || !self.characterBody.IsLocalBody()) return orig(self);
                return new InputBankTest.AimRayInfo(self.GetAimRay(), self.inputBank);
            };
        }

        private static void Log()
        {
            if (logged) return;
            logged = true;
            VRMod.StaticLogger.LogInfo("[VR aim] Skills use the game's new camera aim ray - redirected to the hand aim ray.");
        }
    }
}
