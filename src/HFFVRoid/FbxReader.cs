using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;

namespace HFFVRoid
{
    /// <summary>
    /// A skeleton animation read from a binary FBX file (as downloaded from Mixamo), baked into world-space bone
    /// rotations per frame in Unity's coordinate system. Only rotations are used (no root motion).
    /// </summary>
    internal sealed class FbxClip
    {
        public sealed class Bone
        {
            public string Name;         // without namespace, e.g. "Hips", "LeftArm"
            public int Parent = -1;
            public Quaternion RestWorld; // bind pose (T-pose) world rotation
            public Vector3 RestPos;      // bind pose world position (for facing / proportions)
            public Vector3 LocalPos;     // translation relative to the parent (from the file's default transform)
            public Quaternion LclRestWorld; // world rotation from the default local transforms (diagnostics)
            public Quaternion[] Frames;  // world rotation per frame
        }

        public string Name;
        public float FrameRate = 30f;
        public int FrameCount;
        public readonly List<Bone> Bones = new List<Bone>();
        public float Length { get { return FrameCount > 1 ? (FrameCount - 1) / FrameRate : 0f; } }

        private Dictionary<string, Bone> canonical;

        /// <summary>
        /// Finds a bone by its Mixamo-style name ("Hips", "LeftArm", "LeftHandIndex1", ...). Rigs using VRoid
        /// names (J_Bip_L_UpperArm), VRM / Unity humanoid names (LeftUpperArm) or common variants (UpperArm_L,
        /// Thigh.R) are recognised too.
        /// </summary>
        public Bone Find(string name)
        {
            if (canonical == null)
            {
                canonical = new Dictionary<string, Bone>();
                foreach (var b in Bones)
                {
                    string c = Canonical(b.Name);
                    if (c != null && !canonical.ContainsKey(c)) canonical[c] = b;
                }
            }
            Bone r;
            return canonical.TryGetValue(name, out r) ? r : null;
        }

        private static readonly HashSet<string> MixamoNames = new HashSet<string>(new[]
        {
            "Hips", "Spine", "Spine1", "Spine2", "Neck", "Head",
            "LeftShoulder", "LeftArm", "LeftForeArm", "LeftHand", "RightShoulder", "RightArm", "RightForeArm", "RightHand",
            "LeftUpLeg", "LeftLeg", "LeftFoot", "LeftToeBase", "RightUpLeg", "RightLeg", "RightFoot", "RightToeBase",
        });

        // Body part (lower case, no separators, no side) -> Mixamo part name
        private static readonly Dictionary<string, string> Parts = new Dictionary<string, string>
        {
            { "hips", "Hips" }, { "hip", "Hips" }, { "pelvis", "Hips" },
            { "spine", "Spine" }, { "chest", "Spine1" }, { "spine1", "Spine1" }, { "upperchest", "Spine2" }, { "spine2", "Spine2" },
            { "neck", "Neck" }, { "head", "Head" },
            { "shoulder", "Shoulder" }, { "clavicle", "Shoulder" },
            { "upperarm", "Arm" }, { "arm", "Arm" }, { "lowerarm", "ForeArm" }, { "forearm", "ForeArm" }, { "hand", "Hand" },
            { "upperleg", "UpLeg" }, { "upleg", "UpLeg" }, { "thigh", "UpLeg" },
            { "lowerleg", "Leg" }, { "leg", "Leg" }, { "calf", "Leg" }, { "shin", "Leg" },
            { "foot", "Foot" }, { "toes", "ToeBase" }, { "toe", "ToeBase" }, { "toebase", "ToeBase" },
        };

        private static readonly string[] FingerWords = { "thumb", "index", "middle", "ring", "little", "pinky" };

