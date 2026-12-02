using System;
using System.Collections.Generic;
using UnityEngine;

namespace HFFVRoid
{
    /// <summary>Body regions that get separate animation weights.</summary>
    internal enum AnimRegion
    {
        Spine, Head, ShoulderL, ShoulderR, ArmL, ArmR, FingersL, FingersR, Legs, Toes, Count
    }

    /// <summary>
    /// A Mixamo clip bound to one VRM model. Gives, for every animated VRM bone, its rotation relative to the hips
    /// at a given time, so it can be layered on top of whatever pose the physics ragdoll produces.
    ///
    /// Retargeting is rotation-only and rest-relative (both skeletons rest in a T-pose):
    ///   vrmBone(t) = A * mixamoBone(t) * inv(mixamoRest) * inv(A) * vrmRest
    /// where A turns the Mixamo character to face like the VRM. Only the part relative to the hips is used.
    /// </summary>
    internal sealed class AnimBinding
    {
        internal struct Entry
        {
            public int[] Path;        // VRM bone path (VrmModel.Resolve)
            public string VrmName;
            public int ClipBone;
            public Quaternion Offset;
            public AnimRegion Region;
        }

        public FbxClip Clip;
        public Entry[] Entries;      // parent-first
        public int HipsBone;
        public Quaternion HipsOffset;

        private static readonly string[,] Map =
        {
            { "Hips", "hips" }, { "Spine", "spine" }, { "Spine1", "chest" }, { "Spine2", "upperChest" },
            { "Neck", "neck" }, { "Head", "head" },
            { "LeftShoulder", "leftShoulder" }, { "LeftArm", "leftUpperArm" }, { "LeftForeArm", "leftLowerArm" }, { "LeftHand", "leftHand" },
            { "RightShoulder", "rightShoulder" }, { "RightArm", "rightUpperArm" }, { "RightForeArm", "rightLowerArm" }, { "RightHand", "rightHand" },
            { "LeftUpLeg", "leftUpperLeg" }, { "LeftLeg", "leftLowerLeg" }, { "LeftFoot", "leftFoot" }, { "LeftToeBase", "leftToes" },
            { "RightUpLeg", "rightUpperLeg" }, { "RightLeg", "rightLowerLeg" }, { "RightFoot", "rightFoot" }, { "RightToeBase", "rightToes" },
        };

        private static readonly string[] Fingers = { "Index", "Middle", "Ring", "Pinky" };
        private static readonly string[] FingersVrm = { "Index", "Middle", "Ring", "Little" };

        public static readonly string[] RequiredClipBones = { "Hips", "Spine", "Head", "LeftArm", "RightArm", "LeftUpLeg", "RightUpLeg" };

        /// <summary>Mixamo bone name -> VRM humanoid bone name for this model.</summary>
        private static Dictionary<string, string> NameMap(VrmModel model)
        {
            var d = new Dictionary<string, string>();
            for (int i = 0; i < Map.GetLength(0); i++) d[Map[i, 0]] = Map[i, 1];
            bool vrm1 = model.Info.SpecMajor >= 1;
            foreach (var side in new[] { "Left", "Right" })
            {
                string s = side == "Left" ? "left" : "right";
                d[side + "HandThumb1"] = s + (vrm1 ? "ThumbMetacarpal" : "ThumbProximal");
                d[side + "HandThumb2"] = s + (vrm1 ? "ThumbProximal" : "ThumbIntermediate");
                d[side + "HandThumb3"] = s + "ThumbDistal";
                for (int f = 0; f < Fingers.Length; f++)
                {
                    d[side + "Hand" + Fingers[f] + "1"] = s + FingersVrm[f] + "Proximal";
                    d[side + "Hand" + Fingers[f] + "2"] = s + FingersVrm[f] + "Intermediate";
                    d[side + "Hand" + Fingers[f] + "3"] = s + FingersVrm[f] + "Distal";
                }
            }
            // A VRM without upperChest: let its chest follow the top of the Mixamo spine.
            if (!model.HumanBones.ContainsKey("upperChest")) { d.Remove("Spine1"); d["Spine2"] = "chest"; }
            return d;
        }

