using BepInEx;
using System.Security;
using System.Security.Permissions;
using BepInEx.Logging;
using UnityEngine;
using System.Collections.Generic;
using UnityEngine.XR.Management;
using System;
using UnityEngine.XR;
using UnityEngine.XR.OpenXR;
using UnityEngine.XR.OpenXR.Features;

[module: UnverifiableCode]
[assembly: SecurityPermission(SecurityAction.RequestMinimum, SkipVerification = true)]
namespace VRMod
{
    [BepInPlugin("com.DrBibop.VRMod", "Resurrected VRMod", "1.1.3")]
    [BepInDependency("com.Moffein.BanditTweaks", BepInDependency.DependencyFlags.SoftDependency)]
    public class VRMod : BaseUnityPlugin
    {
        internal static ManualLogSource StaticLogger;

        internal static AssetBundle VRAssetBundle;

        private static XRManagerSettings activeManagerSettings;
        private static bool xrShutDown;

        private void Awake()
        {
            StaticLogger = Logger;

            VRAssetBundle = AssetBundle.LoadFromMemory(Properties.Resources.vrmodassets);

            ModConfig.Init();
            // 2.23.40: Enforcer holds the shield in the RIGHT hand and the shotgun in the LEFT, so his
            // triggers and grips are swapped left<->right: right trigger = secondary, left trigger =
            // primary, left grip = special, right grip = utility.
            Controllers.AddSkillBindingOverride("Enforcer2Body", RoR2.SkillSlot.Secondary, RoR2.SkillSlot.Primary, RoR2.SkillSlot.Special, RoR2.SkillSlot.Utility);
            ActionAddons.Init();
            VanillaContentCompat.Init(); // 2.23.48 - load content like vanilla so vanilla players can play with us
            DamageNumberBudget.Init(); // 2.27.0 - VR option: cap damage numbers per second
            SoundBudget.Init(); // 2.26.0 - VR option: limit duplicate sound starts
            ProjectileGhostBudget.Init(); // 2.28.0 - VR performance mode: max 150 player projectile visuals
            EffectBudget.Init(); // 2.25.0 - VR performance: stricter effect budget under heavy load
            ShieldDashDirection.Init(); // 2.26.51/52 - Enforcer shield dash follows the movement direction
            GazeSelect.Init(); // 2.27.0 - look at a menu/picker control and press A
            ExpOrbBudget.Init(); // 2.26.46 - VR performance mode: cap experience orb visuals (replaces 2.26.42 gold orb cap)
            EclipseLiteEffect.Init(); // 2.23.51 - no proc flash from Eclipse Lite (graphical issues in VR)
            Inputs.DroneFlight.Init(); // 2.23.49/50 - remote-op drone: right grip = up, left grip = down
            SettingsAddon.Init();
            UIFixes.Init();
            ChestHighlighter.Init();
            ItemHints.Init();
            MenuSubmitGuard.Init();
            LobbyNavigation.Init();
            CameraFixes.Init();
            PickerSelectionKeeper.Init(); // 2.26.27 - picker never left with nothing selected
            CutsceneFixes.Init();
            MappingMode.Init(); // 2.23.27 - form hand rebuild + debug freeze / infinite soul
            ItemDisplayHider.Init();
            MultiplayerMenuNavigation.Init();
            ModeMenuFixes.Init();
            SelectionFrame.Init();
            VRKeyboard.Init();
            FocusChecker.Init();
            UIFocusGuard.Init(); // 2.23.46 - clear a stale UI selection that blocks movement after the pause menu
            if (ModConfig.InitialMotionControlsValue)
            {
                RoR2.RoR2Application.isModded = true;
                MotionControls.Init();
                MotionControlledAbilities.Init();
                CameraAimRayFix.Init(); // 1.1.3: game update added GetCameraAimRay (skills aimed from the headset)
                RuntimeHands.Init();
                EntityStateAnimationParameter.Init();
            }

            RoR2.RoR2Application.onLoad += () =>
            {
                InitVR();
                RecenterController.Init();
                UIPointer.Init();
                MenuPickerTracker.Init();
                LaserDrag.Init();
                try { Haptics.HapticsManager.Init(); }
                catch (System.Exception ex) { UnityEngine.Debug.LogWarning("[VRMod] Haptics init failed (missing library?): " + ex.Message); }
                RoR2.RoR2Application.onNextUpdate += InitControllers;
            };
        }