        /// <summary>Mixamo-style name for a bone name in any of the supported conventions, or null.</summary>
        public static string Canonical(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (MixamoNames.Contains(name)) return name;
            if (Regex.IsMatch(name, "^(Left|Right)Hand(Thumb|Index|Middle|Ring|Pinky)[1-3]$")) return name; // Mixamo fingers
            string n = name;
            if (n.StartsWith("mixamorig", StringComparison.OrdinalIgnoreCase))
            {
                int k = 9;
                while (k < n.Length && (char.IsDigit(n[k]) || n[k] == '_' || n[k] == ':')) k++;
                n = n.Substring(k);
                if (MixamoNames.Contains(n)) return n;
                if (n.StartsWith("LeftHand") || n.StartsWith("RightHand")) return n; // fingers
            }
            if (n.StartsWith("J_Bip_", StringComparison.OrdinalIgnoreCase) && n.Length > 8) // VRoid: J_Bip_L_UpperArm
            {
                char sideC = char.ToUpperInvariant(n[6]);
                string rest = n.Substring(8);
                n = (sideC == 'L' ? "Left" : sideC == 'R' ? "Right" : "") + rest;
            }

            // Side detection on the original spelling (separators matter for single-letter sides).
            string side = "";
            string body = n;
            string lower = n.ToLowerInvariant();
            if (lower.StartsWith("left")) { side = "Left"; body = n.Substring(4); }
            else if (lower.StartsWith("right")) { side = "Right"; body = n.Substring(5); }
            else if (lower.EndsWith("left")) { side = "Left"; body = n.Substring(0, n.Length - 4); }
            else if (lower.EndsWith("right")) { side = "Right"; body = n.Substring(0, n.Length - 5); }
            else if (n.Length > 2 && (lower.StartsWith("l_") || lower.StartsWith("l.") || lower.StartsWith("l "))) { side = "Left"; body = n.Substring(2); }
            else if (n.Length > 2 && (lower.StartsWith("r_") || lower.StartsWith("r.") || lower.StartsWith("r "))) { side = "Right"; body = n.Substring(2); }
            else if (n.Length > 2 && (lower.EndsWith("_l") || lower.EndsWith(".l") || lower.EndsWith(" l"))) { side = "Left"; body = n.Substring(0, n.Length - 2); }
            else if (n.Length > 2 && (lower.EndsWith("_r") || lower.EndsWith(".r") || lower.EndsWith(" r"))) { side = "Right"; body = n.Substring(0, n.Length - 2); }

            var sb = new System.Text.StringBuilder();
            foreach (char ch in body) if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
            string key = sb.ToString();
            if (key.StartsWith("bip")) key = key.Substring(3); // "Bip01 L Thigh" style
            if (key.StartsWith("01")) key = key.Substring(2);

            foreach (var f in FingerWords)
            {
                if (!key.StartsWith(f) || side == "") continue;
                string tail = key.Substring(f.Length);
                int num;
                if (tail == "metacarpal" || tail == "proximal" || tail == "1") num = 1;
                else if (tail == "intermediate" || tail == "2") num = 2;
                else if (tail == "distal" || tail == "3") num = 3;
                else return null;
                string fn = f == "little" ? "Pinky" : char.ToUpperInvariant(f[0]) + f.Substring(1);
                return side + "Hand" + fn + num;
            }

            string part;
            if (!Parts.TryGetValue(key, out part)) return null;
            bool sided = part == "Shoulder" || part == "Arm" || part == "ForeArm" || part == "Hand" ||
                         part == "UpLeg" || part == "Leg" || part == "Foot" || part == "ToeBase";
            if (sided != (side != "")) return null;
            return side + part;
        }
    }

    /// <summary>Minimal binary FBX (7.x) reader for skeletal animation.</summary>
    internal static class FbxReader
    {
        private const double TicksPerSecond = 46186158000.0;

        private sealed class Node
        {
            public string Name;
            public readonly List<object> Props = new List<object>();
            public readonly List<Node> Children = new List<Node>();
            public Node Child(string n) { foreach (var c in Children) if (c.Name == n) return c; return null; }
        }

        // ------------------------------------------------------------------ binary parsing

