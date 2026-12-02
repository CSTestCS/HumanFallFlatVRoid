using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.EventSystems;

namespace HFFVRoid
{
    /// <summary>
    /// "Fall outfit": every time a VRM-wearing character falls out of the world (not at the end of a level), one
    /// outfit part the player allowed is hidden. Parts are the VRM's meshes / material slots. The allowed list is
    /// stored per avatar in BepInEx/VRoid/Models/&lt;sha1&gt;.outfit.txt. With nothing allowed, or everything allowed
    /// already hidden, nothing happens. Hidden parts come back when a new level loads.
    /// </summary>
    internal static class Outfit
    {
        internal sealed class Part
        {
            public string Key;          // "<renderer object name>#<submesh index>"
            public string Label;        // shown in the menu
            public string RendererName;
            public int SubMesh;
        }

        private static readonly Dictionary<VrmModel, List<Part>> partsCache = new Dictionary<VrmModel, List<Part>>();
        private static readonly Dictionary<string, HashSet<string>> allowedCache = new Dictionary<string, HashSet<string>>();

        public static List<Part> PartsOf(VrmModel model)
        {
            List<Part> list;
            if (partsCache.TryGetValue(model, out list)) return list;
            list = new List<Part>();
            foreach (var r in model.Template.GetComponentsInChildren<Renderer>(true))
            {
                Mesh mesh = null;
                var smr = r as SkinnedMeshRenderer;
                if (smr != null) mesh = smr.sharedMesh;
                else
                {
                    var mf = r.GetComponent<MeshFilter>();
                    if (mf != null) mesh = mf.sharedMesh;
                }
                if (mesh == null) continue;
                var mats = r.sharedMaterials;
                for (int i = 0; i < mesh.subMeshCount; i++)
                {
                    string mat = i < mats.Length && mats[i] != null ? mats[i].name : "part " + (i + 1);
                    list.Add(new Part
                    {
                        Key = r.gameObject.name + "#" + i,
                        Label = Clean(mat),
                        RendererName = r.gameObject.name,
                        SubMesh = i
                    });
                }
            }
            // Same label twice (double-sided copies, or two meshes sharing a material): merge into one part.
            var merged = new List<Part>();
            var byLabel = new Dictionary<string, List<Part>>();
            foreach (var p in list)
            {
                List<Part> group;
                if (!byLabel.TryGetValue(p.Label, out group)) { group = new List<Part>(); byLabel[p.Label] = group; merged.Add(p); }
                group.Add(p);
            }
            groups[model] = byLabel;
            partsCache[model] = merged;
            return merged;
        }

        // All mesh slots that make up a (merged) part.
        private static readonly Dictionary<VrmModel, Dictionary<string, List<Part>>> groups = new Dictionary<VrmModel, Dictionary<string, List<Part>>>();

        public static List<Part> SlotsOf(VrmModel model, Part part)
        {
            PartsOf(model);
            Dictionary<string, List<Part>> g;
            List<Part> slots;
            if (groups.TryGetValue(model, out g) && g.TryGetValue(part.Label, out slots)) return slots;
            return new List<Part> { part };
        }

        /// <summary>Readable name: "N00_002_01_Tops_01_CLOTH (Instance)" -> "Tops 01 CLOTH".</summary>
        private static string Clean(string s)
        {
            s = s.Replace("(Instance)", "").Trim();
            s = Regex.Replace(s, @"^N\d+_\d+_\d+_", "");
            s = s.Replace('_', ' ').Trim();
            return s.Length == 0 ? "part" : s;
        }

        private static string AllowedFile(string hash) { return Path.Combine(VrmLibrary.ModelsDir, hash + ".outfit.txt"); }

        public static HashSet<string> Allowed(string hash)
        {
            HashSet<string> set;
            if (allowedCache.TryGetValue(hash, out set)) return set;
            set = new HashSet<string>();
            try
            {
                string f = AllowedFile(hash);
                if (File.Exists(f))
                    foreach (var line in File.ReadAllLines(f))
                        if (line.Trim().Length > 0) set.Add(line.Trim());
            }
            catch (Exception e) { Plugin.Log.LogWarning("Could not read outfit settings: " + e.Message); }
            allowedCache[hash] = set;
            return set;
        }

        public static void SaveAllowed(string hash, HashSet<string> labels)
        {
            allowedCache[hash] = new HashSet<string>(labels);
            try
            {
                VrmLibrary.EnsureDirs();
                File.WriteAllLines(AllowedFile(hash), new List<string>(labels).ToArray());
            }
            catch (Exception e) { Plugin.Log.LogWarning("Could not save outfit settings: " + e.Message); }
        }

        /// <summary>
        /// The next part to hide, or null if none is left. Order is a fixed shuffle per avatar so every player who has
        /// the same VRM sees the same parts disappear.
        /// </summary>
        public static Part Next(VrmModel model, string hash, ICollection<string> hiddenLabels)
        {
            var allowed = Allowed(hash);
            if (allowed.Count == 0) return null;
            Part best = null;
            uint bestKey = uint.MaxValue;
            foreach (var p in PartsOf(model))
            {
                if (!allowed.Contains(p.Label) || hiddenLabels.Contains(p.Label)) continue;
                uint k = Fnv(hash + "|" + p.Label);
                if (best == null || k < bestKey) { best = p; bestKey = k; }
            }
            return best;
        }

