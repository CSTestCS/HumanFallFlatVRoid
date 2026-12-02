using System;
using System.Collections.Generic;
using HumanAPI;
using UnityEngine;

namespace HFFVRoid
{
    /// <summary>
    /// Lives on a ragdoll that wears a VRM preset. Hides the game's own body meshes, spawns a copy of the VRM and
    /// drives its humanoid bones from the ragdoll's physics segments every frame (see <see cref="Retargeter"/>).
    /// </summary>
    internal sealed class VrmAvatar : MonoBehaviour
    {
        private RagdollCustomization customization;
        private string hash;
        private VrmModel model;
        private GameObject instance;
        private Retargeter retargeter;
        private readonly List<Renderer> hidden = new List<Renderer>();
        private SpringBoneSystem springs;
        private Vector3 lastHipsPos;
        private int frame;

        // Mixamo idle / walk layer (visual only)
        private AnimLayer anim;
        private int animVersion = -1;
        private Human human;
        private bool humanSearched;
        private Transform hffHipsT;
        private readonly HashSet<string> physicsBones = new HashSet<string>();
        private readonly float[] animWeights = new float[(int)AnimRegion.Count];
        private float standW, armFreeL = 1f, armFreeR = 1f, walkBlend, speed;
        private Vector3 lastHffHips;

        // Fall outfit
        private readonly HashSet<string> hiddenParts = new HashSet<string>();
        private readonly Dictionary<Renderer, Mesh> originalMeshes = new Dictionary<Renderer, Mesh>();
        private static readonly List<VrmAvatar> active = new List<VrmAvatar>();
        private static float lastSceneLoad;
        private Vector3 lastHipsForFall;

        public VrmModel Model { get { return model; } }
        public string Hash { get { return hash; } }

        // ------------------------------------------------------------------ entry point from the ApplyPreset patch

        public static void OnPresetApplied(RagdollCustomization c, RagdollPresetMetadata preset)
        {
            if (c == null) return;
            string h = VrmLibrary.GetHash(preset);
            var avatar = c.GetComponent<VrmAvatar>();
            VrmModel m = h != null ? VrmLibrary.GetModel(h) : null;
            if (m == null)
            {
                // Not a VRM preset, or the model file is not on this PC (e.g. another player's VRM): normal body.
                if (avatar != null) { avatar.Teardown(); Destroy(avatar); }
                return;
            }
            if (avatar == null) avatar = c.gameObject.AddComponent<VrmAvatar>();
            avatar.Setup(c, m, h);
        }

        // ------------------------------------------------------------------ setup

        private string outfitHash;

        private void Setup(RagdollCustomization c, VrmModel m, string h)
        {
            customization = c;
            if (outfitHash != h) { hiddenParts.Clear(); outfitHash = h; } // another avatar: its own outfit
            if (instance == null || hash != h)
            {
                Teardown();
                hash = h;
                model = m;
                try
                {
                    Build();
                }
                catch (Exception e)
                {
                    Plugin.Log.LogError("Could not attach VRM to character: " + e);
                    Teardown();
                    return;
                }
            }
            HideGameBody();
            retargeter.Apply();
            if (springs != null) springs.Reset();
            lastHipsPos = retargeter.VrmHips.position;
        }

        private static HumanSegment[] Segments(Ragdoll r)
        {
            // Same order as Retargeter.VrmNames
            return new[]
            {
                r.partHips, r.partWaist, r.partChest, r.partHead,
                r.partLeftArm, r.partLeftForearm, r.partLeftHand,
                r.partRightArm, r.partRightForearm, r.partRightHand,
                r.partLeftThigh, r.partLeftLeg, r.partLeftFoot,
                r.partRightThigh, r.partRightLeg, r.partRightFoot,
            };
        }