        private static List<Node> Parse(byte[] b)
        {
            const string magic = "Kaydara FBX Binary  ";
            if (b.Length < 27 || Encoding.ASCII.GetString(b, 0, 20) != magic)
                throw new Exception("Not a binary FBX file. In Mixamo, download with Format: FBX Binary (.fbx).");
            uint version = BitConverter.ToUInt32(b, 23);
            bool big = version >= 7500;
            int o = 27;
            var top = new List<Node>();
            while (true)
            {
                Node n = ReadNode(b, ref o, big);
                if (n == null) break;
                top.Add(n);
            }
            return top;
        }

        private static Node ReadNode(byte[] b, ref int o, bool big)
        {
            if (o + (big ? 25 : 13) > b.Length) return null;
            long end, np;
            if (big) { end = (long)BitConverter.ToUInt64(b, o); np = (long)BitConverter.ToUInt64(b, o + 8); o += 24; }
            else { end = BitConverter.ToUInt32(b, o); np = BitConverter.ToUInt32(b, o + 4); o += 12; }
            int nameLen = b[o++];
            if (end == 0) return null;
            var n = new Node { Name = Encoding.ASCII.GetString(b, o, nameLen) };
            o += nameLen;
            for (long i = 0; i < np; i++) n.Props.Add(ReadProp(b, ref o));
            while (o < end)
            {
                var c = ReadNode(b, ref o, big);
                if (c == null) break; // null record terminating the child list
                n.Children.Add(c);
            }
            o = (int)end;
            return n;
        }

        private static object ReadProp(byte[] b, ref int o)
        {
            char t = (char)b[o++];
            switch (t)
            {
                case 'Y': { var v = BitConverter.ToInt16(b, o); o += 2; return (double)v; }
                case 'C': { var v = b[o] != 0; o += 1; return v; }
                case 'I': { var v = BitConverter.ToInt32(b, o); o += 4; return (double)v; }
                case 'F': { var v = BitConverter.ToSingle(b, o); o += 4; return (double)v; }
                case 'D': { var v = BitConverter.ToDouble(b, o); o += 8; return v; }
                case 'L': { var v = BitConverter.ToInt64(b, o); o += 8; return v; }
                case 'S':
                case 'R':
                {
                    int len = (int)BitConverter.ToUInt32(b, o); o += 4;
                    object v = t == 'S' ? (object)Encoding.UTF8.GetString(b, o, len) : null;
                    o += len;
                    return v;
                }
                case 'f': case 'd': case 'l': case 'i': case 'b':
                {
                    int count = (int)BitConverter.ToUInt32(b, o);
                    int enc = (int)BitConverter.ToUInt32(b, o + 4);
                    int clen = (int)BitConverter.ToUInt32(b, o + 8);
                    o += 12;
                    int esize = t == 'f' || t == 'i' ? 4 : (t == 'b' ? 1 : 8);
                    byte[] raw;
                    if (enc == 1)
                    {
                        raw = new byte[count * esize];
                        // zlib: skip the 2-byte header, the rest is raw deflate
                        using (var ms = new MemoryStream(b, o + 2, clen - 2))
                        using (var ds = new DeflateStream(ms, CompressionMode.Decompress))
                        {
                            int read = 0;
                            while (read < raw.Length)
                            {
                                int r = ds.Read(raw, read, raw.Length - read);
                                if (r <= 0) break;
                                read += r;
                            }
                        }
                    }
                    else
                    {
                        raw = new byte[clen];
                        Buffer.BlockCopy(b, o, raw, 0, clen);
                    }
                    o += clen;
                    if (t == 'l')
                    {
                        var arr = new long[count];
                        for (int i = 0; i < count; i++) arr[i] = BitConverter.ToInt64(raw, i * 8);
                        return arr;
                    }
                    var d = new double[count];
                    for (int i = 0; i < count; i++)
                    {
                        switch (t)
                        {
                            case 'f': d[i] = BitConverter.ToSingle(raw, i * 4); break;
                            case 'd': d[i] = BitConverter.ToDouble(raw, i * 8); break;
                            case 'i': d[i] = BitConverter.ToInt32(raw, i * 4); break;
                            default: d[i] = raw[i]; break;
                        }
                    }
                    return d;
                }
            }
            throw new Exception("Unsupported FBX property type '" + t + "'.");
        }