        private static uint Fnv(string s)
        {
            uint h = 2166136261;
            foreach (char c in s) { h ^= c; h *= 16777619; }
            return h;
        }

        // ------------------------------------------------------------------ menu (IMGUI window)

        private static bool open;
        private static VrmAvatar target;
        private static List<Part> menuParts;
        private static HashSet<string> menuAllowed;
        private static Vector2 scroll;
        private static EventSystem pausedEvents;
        private static bool pausedMenu;

        public static bool IsOpen { get { return open; } }

        public static void OpenMenu()
        {
            var cc = CustomizationController.instance;
            var avatar = cc != null && cc.activeCustomization != null ? cc.activeCustomization.GetComponent<VrmAvatar>() : null;
            if (avatar == null || avatar.Model == null)
            {
                Plugin.Toast("Wear a VRM avatar first (LOAD PRESET > pick your VRM > LOAD), then open FALL OUTFIT.", true);
                return;
            }
            target = avatar;
            menuParts = PartsOf(avatar.Model);
            menuAllowed = new HashSet<string>(Allowed(avatar.Hash));
            scroll = Vector2.zero;
            open = true;
            // Keep the game's menu from reacting underneath the window.
            if (MenuSystem.instance != null && MenuSystem.instance.enabled) { MenuSystem.instance.enabled = false; pausedMenu = true; }
            pausedEvents = EventSystem.current;
            if (pausedEvents != null) pausedEvents.enabled = false;
        }

        private static void Close(bool save)
        {
            if (save && target != null && target.Hash != null) SaveAllowed(target.Hash, menuAllowed);
            if (target != null) target.ResetOutfit();
            open = false;
            target = null;
            if (pausedEvents != null) pausedEvents.enabled = true;
            pausedEvents = null;
            if (pausedMenu && MenuSystem.instance != null) MenuSystem.instance.enabled = true;
            pausedMenu = false;
            if (save) Plugin.Toast(menuAllowed.Count == 0
                ? "No parts selected: falling won't change your outfit."
                : menuAllowed.Count + " part(s) can now fall off when you fall out of the world.", false);
        }

        private static GUIStyle label, title, toggle, button;

        public static void DrawGUI()
        {
            if (!open) return;
            if (target == null || target.Model == null) { Close(false); return; }
            float scale = Mathf.Max(1f, Screen.height / 1080f);
            var oldMatrix = GUI.matrix;
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(scale, scale, 1f));
            float w = Mathf.Min(760f, Screen.width / scale - 40f), h = Mathf.Min(820f, Screen.height / scale - 40f);
            var rect = new Rect((Screen.width / scale - w) / 2f, (Screen.height / scale - h) / 2f, w, h);
            if (title == null)
            {
                title = new GUIStyle(GUI.skin.label) { fontSize = 26, fontStyle = FontStyle.Bold, wordWrap = true };
                label = new GUIStyle(GUI.skin.label) { fontSize = 17, wordWrap = true };
                toggle = new GUIStyle(GUI.skin.toggle) { fontSize = 19 };
                toggle.padding.left += 6;
                button = new GUIStyle(GUI.skin.button) { fontSize = 18, fixedHeight = 42 };
            }
            GUI.Box(rect, "");
            GUI.Box(rect, "");
            GUILayout.BeginArea(new Rect(rect.x + 20, rect.y + 16, rect.width - 40, rect.height - 32));
            GUILayout.Label("FALL OUTFIT - " + target.Model.Info.Title, title);
            GUILayout.Label("Each time you fall out of the world, one checked part disappears (falling into the end-of-level " +
                            "void doesn't count). Nothing happens when no part is checked or every checked part is gone. " +
                            "Your outfit is restored when a new level loads.", label);
            GUILayout.Space(8);
            scroll = GUILayout.BeginScrollView(scroll, GUILayout.ExpandHeight(true));
            foreach (var p in menuParts)
            {
                bool on = menuAllowed.Contains(p.Label);
                bool now = GUILayout.Toggle(on, "  " + p.Label, toggle, GUILayout.Height(34));
                if (now != on) { if (now) menuAllowed.Add(p.Label); else menuAllowed.Remove(p.Label); }
            }
            GUILayout.EndScrollView();
            GUILayout.Space(8);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Check all", button)) foreach (var p in menuParts) menuAllowed.Add(p.Label);
            if (GUILayout.Button("Uncheck all", button)) menuAllowed.Clear();
            if (GUILayout.Button("Try a fall", button))
            {
                // Preview on the Customize screen with the unsaved selection.
                var saved = new HashSet<string>(Allowed(target.Hash));
                allowedCache[target.Hash] = new HashSet<string>(menuAllowed);
                if (!target.LoseNextPart(true)) Plugin.Toast("Nothing left to hide with this selection.", false);
                allowedCache[target.Hash] = saved;
            }
            if (GUILayout.Button("Restore", button)) target.ResetOutfit();
            GUILayout.EndHorizontal();
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Save", button)) Close(true);
            if (GUILayout.Button("Cancel", button)) Close(false);
            GUILayout.EndHorizontal();
            GUILayout.EndArea();
            GUI.matrix = oldMatrix;
            if (Event.current.type == EventType.KeyDown && Event.current.keyCode == KeyCode.Escape) { Close(false); Event.current.Use(); }
        }
    }
}
