using UnityEngine;

namespace VRMod
{
    /// <summary>
    /// 2.27.39 (menu-hands): pickers opened during a run (Command/Scrapper item picker, Drone Scrapper,
    /// death drone picker) do not count as UI for Utils.isUsingUI (no pause, no cursor), so the menu
    /// hands never appeared there. Each picker panel gets a marker; open = marker enabled.
    /// </summary>
    internal class MenuPickerTracker : MonoBehaviour
    {
        private static int open;
        internal static bool AnyOpen => open > 0;

        internal static void Init()
        {
            On.RoR2.UI.PickupPickerPanel.Awake += (orig, self) => { orig(self); Mark(self); };
            On.RoR2.DroneScrapperPickerPanel.Awake += (orig, self) => { orig(self); Mark(self); };
            On.RoR2.UI.RemoteOperationDronePickerPanel.Awake += (orig, self) => { orig(self); Mark(self); };
        }

        private static void Mark(Component c)
        {
            if (c && !c.GetComponent<MenuPickerTracker>()) c.gameObject.AddComponent<MenuPickerTracker>();
        }

        private void OnEnable() { open++; }
        private void OnDisable() { open = Mathf.Max(0, open - 1); }
    }
}
