using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using CUE4Parse.UE4.Assets.Exports.Animation;
using CUE4Parse.UE4.Assets.Exports.SkeletalMesh;
using CUE4Parse.UE4.Objects.Core.Math;
using CUE4Parse.UE4.Objects.Engine;
using CUE4Parse_Conversion.Animations;

namespace Scu.Assets;

/// <summary>
/// 스켈레탈 메시(레버)를 움직이지 않는 메시로 굳힌다. 자세가 애니메이션 BP로 정해지는 BP는 Rules에 적는다(지금은 레버뿐이다).
/// Clips에 있는 것(스포너가 내는 배회자와 벌레)은 뼈와 애니메이션을 남겨 뷰어에서 움직인다.
/// </summary>
public static class SkeletalPose {
    /// <summary>bool 변수 값에 따라 애니메이션 첫 프레임 자세를 고른다</summary>
    sealed record Rule(string Component, string Var, string WhenTrue, string WhenFalse);

    static readonly Dictionary<string, Rule> Rules = new() {
        // AnimBP_GimicRaver: IdleUp은 Down의 첫 프레임, IdleDown은 Up의 첫 프레임에 멈춰 있다
        ["/Game/Blueprints/BP_GimikRaver.BP_GimikRaver_C"] = new("GimikRaver", "StartPositionIsUp", "Up", "Down"),
    };

    /// <summary>"메시#자세"의 자세 이름 -> 첫 프레임을 쓸 애니메이션</summary>
    static readonly Dictionary<string, string> Animations = new() {
        ["/Game/Props/GimikRaver/GimikRaver.GimikRaver#Up"] = "/Game/Props/GimikRaver/GimikRaver_Down.GimikRaver_Down",
        ["/Game/Props/GimikRaver/GimikRaver.GimikRaver#Down"] = "/Game/Props/GimikRaver/GimikRaver_Up.GimikRaver_Up",
    };

    /// <summary>"메시#동작"의 동작 이름 -> 되풀이할 애니메이션. 그 메시를 쓰는 애니메이션 BP가 가만히 있을 때 트는 것이다</summary>
    static readonly Dictionary<string, string> Clips = new() {
        ["/Game/Charactor/CryingGirl/CryingGirl.CryingGirl#Crying"] = "/Game/Charactor/CryingGirl/CryingGirl_Anim_Crying.CryingGirl_Anim_Crying",
        ["/Game/Charactor/Bug_Warm/Worm.Worm#Uneune"] = "/Game/Charactor/Bug_Warm/Worm_Anim_Uneune.Worm_Anim_Uneune",
        ["/Game/Charactor/Bug_Fly/MenBug.MenBug#Waiting"] = "/Game/Charactor/Bug_Fly/MenBug_Anim_Waiting.MenBug_Anim_Waiting",
    };

    public static bool IsClip(string path) => Clips.ContainsKey(path);

    /// <summary>자세 규칙이 있는 BP면 기본 자세를 부품에 넣고, 변수 값별 변형을 더한다</summary>
    public static void AddVariants(GameFiles game, string cls, JsonArray parts, JsonArray variants, JsonObject inputs) {
        if (!Rules.TryGetValue(cls, out var rule)) return;
        var part = parts.First(p => (string?)p!["name"] == rule.Component)!;
        var mesh = (string)part["mesh"]!;
        var cdo = game.Provider.LoadPackageObject<UBlueprintGeneratedClass>(cls).ClassDefaultObject.Load();
        var def = cdo?.GetOrDefault(rule.Var, false) ?? false;
        part["mesh"] = $"{mesh}#{(def ? rule.WhenTrue : rule.WhenFalse)}";
        inputs[rule.Var] = def;
        foreach (var value in new[] { true, false }) {
            variants.Add(new JsonObject {
                ["when"] = new JsonObject { [rule.Var] = value },
                ["parts"] = new JsonObject { [rule.Component] = new JsonObject { ["mesh"] = $"{mesh}#{(value ? rule.WhenTrue : rule.WhenFalse)}" } },
            });
        }
    }