        // ------------------------------------------------------------------ scene extraction

        private sealed class Model
        {
            public long Id;
            public string Name;
            public Vector3 T, R, S = Vector3.one, Pre, Post;
            public int Order;
            public long ParentId;
            public Matrix4x4? Bind; // global bind matrix (source space)
            public readonly double[][] Curves = new double[3][]; // rotation X/Y/Z values
            public readonly double[][] Times = new double[3][];
        }

        private static long Id(Node n) { return n.Props.Count > 0 && n.Props[0] is long ? (long)n.Props[0] : 0; }

        private static string CleanName(string s)
        {
            int z = s.IndexOf('\0');
            if (z >= 0) s = s.Substring(0, z);
            if (s.StartsWith("Model::")) s = s.Substring(7);
            int colon = s.LastIndexOf(':');
            if (colon >= 0) s = s.Substring(colon + 1); // "mixamorig:Hips" -> "Hips"
            return s;
        }

        private static Vector3 Vec(Node p)
        {
            // P: "name", "type", "label", "flags", x, y, z
            return new Vector3(Num(p.Props, 4), Num(p.Props, 5), Num(p.Props, 6));
        }

        private static float Num(List<object> props, int i)
        {
            if (i >= props.Count) return 0f;
            var v = props[i];
            if (v is double) return (float)(double)v;
            if (v is long) return (long)v;
            return 0f;
        }

