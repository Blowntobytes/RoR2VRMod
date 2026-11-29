using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Rewired;
using RoR2;
using RoR2.GamepadVibration;
using RoR2.UI;
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.XR;
using UnityEngine.XR.Interaction.Toolkit;
using VRMod.Inputs;

namespace VRMod
{
    public class Controllers
    {
        private static CustomController vrControllers;
        private static CustomControllerMap vrGameplayMap;
        private static CustomControllerMap vrUIMap;

        private static bool initializedMainPlayer;
        private static bool initializedLocalUser;

        private static List<SkillBindingOverride> skillBindingOverrides = new List<SkillBindingOverride>()
        {
            new SkillBindingOverride("LoaderBody", SkillSlot.Primary, SkillSlot.Secondary, SkillSlot.Special, SkillSlot.Utility),
            new SkillBindingOverride("RailgunnerBody", SkillSlot.Primary, SkillSlot.Utility, SkillSlot.Special, SkillSlot.Secondary)
        };

        private static BaseInput[] inputs;
        private static List<BaseInput> modInputs = new List<BaseInput>();

        internal static int leftJoystickID { get; private set; }
        internal static int rightJoystickID { get; private set; }

        internal static int ControllerID => vrControllers.id;

        internal static void Init()
        {
            // Stop the new Input System from claiming the XR controllers as its own native devices;
            // the mod reads them through the legacy XR InputDevices API instead. If the InputSystem
            // build ever renames this method, don't let the whole input path die silently with it.
            try
            {
                var onNativeDeviceDiscovered = typeof(UnityEngine.InputSystem.InputManager).GetMethod("OnNativeDeviceDiscovered", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (onNativeDeviceDiscovered != null)
                    new Hook(onNativeDeviceDiscovered, (Action<Action<UnityEngine.InputSystem.InputManager, int, string>, UnityEngine.InputSystem.InputManager, int, string>)DisableInputManager);
                else
                    VRMod.StaticLogger.LogWarning("[VR input] InputManager.OnNativeDeviceDiscovered not found; skipping the native-device suppression hook.");
            }
            catch (Exception e)
            {
                VRMod.StaticLogger.LogWarning($"[VR input] Failed to hook InputManager.OnNativeDeviceDiscovered (continuing anyway): {e.Message}");
            }

            VRInputDiagnostics.LogInteractionProfiles("Controllers.Init");
            VRInputDiagnostics.DumpDevices("Controllers.Init");

            ReInput.InputSourceUpdateEvent += UpdateVRInputs;

            RoR2Application.onUpdate += Update;

            On.RoR2.UI.InputBindingControl.Awake += DisableControllerBinds;

            On.RoR2.GamepadVibration.GamepadVibrationManager.Update += VRHaptics;

            IL.RoR2.PlayerCharacterMasterController.Update += ControllerMovementDirection;

            On.RoR2.UI.MainMenu.ProfileMainMenuScreen.SetMainProfile += (orig, self, profile) => 
            {
                orig(self, profile);
                if (initializedLocalUser)
                {
                    initializedLocalUser = false;
                    RoR2Application.onUpdate += Update;
                }
            };

            SetupControllerInputs();
        }

        private static void DisableInputManager(Action<UnityEngine.InputSystem.InputManager, int, string> orig, UnityEngine.InputSystem.InputManager self, int deviceId, string deviceDescriptor)
        {
            return;
        }

        private static void VRHaptics(On.RoR2.GamepadVibration.GamepadVibrationManager.orig_Update orig)
        {
            orig();

            if (Utils.localUserProfile == null || Utils.localCameraRig == null || Utils.localInputPlayer == null || Utils.localInputPlayer.controllers.GetLastActiveController() == null || Utils.localInputPlayer.controllers.GetLastActiveController().type != ControllerType.Custom) return;

            VibrationContext context = new VibrationContext();
            context.localUser = LocalUserManager.GetFirstLocalUser();
            context.cameraRigController = Utils.localCameraRig;
            context.userVibrationScale = Utils.localUserProfile.gamepadVibrationScale;

            float motorValue = context.CalcCamDisplacementMagnitude() * context.userVibrationScale;

            InputDevice leftHand = InputDevices.GetDeviceAtXRNode(XRNode.LeftHand);
            InputDevice rightHand = InputDevices.GetDeviceAtXRNode(XRNode.RightHand);

            HapticCapabilities capabilities;

            if (leftHand.TryGetHapticCapabilities(out capabilities))
            {
                if (capabilities.supportsImpulse)
                {
                    leftHand.SendHapticImpulse(0, motorValue, Time.deltaTime);
                }
            }
            if (rightHand.TryGetHapticCapabilities(out capabilities))
            {
                if (capabilities.supportsImpulse)
                {
                    rightHand.SendHapticImpulse(0, motorValue, Time.deltaTime);
                }
            }
        }

        [Obsolete("Deprecated. Use AddSkillBindingOverride instead.")]
        public static void AddSkillRemap(string bodyName, SkillSlot skill1, SkillSlot skill2)
        {
            if (skillBindingOverrides.Exists(x => x.bodyName == bodyName))
            {
                throw new ArgumentException("VR Mod: Cannot add multiple skill binding overrides on the same body.");
            }

            if (skill1 == SkillSlot.None || skill2 == SkillSlot.None)
            {
                throw new ArgumentException("VR Mod: Cannot override a skill binding with None.");
            }

            SkillSlot[] skillSlots = new SkillSlot[] { SkillSlot.Primary, SkillSlot.Secondary, SkillSlot.Utility, SkillSlot.Special };

            int skill1Index = Array.IndexOf(skillSlots, skill1);
            int skill2Index = Array.IndexOf(skillSlots, skill2);

            skillSlots[skill1Index] = skill2;
            skillSlots[skill2Index] = skill1;

            AddSkillBindingOverride(bodyName, skillSlots[0], skillSlots[1], skillSlots[2], skillSlots[3]);
        }

        public static void AddSkillBindingOverride(string bodyName, SkillSlot dominantTrigger, SkillSlot nonDominantTrigger, SkillSlot nonDominantGrip, SkillSlot dominantGrip)
        {
            if (skillBindingOverrides.Exists(x => x.bodyName == bodyName))
            {
                throw new ArgumentException("VR Mod: Cannot add multiple skill binding overrides on the same body.");
            }

            if (dominantTrigger == SkillSlot.None || nonDominantTrigger == SkillSlot.None || nonDominantGrip == SkillSlot.None || dominantGrip == SkillSlot.None)
            {
                throw new ArgumentException("VR Mod: Cannot override a skill binding with None.");
            }

            skillBindingOverrides.Add(new SkillBindingOverride(bodyName, dominantTrigger, nonDominantTrigger, nonDominantGrip, dominantGrip));
        }

        internal static void ApplyRemaps(string bodyName)
        {
            // 2.24.27: Enforcer's shotgun is always in the DOMINANT hand (right: shotgun right / shield left;
            // left-handed: shotgun left / shield right), which is exactly the default dominance layout
            // (dominant trigger = primary), so no swap override.
            if (bodyName == "Enforcer2Body")
            {
                VRMod.StaticLogger.LogInfo($"Enforcer: shotgun in the {(ModConfig.LeftDominantHand.Value ? "LEFT" : "RIGHT")} (dominant) hand, shield in the other - default trigger/grip layout.");
                RevertRemap();
                return;
            }
            if (!skillBindingOverrides.Exists(x => x.bodyName == bodyName))
            {
                VRMod.StaticLogger.LogInfo(String.Format("No binding overrides found for \'{0}\'. Using default binding.", bodyName));
                RevertRemap();
                return;
            }

            VRMod.StaticLogger.LogInfo(String.Format("Binding overrides were found for \'{0}\'. Applying overrides.", bodyName));
            SkillBindingOverride bindingOverride = skillBindingOverrides.FirstOrDefault(x => x.bodyName == bodyName);

            if (bindingOverride.bodyName == bodyName)
            {
                int[] originalSkillBindingIDs = new int[]
                {
                    (ModConfig.LeftDominantHand.Value ? 9 : 8),
                    (ModConfig.LeftDominantHand.Value ? 8 : 9),
                    (ModConfig.LeftDominantHand.Value ? 11 : 10),
                    (ModConfig.LeftDominantHand.Value ? 10 : 11)
                };

                ActionElementMap[] newMapOrder = new ActionElementMap[]
                {
                    vrGameplayMap.GetElementMapsWithAction(7 + (int)bindingOverride.dominantTrigger)[0],
                    vrGameplayMap.GetElementMapsWithAction(7 + (int)bindingOverride.nonDominantTrigger)[0],
                    vrGameplayMap.GetElementMapsWithAction(7 + (int)bindingOverride.nonDominantGrip)[0],
                    vrGameplayMap.GetElementMapsWithAction(7 + (int)bindingOverride.dominantGrip)[0]
                };

                ControllerMap controllerMap = Utils.localInputPlayer.controllers.maps.GetMap(vrControllers, vrGameplayMap.id);

                for (int i = 0; i < 4; i++)
                {
                    ActionElementMap elementMap = newMapOrder[i];

                    if (elementMap.elementIdentifierId == originalSkillBindingIDs[i]) continue;

                    if (!controllerMap.ReplaceElementMap(elementMap.id, elementMap.actionId, elementMap.axisContribution, originalSkillBindingIDs[i], elementMap.elementType, elementMap.axisRange, elementMap.invert))
                    {
                        VRMod.StaticLogger.LogError("An error occured while trying to override skill bindings.");
                    }
                }
            }
        }

        internal static void RevertRemap()
        {
            ControllerMap map = Utils.localInputPlayer.controllers.maps.GetMap(vrControllers, vrGameplayMap.id);

            int[] originalSkillBindingIDs = new int[]
            {
                (ModConfig.LeftDominantHand.Value ? 9 : 8),
                (ModConfig.LeftDominantHand.Value ? 8 : 9),
                (ModConfig.LeftDominantHand.Value ? 11 : 10),
                (ModConfig.LeftDominantHand.Value ? 10 : 11)
            };

            for (int i = 0; i < 4; i++)
            {
                ActionElementMap elementMap = vrGameplayMap.GetElementMapsWithAction(7 + i)[0];

                if (elementMap.elementIdentifierId == originalSkillBindingIDs[i]) continue;

                if (!map.ReplaceElementMap(elementMap.id, elementMap.actionId, elementMap.axisContribution, originalSkillBindingIDs[i], elementMap.elementType, elementMap.axisRange, elementMap.invert))
                {
                    VRMod.StaticLogger.LogError("An error occured while trying to revert skill binding overrides.");
                }
            }
        }

        internal static void ChangeDominanceDependantMaps()
        {
            Player player = Utils.localInputPlayer;

            for (int i = 7; i < 11; i++)
            {
                ActionElementMap map = vrGameplayMap.GetElementMapsWithAction(i)[0];
                int elementIdentifier = map.elementIdentifierId;

                if (elementIdentifier == 8) elementIdentifier = 9;
                else if (elementIdentifier == 9) elementIdentifier = 8;
                else if (elementIdentifier == 10) elementIdentifier = 11;
                else if (elementIdentifier == 11) elementIdentifier = 10;

                bool result = player.controllers.maps.GetMap(vrControllers, vrGameplayMap.id).ReplaceElementMap(map.id, map.actionId, map.axisContribution, elementIdentifier, map.elementType, map.axisRange, map.invert);

                if (!result)
                {
                    VRMod.StaticLogger.LogError("Failed to remap");
                    return;
                }
            }
        }

        private static void ControllerMovementDirection(ILContext il)
        {
            ILCursor c = new ILCursor(il);

            // Find the locals by type instead of fixed slots: the Oct 2026 game update added three locals at the
            // start of PlayerCharacterMasterController.Update, shifting the camera Transform from 6 to 9 and the
            // two move-input Vector2s from 7/8 to 10/11.
            int transformLocal = -1, moveLocal = -1, moveLocal2 = -1;
            foreach (var v in il.Body.Variables)
            {
                string tn = v.VariableType.FullName;
                if (transformLocal < 0 && tn == "UnityEngine.Transform") transformLocal = v.Index;
                else if (tn == "UnityEngine.Vector2") { if (moveLocal < 0) moveLocal = v.Index; else if (moveLocal2 < 0) moveLocal2 = v.Index; }
            }
            if (transformLocal < 0 || moveLocal < 0 || moveLocal2 < 0)
            {
                VRMod.StaticLogger.LogWarning($"[VR hooks] ControllerMovementDirection: locals not found (T={transformLocal}, V2={moveLocal}/{moveLocal2}) - movement follows the head");
                return;
            }
            var moveVar = il.Body.Variables[moveLocal];

            c.GotoNext(x => x.MatchStloc(transformLocal));
            c.EmitDelegate<Func<Transform, Transform>>((headTransform) =>
            {
                if (!ModConfig.ControllerMovementDirection.Value) return headTransform;

                if (MotionControls.HandsReady)
                {
                    // If controller movement tracking is enabled, replace the base camera transform with the controller transform.
                    return MotionControls.GetHandByDominance(false).muzzle.transform;
                }
                else
                {
                    // See below for handling of the case where hands are not ready.
                    return headTransform;
                }
            });

            c.GotoNext(x => x.MatchLdloca(moveLocal2));

            c.Emit(OpCodes.Ldloc, moveVar);
            c.EmitDelegate<Func<Vector2, Vector2>>((vector) =>
            {
                if (!ModConfig.ControllerMovementDirection.Value || MotionControls.HandsReady) return vector;

                // Special case only for if hands are not ready; in this case, we can't assume a hand transform exists, so we fall back to old logic.
                // Note: this will only provide y-axis rotation (yaw); z-axis rotation (pitch) will still be controlled by the head.
                
                Quaternion controllerRotation = InputTracking.GetLocalRotation(XRNode.LeftHand);
                Quaternion headRotation = Camera.main.transform.localRotation;

                float angleDifference = headRotation.eulerAngles.y - controllerRotation.eulerAngles.y;

                return Quaternion.Euler(new Vector3(0, 0, angleDifference)) * vector;
            });
            c.Emit(OpCodes.Stloc, moveVar);

            c.GotoNext(x => x.MatchCallvirt<Transform>("get_right"));
            c.Index += 1;
            c.EmitDelegate<Func<Vector3, Vector3>>((vector) =>
            {
                if (!ModConfig.ControllerMovementDirection.Value || !MotionControls.HandsReady) return vector;
                // In flight mode, clamp the controller's left-right vector to the xz plane (normal to Vector3.up) so that only pitch and yaw are affected, not roll.
                return Vector3.ProjectOnPlane(vector, Vector3.up).normalized * vector.magnitude;
            });
        }

        private static void DisableControllerBinds(On.RoR2.UI.InputBindingControl.orig_Awake orig, InputBindingControl self)
        {
            orig(self);

            // The game's own rebinding rows edit Rewired keyboard/gamepad maps, which VR does not use;
            // in VR they only LOOK like they work (the prompts show our glyphs). VR controls are rebound
            // in the BINDINGS tab, so these are switched off for both sources.
            if (ModConfig.InitialMotionControlsValue && self.button)
            {
                self.button.interactable = false;
                // (2.28.0) No hover text here: these rows have no hoverLanguageTextMeshController, so
                // setting updateTextOnHover made HGButton.Start log one error per row and the text
                // never showed anyway.
                self.button = null;
            }
        }

        private static void SetupControllerInputs()
        {
            vrControllers = RewiredAddons.CreateRewiredController();
            vrUIMap = RewiredAddons.CreateUIMap(vrControllers.id);
            vrGameplayMap = RewiredAddons.CreateGameplayMap(vrControllers.id);

            // Gameplay buttons (elements 6-15, 24, 33-35) are no longer fixed here: they come from the
            // player's chords in [Bindings] (Inputs/Bindings) and are written by BindingResolver.
            // Only the sticks and the MENU elements (17-23) stay hard-wired.
            inputs = new BaseInput[]
            {
                new VectorInput(XRNode.LeftHand, InputHelpers.Axis2D.PrimaryAxis2D, 0, 1),
                new VectorInput(XRNode.RightHand, InputHelpers.Axis2D.PrimaryAxis2D, 2, 3),
                new VectorInput(XRNode.LeftHand, InputHelpers.Axis2D.PrimaryAxis2D, 4, 5),
                // These elements MUST match ControllerGlyphs.standardGlyphs, which is indexed by element
                // id and is what the game draws in every on-screen prompt. The OpenXR port wired them to
                // the wrong physical buttons: the glyph art says 17=A, 19=X, 20/21=triggers, 22/23=grips,
                // but 17 was the right trigger, 19 was A, and the triggers and grips were swapped. So the
                // footer prompts advertised buttons that did something else - "left/right trigger" was
                // drawn for tab left/right while the triggers actually fired submenu left/right. Bound
                // the way the glyphs describe, every prompt now names the button that really does it.
                new ButtonInput(XRNode.RightHand, InputHelpers.Button.PrimaryButton, 17, ViveOverride.PadClickDown),      // Submit (A)
                new ButtonInput(XRNode.RightHand, InputHelpers.Button.SecondaryButton, 18, ViveOverride.PadClickUp),    // Cancel (B)
                new ButtonInput(XRNode.LeftHand, InputHelpers.Button.PrimaryButton, 19, ViveOverride.PadClickUp),       // Ready / alt submit (X)
                new ButtonInput(XRNode.LeftHand, InputHelpers.Button.TriggerButton, 20),       // Tab left (left trigger)
                new ButtonInput(XRNode.RightHand, InputHelpers.Button.TriggerButton, 21),      // Tab right (right trigger)
                new ButtonInput(XRNode.LeftHand, InputHelpers.Button.GripButton, 22),          // Submenu left (left grip)
                new ButtonInput(XRNode.RightHand, InputHelpers.Button.GripButton, 23),         // Submenu right (right grip)
            };
        }

        private static void Update()
        {
            if (!initializedMainPlayer)
            {
                if (AddVRController(LocalUserManager.GetRewiredMainPlayer()))
                    initializedMainPlayer = true;
            }

            LocalUser localUser = LocalUserManager.GetFirstLocalUser();

            if (localUser != null)
            {
                if (AddVRController(localUser.inputPlayer))
                {
                    initializedLocalUser = true;
                    RoR2Application.onUpdate -= Update;
                }
            }
        }

        internal static bool AddVRController(Player inputPlayer)
        {
            if (!inputPlayer.controllers.ContainsController(vrControllers))
            {
                inputPlayer.controllers.AddController(vrControllers, false);
                vrControllers.enabled = true;
                VRInputDiagnostics.OnControllerAddedToPlayer(inputPlayer.name);
            }

            if (inputPlayer.controllers.maps.GetAllMaps(ControllerType.Custom).ToList().Count < 2)
            {
                if (inputPlayer.controllers.maps.GetMap(ControllerType.Custom, vrControllers.id, 2, 0) == null)
                    inputPlayer.controllers.maps.AddMap(vrControllers, vrUIMap);
                if (inputPlayer.controllers.maps.GetMap(ControllerType.Custom, vrControllers.id, 0, 0) == null)
                    inputPlayer.controllers.maps.AddMap(vrControllers, vrGameplayMap);
                if (!vrGameplayMap.enabled)
                    vrGameplayMap.enabled = true;
                if (!vrUIMap.enabled)
                    vrUIMap.enabled = true;
            }

            return inputPlayer.controllers.ContainsController(vrControllers) && inputPlayer.controllers.maps.GetAllMaps(ControllerType.Custom).ToList().Count >= 2;
        }

        private static float suppressGameInputUntil;
        private static bool suppressUntilReleased;

        /// <summary>Mutes all VR->game input until the given unscaled time.</summary>
        internal static void SuppressUntil(float time)
        {
            if (time > suppressGameInputUntil) suppressGameInputUntil = time;
        }

        /// <summary>
        /// Mutes all VR->game input until the given time AND until every face button and stick
        /// click is physically released. A fixed delay alone was not enough: when the press that
        /// closed the keyboard outlasted it, the game saw the still-held button as a fresh press.
        /// </summary>
        internal static void SuppressUntilReleased(float time)
        {
            SuppressUntil(time);
            suppressUntilReleased = true;
        }

        private static bool AnyFaceButtonHeld()
        {
            UnityEngine.XR.InputDevice l = UnityEngine.XR.InputDevices.GetDeviceAtXRNode(UnityEngine.XR.XRNode.LeftHand);
            UnityEngine.XR.InputDevice r = UnityEngine.XR.InputDevices.GetDeviceAtXRNode(UnityEngine.XR.XRNode.RightHand);
            bool v;
            if (l.isValid)
            {
                if (l.TryGetFeatureValue(UnityEngine.XR.CommonUsages.primaryButton, out v) && v) return true;
                if (l.TryGetFeatureValue(UnityEngine.XR.CommonUsages.secondaryButton, out v) && v) return true;
                if (l.TryGetFeatureValue(UnityEngine.XR.CommonUsages.primary2DAxisClick, out v) && v) return true;
            }
            if (r.isValid)
            {
                if (r.TryGetFeatureValue(UnityEngine.XR.CommonUsages.primaryButton, out v) && v) return true;
                if (r.TryGetFeatureValue(UnityEngine.XR.CommonUsages.secondaryButton, out v) && v) return true;
                if (r.TryGetFeatureValue(UnityEngine.XR.CommonUsages.primary2DAxisClick, out v) && v) return true;
            }
            // 2.27.65: the laser trigger types on the keyboard too - the pull that presses DONE must not reach the menu.
            float t;
            if (l.isValid && l.TryGetFeatureValue(UnityEngine.XR.CommonUsages.trigger, out t) && t > 0.35f) return true;
            if (r.isValid && r.TryGetFeatureValue(UnityEngine.XR.CommonUsages.trigger, out t) && t > 0.35f) return true;
            return false;
        }

        private static bool laserSubmitPress, laserSubmitWasHeld;
        private static bool lobbyYHeld;
        private static float lobbyYReleasedAt = -1f;

        private static void UpdateVRInputs()
        {
            // NOTE: the old "Use Oculus mode" path used to live here. It scanned Unity's LEGACY
            // joystick names for ones containing "left"/"right" and bailed out entirely when it found
            // none - which under OpenXR is always, so switching that option on silently killed every
            // VR input. It is meaningless now: OpenXR talks to whichever runtime is active (SteamVR,
            // Oculus/Meta, VDXR, WMR) with no per-vendor code path, so the branch is gone.

            // In the lobby, the Y button should trigger Load (element 32) instead of
            // Pause (24) and Info/Scoreboard (15).  We must prevent those elements from
            // ever being set — clearing them after the fact doesn't work because Rewired
            // latches the button-down edge the instant SetButtonValueById is called, so
            // the pause menu flickers open even if we immediately clear element 24.
            bool lobbyActive = LobbyNavigation.IsInLobby;

            // The VR keyboard owns the controllers while it is open (and for a moment after it
            // closes, so the closing press does not leak into the menu underneath).
            if (suppressUntilReleased && Time.unscaledTime >= suppressGameInputUntil)
            {
                if (AnyFaceButtonHeld()) suppressGameInputUntil = Time.unscaledTime + 0.1f;
                else suppressUntilReleased = false;
            }
            if (VRKeyboard.IsOpen || Time.unscaledTime < suppressGameInputUntil)
            {
                for (int id = 0; id <= 5; id++) vrControllers.SetAxisValueById(id, 0f);
                for (int id = 6; id <= 35; id++) vrControllers.SetButtonValueById(id, false);
                Inputs.Bindings.BindingResolver.Reset();
                VRKeyboard.Tick();
                return;
            }

            // Chords first (they decide what the sticks may do this frame), then sticks + menu buttons.
            Inputs.Bindings.BindingResolver.Update();
            Inputs.DroneFlight.Poll();  // 2.23.49 - grips = up/down while flying a remote-op drone
            Inputs.InteractOrJump.Poll(); // 2.23.51 - A jumps when nothing is in reach (VR setting)

            if (Inputs.Bindings.BindingResolver.Listening)
            {
                // Capturing a binding in the settings menu: nothing reaches the game or the menu.
                for (int id = 0; id <= 5; id++) vrControllers.SetAxisValueById(id, 0f);
                for (int id = 6; id <= 35; id++) vrControllers.SetButtonValueById(id, false);
                return;
            }

            foreach (BaseInput input in inputs)
            {
                input.UpdateValues(vrControllers);
            }

            // 2.26.20 log: after loading a ProperSave from the lobby with Y (= Load there), the
            // pause menu opened by itself in the new stage - the Y press is a Load, but its release
            // still produced the Y "tap" (= Pause) a moment later, when the lobby was already gone.
            // So a Y press that started in the lobby can't pause/open the scoreboard until 0.3 s after
            // Y is released.
            InputDevice yHand = InputDevices.GetDeviceAtXRNode(XRNode.LeftHand);
            bool yHeld = yHand.isValid && yHand.IsPressed(InputHelpers.Button.SecondaryButton, out bool yh) && yh;
            if (lobbyActive && yHeld) lobbyYHeld = true;
            if (lobbyYHeld)
            {
                if (yHeld) lobbyYReleasedAt = -1f;
                else if (lobbyYReleasedAt < 0f) lobbyYReleasedAt = Time.unscaledTime;
                else if (Time.unscaledTime - lobbyYReleasedAt > 0.3f) { lobbyYHeld = false; lobbyYReleasedAt = -1f; }
            }
            Inputs.Bindings.BindingResolver.Apply(vrControllers, lobbyActive, lobbyYHeld);
            Inputs.DroneFlight.Apply(vrControllers);

            foreach (BaseInput input in modInputs)
            {
                input.UpdateValues(vrControllers);
            }

            // With elements 15 and 24 skipped above, poll Y directly for Load: element 32 =
            // UISubmitTertiary (ProperSave <= 3.1.2) and, since 2.26.32, element 12 = Equipment
            // (ProperSave 3.1.3's Load action; X no longer writes it in the lobby).
            if (lobbyActive)
            {
                InputDevice leftHand = InputDevices.GetDeviceAtXRNode(XRNode.LeftHand);
                bool yDown = leftHand.isValid && leftHand.IsPressed(InputHelpers.Button.SecondaryButton, out bool yv) && yv;
                vrControllers.SetButtonValueById(32, yDown);
                vrControllers.SetButtonValueById(12, yDown);
                // 2.27.16 (user): with gaze selection on, the triggers do nothing in the lobby (A clicks).
                if (GazeSelect.SelectOn) { vrControllers.SetButtonValueById(20, false); vrControllers.SetButtonValueById(21, false); }
            }

            // 2.27.42 (user): Hands in menus - the trigger of the hand holding the laser = A (UISubmit,
            // element 17) in every menu and picker; the triggers' own menu meaning (page left/right) is off.
            if (GazeSelect.LaserActive)
            {
                GazeSelect.UpdateLaserHand();
                vrControllers.SetButtonValueById(20, false);
                vrControllers.SetButtonValueById(21, false);
                // 2.27.60: a laser pull on a report arrow pages players instead of sending submit.
                bool arrowPull = ReportArrows.HandleLaser();
                // 2.27.62: laser on a scrolling list -> the laser hand's stick scrolls it; keep that stick from the game.
                if (LaserStickScroll.Tick())
                {
                    if (GazeSelect.LaserLeft) { vrControllers.SetAxisValueById(0, 0f); vrControllers.SetAxisValueById(1, 0f); vrControllers.SetAxisValueById(4, 0f); vrControllers.SetAxisValueById(5, 0f); }
                    else { vrControllers.SetAxisValueById(2, 0f); vrControllers.SetAxisValueById(3, 0f); }
                }
                // 2.27.67: submit only for the control the laser is on (decided at the press, kept while held,
                // so the button can't latch on and off mid-press).
                if (!GazeSelect.LaserTriggerHeld) laserSubmitPress = false;
                else if (!laserSubmitWasHeld) laserSubmitPress = GazeSelect.LaserOnSelection;
                laserSubmitWasHeld = GazeSelect.LaserTriggerHeld;
                if (laserSubmitPress && !arrowPull) vrControllers.SetButtonValueById(17, true);
            }

            ApplyAutoSprint();

            LobbyNavigation.Poll();
            SettingsTabs.Poll();

            VRInputDiagnostics.Tick(inputs);
        }

        /// <summary>
        /// Auto Sprint: hold the sprint button (element 13) on whenever the left stick is pushed, so
        /// the player never has to click the stick in. The game's own sprint logic still handles
        /// abilities that cancel sprinting; we just keep "re-pressing" sprint while moving.
        /// </summary>
        private static bool autoSprintHeldHigh;

        private static float lastAutoSprintPulse;

        /// <summary>
        /// Auto Sprint. For ordinary (non-flying) characters the game does NOT read sprint as a hold:
        /// PlayerCharacterMasterController records GetButtonDown and PollButtonInput TOGGLES the sprint
        /// state on each press. Simply holding the sprint button down - what this used to do - produces
        /// exactly one press when you start moving, so sprint engaged once and never came back after
        /// anything cancelled it (firing a skill, taking a hit), because no new press could occur while
        /// the stick stayed pushed. Worse, releasing and re-pushing the stick sent a second press, which
        /// toggled sprint back OFF: that is the "go backwards then forwards to get it to engage" feel.
        ///
        /// So it now sends a fresh press only while moving AND not already sprinting, one frame high
        /// with a gap in between so each is a clean edge, and stops the moment sprint is on. Flying
        /// characters take the game's other path, which really is a hold, so for them the button is
        /// simply held.
        ///
        /// Attack priority: while any skill button (trigger or grip on either hand) is held, auto
        /// sprint is suppressed so the attack is never cancelled by a sprint re-engage. Sprint
        /// resumes naturally when the attack button is released and the stick is still pushed forward.
        /// </summary>
        private static void ApplyAutoSprint()
        {
            if (!ModConfig.AutoSprint.Value || vrControllers == null || !RoR2.Run.instance)
                return;
            if (Inputs.DroneFlight.Active) return; // 2.24.27: sprint = dive in the game's PlayerFlyState

            UnityEngine.XR.InputDevice leftHand = UnityEngine.XR.InputDevices.GetDeviceAtXRNode(UnityEngine.XR.XRNode.LeftHand);
            Vector2 stick;
            if (!leftHand.isValid || !leftHand.TryGetFeatureValue(UnityEngine.XR.CommonUsages.primary2DAxis, out stick))
            {
                // 2.24.31: no motion controller (gamepad, e.g. third person with an Xbox controller):
                // read the game's own move axes (Rewired actions 0/1) instead.
                Player gp = GamepadPlayer();
                if (gp == null) return;
                stick = new Vector2(gp.GetAxis(0), gp.GetAxis(1));
            }

            bool moving = stick.sqrMagnitude > 0.04f; // ~0.2 deadzone

            RoR2.CharacterBody body = Utils.localBody;

            if (!moving || !body)
            {
                autoSprintHeldHigh = false;
                return;
            }

            // Attack priority: suppress auto sprint while any skill button is held.
            // This ensures attacks are never cancelled by sprint re-engaging mid-fire.
            if (IsAnySkillButtonHeld())
            {
                autoSprintHeldHigh = false;
                skillBusyUntil = Time.unscaledTime + 0.2f;
                return;
            }

            // Also yield while a skill is still PLAYING OUT after the button was released (Bandit's
            // revolver has a wind-up before the shot; re-engaging sprint during it cancels the skill).
            // "Busy" = the Weapon state machines are not in their idle/main state.
            if (IsSkillStateBusy(body))
            {
                autoSprintHeldHigh = false;
                skillBusyUntil = Time.unscaledTime + 0.2f;
                return;
            }
            if (Time.unscaledTime < skillBusyUntil)
            {
                autoSprintHeldHigh = false;
                return;
            }

            // Fliers: the game reads the sprint button as a hold for them, so hold it.
            if (IsFlier())
            {
                vrControllers.SetButtonValueById(13, true);
                return;
            }

            if (body.isSprinting)
            {
                autoSprintHeldHigh = false;
                return;
            }

            // The element is rewritten from the physical stick-click every frame before this runs, so
            // simply not setting it lets the button fall low again - that is the release half of the pulse.
            if (autoSprintHeldHigh)
            {
                autoSprintHeldHigh = false;
                return;
            }

            if (Time.unscaledTime - lastAutoSprintPulse < 0.15f)
                return;

            lastAutoSprintPulse = Time.unscaledTime;
            autoSprintHeldHigh = true;
            vrControllers.SetButtonValueById(13, true);
        }

        private static float skillBusyUntil;
        private static RoR2.CharacterBody skillMachinesBody;
        private static readonly List<EntityStateMachine> skillMachines = new List<EntityStateMachine>();

        /// <summary>
        /// True while one of the character's skill state machines ("Weapon", "Weapon2") is running
        /// a state other than its idle/main state - i.e. an attack is winding up, firing or
        /// recovering. Machines such as "Body" (movement) or "Stance" (MUL-T, permanently
        /// non-idle) are deliberately not consulted.
        /// </summary>
        private static bool IsSkillStateBusy(RoR2.CharacterBody body)
        {
            if (!body) return false;
            if (skillMachinesBody != body)
            {
                skillMachinesBody = body;
                skillMachines.Clear();
                foreach (EntityStateMachine m in body.GetComponents<EntityStateMachine>())
                {
                    if (m && (m.customName == "Weapon" || m.customName == "Weapon2"))
                        skillMachines.Add(m);
                }
            }
            for (int i = 0; i < skillMachines.Count; i++)
            {
                EntityStateMachine m = skillMachines[i];
                if (!m || m.state == null) continue;
                Type main = m.mainStateType.stateType;
                if (main != null && m.state.GetType() != main) return true;
            }
            return false;
        }

        /// <summary>
        /// Returns true when any skill button (trigger or grip on either hand) is currently pressed.
        /// Reads the XR hardware state directly so auto sprint can yield to attacks regardless of
        /// which skill is bound to which button.
        /// </summary>
        private static Player GamepadPlayer()
        {
            try { LocalUser u = LocalUserManager.GetFirstLocalUser(); return u != null ? u.inputPlayer : null; }
            catch { return null; }
        }

        private static bool IsAnySkillButtonHeld()
        {
            try
            {
                // 2.24.31: gamepad / any controller - the game's skill actions (7-10) themselves.
                Player gp = GamepadPlayer();
                if (gp != null && (gp.GetButton(7) || gp.GetButton(8) || gp.GetButton(9) || gp.GetButton(10)))
                    return true;

                UnityEngine.XR.InputDevice left = UnityEngine.XR.InputDevices.GetDeviceAtXRNode(UnityEngine.XR.XRNode.LeftHand);
                UnityEngine.XR.InputDevice right = UnityEngine.XR.InputDevices.GetDeviceAtXRNode(UnityEngine.XR.XRNode.RightHand);

                bool pressed;

                // Right trigger
                if (right.isValid && right.IsPressed(InputHelpers.Button.TriggerButton, out pressed) && pressed)
                    return true;
                // Left trigger
                if (left.isValid && left.IsPressed(InputHelpers.Button.TriggerButton, out pressed) && pressed)
                    return true;
                // Left grip
                if (left.isValid && left.IsPressed(InputHelpers.Button.GripButton, out pressed) && pressed)
                    return true;
                // Right grip
                if (right.isValid && right.IsPressed(InputHelpers.Button.GripButton, out pressed) && pressed)
                    return true;
            }
            catch { }

            return false;
        }

        private static bool IsFlier()
        {
            try
            {
                RoR2.LocalUser user = RoR2.LocalUserManager.GetFirstLocalUser();
                RoR2.PlayerCharacterMasterController controller = user != null ? user.cachedMasterController : null;
                return controller && controller.bodyIsFlier;
            }
            catch
            {
                return false;
            }
        }

        public struct SkillBindingOverride
        {
            public string bodyName;
            public SkillSlot dominantTrigger;
            public SkillSlot nonDominantTrigger;
            public SkillSlot nonDominantGrip;
            public SkillSlot dominantGrip;

            public SkillBindingOverride(string bodyName, SkillSlot dominantTrigger, SkillSlot nonDominantTrigger, SkillSlot nonDominantGrip, SkillSlot dominantGrip)
            {
                this.bodyName = bodyName;
                this.dominantTrigger = dominantTrigger;
                this.nonDominantTrigger = nonDominantTrigger;
                this.nonDominantGrip = nonDominantGrip;
                this.dominantGrip = dominantGrip;
            }
        }
    }
}