    /// <summary>GLB의 정점을 자세대로 옮기고 뼈 정보를 뺀다. pose가 없으면 원래 자세 그대로 둔다</summary>
    public static byte[] Bake(GameFiles game, USkeletalMesh mesh, byte[] glb, string? pose) {
        int jsonLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(12));
        var json = JsonNode.Parse(Encoding.UTF8.GetString(glb, 20, jsonLen))!.AsObject();
        var bin = glb.AsSpan(20 + jsonLen + 8).ToArray();
        var nodes = json["nodes"]!.AsArray();
        var meshNode = nodes.First(n => n!["mesh"] != null)!.AsObject();

        if (pose != null) {
            var key = RoomExport.ToGame(mesh.GetPathName()) + "#" + pose;
            var move = BoneMotion(game, mesh, Animations[key]);
            var joints = json["skins"]![(int)meshNode["skin"]!]!["joints"]!.AsArray();
            var names = joints.Select(j => (string)nodes[(int)j!]!["name"]!).ToArray();
            var done = new HashSet<int>();
            foreach (var prim in json["meshes"]![(int)meshNode["mesh"]!]!["primitives"]!.AsArray()) {
                var at = prim!["attributes"]!;
                if (!done.Add((int)at["POSITION"]!)) continue;
                var pos = new Accessor(json, bin, (int)at["POSITION"]!);
                var nrm = new Accessor(json, bin, (int)at["NORMAL"]!);
                var jnt = new Accessor(json, bin, (int)at["JOINTS_0"]!);
                var wgt = new Accessor(json, bin, (int)at["WEIGHTS_0"]!);
                for (int i = 0; i < pos.Count; i++) {
                    // GLB는 (x, z, y) * 0.01 이다
                    var p = new FVector((float)pos.Get(i, 0) * 100, (float)pos.Get(i, 2) * 100, (float)pos.Get(i, 1) * 100);
                    var n = new FVector((float)nrm.Get(i, 0), (float)nrm.Get(i, 2), (float)nrm.Get(i, 1));
                    var np = new FVector(0, 0, 0);
                    var nn = new FVector(0, 0, 0);
                    float total = 0;
                    for (int k = 0; k < 4; k++) {
                        var w = (float)wgt.Get(i, k);
                        if (w <= 0) continue;
                        var m = move[names[(int)jnt.Get(i, k)]];
                        np += m.TransformPosition(p) * w;
                        nn += m.Rotation.RotateVector(n) * w;
                        total += w;
                    }
                    if (total <= 0) continue;
                    np = np / total;
                    nn.Normalize();
                    pos.Set(i, 0, np.X / 100); pos.Set(i, 1, np.Z / 100); pos.Set(i, 2, np.Y / 100);
                    nrm.Set(i, 0, nn.X); nrm.Set(i, 1, nn.Z); nrm.Set(i, 2, nn.Y);
                }
                pos.UpdateRange();
            }
        }