        /// <summary>Reads the first (or longest) animation of a binary FBX.</summary>
        public static FbxClip Load(byte[] data, string name)
        {
            var top = Parse(data);
            Node objects = null, connections = null, global = null;
            foreach (var n in top)
            {
                if (n.Name == "Objects") objects = n;
                else if (n.Name == "Connections") connections = n;
                else if (n.Name == "GlobalSettings") global = n;
            }
            if (objects == null || connections == null) throw new Exception("The FBX has no scene data.");

            float fps = 30f;
            var gp = global != null ? global.Child("Properties70") : null;
            if (gp != null)
                foreach (var p in gp.Children)
                {
                    string pn = p.Props.Count > 0 ? p.Props[0] as string : null;
                    if (pn == "TimeMode")
                    {
                        switch ((int)Num(p.Props, 4))
                        {
                            case 1: fps = 120; break; case 2: fps = 100; break; case 3: fps = 60; break;
                            case 4: fps = 50; break; case 5: fps = 48; break; case 6: fps = 30; break;
                            case 9: fps = 25; break; case 10: fps = 24; break; case 13: fps = 60; break;
                        }
                    }
                    else if (pn == "CustomFrameRate" && Num(p.Props, 4) > 0 && fps <= 0) fps = Num(p.Props, 4);
                }

            var models = new Dictionary<long, Model>();
            var curveNodes = new Dictionary<long, Node>();
            var curves = new Dictionary<long, Node>();
            var layersOfStack = new Dictionary<long, List<long>>();
            var stacks = new List<long>();
            var bindPoses = new List<Node>();
            foreach (var n in objects.Children)
            {
                long id = Id(n);
                switch (n.Name)
                {
                    case "Model":
                    {
                        string type = n.Props.Count > 2 ? n.Props[2] as string : "";
                        var m = new Model { Id = id, Name = CleanName(n.Props.Count > 1 ? n.Props[1] as string ?? "" : "") };
                        var p70 = n.Child("Properties70");
                        if (p70 != null)
                            foreach (var p in p70.Children)
                            {
                                string pn = p.Props.Count > 0 ? p.Props[0] as string : null;
                                switch (pn)
                                {
                                    case "Lcl Translation": m.T = Vec(p); break;
                                    case "Lcl Rotation": m.R = Vec(p); break;
                                    case "Lcl Scaling": m.S = Vec(p); break;
                                    case "PreRotation": m.Pre = Vec(p); break;
                                    case "PostRotation": m.Post = Vec(p); break;
                                    case "RotationOrder": m.Order = (int)Num(p.Props, 4); break;
                                }
                            }
                        if (type == "LimbNode" || type == "Null" || type == "Root" || type == "Skeleton") models[id] = m;
                        break;
                    }
                    case "AnimationCurveNode": curveNodes[id] = n; break;
                    case "AnimationCurve": curves[id] = n; break;
                    case "AnimationStack": stacks.Add(id); break;
                    case "Pose":
                        if (n.Props.Count > 2 && (n.Props[2] as string) == "BindPose") bindPoses.Add(n);
                        break;
                }
            }
            if (models.Count == 0) throw new Exception("The FBX contains no skeleton.");

            // Connections
            var curveToNode = new Dictionary<long, KeyValuePair<long, string>>();
            var nodeToModel = new Dictionary<long, KeyValuePair<long, string>>();
            var nodeToLayer = new Dictionary<long, long>();
            var layerToStack = new Dictionary<long, long>();
            foreach (var c in connections.Children)
            {
                if (c.Name != "C" || c.Props.Count < 3) continue;
                string kind = c.Props[0] as string;
                long child = c.Props[1] is long ? (long)c.Props[1] : 0;
                long parent = c.Props[2] is long ? (long)c.Props[2] : 0;
                string prop = c.Props.Count > 3 ? c.Props[3] as string : null;
                if (kind == "OO")
                {
                    if (models.ContainsKey(child) && models.ContainsKey(parent)) models[child].ParentId = parent;
                    else if (curveNodes.ContainsKey(child) && !models.ContainsKey(parent)) nodeToLayer[child] = parent;
                    else if (stacks.Contains(parent)) layerToStack[child] = parent;
                }
                else if (kind == "OP")
                {
                    if (curves.ContainsKey(child) && curveNodes.ContainsKey(parent)) curveToNode[child] = new KeyValuePair<long, string>(parent, prop);
                    else if (curveNodes.ContainsKey(child) && models.ContainsKey(parent)) nodeToModel[child] = new KeyValuePair<long, string>(parent, prop);
                }
            }

            // Pick the animation stack with the most rotation curve nodes.
            var countPerStack = new Dictionary<long, int>();
            foreach (var kv in nodeToModel)
            {
                if (kv.Value.Value != "Lcl Rotation") continue;
                long layer, stack;
                if (!nodeToLayer.TryGetValue(kv.Key, out layer) || !layerToStack.TryGetValue(layer, out stack)) stack = 0;
                int cnt;
                countPerStack.TryGetValue(stack, out cnt);
                countPerStack[stack] = cnt + 1;
            }
            long bestStack = 0; int bestCount = -1;
            foreach (var kv in countPerStack) if (kv.Value > bestCount) { bestCount = kv.Value; bestStack = kv.Key; }
            if (bestCount <= 0) throw new Exception("The FBX contains no animation.");

            double minT = double.MaxValue, maxT = double.MinValue;
            foreach (var kv in curveToNode)
            {
                KeyValuePair<long, string> nm;
                if (!nodeToModel.TryGetValue(kv.Value.Key, out nm) || nm.Value != "Lcl Rotation") continue;
                long layer, stack;
                if (!nodeToLayer.TryGetValue(kv.Value.Key, out layer) || !layerToStack.TryGetValue(layer, out stack)) stack = 0;
                if (stack != bestStack) continue;
                int axis = kv.Value.Value == "d|X" ? 0 : kv.Value.Value == "d|Y" ? 1 : kv.Value.Value == "d|Z" ? 2 : -1;
                if (axis < 0) continue;
                var cn = curves[kv.Key];
                var times = cn.Child("KeyTime");
                var values = cn.Child("KeyValueFloat");
                if (times == null || values == null || !(times.Props[0] is long[]) || !(values.Props[0] is double[])) continue;
                var t = (long[])times.Props[0];
                var v = (double[])values.Props[0];
                var td = new double[t.Length];
                for (int i = 0; i < t.Length; i++)
                {
                    td[i] = t[i] / TicksPerSecond;
                    if (td[i] < minT) minT = td[i];
                    if (td[i] > maxT) maxT = td[i];
                }
                var m = models[nm.Key];
                m.Times[axis] = td;
                m.Curves[axis] = v;
            }
            if (minT > maxT) throw new Exception("The FBX animation has no keys.");

            // Bind pose (global matrices)
            foreach (var pose in bindPoses)
                foreach (var pn in pose.Children)
                {
                    if (pn.Name != "PoseNode") continue;
                    var nodeRef = pn.Child("Node");
                    var mat = pn.Child("Matrix");
                    if (nodeRef == null || mat == null || !(nodeRef.Props[0] is long) || !(mat.Props[0] is double[])) continue;
                    Model m;
                    if (!models.TryGetValue((long)nodeRef.Props[0], out m) || m.Bind.HasValue) continue;
                    var d = (double[])mat.Props[0];
                    var mm = new Matrix4x4();
                    for (int c = 0; c < 4; c++) for (int r = 0; r < 4; r++) mm[r, c] = (float)d[c * 4 + r];
                    m.Bind = mm;
                }

            // Order bones parent-first
            var clip = new FbxClip { Name = name, FrameRate = fps };
            var order = new List<Model>();
            var visited = new HashSet<long>();
            Action<Model> visit = null;
            visit = m =>
            {
                if (visited.Contains(m.Id)) return;
                visited.Add(m.Id);
                Model parent;
                if (m.ParentId != 0 && models.TryGetValue(m.ParentId, out parent)) visit(parent);
                order.Add(m);
            };
            foreach (var m in models.Values) visit(m);
            var index = new Dictionary<long, int>();
            foreach (var m in order)
            {
                index[m.Id] = clip.Bones.Count;
                var b = new FbxClip.Bone { Name = m.Name };
                Model parent;
                if (m.ParentId != 0 && models.TryGetValue(m.ParentId, out parent)) b.Parent = index[parent.Id];
                clip.Bones.Add(b);
            }

            // Rest pose. Bone frames (twist) must follow the file's own local-transform convention, which the
            // animation curves use, while the pose itself must be the T-pose from the bind pose. Some exports store
            // bind matrices with a different twist (e.g. 180 degrees on a leg), so: take the default-transform
            // orientation and swing each bone to point where the bind pose says.
            var lclPos = new Vector3[order.Count];
            var bindPos = new Vector3[order.Count];
            var hasBind = new bool[order.Count];
            var firstChild = new int[order.Count];
            for (int i = 0; i < order.Count; i++) firstChild[i] = -1;
            for (int i = 0; i < order.Count; i++)
            {
                var m = order[i];
                var b = clip.Bones[i];
                b.LocalPos = FlipP(m.T);
                Quaternion lr = LocalRotation(m, m.R);
                if (b.Parent >= 0)
                {
                    var p = clip.Bones[b.Parent];
                    b.LclRestWorld = p.LclRestWorld * lr;
                    lclPos[i] = lclPos[b.Parent] + p.LclRestWorld * b.LocalPos; // scale ignored (Mixamo uses 1)
                    if (firstChild[b.Parent] < 0) firstChild[b.Parent] = i;
                }
                else { b.LclRestWorld = lr; lclPos[i] = b.LocalPos; }
                if (m.Bind.HasValue)
                {
                    hasBind[i] = true;
                    bindPos[i] = Flip(m.Bind.Value).GetColumn(3);
                }
            }
            var swing = new Quaternion[order.Count];
            for (int i = 0; i < order.Count; i++)
            {
                var b = clip.Bones[i];
                int c = firstChild[i];
                Quaternion parentSwing = b.Parent >= 0 ? swing[b.Parent] : Quaternion.identity;
                swing[i] = parentSwing;
                if (c >= 0 && hasBind[i] && hasBind[c])
                {
                    Vector3 from = lclPos[c] - lclPos[i], to = bindPos[c] - bindPos[i];
                    if (from.sqrMagnitude > 1e-8f && to.sqrMagnitude > 1e-8f)
                        swing[i] = Quaternion.FromToRotation(from, to);
                }
                b.RestWorld = swing[i] * b.LclRestWorld;
                if (hasBind[i]) b.RestPos = bindPos[i];
                else b.RestPos = b.Parent >= 0 ? clip.Bones[b.Parent].RestPos + clip.Bones[b.Parent].RestWorld * b.LocalPos : lclPos[i];
            }

            // Bake frames
            int frames = Mathf.Max(1, (int)Math.Round((maxT - minT) * fps) + 1);
            clip.FrameCount = frames;
            foreach (var b in clip.Bones) b.Frames = new Quaternion[frames];
            for (int f = 0; f < frames; f++)
            {
                double time = minT + f / (double)fps;
                for (int i = 0; i < order.Count; i++)
                {
                    var m = order[i];
                    var b = clip.Bones[i];
                    var e = new Vector3(
                        m.Curves[0] != null ? Sample(m.Times[0], m.Curves[0], time) : m.R.x,
                        m.Curves[1] != null ? Sample(m.Times[1], m.Curves[1], time) : m.R.y,
                        m.Curves[2] != null ? Sample(m.Times[2], m.Curves[2], time) : m.R.z);
                    Quaternion local = LocalRotation(m, e);
                    b.Frames[f] = b.Parent >= 0 ? clip.Bones[b.Parent].Frames[f] * local : local;
                }
            }
            // Bones above the animated skeleton without a bind pose may carry extra rotation; the retargeter only
            // ever uses rotations relative to the hips, so that does not matter.
            return clip;
        }

