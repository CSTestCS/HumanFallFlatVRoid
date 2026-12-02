using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace HFFVRoid
{
    // Stand-ins for the BepInEx plugin statics the loader uses.
    internal sealed class Entry<T> { public T Value; public Entry(T v) { Value = v; } }
    internal sealed class Logger
    {
        public void LogInfo(object o) { Console.WriteLine("  [info] " + o); }
        public void LogWarning(object o) { Console.WriteLine("  [warn] " + o); }
        public void LogError(object o) { Console.WriteLine("  [error] " + o); }
    }
    internal static class Plugin
    {
        public static Logger Log = new Logger();
        public static Entry<string> CfgShaderNames = new Entry<string>("Standard");
        public static Entry<float> CfgShadeLift = new Entry<float>(0.35f);
    }

    internal static class Program
    {
        static int failures;
        static void Check(bool ok, string what) { if (!ok) { failures++; Console.WriteLine("  FAIL: " + what); } }

        /// <summary>
        /// Swings the arms and the hips around for two seconds while spring bones simulate, and returns how deep any
        /// spring joint got inside its colliders (measured against the generated body colliders).
        /// </summary>
        static float BodyMotionPenetration(byte[] vrm, bool bodyColliders)
        {
            var m = VrmLoader.Load(vrm, "motion");
            var root = m.Template.transform;
            Func<string, Transform> V = n => VrmModel.Resolve(root, m.HumanBones[n]);
            var probe = new SpringBoneSystem(m, root, 1f, true);      // measures against all colliders
            var sim = bodyColliders ? probe : new SpringBoneSystem(m, root, 1f, false);
            var la = V("leftUpperArm"); var ra = V("rightUpperArm"); var hips = V("hips");
            var ll = V("leftUpperLeg"); var rl = V("rightUpperLeg");
            Quaternion la0 = la.localRotation, ra0 = ra.localRotation, h0 = hips.localRotation, ll0 = ll.localRotation, rl0 = rl.localRotation;
            float worst = 0f;
            for (int f = 0; f < 120; f++)
            {
                float t = f / 60f;
                // arms sweep up/back through the hair and down through the skirt, legs kick, hips twist
                la.localRotation = Quaternion.AngleAxis(90f * (float)Math.Sin(t * 3), Vector3.forward) * Quaternion.AngleAxis(-70f * (float)Math.Abs(Math.Sin(t * 2)), Vector3.up) * la0;
                ra.localRotation = Quaternion.AngleAxis(-90f * (float)Math.Sin(t * 3 + 1), Vector3.forward) * Quaternion.AngleAxis(70f * (float)Math.Abs(Math.Sin(t * 2)), Vector3.up) * ra0;
                ll.localRotation = Quaternion.AngleAxis(60f * (float)Math.Sin(t * 5), Vector3.right) * ll0;
                rl.localRotation = Quaternion.AngleAxis(-60f * (float)Math.Sin(t * 5), Vector3.right) * rl0;
                hips.localRotation = Quaternion.AngleAxis(40f * (float)Math.Sin(t * 4), Vector3.up) * h0;
                sim.Update(1f / 60f);
                if (!bodyColliders) probe.CopyTailsFrom(sim);
                if (f > 30) worst = Math.Max(worst, probe.MaxPenetration());
            }
            return worst;
        }

        static float AngleBetween(Vector3 a, Vector3 b)
        {
            return (float)(Math.Acos(Math.Max(-1, Math.Min(1, Vector3.Dot(a.normalized, b.normalized)))) * 180 / Math.PI);
        }

        /// <summary>
        /// Uses one VRM's skeleton as a stand-in for the game's ragdoll (with random local axes on every segment and a
        /// rotated root, like the customization turntable) and checks that another VRM follows its poses.
        /// </summary>
        static void RetargetTest(string hffFile, string vrmFile)
        {
            Console.WriteLine("== retarget: " + Path.GetFileName(vrmFile) + " driven by " + Path.GetFileName(hffFile) + " skeleton");
            var hffModel = VrmLoader.Load(File.ReadAllBytes(hffFile), "hff");
            var ragdollRoot = new GameObject("ragdoll").transform;
            ragdollRoot.localPosition = new Vector3(3, 0.2f, -1);
            ragdollRoot.localRotation = Quaternion.AngleAxis(30, Vector3.up);
            hffModel.Template.transform.SetParent(ragdollRoot, false);
            var rnd = new Random(7);
            var segs = new Transform[Retargeter.Count];
            var src = new Transform[Retargeter.Count];
            var restPos = new Vector3[Retargeter.Count];
            var restRot = new Quaternion[Retargeter.Count];
            for (int i = 0; i < Retargeter.Count; i++)
            {
                var bone = VrmModel.Resolve(hffModel.Template.transform, hffModel.HumanBones[Retargeter.VrmNames[i]]);
                src[i] = bone;
                // segment with arbitrary local axes rigidly attached to the bone
                var seg = new GameObject("seg" + i).transform;
                seg.SetParent(bone, false);
                seg.localRotation = Quaternion.AngleAxis((float)rnd.NextDouble() * 360, new Vector3((float)rnd.NextDouble() - 0.5f, (float)rnd.NextDouble() - 0.5f, (float)rnd.NextDouble() - 0.5f));
                segs[i] = seg;
                restPos[i] = ragdollRoot.InverseTransformPoint(seg.position);
                restRot[i] = Quaternion.Inverse(ragdollRoot.rotation) * seg.rotation;
            }

            var vrm = VrmLoader.Load(File.ReadAllBytes(vrmFile), "vrm");
            var root = vrm.Template.transform;
            var vb = new Transform[Retargeter.Count];
            for (int i = 0; i < Retargeter.Count; i++)
            {
                int[] path;
                if (vrm.HumanBones.TryGetValue(Retargeter.VrmNames[i], out path)) vb[i] = VrmModel.Resolve(root, path);
            }
            // Head top of the stand-in "game character", in the ragdoll's rest space.
            var hffHead = VrmModel.Resolve(hffModel.Template.transform, hffModel.HumanBones["head"]);
            var hTopWorld = hffHead.TransformPoint(hffModel.HeadTopLocal);
            Vector3 hTopRest = ragdollRoot.InverseTransformPoint(hTopWorld);
            var rt = Retargeter.Create(restPos, restRot, segs, vb, root, ScaleMode.HeadTop, 1f, 0f, true,
                hTopRest, vrm.HeadTopLocal);
            var vHead = vb[3];
            rt.Apply();
            var vTopWorld = vHead.TransformPoint(vrm.HeadTopLocal);
            var upW = ragdollRoot.rotation * Vector3.up;
            float topGap = Vector3.Dot(vTopWorld - hTopWorld, upW);
            Console.WriteLine("  HeadTop scale " + rt.Scale.ToString("0.000") + ": head-top height difference " + topGap.ToString("0.0000") + " m");
            if (hffModel.HasHeadTop && vrm.HasHeadTop) Check(Math.Abs(topGap) < 0.01f, "HeadTop: head tops level");
            Func<Transform[], int, int, Vector3> Dir = (arr, a, b) => arr[b].position - arr[a].position;
            Action<string> Compare = label =>
            {
                rt.Apply();
                float worst = 0; string worstName = "";
                int[,] limbs = { { 0, 3 }, { 4, 5 }, { 5, 6 }, { 7, 8 }, { 8, 9 }, { 10, 11 }, { 11, 12 }, { 13, 14 }, { 14, 15 } };
                for (int k = 0; k < limbs.GetLength(0); k++)
                {
                    float ang = AngleBetween(Dir(src, limbs[k, 0], limbs[k, 1]), Dir(vb, limbs[k, 0], limbs[k, 1]));
                    if (ang > worst) { worst = ang; worstName = Retargeter.VrmNames[limbs[k, 0]] + "->" + Retargeter.VrmNames[limbs[k, 1]]; }
                }
                Vector3 hf = (src[12].position + src[15].position) * 0.5f, vf = (vb[12].position + vb[15].position) * 0.5f;
                Console.WriteLine("  " + label + ": worst limb direction error " + worst.ToString("0.0") + " deg (" + worstName + "), feet gap " + (hf - vf).magnitude.ToString("0.000") + " m, scale " + rt.Scale.ToString("0.000"));
                Check(worst < 3f, label + ": limbs follow the ragdoll");
                Check((hf - vf).magnitude < 0.05f, label + ": feet stay on the ragdoll's feet");
                // same facing: character's left hand on the same side
                var hRight = src[7].position - src[4].position; var vRight = vb[7].position - vb[4].position;
                Check(Vector3.Dot(hRight, vRight) > 0, label + ": left/right not mirrored");
            };
            Compare("rest pose");
            // Pose 1: arms down and forward, one knee bent
            src[4].rotation = Quaternion.AngleAxis(70, ragdollRoot.rotation * Vector3.forward) * src[4].rotation;
            src[7].rotation = Quaternion.AngleAxis(-40, ragdollRoot.rotation * Vector3.up) * src[7].rotation;
            src[8].rotation = Quaternion.AngleAxis(60, ragdollRoot.rotation * Vector3.up) * src[8].rotation;
            src[11].rotation = Quaternion.AngleAxis(-80, ragdollRoot.rotation * Vector3.right) * src[11].rotation;
            Compare("posed");
            // Pose 2: whole body falls flat on its face
            src[0].rotation = Quaternion.AngleAxis(90, ragdollRoot.rotation * Vector3.right) * src[0].rotation;
            src[0].position = src[0].position + new Vector3(0, -0.5f, 0.3f);
            Compare("fallen");
        }

        /// <summary>
        /// Loads a Mixamo FBX, checks its rest pose is a T-pose, binds it to a VRM and checks that, with full weight,
        /// the VRM's limbs point the same way (relative to the hips) as the Mixamo skeleton's, over the whole clip.
        /// </summary>
        static void AnimTest(string fbxFile, string vrmFile)
        {
            Console.WriteLine("== anim: " + Path.GetFileName(fbxFile) + " on " + Path.GetFileName(vrmFile));
            var clip = FbxReader.Load(File.ReadAllBytes(fbxFile), Path.GetFileName(fbxFile));
            Console.WriteLine("  bones=" + clip.Bones.Count + " frames=" + clip.FrameCount + " fps=" + clip.FrameRate + " length=" + clip.Length.ToString("0.00") + "s");
            AnimBinding.Validate(clip);
            Func<string, FbxClip.Bone> B = clip.Find;
            var la = B("LeftArm").RestPos; var lh = B("LeftHand").RestPos; var hips = B("Hips").RestPos; var head = B("Head").RestPos;
            float armTilt = AngleBetween(lh - la, new Vector3(lh.x - la.x, 0, lh.z - la.z));
            Console.WriteLine("  rest: left arm tilt from horizontal " + armTilt.ToString("0.0") + " deg, left hand x=" + lh.x.ToString("0.00"));
            Check(head.y > hips.y, "rest upright");
            Check(armTilt < 15f, "rest pose is a T-pose");
            float maxDiff = 0; string diffName = "";
            foreach (var bn in clip.Bones) { float a = Quaternion.Angle(bn.RestWorld, bn.LclRestWorld); if (a > maxDiff) { maxDiff = a; diffName = bn.Name; } }
            Console.WriteLine("  bind pose vs default transforms: max " + maxDiff.ToString("0.0") + " deg (" + diffName + ")");

            var model = VrmLoader.Load(File.ReadAllBytes(vrmFile), "vrm");
            var binding = AnimBinding.Create(clip, model);
            Check(binding.Entries.Length >= 15, "most bones bound (" + binding.Entries.Length + ")");
            var inst = model.Template.transform; // test on the template itself
            var physics = new HashSet<string>();
            var layer = new AnimLayer(binding, null, model, inst, physics);
            var weights = new float[(int)AnimRegion.Count];
            for (int i = 0; i < weights.Length; i++) weights[i] = 1f;
            Func<string, Transform> V = n => VrmModel.Resolve(inst, model.HumanBones[n]);
            // Mixamo -> VRM facing alignment for comparing directions
            Func<Vector3, Vector3, Vector3, Vector3, Quaternion> Frame = (hp, hd, l, r) =>
            {
                var up = (hd - hp).normalized; var rt = (r - l).normalized;
                return Quaternion.LookRotation(Vector3.Cross(rt, up), up);
            };
            string[,] limbs = { { "LeftArm", "LeftForeArm", "leftUpperArm", "leftLowerArm" }, { "RightForeArm", "RightHand", "rightLowerArm", "rightHand" },
                                { "LeftUpLeg", "LeftLeg", "leftUpperLeg", "leftLowerLeg" }, { "RightLeg", "RightFoot", "rightLowerLeg", "rightFoot" },
                                { "Spine", "Neck", "spine", "neck" } };
            float worst = 0; string worstName = "";
            // Facing alignment between the two rest poses (measured once, before the VRM is animated).
            var mFrame = Frame(B("Hips").RestPos, B("Head").RestPos, B("LeftArm").RestPos, B("RightArm").RestPos);
            var vFrame = Frame(V("hips").position, V("head").position, V("leftUpperArm").position, V("rightUpperArm").position);
            int steps = Math.Min(12, clip.FrameCount);
            for (int s = 0; s < steps; s++)
            {
                float t = clip.Length * s / steps;
                layer.Apply(s == 0 ? 0f : clip.Length / steps, 0f, 1f, weights);
                int f = (int)Math.Round(t * clip.FrameRate);
                // Mixamo world positions at frame f via forward kinematics from rest offsets
                var pos = new Vector3[clip.Bones.Count];
                for (int i = 0; i < clip.Bones.Count; i++)
                {
                    var b = clip.Bones[i];
                    if (b.Parent < 0) { pos[i] = b.RestPos; continue; }
                    var p = clip.Bones[b.Parent];
                    pos[i] = pos[b.Parent] + p.Frames[f] * b.LocalPos; // plain forward kinematics
                }
                Func<string, Vector3> MP = n => pos[clip.Bones.IndexOf(B(n))];
                // express both relative to their own hips orientation
                var mHipsInv = Quaternion.Inverse(B("Hips").Frames[f] * Quaternion.Inverse(B("Hips").RestWorld));
                var vHipsInv = Quaternion.Inverse(V("hips").rotation * Quaternion.Inverse(VrmModel.Resolve(model.Template.transform, model.HumanBones["hips"]).rotation));
                for (int k = 0; k < limbs.GetLength(0); k++)
                {
                    var md = mHipsInv * (MP(limbs[k, 1]) - MP(limbs[k, 0]));
                    var vd = vHipsInv * (V(limbs[k, 3]).position - V(limbs[k, 2]).position);
                    // rotate Mixamo direction into VRM facing
                    md = vFrame * Quaternion.Inverse(mFrame) * md;
                    float ang = AngleBetween(md, vd);
                    if (Environment.GetEnvironmentVariable("ANIMDEBUG") != null) Console.WriteLine("    f" + f + " " + limbs[k, 2] + " " + ang.ToString("0.0") + " m=" + md.normalized + " v=" + vd.normalized);
                    if (ang > worst) { worst = ang; worstName = limbs[k, 2] + " @" + t.ToString("0.00") + "s"; }
                }
            }
            Console.WriteLine("  worst limb direction error vs Mixamo: " + worst.ToString("0.0") + " deg (" + worstName + ")");
            Check(worst < 12f, "VRM follows the Mixamo animation");

            // Partial blend on top of a "physics" pose must not drift when applied repeatedly to the same frame.
            var model2 = VrmLoader.Load(File.ReadAllBytes(vrmFile), "vrm2");
            var inst2 = model2.Template.transform;
            var driven = new HashSet<string> { "leftUpperArm", "leftLowerArm", "rightUpperLeg" };
            var layer2 = new AnimLayer(AnimBinding.Create(clip, model2), null, model2, inst2, driven);
            var half = new float[(int)AnimRegion.Count];
            for (int i = 0; i < half.Length; i++) half[i] = 0.5f;
            Func<string, Transform> V2 = n => VrmModel.Resolve(inst2, model2.HumanBones[n]);
            var physRest = new Dictionary<string, Quaternion>();
            foreach (var n in driven) physRest[n] = V2(n).rotation;
            Quaternion first = Quaternion.identity, firstNeck = Quaternion.identity;
            float drift = 0, firstDiff = 0;
            for (int rep = 0; rep < 5; rep++)
            {
                foreach (var n in new[] { "leftUpperArm", "leftLowerArm", "rightUpperLeg" }) // parent-first, like the retargeter
                    V2(n).rotation = physRest[n];
                layer2.Apply(rep == 0 ? clip.Length * 0.3f : 0f, 0f, 1f, half);
                float d0 = Quaternion.Angle(first, V2("leftLowerArm").rotation), d1 = Quaternion.Angle(firstNeck, V2("neck").rotation);
                if (rep == 1) firstDiff = Math.Max(d0, d1);
                if (rep <= 1) { first = V2("leftLowerArm").rotation; firstNeck = V2("neck").rotation; }
                else drift = Math.Max(drift, Math.Max(d0, d1));
            }
            Console.WriteLine("  repeated 50% blend drift: " + drift.ToString("0.000") + " deg (first frame vs second: " + firstDiff.ToString("0.000") + ")");
            Check(drift < 0.01f && firstDiff < 1f, "blending is stable frame to frame");
        }

        static IEnumerable<Transform> All(Transform t)
        {
            yield return t;
            for (int i = 0; i < t.childCount; i++) foreach (var c in All(t.GetChild(i))) yield return c;
        }

        static int Main(string[] args)
        {
            // Bone-name conventions understood by the animation importer
            var names = new[,] {
                { "Hips", "Hips" }, { "J_Bip_C_Hips", "Hips" }, { "J_Bip_C_Chest", "Spine1" }, { "J_Bip_C_UpperChest", "Spine2" },
                { "J_Bip_L_UpperArm", "LeftArm" }, { "J_Bip_R_LowerLeg", "RightLeg" }, { "J_Bip_L_Little2", "LeftHandPinky2" },
                { "J_Bip_R_Thumb1", "RightHandThumb1" }, { "J_Bip_L_ToeBase", "LeftToeBase" }, { "LeftUpperArm", "LeftArm" },
                { "leftThumbDistal", "LeftHandThumb3" }, { "UpperArm_L", "LeftArm" }, { "Thigh.R", "RightUpLeg" },
                { "LeftHandIndex1", "LeftHandIndex1" }, { "Root", null }, { "J_Sec_Hair1_01", null }, { "Leg", null }, { "J_Adj_L_FaceEye", null } };
            for (int i = 0; i < names.GetLength(0); i++)
            {
                string got = FbxClip.Canonical(names[i, 0]);
                if (got != names[i, 1]) Check(false, "bone name " + names[i, 0] + " -> " + (got ?? "null") + " (expected " + (names[i, 1] ?? "null") + ")");
            }

            var fbx = new List<string>();
            var vrms = new List<string>();
            foreach (var a in args) (a.EndsWith(".fbx", StringComparison.OrdinalIgnoreCase) ? fbx : vrms).Add(a);
            if (fbx.Count > 0)
            {
                foreach (var f in fbx) foreach (var v in vrms) AnimTest(f, v);
                Console.WriteLine(failures == 0 ? "ALL CHECKS PASSED" : failures + " CHECK(S) FAILED");
                return failures == 0 ? 0 : 1;
            }
            foreach (var file in vrms)
            {
                Console.WriteLine("== " + Path.GetFileName(file));
                var bytes = File.ReadAllBytes(file);
                var info = VrmLoader.ReadInfo(bytes);
                Console.WriteLine("  title='" + info.Title + "' author='" + info.Author + "' spec=" + info.SpecMajor);
                var model = VrmLoader.Load(bytes, "fallback");
                var root = model.Template.transform;

                // Torso and legs must have bind pose == rest pose. Some VRM 1.0 files bind arms/fingers in a different pose
                // than their rest pose (glTF allows it; verified against the raw file), so those are not checked.
                var core = new HashSet<Transform>();
                foreach (var n in new[] { "hips", "spine", "chest", "head", "leftUpperLeg", "leftLowerLeg", "rightUpperLeg", "rightLowerLeg" })
                    if (model.HumanBones.ContainsKey(n)) core.Add(VrmModel.Resolve(root, model.HumanBones[n]));
                int smrCount = 0, meshCount = 0; double maxErr = 0; int verts = 0;
                foreach (var t in All(root))
                    foreach (var c in t.gameObject.components)
                    {
                        if (c is MeshFilter) meshCount++;
                        var smr = c as SkinnedMeshRenderer;
                        if (smr == null) continue;
                        smrCount++;
                        var mesh = smr.sharedMesh;
                        verts += mesh.vertices.Count;
                        Check(mesh.bindposes.Length == smr.bones.Length, "bindpose count");
                        for (int b = 0; b < smr.bones.Length; b++)
                        {
                            if (!core.Contains(smr.bones[b])) continue;
                            var m = smr.bones[b].localToWorldMatrix * mesh.bindposes[b] * smr.transform.worldToLocalMatrix;
                            for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++)
                                    maxErr = Math.Max(maxErr, Math.Abs(m[i, j] - (i == j ? 1 : 0)));
                        }
                        foreach (var kv in mesh.tris)
                            foreach (var idx in kv.Value) if (idx < 0 || idx >= mesh.vertices.Count) { Check(false, "triangle index out of range"); break; }
                        foreach (var w in mesh.boneWeights)
                        {
                            if (w.boneIndex0 >= smr.bones.Length || w.boneIndex1 >= smr.bones.Length || w.boneIndex2 >= smr.bones.Length || w.boneIndex3 >= smr.bones.Length) { Check(false, "bone index out of range"); break; }
                            float s = w.weight0 + w.weight1 + w.weight2 + w.weight3;
                            if (Math.Abs(s - 1) > 1e-3) { Check(false, "weights don't sum to 1"); break; }
                        }
                        Check(mesh.subMeshCount == smr.sharedMaterials.Length, "submesh/material count");
                    }
                Console.WriteLine("  skinned renderers=" + smrCount + " static meshes=" + meshCount + " vertices=" + verts + " max bindpose error=" + maxErr.ToString("0.00000"));
                Check(smrCount + meshCount > 0, "has meshes");
                Check(maxErr < 0.02, "bind poses match rest skeleton"); // VRM1 twist sample has 0.0118 in the raw file

                Func<string, Vector3> P = n => VrmModel.Resolve(root, model.HumanBones[n]).position;
                Vector3 hips = P("hips"), head = P("head"), lh = P("leftHand"), rh = P("rightHand"), lf = P("leftFoot"), rf = P("rightFoot");
                Console.WriteLine("  hips=" + hips + " head=" + head + " leftHand=" + lh + " rightHand=" + rh + " leftFoot=" + lf);
                Check(head.y > hips.y && hips.y > lf.y, "upright");
                // (A model without any head-driven mesh has no head top; the mod then falls back to Height scaling.)
                Check(model.HasHeadTop || smrCount == 0, "head top found");
                if (model.HasHeadTop) {
                var headT = VrmModel.Resolve(root, model.HumanBones["head"]);
                var topW = headT.TransformPoint(model.HeadTopLocal);
                Console.WriteLine("  head top=" + topW + " (" + (topW.y - head.y).ToString("0.000") + " m above head joint)");
                Check(topW.y > head.y + 0.05f && topW.y < head.y + 0.6f, "head top is plausible");
                }
                Check(Math.Abs(lh.y - P("leftUpperArm").y) < 0.1f, "T-pose (left arm horizontal)");
                // Character's right is +X in Unity when facing +Z. Facing direction = Cross(right, up).
                var right = (P("rightUpperArm") - P("leftUpperArm")).normalized;
                var fwd = Vector3.Cross(right, (head - hips).normalized);
                Console.WriteLine("  facing=" + fwd + " humanBones=" + model.HumanBones.Count + " springJoints=" + model.Joints.Count + " colliders=" + model.Colliders.Count);

                // Generated body colliders: hair / skirts must not pass through the body when it moves.
                int withBody = 0; foreach (var jd in model.Joints) if (jd.AutoColliderIndices != null && jd.AutoColliderIndices.Length > 0) withBody++;
                var radii = new List<string>(); foreach (int ci in model.AutoColliders) radii.Add((model.Colliders[ci].Radius * 100).ToString("0"));
                Console.WriteLine("  body colliders=" + model.AutoColliders.Count + " (radii cm: " + string.Join(",", radii) + "), spring joints using them: " + withBody + "/" + model.Joints.Count);
                if (model.Joints.Count > 0 && model.AutoColliders.Count > 0)
                {
                    Check(model.AutoColliders.Count >= 8, "body colliders generated");
                    float without = BodyMotionPenetration(bytes, false), with = BodyMotionPenetration(bytes, true);
                    Console.WriteLine("  deepest spring bone inside the body while moving: " + (without * 100).ToString("0.0") +
                                      " cm without body colliders, " + (with * 100).ToString("0.0") + " cm with");
                    Check(with < 0.02f, "spring bones stay outside the body");
                }
                // Spring bones: simulate a second and make sure nothing explodes.
                var springs = new SpringBoneSystem(model, root, 0.6f);
                for (int i = 0; i < 120; i++)
                {
                    root.localPosition = new Vector3((float)Math.Sin(i * 0.2) * 0.3f, 0, 0);
                    springs.Update(1f / 60f);
                }
                bool finite = true;
                foreach (var t in All(root))
                {
                    var q = t.localRotation;
                    if (float.IsNaN(q.x) || float.IsNaN(q.w) || float.IsInfinity(q.x)) finite = false;
                }
                Check(finite, "spring bones stay finite");
            }
            if (args.Length >= 2) RetargetTest(args[1], args[0]);
            Console.WriteLine(failures == 0 ? "ALL CHECKS PASSED" : failures + " CHECK(S) FAILED");
            return failures == 0 ? 0 : 1;
        }
    }
}