        private static AnimRegion RegionOf(string vrmName)
        {
            bool left = vrmName.StartsWith("left");
            if (vrmName == "spine" || vrmName == "chest" || vrmName == "upperChest") return AnimRegion.Spine;
            if (vrmName == "neck" || vrmName == "head") return AnimRegion.Head;
            if (vrmName.EndsWith("Shoulder")) return left ? AnimRegion.ShoulderL : AnimRegion.ShoulderR;
            if (vrmName.EndsWith("UpperArm") || vrmName.EndsWith("LowerArm") || vrmName.EndsWith("Hand")) return left ? AnimRegion.ArmL : AnimRegion.ArmR;
            if (vrmName.EndsWith("Toes")) return AnimRegion.Toes;
            if (vrmName.EndsWith("Leg") || vrmName.EndsWith("Foot")) return AnimRegion.Legs;
            return left ? AnimRegion.FingersL : AnimRegion.FingersR;
        }

        /// <summary>Checks a clip looks like a Mixamo humanoid. Throws a readable message if not.</summary>
        public static void Validate(FbxClip clip)
        {
            foreach (var b in RequiredClipBones)
                if (clip.Find(b) == null)
                {
                    var sample = new List<string>();
                    foreach (var bone in clip.Bones) { if (sample.Count >= 8) break; sample.Add(bone.Name); }
                    throw new Exception("Couldn't find a '" + b + "' bone in this animation. Supported rigs: Mixamo, VRoid and " +
                                        "standard humanoid bone names. First bones in the file: " + string.Join(", ", sample.ToArray()) + ".");
                }
        }

        /// <summary>Binds a clip to a VRM. Uses the model's template, which always stands in its rest pose.</summary>
        public static AnimBinding Create(FbxClip clip, VrmModel model)
        {
            Validate(clip);
            var root = model.Template.transform;
            Func<string, Transform> vb = n =>
            {
                int[] p;
                return model.HumanBones.TryGetValue(n, out p) ? VrmModel.Resolve(root, p) : null;
            };
            Func<string, FbxClip.Bone> cb = clip.Find;

            // Facing frames of both skeletons in rest
            Quaternion mFrame = Frame(cb("Hips").RestPos, cb("Head").RestPos, cb("LeftArm").RestPos, cb("RightArm").RestPos);
            Quaternion vFrame = Frame(vb("hips").position, vb("head").position, vb("leftUpperArm").position, vb("rightUpperArm").position);
            Quaternion invA = Quaternion.Inverse(vFrame * Quaternion.Inverse(mFrame)); // VRM space -> Mixamo space

            var b = new AnimBinding { Clip = clip };
            var names = NameMap(model);
            var list = new List<KeyValuePair<int, Entry>>(); // (depth, entry) for parent-first order
            foreach (var kv in names)
            {
                var src = cb(kv.Key);
                var dst = vb(kv.Value);
                if (src == null || dst == null) continue;
                var e = new Entry
                {
                    Path = VrmModel.PathOf(dst, root),
                    VrmName = kv.Value,
                    ClipBone = clip.Bones.IndexOf(src),
                    Offset = Quaternion.Inverse(src.RestWorld) * invA * dst.rotation,
                    Region = RegionOf(kv.Value),
                };
                if (kv.Value == "hips")
                {
                    b.HipsBone = e.ClipBone;
                    b.HipsOffset = e.Offset;
                    continue; // the physics ragdoll always owns the hips
                }
                list.Add(new KeyValuePair<int, Entry>(e.Path.Length, e));
            }
            list.Sort((x, y) => x.Key.CompareTo(y.Key));
            b.Entries = new Entry[list.Count];
            for (int i = 0; i < list.Count; i++) b.Entries[i] = list[i].Value;
            return b;
        }

        private static Quaternion Frame(Vector3 hips, Vector3 head, Vector3 leftArm, Vector3 rightArm)
        {
            Vector3 up = (head - hips).normalized;
            Vector3 right = (rightArm - leftArm).normalized;
            return Quaternion.LookRotation(Vector3.Cross(right, up), up);
        }

        private static Quaternion SampleBone(FbxClip.Bone bone, float frame)
        {
            int n = bone.Frames.Length;
            if (n == 1) return bone.Frames[0];
            frame = Mathf.Repeat(frame, n - 1);
            int i = (int)frame;
            return Quaternion.Slerp(bone.Frames[i], bone.Frames[Mathf.Min(i + 1, n - 1)], frame - i);
        }

