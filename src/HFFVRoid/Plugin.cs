using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using HumanAPI;
using UnityEngine;

namespace HFFVRoid
{
    [BepInPlugin(Guid, "HFF VRoid (VRM avatar importer)", Version)]
    [BepInProcess("Human.exe")]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Guid = "com.hffvroid.vrmimport";
        public const string Version = "1.5.1";

        internal static Plugin Instance;
        internal static ManualLogSource Log;

        internal static ConfigEntry<ScaleMode> CfgScaleMode;
        internal static ConfigEntry<float> CfgScaleMultiplier;
        internal static ConfigEntry<float> CfgVerticalOffset;
        internal static ConfigEntry<float> CfgShadeLift;
        internal static ConfigEntry<bool> CfgSpringBones;
        internal static ConfigEntry<bool> CfgMatchRestPose;
        internal static ConfigEntry<bool> CfgMirror;
        internal static ConfigEntry<bool> CfgBodyColliders;
        internal static ConfigEntry<string> CfgShaderNames;
        internal static ConfigEntry<bool> CfgDeleteUnusedFiles;
        internal static ConfigEntry<string> CfgOnlineLook;
        internal static ConfigEntry<bool> CfgAnimEnabled, CfgAnimWobble;
        internal static ConfigEntry<bool> CfgOutfitMessage, CfgOutfitResetPerLevel, CfgOutfitDrowning;
        internal static ConfigEntry<float> CfgAnimStrength, CfgAnimArms, CfgAnimLegs, CfgAnimSpine, CfgAnimHead, CfgAnimWalkSpeed;

        private readonly FileDialog dialog = new FileDialog();
        private enum DialogPurpose { Vrm, AnimIdle, AnimWalk }
        private DialogPurpose dialogPurpose;
        private int animImported;
        private const string FbxFilter = "Mixamo animation (*.fbx)\0*.fbx\0All files (*.*)\0*.*\0\0";
        private CustomizationController lastController;
        private bool pendingDropScan;

        private static string toastText;
        private static bool toastError;
        private static float toastUntil;
        private GUIStyle toastStyle;

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            // (New key name so installs that already saved the old "ScaleMode = Legs" default get the new HeadTop default.)
            CfgScaleMode = Config.Bind("Avatar", "SizeMode", ScaleMode.HeadTop,
                "How the VRM is sized. HeadTop = top of the avatar's head level with the top of a default Human's head. " +
                "Legs = match leg length. Height = match ankle-to-head-joint height.");
            CfgScaleMultiplier = Config.Bind("Avatar", "ScaleMultiplier", 1f, "Extra size multiplier applied after automatic scaling.");
            CfgVerticalOffset = Config.Bind("Avatar", "VerticalOffset", 0f, "Moves the avatar up (+) or down (-) in metres.");
            CfgMatchRestPose = Config.Bind("Avatar", "MatchRestPose", true,
                "Bend the VRM's limbs to match the game character's rest pose before following it. Turn off to use the VRM's own T-pose.");
            CfgMirror = Config.Bind("Avatar", "SwapLeftRight", false,
                "Swap the avatar's left and right limbs. Only needed if arms/legs move on the wrong side.");
            CfgBodyColliders = Config.Bind("Avatar", "BodyColliders", true,
                "Keep hair / skirts / accessories from passing through the avatar's body, arms and legs (colliders generated " +
                "from the model, in addition to the ones in the VRM file).");
            CfgSpringBones = Config.Bind("Avatar", "SpringBones", true, "Simulate VRM hair / skirt / accessory physics.");
            CfgShadeLift = Config.Bind("Rendering", "ShadeLift", 0.35f,
                "0..1. Brightens shadowed parts of the avatar to mimic VRM toon shading. 0 = plain lighting.");
            CfgShaderNames = Config.Bind("Rendering", "Shaders", "Standard,Legacy Shaders/Diffuse,Diffuse,Unlit/Texture",
                "Comma separated list of shaders to try for VRM materials (first one found is used).");
            CfgDeleteUnusedFiles = Config.Bind("Library", "DeleteUnusedFiles", true,
                "When a VRM preset is deleted in game, also delete its .vrm copy from BepInEx/VRoid/Models if nothing else uses it.");

            try { VrmLibrary.EnsureDirs(); }
            catch (Exception e) { Log.LogWarning("Could not create library folders: " + e.Message); }