        private void InitControllers()
        {
            Controllers.Init();
            ControllerGlyphs.Init();
        }

        private void InitVR()
        {
            var generalSettings = ScriptableObject.CreateInstance<XRGeneralSettings>();
            var managerSettings = ScriptableObject.CreateInstance<XRManagerSettings>();

            generalSettings.Manager = managerSettings;

            ((List<XRLoader>)managerSettings.activeLoaders).Clear();

            XRLoader xrLoader = ScriptableObject.CreateInstance<OpenXRLoader>();

            OpenXRSettings.Instance.renderMode = OpenXRSettings.RenderMode.MultiPass;

            SetupControllerProfiles();

            managerSettings.m_Loaders.Add(xrLoader);

            managerSettings.InitializeLoaderSync();

            if (managerSettings.activeLoader == null)
            {
                StaticLogger.LogError("Failed to initialize OpenXR Loader. Is the VR headset ready?");
                return;
            }

            // InitializeLoaderSync() already ran the loader's Initialize(); StartSubsystems() runs
            // Start(). Calling Initialize() again on a started loader returns false by design, which
            // previously produced a bogus "Failed to start OpenXR" error even though VR was running.
            managerSettings.StartSubsystems();
            activeManagerSettings = managerSettings;

            // The manager settings are created by hand, so Unity's XR Management never registers its
            // own quit handler for them. Without one the OpenXR session is still running while the
            // engine tears down, which hangs or crashes the process on exit. Stop and deinitialise
            // the loader ourselves as soon as the application starts quitting.
            Application.quitting += ShutdownXR;

            List<XRDisplaySubsystem> displaySubsystems = new List<XRDisplaySubsystem>();
            SubsystemManager.GetInstances(displaySubsystems);
            bool displayRunning = displaySubsystems.Exists(d => d.running);

            List<XRInputSubsystem> xrSubsystems = new List<XRInputSubsystem>();
            SubsystemManager.GetInstances(xrSubsystems);

            foreach (XRInputSubsystem xrSubsystem in xrSubsystems)
            {
                // Device (seated) origin unconditionally: it keeps the camera at eye level and makes
                // TryRecenter behave predictably. Floor origin is what dropped the view to the ground
                // and made recenter ineffective when the config had Seated Mode off.
                xrSubsystem.TrySetTrackingOriginMode(TrackingOriginModeFlags.Device);
            }

            if (!displayRunning)
            {
                // The display subsystem often finishes starting a frame or two later, so this is not
                // necessarily an error - VR usually comes up fine. Only worry if the headset stays black.
                StaticLogger.LogInfo("InitVR: XR display subsystem not running yet (it usually starts a moment later). If the headset stays black, check that the OpenXR runtime is active.");
            }

            StaticLogger.LogInfo($"InitVR: OpenXR display running={displayRunning}, {xrSubsystems.Count} XR input subsystem(s).");
            StaticLogger.LogInfo($"[VR config] SeatedMode(config)={ModConfig.SeatedMode.Value} -> forcing device origin + eye level; ControllerAngleOffset={ModConfig.ControllerAngleOffset.Value}; IntroCameraYaw={ModConfig.IntroCameraYaw.Value}; MotionControls={ModConfig.InitialMotionControlsValue}; FirstPerson={ModConfig.InitialFirstPersonValue}");
            global::VRMod.Inputs.VRInputDiagnostics.LogInteractionProfiles("after InitVR");
        }