        private void Build()
        {
            var ragdoll = customization.ragdoll != null ? customization.ragdoll : GetComponent<Ragdoll>();
            if (ragdoll == null || ragdoll.partHips == null) throw new Exception("character has no ragdoll segments");

            instance = (GameObject)Instantiate(model.Template);
            instance.name = model.Template.name;
            var root = instance.transform;
            root.SetParent(null, false);
            // Its lifetime follows this component (OnDestroy), not the scene: player characters can survive level loads.
            DontDestroyOnLoad(instance);
            root.position = Vector3.zero;
            root.rotation = Quaternion.identity;
            root.localScale = Vector3.one;

            var segs = Segments(ragdoll);
            if (Plugin.CfgMirror.Value)
            {
                // Swap left/right segments in case the game's naming is mirrored.
                for (int i = 4; i <= 6; i++) { var t = segs[i]; segs[i] = segs[i + 3]; segs[i + 3] = t; }
                for (int i = 10; i <= 12; i++) { var t = segs[i]; segs[i] = segs[i + 3]; segs[i + 3] = t; }
            }
            float rootScale = Mathf.Abs(ragdoll.transform.lossyScale.y);
            if (rootScale < 1e-4f) rootScale = 1f;

            var restPos = new Vector3[Retargeter.Count];
            var restRot = new Quaternion[Retargeter.Count];
            var segT = new Transform[Retargeter.Count];
            var vBones = new Transform[Retargeter.Count];
            for (int i = 0; i < Retargeter.Count; i++)
            {
                restRot[i] = Quaternion.identity;
                if (segs[i] != null && segs[i].transform != null)
                {
                    // bindPose = segment.worldToLocal * ragdollRoot.localToWorld, captured in the T-pose on Awake.
                    Matrix4x4 inv = segs[i].bindPose.inverse;
                    restPos[i] = (Vector3)inv.GetColumn(3) * rootScale;
                    restRot[i] = Quaternion.LookRotation(inv.GetColumn(2), inv.GetColumn(1));
                    segT[i] = segs[i].transform;
                }
                int[] path;
                if (model.HumanBones.TryGetValue(Retargeter.VrmNames[i], out path)) vBones[i] = VrmModel.Resolve(root, path);
            }
            physicsBones.Clear();
            for (int i = 0; i < Retargeter.Count; i++)
                if (segT[i] != null && vBones[i] != null) physicsBones.Add(Retargeter.VrmNames[i]);
            hffHipsT = segT[0];
            if (hffHipsT != null) lastHffHips = hffHipsT.position;
            anim = null;
            animVersion = -1;

            Vector3? hHeadTop = null;
            if (Plugin.CfgScaleMode.Value == ScaleMode.HeadTop && segs[3] != null && segs[3].transform != null)
                hHeadTop = GameHeadTop(ragdoll, rootScale, restPos, restRot, segs[3]);
            retargeter = Retargeter.Create(restPos, restRot, segT, vBones, root, Plugin.CfgScaleMode.Value,
                Plugin.CfgScaleMultiplier.Value, Plugin.CfgVerticalOffset.Value, Plugin.CfgMatchRestPose.Value,
                hHeadTop, model.HasHeadTop ? (Vector3?)model.HeadTopLocal : null);

            // Match the layer the game uses for this character so its cameras (incl. the thumbnail camera) see it.
            int layer = gameObject.layer;
            var r0 = FindGameRenderers();
            if (r0.Count > 0) layer = r0[0].gameObject.layer;
            foreach (var t in instance.GetComponentsInChildren<Transform>(true)) t.gameObject.layer = layer;

            instance.SetActive(enabled && gameObject.activeInHierarchy);
            retargeter.Apply();
            if (Plugin.CfgSpringBones.Value && model.Joints.Count > 0)
                springs = new SpringBoneSystem(model, root, retargeter.Scale, Plugin.CfgBodyColliders.Value);
            originalMeshes.Clear();
            foreach (var label in hiddenParts) HideLabel(label);
            if (hffHipsT != null) lastHipsForFall = hffHipsT.position;
            Plugin.Log.LogInfo("Attached VRM '" + model.Info.Title + "' to " + name + " (scale " + retargeter.Scale.ToString("0.000") + ").");
        }

        // ------------------------------------------------------------------ head-top of the default game character

        private const int HEAD = 3, HIPS = 0;
        private static Vector3? cachedHeadTop; // in the head segment's rest frame (world units)
        private static bool cacheLoaded;
        private static string CacheFile { get { return System.IO.Path.Combine(VrmLibrary.RootDir, "hff_head_top.txt"); } }