            CfgOnlineLook = Config.Bind("Multiplayer", "OnlineLookPreset", "",
                "Preset folder (e.g. pr:Presets/3) that other players see while you wear a VRM. Set it in game with " +
                "LOAD PRESET > select a normal preset > SET AS ONLINE LOOK. Empty = plain default Human.");

            CfgAnimEnabled = Config.Bind("Animation", "Enabled", true,
                "Layer imported Mixamo idle / walk animations over the ragdoll pose (visual only).");
            CfgAnimWobble = Config.Bind("Animation", "Wobble", false,
                "false = while standing / walking the avatar keeps upright hips and fully follows the idle / walk animation " +
                "(no ragdoll sway). true = keep the game character's wobble and only blend the animation partly " +
                "(ArmWeight / LegWeight / SpineWeight / HeadWeight). Reaching, grabbing, jumping and falling always use physics.");
            CfgAnimStrength = Config.Bind("Animation", "Strength", 1f, "0..1 overall strength of the animation layer.");
            CfgAnimArms = Config.Bind("Animation", "ArmWeight", 0.6f,
                "0..1 how much the animation moves free arms (an arm that reaches or grabs always follows physics).");
            CfgAnimLegs = Config.Bind("Animation", "LegWeight", 0.35f, "0..1 how much the animation moves the legs.");
            CfgAnimSpine = Config.Bind("Animation", "SpineWeight", 0.5f, "0..1 how much the animation moves the spine.");
            CfgAnimHead = Config.Bind("Animation", "HeadWeight", 0.5f, "0..1 how much the animation moves the neck and head.");
            CfgAnimWalkSpeed = Config.Bind("Animation", "WalkClipSpeed", 1.6f,
                "Walking speed (m/s) at which the walk animation plays at normal speed.");

            CfgOutfitMessage = Config.Bind("FallOutfit", "ShowMessage", true, "Show which part was lost after a fall (your own character).");
            CfgOutfitResetPerLevel = Config.Bind("FallOutfit", "RestoreEachLevel", true, "Give everyone their full outfit back when a level loads.");
            CfgOutfitDrowning = Config.Bind("FallOutfit", "CountDrowning", false, "Also lose a part when drowning.");
            UnityEngine.SceneManagement.SceneManager.sceneLoaded += (scene, mode) =>
            {
                try { VrmAvatar.OnSceneLoaded(); } catch (Exception e) { Log.LogWarning("Outfit reset failed: " + e.Message); }
            };

