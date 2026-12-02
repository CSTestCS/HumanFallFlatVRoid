using System;
using System.Collections.Generic;
using System.IO;

namespace HFFVRoid
{
    /// <summary>
    /// Imported Mixamo clips: BepInEx/VRoid/Animations/idle.fbx and walk.fbx (shared by all VRM avatars).
    /// </summary>
    internal static class AnimLibrary
    {
        public enum Slot { Idle, Walk }

        private static FbxClip idle, walk;
        private static bool loaded;
        private static readonly Dictionary<string, AnimBinding> bindings = new Dictionary<string, AnimBinding>();

        /// <summary>Bumped whenever clips change so avatars rebuild their animation layer.</summary>
        public static int Version { get; private set; }

        public static string Dir { get { return Path.Combine(VrmLibrary.RootDir, "Animations"); } }
        public static string PathOf(Slot s) { return Path.Combine(Dir, s == Slot.Idle ? "idle.fbx" : "walk.fbx"); }

        private static void EnsureLoaded()
        {
            if (loaded) return;
            loaded = true;
            idle = TryLoad(Slot.Idle);
            walk = TryLoad(Slot.Walk);
        }

        private static FbxClip TryLoad(Slot s)
        {
            string p = PathOf(s);
            if (!File.Exists(p)) return null;
            try
            {
                var c = FbxReader.Load(File.ReadAllBytes(p), s.ToString());
                AnimBinding.Validate(c);
                Plugin.Log.LogInfo(string.Format("Loaded {0} animation ({1} bones, {2:0.0}s).", s, c.Bones.Count, c.Length));
                return c;
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Could not load " + p + ": " + e.Message);
                return null;
            }
        }

        public static bool HasAny { get { EnsureLoaded(); return idle != null || walk != null; } }

        /// <summary>Binding of a clip to a VRM model (cached per model).</summary>
        public static AnimBinding Binding(Slot s, VrmModel model, string modelKey)
        {
            EnsureLoaded();
            var clip = s == Slot.Idle ? idle : walk;
            if (clip == null || model == null) return null;
            string key = modelKey + "|" + s + "|" + Version;
            AnimBinding b;
            if (bindings.TryGetValue(key, out b)) return b;
            try
            {
                b = AnimBinding.Create(clip, model);
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Could not apply the " + s + " animation to '" + model.Info.Title + "': " + e.Message);
                b = null;
            }
            bindings[key] = b;
            return b;
        }

        /// <summary>Validates and stores a Mixamo FBX in the given slot. Throws with a readable message.</summary>
        public static void Import(string source, Slot s)
        {
            byte[] data = File.ReadAllBytes(source);
            var clip = FbxReader.Load(data, s.ToString());
            AnimBinding.Validate(clip);
            Directory.CreateDirectory(Dir);
            File.WriteAllBytes(PathOf(s), data);
            if (s == Slot.Idle) idle = clip; else walk = clip;
            loaded = true;
            bindings.Clear();
            Version++;
            Plugin.Log.LogInfo("Imported " + s + " animation from " + source + ".");
        }

        /// <summary>Picks up .fbx files dropped into BepInEx/VRoid/Import ("walk"/"run" in the name = walk, else idle).</summary>
        public static void ImportDropFolder()
        {
            string[] files;
            try { files = Directory.GetFiles(VrmLibrary.ImportDir, "*.fbx"); }
            catch { return; }
            foreach (var f in files)
            {
                string n = Path.GetFileNameWithoutExtension(f).ToLowerInvariant();
                var slot = n.Contains("walk") || n.Contains("run") ? Slot.Walk : Slot.Idle;
                string sub = "imported";
                try
                {
                    Import(f, slot);
                    Plugin.Toast("Imported " + Path.GetFileName(f) + " as the " + slot.ToString().ToLowerInvariant() + " animation.", false);
                }
                catch (Exception e)
                {
                    sub = "failed";
                    Plugin.Toast("Could not import " + Path.GetFileName(f) + ": " + e.Message, true);
                }
                try
                {
                    string dir = Path.Combine(VrmLibrary.ImportDir, sub);
                    Directory.CreateDirectory(dir);
                    string target = Path.Combine(dir, Path.GetFileName(f));
                    if (File.Exists(target)) File.Delete(target);
                    File.Move(f, target);
                }
                catch { }
            }
        }
    }
}