        /// <summary>Rotation of entry e relative to the VRM hips at normalized time (0..1, looping).</summary>
        public Quaternion HipsRelative(int e, float phase, ref Quaternion invHips, ref bool haveHips)
        {
            float frame = phase * (Clip.FrameCount - 1);
            if (!haveHips)
            {
                invHips = Quaternion.Inverse(SampleBone(Clip.Bones[HipsBone], frame) * HipsOffset);
                haveHips = true;
            }
            var en = Entries[e];
            return invHips * (SampleBone(Clip.Bones[en.ClipBone], frame) * en.Offset);
        }
    }

    /// <summary>
    /// Layers idle / walk clips onto a posed VRM instance. Purely visual: it only rotates the VRM's own bones
    /// after the ragdoll has posed them, and never touches the game's physics.
    /// </summary>
    internal sealed class AnimLayer
    {
        private struct Target
        {
            public Transform T;
            public Quaternion RestLocal;
            public bool PhysicsDriven;
            public AnimRegion Region;
            public int IdleEntry, WalkEntry; // -1 if not in that clip
        }

        private readonly AnimBinding idle, walk;
        private readonly Target[] targets;
        private readonly Transform hips;
        private float idlePhase, walkPhase;
        private Quaternion[] physicsPose;
        private Quaternion hipsRest = Quaternion.identity; // VRM hips rotation in the model's rest pose
        private Vector3 modelForward = Vector3.forward;   // VRM facing direction in model space

        /// <param name="instance">The VRM instance (a clone of the model template).</param>
        /// <param name="physicsBones">Names of the VRM humanoid bones the ragdoll drives.</param>
        public AnimLayer(AnimBinding idle, AnimBinding walk, VrmModel model, Transform instance, ICollection<string> physicsBones)
        {
            this.idle = idle;
            this.walk = walk;
            var templateRoot = model.Template.transform;
            int[] hp;
            if (model.HumanBones.TryGetValue("hips", out hp)) hips = VrmModel.Resolve(instance, hp);
            try
            {
                Func<string, Transform> tb = n => { int[] p; return model.HumanBones.TryGetValue(n, out p) ? VrmModel.Resolve(templateRoot, p) : null; };
                Transform th = tb("hips"), thd = tb("head"), tl = tb("leftUpperArm"), tr = tb("rightUpperArm");
                hipsRest = th.rotation;
                Vector3 up = (thd.position - th.position).normalized, right = (tr.position - tl.position).normalized;
                Vector3 f = Vector3.Cross(right, up);
                f.y = 0f;
                if (f.sqrMagnitude > 1e-6f) modelForward = f.normalized;
            }
            catch { }
            var names = new List<string>();
            var paths = new Dictionary<string, int[]>();
            foreach (var bnd in new[] { idle, walk })
            {
                if (bnd == null) continue;
                foreach (var e in bnd.Entries)
                    if (!paths.ContainsKey(e.VrmName)) { paths[e.VrmName] = e.Path; names.Add(e.VrmName); }
            }
            // Physics-driven bones are included even without animation, so their ragdoll pose can be restored
            // after a parent above them was reset or animated.
            foreach (var n in physicsBones)
            {
                int[] p;
                if (n != "hips" && !paths.ContainsKey(n) && model.HumanBones.TryGetValue(n, out p)) { paths[n] = p; names.Add(n); }
            }
            names.Sort((a, b) => paths[a].Length.CompareTo(paths[b].Length)); // parent-first
            var list = new List<Target>();
            foreach (var n in names)
            {
                var t = VrmModel.Resolve(instance, paths[n]);
                var rest = VrmModel.Resolve(templateRoot, paths[n]);
                if (t == null || rest == null) continue;
                list.Add(new Target
                {
                    T = t,
                    RestLocal = rest.localRotation,
                    PhysicsDriven = physicsBones.Contains(n),
                    Region = idle != null ? RegionFor(idle, n, walk) : RegionFor(walk, n, null),
                    IdleEntry = IndexOf(idle, n),
                    WalkEntry = IndexOf(walk, n),
                });
            }
            targets = list.ToArray();
            physicsPose = new Quaternion[targets.Length];
            idlePhase = 0f;
            walkPhase = 0f;
        }