        // 메시 노드 하나만 남긴다(뼈 노드의 변환은 스킨이 있을 때만 의미가 있다)
        json["nodes"] = new JsonArray(new JsonObject { ["mesh"] = (int)meshNode["mesh"]! });
        json["scenes"] = new JsonArray(new JsonObject { ["nodes"] = new JsonArray(0) });
        json["scene"] = 0;
        json.Remove("skins");
        json.Remove("animations");
        return Write(json, bin);
    }

    /// <summary>1초에 담는 자세 수. 사이는 뷰어가 잇는다</summary>
    const int SamplesPerSecond = 20;

    /// <summary>GLB에 애니메이션(clip: "메시#동작")을 넣는다. 뼈와 가중치는 CUE4Parse가 만든 것을 그대로 쓴다</summary>
    public static byte[] Animate(GameFiles game, USkeletalMesh mesh, byte[] glb, string clip) {
        int jsonLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(12));
        var json = JsonNode.Parse(Encoding.UTF8.GetString(glb, 20, jsonLen))!.AsObject();
        using var bin = new MemoryStream();
        bin.Write(glb.AsSpan(20 + jsonLen + 8));
        var nodes = json["nodes"]!.AsArray();
        var joints = json["skins"]![0]!["joints"]!.AsArray().Select(j => (int)j!).ToArray();
        var nodeOf = joints.ToDictionary(j => (string)nodes[j]!["name"]!, j => j);

        var anim = game.Provider.LoadPackageObject<UAnimSequence>(Clips[clip]);
        var skeleton = anim.Skeleton!.Load<USkeleton>()!;
        var sequence = AnimConverter.ConvertAnims(skeleton, anim).Sequences[0];
        var length = anim.SequenceLength;
        var count = Math.Max(2, (int)Math.Ceiling(length * SamplesPerSecond) + 1);

        int AddAccessor(float[] values, string type, int width) {
            while (bin.Length % 4 != 0) bin.WriteByte(0);
            json["bufferViews"]!.AsArray().Add(new JsonObject { ["buffer"] = 0, ["byteOffset"] = (int)bin.Length, ["byteLength"] = values.Length * 4 });
            foreach (var v in values) bin.Write(BitConverter.GetBytes(v));
            var acc = new JsonObject { ["bufferView"] = json["bufferViews"]!.AsArray().Count - 1, ["componentType"] = 5126, ["count"] = values.Length / width, ["type"] = type };
            if (width == 1) { acc["min"] = new JsonArray(values.Min()); acc["max"] = new JsonArray(values.Max()); }
            json["accessors"]!.AsArray().Add(acc);
            return json["accessors"]!.AsArray().Count - 1;
        }

        var times = AddAccessor(Enumerable.Range(0, count).Select(i => length * i / (count - 1)).ToArray(), "SCALAR", 1);
        var samplers = new JsonArray();
        var channels = new JsonArray();
        var bones = skeleton.ReferenceSkeleton.FinalRefBoneInfo;
        for (int b = 0; b < bones.Length; b++) {
            if (!nodeOf.TryGetValue(bones[b].Name.Text, out var node) || !sequence.Tracks[b].HasKeys()) continue;
            var rot = new float[count * 4];
            var pos = new float[count * 3];
            for (int i = 0; i < count; i++) {
                var q = FQuat.Identity;
                var p = new FVector(0, 0, 0);
                var s = new FVector(1, 1, 1);
                sequence.Tracks[b].GetBoneTransform((sequence.NumFrames - 1) * i / (float)(count - 1), sequence.NumFrames, ref q, ref p, ref s);
                q.Normalize();
                // GLB는 (x, z, y) * 0.01 이다. 축 둘을 바꾸면 방향이 뒤집히므로 회전축의 부호도 바뀐다
                float[] r = [-q.X, -q.Z, -q.Y, q.W];
                // 이웃한 자세와 반대쪽 표현이면 먼 길로 돈다
                if (i > 0 && Enumerable.Range(0, 4).Sum(k => r[k] * rot[(i - 1) * 4 + k]) < 0) for (int k = 0; k < 4; k++) r[k] = -r[k];
                r.CopyTo(rot, i * 4);
                pos[i * 3] = p.X / 100; pos[i * 3 + 1] = p.Z / 100; pos[i * 3 + 2] = p.Y / 100;
            }
            void Channel(string path, float[] values, string type, int width) {
                // 움직이지 않으면 뼈의 자세로만 둔다
                if (Enumerable.Range(0, values.Length).All(i => Math.Abs(values[i] - values[i % width]) < 1e-5f)) {
                    nodes[node]![path] = new JsonArray(values.Take(width).Select(v => (JsonNode?)v).ToArray());
                    return;
                }
                samplers.Add(new JsonObject { ["input"] = times, ["output"] = AddAccessor(values, type, width) });
                channels.Add(new JsonObject { ["sampler"] = samplers.Count - 1, ["target"] = new JsonObject { ["node"] = node, ["path"] = path } });
            }
            Channel("rotation", rot, "VEC4", 4);
            Channel("translation", pos, "VEC3", 3);
        }
        if (channels.Count > 0) json["animations"] = new JsonArray(new JsonObject { ["name"] = clip[(clip.IndexOf('#') + 1)..], ["samplers"] = samplers, ["channels"] = channels });
        json["buffers"]![0]!["byteLength"] = (int)bin.Length;
        return Write(json, bin.ToArray());
    }

    /// <summary>뼈마다 원래 자세 -> 애니메이션 첫 프레임 자세로 옮기는 변환(메시 공간)</summary>
    static Dictionary<string, FTransform> BoneMotion(GameFiles game, USkeletalMesh mesh, string animation) {
        var anim = game.Provider.LoadPackageObject<UAnimSequence>(animation);
        var skeleton = anim.Skeleton!.Load<USkeleton>()!;
        var tracks = AnimConverter.ConvertAnims(skeleton, anim).Sequences[0].Tracks;
        var bones = mesh.ReferenceSkeleton.FinalRefBoneInfo;
        var rest = mesh.ReferenceSkeleton.FinalRefBonePose;
        var trackOf = skeleton.ReferenceSkeleton.FinalRefBoneInfo.Select((b, i) => (b.Name.Text, i)).ToDictionary(x => x.Text, x => x.i);
        var restWorld = new FTransform[bones.Length];
        var poseWorld = new FTransform[bones.Length];
        var result = new Dictionary<string, FTransform>();
        for (int i = 0; i < bones.Length; i++) {
            var local = rest[i];
            var posed = local;
            if (trackOf.TryGetValue(bones[i].Name.Text, out var t) && tracks[t] is { KeyQuat.Length: > 0, KeyPos.Length: > 0 } track)
                posed = new FTransform(track.KeyQuat[0], track.KeyPos[0], local.Scale3D);
            var parent = bones[i].ParentIndex;
            restWorld[i] = parent < 0 ? local : local * restWorld[parent];
            poseWorld[i] = parent < 0 ? posed : posed * poseWorld[parent];
            result[bones[i].Name.Text] = restWorld[i].Inverse() * poseWorld[i];
        }
        return result;
    }

    sealed class Accessor {
        readonly JsonNode acc;
        readonly byte[] bin;
        readonly int offset, stride, type, size, width;
        public int Count { get; }

        public Accessor(JsonObject json, byte[] bin, int index) {
            this.bin = bin;
            acc = json["accessors"]![index]!;
            var view = json["bufferViews"]![(int)acc["bufferView"]!]!;
            type = (int)acc["componentType"]!;
            size = type switch { 5126 or 5125 => 4, 5123 => 2, 5121 => 1, _ => throw new InvalidDataException($"component type {type}") };
            width = (string)acc["type"]! switch { "VEC3" => 3, "VEC4" => 4, var x => throw new InvalidDataException($"accessor type {x}") };
            offset = ((int?)view["byteOffset"] ?? 0) + ((int?)acc["byteOffset"] ?? 0);
            stride = (int?)view["byteStride"] ?? size * width;
            Count = (int)acc["count"]!;
        }

        Span<byte> At(int i, int c) => bin.AsSpan(offset + i * stride + c * size, size);

        public double Get(int i, int c) {
            var normalized = (bool?)acc["normalized"] ?? false;
            return type switch {
                5126 => BinaryPrimitives.ReadSingleLittleEndian(At(i, c)),
                5125 => BinaryPrimitives.ReadUInt32LittleEndian(At(i, c)),
                5123 => BinaryPrimitives.ReadUInt16LittleEndian(At(i, c)) / (normalized ? 65535.0 : 1),
                _ => At(i, c)[0] / (normalized ? 255.0 : 1),
            };
        }

        public void Set(int i, int c, float v) => BinaryPrimitives.WriteSingleLittleEndian(At(i, c), v);

        public void UpdateRange() {
            var all = Enumerable.Range(0, width).Select(c => Enumerable.Range(0, Count).Select(i => (float)Get(i, c)).ToArray()).ToArray();
            acc["min"] = new JsonArray(all.Select(a => (JsonNode?)a.Min()).ToArray());
            acc["max"] = new JsonArray(all.Select(a => (JsonNode?)a.Max()).ToArray());
        }
    }

    static byte[] Write(JsonObject json, byte[] bin) {
        var text = Encoding.UTF8.GetBytes(json.ToJsonString());
        var pad = (4 - text.Length % 4) % 4;
        using var o = new MemoryStream();
        using var w = new BinaryWriter(o);
        w.Write(0x46546C67u); w.Write(2u); w.Write((uint)(28 + text.Length + pad + bin.Length));
        w.Write((uint)(text.Length + pad)); w.Write(0x4E4F534Au); w.Write(text);
        for (int i = 0; i < pad; i++) w.Write((byte)0x20);
        w.Write((uint)bin.Length); w.Write(0x004E4942u); w.Write(bin);
        w.Flush();
        return o.ToArray();
    }
}