        private static float Sample(double[] times, double[] values, double t)
        {
            int n = Math.Min(times.Length, values.Length);
            if (n == 0) return 0f;
            if (t <= times[0]) return (float)values[0];
            if (t >= times[n - 1]) return (float)values[n - 1];
            int lo = 0, hi = n - 1;
            while (hi - lo > 1)
            {
                int mid = (lo + hi) / 2;
                if (times[mid] <= t) lo = mid; else hi = mid;
            }
            double k = (t - times[lo]) / Math.Max(1e-9, times[hi] - times[lo]);
            return (float)(values[lo] + (values[hi] - values[lo]) * k);
        }

        // ---- rotations (FBX is right-handed; Unity's importer flips X)

        private static Quaternion Axis(float deg, int axis)
        {
            float h = deg * Mathf.Deg2Rad * 0.5f;
            float s = Mathf.Sin(h), c = Mathf.Cos(h);
            return axis == 0 ? new Quaternion(s, 0, 0, c) : axis == 1 ? new Quaternion(0, s, 0, c) : new Quaternion(0, 0, s, c);
        }

        /// <summary>FBX Euler rotation (degrees) in the right-handed source space.</summary>
        private static Quaternion Euler(Vector3 e, int order)
        {
            Quaternion x = Axis(e.x, 0), y = Axis(e.y, 1), z = Axis(e.z, 2);
            switch (order)
            {
                case 1: return y * z * x; // XZY
                case 2: return x * z * y; // YZX
                case 3: return z * x * y; // YXZ
                case 4: return y * x * z; // ZXY
                case 5: return x * y * z; // ZYX
                default: return z * y * x; // XYZ: X applied first
            }
        }

        private static Quaternion LocalRotation(Model m, Vector3 euler)
        {
            Quaternion q = Euler(m.Pre, 0) * Euler(euler, m.Order) * Quaternion.Inverse(Euler(m.Post, 0));
            return FlipQ(q);
        }

        private static Quaternion FlipQ(Quaternion q) { return new Quaternion(q.x, -q.y, -q.z, q.w); }
        private static Vector3 FlipP(Vector3 p) { return new Vector3(-p.x, p.y, p.z); }

        private static Matrix4x4 Flip(Matrix4x4 m)
        {
            var s = Matrix4x4.identity;
            s.m00 = -1;
            return s * m * s;
        }
    }
}