        private static AnimRegion RegionFor(AnimBinding a, string n, AnimBinding b)
        {
            foreach (var bnd in new[] { a, b })
            {
                if (bnd == null) continue;
                foreach (var e in bnd.Entries) if (e.VrmName == n) return e.Region;
            }
            return AnimRegion.FingersL;
        }

        private static int IndexOf(AnimBinding b, string n)
        {
            if (b == null) return -1;
            for (int i = 0; i < b.Entries.Length; i++) if (b.Entries[i].VrmName == n) return i;
            return -1;
        }

        /// <summary>
        /// Advances the clips and blends them onto the current pose.
        /// </summary>
        /// <param name="walkBlend">0 = idle clip, 1 = walk clip.</param>
        /// <param name="walkRate">Walk playback speed multiplier.</param>
        /// <param name="weights">Per-region blend weights (0 = pure physics pose, 1 = pure animation), indexed by AnimRegion.</param>
        /// <param name="steady">0..1: how much to replace the ragdoll's hip sway with an upright hips orientation that
        /// only keeps the facing direction (removes the game character's wobble).</param>
        public void Apply(float dt, float walkBlend, float walkRate, float[] weights, float steady = 0f)
        {
            if (hips == null) return;
            if (idle != null && idle.Clip.Length > 0) idlePhase = Mathf.Repeat(idlePhase + dt / idle.Clip.Length, 1f);
            if (walk != null && walk.Clip.Length > 0) walkPhase = Mathf.Repeat(walkPhase + dt * walkRate / walk.Clip.Length, 1f);
            if (idle == null) walkBlend = 1f;
            if (walk == null) walkBlend = 0f;

            Quaternion hipsRot = hips.rotation;
            // Remember the ragdoll pose before anything above these bones changes.
            for (int i = 0; i < targets.Length; i++)
                if (targets[i].PhysicsDriven && targets[i].T != null) physicsPose[i] = targets[i].T.rotation;
            if (steady > 0.001f)
            {
                // Facing direction of the ragdoll's hips, flattened onto the ground plane.
                Vector3 f = hips.rotation * Quaternion.Inverse(hipsRest) * modelForward;
                f.y = 0f;
                if (f.sqrMagnitude > 1e-4f)
                {
                    Quaternion upright = Quaternion.LookRotation(f.normalized, Vector3.up) *
                                         Quaternion.Inverse(Quaternion.LookRotation(modelForward, Vector3.up)) * hipsRest;
                    hips.rotation = Quaternion.Slerp(hips.rotation, upright, Mathf.Clamp01(steady));
                    hipsRot = hips.rotation;
                }
            }
            Quaternion invIdle = Quaternion.identity, invWalk = Quaternion.identity;
            bool haveIdle = false, haveWalk = false;
            for (int i = 0; i < targets.Length; i++)
            {
                var t = targets[i];
                if (t.T == null) continue;
                // Start from the physics pose: the ragdoll's rotation for driven bones, the rest pose relative to the
                // parent for the others (which would otherwise keep last frame's animated rotation).
                if (t.PhysicsDriven) t.T.rotation = physicsPose[i];
                else t.T.localRotation = t.RestLocal;
                float w = weights[(int)t.Region];
                if (w <= 0.001f) continue;

                Quaternion rel;
                bool hasIdle = t.IdleEntry >= 0 && walkBlend < 0.999f;
                bool hasWalk = t.WalkEntry >= 0 && walkBlend > 0.001f;
                if (hasIdle && hasWalk)
                    rel = Quaternion.Slerp(idle.HipsRelative(t.IdleEntry, idlePhase, ref invIdle, ref haveIdle),
                        walk.HipsRelative(t.WalkEntry, walkPhase, ref invWalk, ref haveWalk), walkBlend);
                else if (hasIdle) rel = idle.HipsRelative(t.IdleEntry, idlePhase, ref invIdle, ref haveIdle);
                else if (hasWalk) rel = walk.HipsRelative(t.WalkEntry, walkPhase, ref invWalk, ref haveWalk);
                else continue;

                t.T.rotation = Quaternion.Slerp(t.T.rotation, hipsRot * rel, Mathf.Clamp01(w));
            }
        }
    }
}