            // Patch each hook separately so one missing game method (after a game update) doesn't disable the rest.
            var harmony = new Harmony(Guid);
            foreach (var patch in new[] { typeof(Patch_ApplyPreset), typeof(Patch_RootMenuFocus), typeof(Patch_DeletePreset),
                         typeof(Patch_PresetMenuFocus), typeof(Patch_PresetMenuButtons), typeof(Patch_PresetItemBind),
                         typeof(Patch_SelectSkinPreset), typeof(Patch_GameFall), typeof(Patch_MenuSystemUpdate),
                         typeof(Patch_EventSystemUpdate) })
            {
                try { harmony.CreateClassProcessor(patch).Patch(); }
                catch (Exception e) { Log.LogError("Could not apply " + patch.Name + " - this game version may not be supported: " + e.Message); }
            }
            Log.LogInfo("HFF VRoid " + Version + " loaded. VRM library: " + VrmLibrary.RootDir);
        }

        internal static void Toast(string text, bool error)
        {
            toastText = text;
            toastError = error;
            toastUntil = Time.realtimeSinceStartup + (error ? 8f : 5f);
            if (error) Log.LogWarning(text); else Log.LogInfo(text);
        }

        internal void OpenImportDialog()
        {
            if (dialog.IsOpen) return;
            string start = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            dialogPurpose = DialogPurpose.Vrm;
            dialog.Open("Choose a VRM avatar to import into Human: Fall Flat", start);
            toastText = "Choose a .vrm file in the window that opened (press Alt+Tab if you can't see it).";
            toastError = false;
            toastUntil = float.MaxValue;
        }

        /// <summary>Two file pickers in a row: idle animation, then walk animation (either can be skipped).</summary>
        internal void OpenAnimationDialogs()
        {
            if (dialog.IsOpen) return;
            animImported = 0;
            OpenAnimDialog(DialogPurpose.AnimIdle);
        }

        private void OpenAnimDialog(DialogPurpose p)
        {
            dialogPurpose = p;
            string start = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string downloads = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            if (System.IO.Directory.Exists(downloads)) start = downloads;
            bool idle = p == DialogPurpose.AnimIdle;
            dialog.Open((idle ? "Step 1 of 2: choose an IDLE" : "Step 2 of 2: choose a WALK") +
                        " animation (Mixamo .fbx) - Cancel to skip", start, FbxFilter, "fbx");
            toastText = (idle ? "Choose an IDLE" : "Choose a WALK") + " animation (.fbx from Mixamo), or Cancel to skip. " +
                        "Press Alt+Tab if you can't see the window.";
            toastError = false;
            toastUntil = float.MaxValue;
        }

        private void Update()
        {
            string path, err;
            if (dialog.TryGetResult(out path, out err))
            {
                toastUntil = 0;
                if (err != null)
                    Toast("The file dialog failed: " + err + ". Put files in " + VrmLibrary.ImportDir + " instead.", true);
                else if (dialogPurpose == DialogPurpose.Vrm)
                {
                    if (path != null) ImportFromDialog(path);
                }
                else
                {
                    var slot = dialogPurpose == DialogPurpose.AnimIdle ? AnimLibrary.Slot.Idle : AnimLibrary.Slot.Walk;
                    bool failed = false;
                    if (path != null)
                    {
                        try { AnimLibrary.Import(path, slot); animImported++; }
                        catch (Exception e)
                        {
                            failed = true;
                            Log.LogError("Animation import failed: " + e);
                            Toast("Could not import that " + slot.ToString().ToLowerInvariant() + " animation: " + e.Message, true);
                        }
                    }
                    if (dialogPurpose == DialogPurpose.AnimIdle) OpenAnimDialog(DialogPurpose.AnimWalk);
                    else if (!failed)
                        Toast(animImported > 0
                            ? "Animations imported. Your VRM avatars use them in levels while standing and walking."
                            : "No animations imported.", false);
                }
            }

            // Pick up files dropped into BepInEx/VRoid/Import each time the customization scene is entered.
            var cc = CustomizationController.instance;
            if (cc != lastController)
            {
                lastController = cc;
                pendingDropScan = cc != null;
            }
            if (pendingDropScan && cc != null && cc.activeCustomization != null && MenuSystem.instance != null &&
                MenuSystem.instance.activeMenu is CustomizationRootMenu && MenuSystem.CanInvoke)
            {
                pendingDropScan = false;
                try { VrmLibrary.RefreshThumbnailsOnce(); }
                catch (Exception e) { Log.LogError("Thumbnail refresh failed: " + e); }
                try { AnimLibrary.ImportDropFolder(); }
                catch (Exception e) { Log.LogError("Animation import folder scan failed: " + e); }
                try { VrmLibrary.ImportDropFolder(); }
                catch (Exception e) { Log.LogError("Import folder scan failed: " + e); }
                try { OnlineLook.SyncAll(); }
                catch (Exception e) { Log.LogError("Online look sync failed: " + e); }
            }
        }

        private void ImportFromDialog(string path)
        {
            try
            {
                RagdollPresetMetadata preset = VrmLibrary.Import(path);
                Toast("Imported \"" + preset.title + "\". It is now in LOAD PRESET.", false);
                MenuInjector.ShowImported(preset);
            }
            catch (Exception e)
            {
                Log.LogError("Import failed: " + e);
                Toast("Could not import VRM: " + e.Message, true);
            }
        }

        private void OnGUI()
        {
            try { Outfit.DrawGUI(); } catch (Exception e) { Log.LogError("Fall outfit menu: " + e); }
            if (string.IsNullOrEmpty(toastText) || Time.realtimeSinceStartup > toastUntil) return;
            if (toastStyle == null)
            {
                toastStyle = new GUIStyle(GUI.skin.box);
                toastStyle.wordWrap = true;
                toastStyle.alignment = TextAnchor.MiddleCenter;
                toastStyle.padding = new RectOffset(16, 16, 10, 10);
            }
            toastStyle.fontSize = Mathf.Max(14, Screen.height / 45);
            float w = Mathf.Min(Screen.width - 40, Screen.width * 0.6f);
            float h = toastStyle.CalcHeight(new GUIContent(toastText), w) + 4;
            var rect = new Rect((Screen.width - w) / 2f, Screen.height * 0.82f - h, w, h);
            var old = GUI.color;
            GUI.color = toastError ? new Color(1f, 0.6f, 0.6f, 0.95f) : new Color(1f, 1f, 1f, 0.95f);
            GUI.Box(rect, toastText, toastStyle);
            GUI.Box(rect, toastText, toastStyle); // draw twice for a more opaque background
            GUI.color = old;
        }
    }

    // ---------------------------------------------------------------------- Harmony patches

    [HarmonyPatch(typeof(RagdollCustomization), "ApplyPreset")]
    internal static class Patch_ApplyPreset
    {
        private static void Postfix(RagdollCustomization __instance)
        {
            try { VrmAvatar.OnPresetApplied(__instance, __instance.preset); }
            catch (Exception e) { Plugin.Log.LogError("VRM apply failed: " + e); }
        }
    }

    [HarmonyPatch(typeof(CustomizationRootMenu), "OnGotFocus")]
    internal static class Patch_RootMenuFocus
    {
        private static void Postfix(CustomizationRootMenu __instance)
        {
            try { MenuInjector.Inject(__instance); }
            catch (Exception e) { Plugin.Log.LogError("Adding IMPORT VRM button failed: " + e); }
        }
    }

    [HarmonyPatch(typeof(PresetRepository), "DeletePreset")]
    internal static class Patch_DeletePreset
    {
        private static void Postfix(RagdollPresetMetadata preset)
        {
            try { VrmLibrary.OnPresetDeleted(preset); }
            catch (Exception e) { Plugin.Log.LogError("VRM cleanup failed: " + e); }
        }
    }

    [HarmonyPatch(typeof(CustomizationPresetMenu), "OnGotFocus")]
    internal static class Patch_PresetMenuFocus
    {
        private static void Postfix(CustomizationPresetMenu __instance)
        {
            try { OnlineLook.Inject(__instance); }
            catch (Exception e) { Plugin.Log.LogError("Adding SET AS ONLINE LOOK button failed: " + e); }
        }
    }

    [HarmonyPatch(typeof(CustomizationPresetMenu), "BindButtons")]
    internal static class Patch_PresetMenuButtons
    {
        private static void Postfix(CustomizationPresetMenu __instance)
        {
            try { OnlineLook.Refresh(__instance); }
            catch (Exception e) { Plugin.Log.LogError("Online look button update failed: " + e); }
        }
    }

    [HarmonyPatch(typeof(CustomizationPresetMenuItem), "Bind")]
    internal static class Patch_PresetItemBind
    {
        private static void Postfix(CustomizationPresetMenuItem __instance, object data)
        {
            try { OnlineLook.DecorateItem(__instance, data); }
            catch (Exception e) { Plugin.Log.LogError("Preset label update failed: " + e); }
        }
    }

    // Wearing a VRM preset: make sure it carries the current online look before the game saves it as your skin.
    [HarmonyPatch(typeof(PresetRepository), "SelectSkinPreset")]
    internal static class Patch_SelectSkinPreset
    {
        private static void Prefix(RagdollPresetMetadata preset)
        {
            try { OnlineLook.ApplyTo(preset); }
            catch (Exception e) { Plugin.Log.LogError("Online look apply failed: " + e); }
        }
    }

    // Falling out of the world. Runs on the host / in single player (clients detect respawns themselves).
    // The end of a level is also a "fall" in the game; that case is recognised with the game's own condition.
    [HarmonyPatch(typeof(Game), "Fall")]
    internal static class Patch_GameFall
    {
        private static void Prefix(Game __instance, HumanBase humanBase, bool drown)
        {
            try
            {
                if (ReplayRecorder.isPlaying || Multiplayer.NetGame.isClient) return;
                var g = __instance;
                bool levelEnd = g.passedLevel && ((g.currentLevelNumber >= 0 && g.levels != null && g.currentLevelNumber < g.levels.Length) ||
                                                  g.workshopLevel != null || g.currentLevelType == WorkshopItemSource.EditorPick);
                if (levelEnd) return;
                if (drown && !Plugin.CfgOutfitDrowning.Value) return;
                VrmAvatar.OnFellOut(humanBase as Human);
            }
            catch (Exception e) { Plugin.Log.LogError("Fall outfit failed: " + e); }
        }
    }

    // While the FALL OUTFIT window is open, the game's menus must not react to Escape / controller back or to clicks
    // underneath the window. Skipping these updates pauses that input without changing any menu state.
    [HarmonyPatch(typeof(MenuSystem), "Update")]
    internal static class Patch_MenuSystemUpdate
    {
        private static bool Prefix() { return !Outfit.IsOpen; }
    }

    [HarmonyPatch(typeof(UnityEngine.EventSystems.EventSystem), "Update")]
    internal static class Patch_EventSystemUpdate
    {
        private static bool Prefix() { return !Outfit.IsOpen; }
    }
}