        /// <summary>
        /// Top of the default character's head in the ragdoll's rest space. Measured from the game's own body mesh
        /// whenever the ragdoll stands in its rest pose (always true in Customize Character), remembered relative to
        /// the head segment for use in levels, with an estimate from the head collider as a last resort.
        /// </summary>
        private Vector3? GameHeadTop(Ragdoll ragdoll, float rootScale, Vector3[] restPos, Quaternion[] restRot, HumanSegment head)
        {
            Vector3 hUp = (restPos[HEAD] - restPos[HIPS]).normalized;
            Quaternion invHead = Quaternion.Inverse(restRot[HEAD]);
            LoadCache();

            // 1. Measure the mesh if the ragdoll is at rest right now.
            try
            {
                Vector3 headNow = ragdoll.transform.InverseTransformPoint(head.transform.position) * rootScale;
                // Only the plain default body is measured (a VRM preset may carry another online look).
                if ((headNow - restPos[HEAD]).magnitude < 0.01f && OnlineLook.IsDefaultBody(customization.preset))
                {
                    float best = float.NegativeInfinity;
                    Vector3 bestP = Vector3.zero;
                    foreach (var r in FindGameRenderers())
                    {
                        Vector3[] verts = null;
                        Matrix4x4 m = r.transform.localToWorldMatrix;
                        var smr = r as SkinnedMeshRenderer;
                        if (smr != null && smr.sharedMesh != null)
                        {
                            var baked = new Mesh();
                            smr.BakeMesh(baked); // same convention as the game's own RagdollModelSkinnedMesh
                            verts = baked.vertices;
                            Destroy(baked);
                        }
                        else
                        {
                            var mf = r.GetComponent<MeshFilter>();
                            if (mf != null && mf.sharedMesh != null && mf.sharedMesh.isReadable) verts = mf.sharedMesh.vertices;
                        }
                        if (verts == null) continue;
                        foreach (var v in verts)
                        {
                            Vector3 p = ragdoll.transform.InverseTransformPoint(m.MultiplyPoint3x4(v)) * rootScale;
                            float d = Vector3.Dot(p, hUp);
                            if (d > best) { best = d; bestP = p; }
                        }
                    }
                    float aboveHead = best - Vector3.Dot(restPos[HEAD], hUp);
                    if (!float.IsNegativeInfinity(best) && aboveHead > 0f && aboveHead < 1f)
                    {
                        Vector3 local = invHead * (bestP - restPos[HEAD]);
                        if (!cachedHeadTop.HasValue || (cachedHeadTop.Value - local).magnitude > 0.001f)
                        {
                            cachedHeadTop = local;
                            SaveCache();
                            Plugin.Log.LogInfo("Measured default character head top: " + aboveHead.ToString("0.000") + " m above the head joint.");
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("Could not measure the character's head: " + e.Message);
            }
            if (cachedHeadTop.HasValue) return restPos[HEAD] + restRot[HEAD] * cachedHeadTop.Value;

            // 2. Estimate from the head collider (top of its local bounding box).
            var col = head.collider;
            if (col == null) return null;
            var pts = new List<Vector3>();
            Vector3 c = Vector3.zero, ext = Vector3.zero;
            var sphere = col as SphereCollider;
            var capsule = col as CapsuleCollider;
            var box = col as BoxCollider;
            if (sphere != null) { c = sphere.center; ext = Vector3.one * sphere.radius; }
            else if (capsule != null)
            {
                c = capsule.center;
                ext = Vector3.one * capsule.radius;
                ext[capsule.direction] = Mathf.Max(capsule.radius, capsule.height * 0.5f);
            }
            else if (box != null) { c = box.center; ext = box.size * 0.5f; }
            else return null;
            for (int sx = -1; sx <= 1; sx += 2)
                for (int sy = -1; sy <= 1; sy += 2)
                    for (int sz = -1; sz <= 1; sz += 2)
                        pts.Add(c + new Vector3(sx * ext.x, sy * ext.y, sz * ext.z));
            Vector3 hs = head.transform.lossyScale;
            float bestC = float.NegativeInfinity;
            Vector3 top = restPos[HEAD];
            foreach (var lp in pts)
            {
                // Collider space == segment local space; place it in the rest pose.
                Vector3 p = restPos[HEAD] + restRot[HEAD] * Vector3.Scale(lp, hs);
                float d = Vector3.Dot(p, hUp);
                if (d > bestC) { bestC = d; top = p; }
            }
            return top;
        }

        private static void LoadCache()
        {
            if (cacheLoaded) return;
            cacheLoaded = true;
            try
            {
                if (!System.IO.File.Exists(CacheFile)) return;
                var parts = System.IO.File.ReadAllText(CacheFile).Trim().Split(' ');
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                cachedHeadTop = new Vector3(float.Parse(parts[0], inv), float.Parse(parts[1], inv), float.Parse(parts[2], inv));
            }
            catch { cachedHeadTop = null; }
        }

        private static void SaveCache()
        {
            try
            {
                var v = cachedHeadTop.Value;
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                System.IO.File.WriteAllText(CacheFile, v.x.ToString("R", inv) + " " + v.y.ToString("R", inv) + " " + v.z.ToString("R", inv));
            }
            catch { }
        }

        private List<Renderer> FindGameRenderers()
        {
            var result = new List<Renderer>();
            if (customization == null) return result;
            foreach (var m in new RagdollModel[] { customization.main, customization.head, customization.upper, customization.lower })
            {
                if (m == null) continue;
                result.AddRange(m.GetComponentsInChildren<Renderer>(true));
            }
            return result;
        }

        private void HideGameBody()
        {
            RestoreGameBody();
            RefreshHidden();
        }

        // Adds any game body renderer we are not hiding yet (safety net in case the game rebuilds meshes).
        private void RefreshHidden()
        {
            foreach (var r in FindGameRenderers())
            {
                if (r == null || hidden.Contains(r)) continue;
                hidden.Add(r);
                r.enabled = false;
            }
        }

        private void RestoreGameBody()
        {
            foreach (var r in hidden) if (r != null) r.enabled = true;
            hidden.Clear();
        }

        public void Teardown()
        {
            RestoreGameBody();
            if (instance != null) Destroy(instance);
            instance = null;
            springs = null;
            retargeter = null;
            anim = null;
            RestoreMeshes();
            hash = null;
            model = null;
        }

        // ------------------------------------------------------------------ per frame

        private void LateUpdate()
        {
            if (instance == null && model != null && customization != null && Time.frameCount % 30 == 0)
            {
                // The avatar object was destroyed behind our back (e.g. by a scene change): rebuild it.
                var m = model; var h = hash;
                Teardown();
                Setup(customization, m, h);
            }
            if (instance == null || retargeter == null) return;
            if (++frame % 60 == 0) { hidden.RemoveAll(r => r == null); RefreshHidden(); }
            for (int i = 0; i < hidden.Count; i++)
                if (hidden[i] != null && hidden[i].enabled) hidden[i].enabled = false;
            retargeter.Apply();
            try { UpdateAnimation(Time.deltaTime); }
            catch (Exception e) { Plugin.Log.LogError("Animation layer failed, turning it off for this avatar: " + e); anim = null; animVersion = int.MinValue; }
            try { if (!humanSearched) { humanSearched = true; human = GetComponentInParent<Human>(); } DetectClientFall(); }
            catch (Exception e) { Plugin.Log.LogWarning("Fall detection: " + e.Message); }
            Vector3 hips = retargeter.VrmHips.position;
            if (springs != null)
            {
                if ((hips - lastHipsPos).magnitude > 2f) springs.Reset(); // respawn / teleport
                else springs.Update(Time.deltaTime);
            }
            lastHipsPos = hips;
        }

        // ------------------------------------------------------------------ Mixamo idle / walk layer

        /// <summary>
        /// Blends the imported idle / walk clips over the physics pose. Only the VRM's bones are touched, after the
        /// ragdoll has posed them; the game's physics, controls and grabbing are unaffected. The layer fades out
        /// whenever the character isn't simply standing or walking, and per arm while that arm reaches or grabs.
        /// </summary>
        private void UpdateAnimation(float dt)
        {
            if (animVersion == int.MinValue) return; // disabled after an error
            if (!Plugin.CfgAnimEnabled.Value || !AnimLibrary.HasAny)
            {
                if (anim != null)
                {
                    // Switched off: put animated bones back to rest once.
                    for (int i = 0; i < animWeights.Length; i++) animWeights[i] = 0f;
                    anim.Apply(0f, 0f, 1f, animWeights);
                    anim = null;
                    animVersion = -1;
                }
                return;
            }
            if (dt <= 0f) return;
            if (!humanSearched)
            {
                humanSearched = true;
                human = GetComponentInParent<Human>(); // null on the Customize screen: keep the T-pose there
            }
            if (human == null || hffHipsT == null) return;
            if (anim == null || animVersion != AnimLibrary.Version)
            {
                animVersion = AnimLibrary.Version;
                var idle = AnimLibrary.Binding(AnimLibrary.Slot.Idle, model, hash);
                var walk = AnimLibrary.Binding(AnimLibrary.Slot.Walk, model, hash);
                anim = idle != null || walk != null ? new AnimLayer(idle, walk, model, instance.transform, physicsBones) : null;
                if (anim == null) return;
            }

            // Horizontal speed from the ragdoll's hips (works for remote players too).
            Vector3 hp = hffHipsT.position;
            Vector3 v = (hp - lastHffHips) / dt;
            lastHffHips = hp;
            v.y = 0f;
            float inst = v.magnitude;
            if (inst > 20f) inst = 0f; // teleport / respawn
            speed = Mathf.Lerp(speed, inst, Mathf.Clamp01(dt * 6f));

            var st = human.state;
            bool standing = (st == HumanState.Idle || st == HumanState.Walk) && !human.isClimbing;
            var c = human.controls;
            bool leftBusy = c != null && (c.leftGrab || c.leftExtend > 0.1f);
            bool rightBusy = c != null && (c.rightGrab || c.rightExtend > 0.1f);

            float k = Mathf.Clamp01(dt * 6f);
            standW = Mathf.Lerp(standW, standing ? 1f : 0f, k);
            armFreeL = Mathf.Lerp(armFreeL, leftBusy ? 0f : 1f, Mathf.Clamp01(dt * 10f));
            armFreeR = Mathf.Lerp(armFreeR, rightBusy ? 0f : 1f, Mathf.Clamp01(dt * 10f));
            float targetWalk = standing ? Mathf.Clamp01((speed - 0.4f) / 0.8f) : 0f;
            walkBlend = Mathf.Lerp(walkBlend, targetWalk, k);
            float rate = Mathf.Clamp(speed / Mathf.Max(0.1f, Plugin.CfgAnimWalkSpeed.Value), 0.6f, 1.8f);

            float s = Mathf.Clamp01(Plugin.CfgAnimStrength.Value);
            float g = s * standW;
            // Wobble off: while standing / walking the animation fully drives the body over steady, upright hips.
            bool steady = !Plugin.CfgAnimWobble.Value;
            float spineW = steady ? 1f : Plugin.CfgAnimSpine.Value, headW = steady ? 1f : Plugin.CfgAnimHead.Value;
            float armW = steady ? 1f : Plugin.CfgAnimArms.Value, legW = steady ? 1f : Plugin.CfgAnimLegs.Value;
            animWeights[(int)AnimRegion.Spine] = g * spineW;
            animWeights[(int)AnimRegion.Head] = g * headW;
            animWeights[(int)AnimRegion.ShoulderL] = g * armFreeL;
            animWeights[(int)AnimRegion.ShoulderR] = g * armFreeR;
            animWeights[(int)AnimRegion.ArmL] = g * armW * armFreeL;
            animWeights[(int)AnimRegion.ArmR] = g * armW * armFreeR;
            animWeights[(int)AnimRegion.FingersL] = s * armFreeL;
            animWeights[(int)AnimRegion.FingersR] = s * armFreeR;
            animWeights[(int)AnimRegion.Legs] = g * legW;
            animWeights[(int)AnimRegion.Toes] = g;
            anim.Apply(dt, walkBlend, rate, animWeights, steady ? g : 0f);
        }

        // ------------------------------------------------------------------ fall outfit

        /// <summary>Called when this character fell out of the world (never at the end of a level).</summary>
        public static void OnFellOut(Human human)
        {
            if (human == null || human.ragdoll == null) return;
            var avatar = human.ragdoll.GetComponent<VrmAvatar>();
            if (avatar != null) avatar.FellOut(human.IsLocalPlayer);
        }

        private float lastFallTime = -100f;

        /// <summary>
        /// One fall = one lost part. The game can report the same fall several times (e.g. one trigger hit per body
        /// part), so further reports within a few seconds are ignored.
        /// </summary>
        private void FellOut(bool announce)
        {
            float now = Time.realtimeSinceStartup;
            if (now - lastFallTime < 4f) return;
            lastFallTime = now;
            LoseNextPart(announce);
        }

        /// <summary>Hides the next allowed outfit part. Returns false if there is nothing left to hide.</summary>
        public bool LoseNextPart(bool announce)
        {
            if (model == null || instance == null || hash == null) return false;
            var part = Outfit.Next(model, hash, hiddenParts);
            if (part == null) return false;
            hiddenParts.Add(part.Label);
            HideLabel(part.Label);
            if (announce && Plugin.CfgOutfitMessage.Value) Plugin.Toast("Lost: " + part.Label, false);
            Plugin.Log.LogInfo("Fall outfit: hid '" + part.Label + "' on " + model.Info.Title + ".");
            return true;
        }

        private void HideLabel(string label)
        {
            if (instance == null || model == null) return;
            Outfit.Part any = null;
            foreach (var p in Outfit.PartsOf(model)) if (p.Label == label) { any = p; break; }
            if (any == null) return;
            var renderers = instance.GetComponentsInChildren<Renderer>(true);
            foreach (var slot in Outfit.SlotsOf(model, any))
                foreach (var r in renderers)
                {
                    if (r.gameObject.name != slot.RendererName) continue;
                    var smr = r as SkinnedMeshRenderer;
                    var mf = smr == null ? r.GetComponent<MeshFilter>() : null;
                    Mesh mesh = smr != null ? smr.sharedMesh : (mf != null ? mf.sharedMesh : null);
                    if (mesh == null || slot.SubMesh >= mesh.subMeshCount) continue;
                    if (!originalMeshes.ContainsKey(r))
                    {
                        // Edit a private copy so the shared model (and other characters) keep the full outfit.
                        originalMeshes[r] = mesh;
                        mesh = Instantiate(mesh);
                        if (smr != null) smr.sharedMesh = mesh; else mf.sharedMesh = mesh;
                    }
                    mesh.SetTriangles(new int[0], slot.SubMesh);
                }
        }

        private void RestoreMeshes()
        {
            foreach (var kv in originalMeshes)
            {
                if (kv.Key == null) continue;
                var smr = kv.Key as SkinnedMeshRenderer;
                Mesh copy;
                if (smr != null) { copy = smr.sharedMesh; smr.sharedMesh = kv.Value; }
                else
                {
                    var mf = kv.Key.GetComponent<MeshFilter>();
                    copy = mf != null ? mf.sharedMesh : null;
                    if (mf != null) mf.sharedMesh = kv.Value;
                }
                if (copy != null && copy != kv.Value) Destroy(copy);
            }
            originalMeshes.Clear();
        }

        /// <summary>Puts every hidden part back.</summary>
        public void ResetOutfit()
        {
            hiddenParts.Clear();
            RestoreMeshes();
        }

        /// <summary>A new level was loaded: everyone gets their full outfit back.</summary>
        public static void OnSceneLoaded()
        {
            lastSceneLoad = Time.realtimeSinceStartup;
            if (!Plugin.CfgOutfitResetPerLevel.Value) return;
            foreach (var a in active) if (a != null) a.ResetOutfit();
        }

        /// <summary>
        /// Clients in multiplayer never run the game's fall logic (the host does), so there a respawn is recognised
        /// by the character jumping a long way in one frame while a level is being played.
        /// </summary>
        private void DetectClientFall()
        {
            if (hffHipsT == null) return;
            Vector3 p = hffHipsT.position;
            Vector3 last = lastHipsForFall;
            lastHipsForFall = p;
            if (!Multiplayer.NetGame.isClient || human == null) return;
            if (Time.realtimeSinceStartup - lastSceneLoad < 5f) return;
            var g = Game.instance;
            if (g == null || g.passedLevel || g.state != GameState.PlayingLevel) return;
            if ((p - last).magnitude > 8f && p.y > last.y) FellOut(human.IsLocalPlayer);
        }

        private void Awake() { active.Add(this); }

        private void OnEnable()
        {
            if (instance != null) instance.SetActive(true);
        }

        private void OnDisable()
        {
            if (instance != null) instance.SetActive(false);
        }

        private void OnDestroy()
        {
            active.Remove(this);
            Teardown();
        }
    }
}