        private static void ShutdownXR()
        {
            if (xrShutDown) return;
            xrShutDown = true;
            // Application.quitting fires after OnApplicationQuit, so by now the game has saved its
            // convars and user profiles and unloaded Steamworks. What remains is Unity's own scene
            // teardown, and with an OpenXR session attached that teardown is what hangs or crashes
            // the process (the BepInEx log always ends mid-line right after this point). So: stop
            // the XR session cleanly, flush the log, and end the process ourselves.
            try
            {
                if (activeManagerSettings != null && activeManagerSettings.activeLoader != null)
                {
                    StaticLogger.LogInfo("[VR shutdown] Stopping OpenXR subsystems.");
                    activeManagerSettings.StopSubsystems();
                    StaticLogger.LogInfo("[VR shutdown] Deinitialising the OpenXR loader.");
                    activeManagerSettings.DeinitializeLoader();
                    StaticLogger.LogInfo("[VR shutdown] OpenXR loader deinitialised.");
                }
            }
            catch (Exception e)
            {
                StaticLogger.LogWarning("[VR shutdown] " + e.Message);
            }
            finally
            {
                StaticLogger.LogInfo("[VR shutdown] Ending process.");
                FlushBepInExLog();
                try { System.Diagnostics.Process.GetCurrentProcess().Kill(); }
                catch (Exception e) { StaticLogger.LogWarning("[VR shutdown] Kill failed: " + e.Message); }
            }
        }

        private static void FlushBepInExLog()
        {
            try
            {
                foreach (ILogListener listener in BepInEx.Logging.Logger.Listeners)
                {
                    if (listener is DiskLogListener disk && disk.LogWriter != null)
                        disk.LogWriter.Flush();
                }
            }
            catch { }
        }

        private void SetupControllerProfiles()
        {
            StaticLogger.LogInfo("SetupControllerProfiles: Setting up OpenXR controller profiles...");
            try
            {
                var openXRSettings = OpenXRSettings.Instance;

                if (openXRSettings.features.Length > 0) 
                {
                    StaticLogger.LogInfo($"SetupControllerProfiles: Features already configured ({openXRSettings.features.Length} features)");
                    return;
                }

                // Try to create controller profiles
                var features = new List<OpenXRFeature>();

                Type[] profileTypes = {
                    typeof(UnityEngine.XR.OpenXR.Features.Interactions.OculusTouchControllerProfile),
                    typeof(UnityEngine.XR.OpenXR.Features.Interactions.MetaQuestTouchProControllerProfile),
                    typeof(UnityEngine.XR.OpenXR.Features.Interactions.ValveIndexControllerProfile),
                    typeof(UnityEngine.XR.OpenXR.Features.Interactions.HTCViveControllerProfile),
                    typeof(UnityEngine.XR.OpenXR.Features.Interactions.HPReverbG2ControllerProfile),
                    typeof(UnityEngine.XR.OpenXR.Features.Interactions.MicrosoftMotionControllerProfile),
                    typeof(UnityEngine.XR.OpenXR.Features.Interactions.KHRSimpleControllerProfile),
                    typeof(global::VRMod.Inputs.SteamFrameControllerProfile)
                };

                foreach (var profileType in profileTypes)
                {
                    try
                    {
                        var profile = (OpenXRFeature)ScriptableObject.CreateInstance(profileType);
                        profile.enabled = true;
                        if (profileType == typeof(global::VRMod.Inputs.SteamFrameControllerProfile))
                        {
                            // Features made at runtime have no extension list (the editor normally fills it),
                            // so request the Frame controller extension explicitly. Runtimes without it ignore it.
                            var extField = typeof(OpenXRFeature).GetField("openxrExtensionStrings",
                                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                            if (extField != null) extField.SetValue(profile, "XR_VALVE_frame_controller_interaction");
                            else StaticLogger.LogWarning("  SteamFrame profile: openxrExtensionStrings field not found");
                        }
                        features.Add(profile);
                        StaticLogger.LogInfo($"  Created profile: {profileType.Name}");
                    }
                    catch (Exception e)
                    {
                        StaticLogger.LogWarning($"  Failed to create {profileType.Name}: {e.Message}");
                    }
                }

                if (features.Count > 0)
                {
                    openXRSettings.features = features.ToArray();
                    StaticLogger.LogInfo($"SetupControllerProfiles: Added {features.Count} controller profiles");
                }
                else
                {
                    StaticLogger.LogWarning("SetupControllerProfiles: No controller profiles could be created");
                }
            }
            catch (Exception e)
            {
                StaticLogger.LogError($"SetupControllerProfiles failed: {e}");
            }
        }
    }
}