using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;

namespace Scu.Assets;

/// <summary>
/// CUE4Parse가 만든 GLB를 뷰어용으로 줄인다.
/// - 정점 속성은 POSITION, NORMAL, TEXCOORD_0만 남긴다 (UE가 넣는 UV 1~7, 탄젠트, 정점 색은 뺀다)
/// - 이미지·텍스처를 모두 빼고, 재질은 이름만 남긴다 (텍스처는 카탈로그가 이름으로 잇는다)
/// - 쓰는 bufferView만 새 BIN에 모은다
/// - keepSkin이면 뼈 가중치, 스킨, 애니메이션도 남긴다
/// </summary>
public static class Glb {
    public sealed record Stripped(byte[] Bytes, List<(string Name, byte[]? BaseColor)> Materials, bool BySlot);

    static readonly HashSet<string> KeepAttributes = ["POSITION", "NORMAL", "TEXCOORD_0"];
    static readonly HashSet<string> SkinAttributes = ["JOINTS_0", "WEIGHTS_0"];

    /// <param name="primitiveSlots">프리미티브 순서대로 메시 재질 슬롯 번호 (LOD0 섹션의 MaterialIndex). 개수가 맞으면 재질을 슬롯별로 다시 짜서 이름을 "slot:N"으로 둔다</param>
    public static Stripped Strip(byte[] glb, int[]? primitiveSlots = null, int slotCount = 0, bool keepSkin = false) {
        if (glb.Length < 20 || BinaryPrimitives.ReadUInt32LittleEndian(glb) != 0x46546C67) throw new InvalidDataException("not a glb");
        int jsonLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(12));
        var json = JsonNode.Parse(Encoding.UTF8.GetString(glb, 20, jsonLen))!.AsObject();
        int binAt = 20 + jsonLen;
        var bin = binAt + 8 <= glb.Length ? glb.AsMemory(binAt + 8, (int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(binAt))) : Memory<byte>.Empty;

        var views = json["bufferViews"]?.AsArray() ?? [];
        var accessors = json["accessors"]?.AsArray() ?? [];
        byte[] ViewBytes(int v) {
            var bv = views[v]!;
            int off = (int?)bv["byteOffset"] ?? 0, len = (int)bv["byteLength"]!;
            return bin.Slice(off, len).ToArray();
        }

        // 재질의 베이스 컬러 이미지
        var images = json["images"]?.AsArray() ?? [];
        var textures = json["textures"]?.AsArray() ?? [];
        var materials = new List<(string, byte[]?)>();
        foreach (var m in json["materials"]?.AsArray() ?? []) {
            byte[]? color = null;
            if ((int?)m?["pbrMetallicRoughness"]?["baseColorTexture"]?["index"] is { } ti && (int?)textures[ti]?["source"] is { } si && (int?)images[si]?["bufferView"] is { } iv)
                color = ViewBytes(iv);
            materials.Add(((string?)m?["name"] ?? "", color));
        }

        // 남길 accessor와 bufferView
        var accMap = new Dictionary<int, int>();
        var viewMap = new Dictionary<int, int>();
        var newAcc = new JsonArray();
        var newViews = new JsonArray();
        using var newBin = new MemoryStream();
        int MapAccessor(int a) {
            if (accMap.TryGetValue(a, out var na)) return na;
            var acc = accessors[a]!.DeepClone().AsObject();
            if ((int?)acc["bufferView"] is { } v) {
                if (!viewMap.TryGetValue(v, out var nv)) {
                    while (newBin.Length % 4 != 0) newBin.WriteByte(0);
                    var bytes = ViewBytes(v);
                    var bv = views[v]!.DeepClone().AsObject();
                    bv["byteOffset"] = (int)newBin.Length;
                    bv["buffer"] = 0;
                    newBin.Write(bytes);
                    nv = newViews.Count;
                    newViews.Add(bv);
                    viewMap[v] = nv;
                }
                acc["bufferView"] = nv;
            }
            na = newAcc.Count;
            newAcc.Add(acc);
            accMap[a] = na;
            return na;
        }
        var allPrims = (json["meshes"]?.AsArray() ?? []).SelectMany(m => m!["primitives"]!.AsArray()).ToList();
        var bySlot = primitiveSlots != null && primitiveSlots.Length == allPrims.Count && slotCount > 0;
        if (bySlot) for (int i = 0; i < allPrims.Count; i++) allPrims[i]!["material"] = primitiveSlots![i];
        foreach (var mesh in json["meshes"]?.AsArray() ?? []) {
            foreach (var prim in mesh!["primitives"]!.AsArray()) {
                var attrs = prim!["attributes"]!.AsObject();
                var keep = new JsonObject();
                foreach (var (k, v) in attrs) if ((KeepAttributes.Contains(k) && k != "TEXCOORD_0") || (keepSkin && SkinAttributes.Contains(k))) keep[k] = MapAccessor((int)v!);
                // UV0이 한 점으로 뭉친 메시(재질이 UV1을 쓰는 경우)는 처음으로 퍼진 UV 채널을 UV0으로 쓴다
                for (int ch = 0; ch < 8; ch++) {
                    if (attrs[$"TEXCOORD_{ch}"] is not JsonNode uvNode) break;
                    var acc = accessors[(int)uvNode]!;
                    bool spread = acc["min"] is JsonArray mn && acc["max"] is JsonArray mx && ((double)mx[0]! - (double)mn[0]! > 1e-4 || (double)mx[1]! - (double)mn[1]! > 1e-4);
                    if (spread || ch == 7 || attrs[$"TEXCOORD_{ch + 1}"] == null) { keep["TEXCOORD_0"] = MapAccessor((int)uvNode); break; }
                    if (ch == 0 && acc["min"] == null) { keep["TEXCOORD_0"] = MapAccessor((int)uvNode); break; }   // 범위가 없으면 알 수 없으니 UV0
                }
                prim["attributes"] = keep;
                if ((int?)prim["indices"] is { } ix) prim["indices"] = MapAccessor(ix);
                prim.AsObject().Remove("targets");
            }
        }
        if (keepSkin) {
            foreach (var skin in json["skins"]?.AsArray() ?? [])
                if ((int?)skin!["inverseBindMatrices"] is { } ibm) skin["inverseBindMatrices"] = MapAccessor(ibm);
            foreach (var anim in json["animations"]?.AsArray() ?? [])
                foreach (var s in anim!["samplers"]!.AsArray()) {
                    s!["input"] = MapAccessor((int)s["input"]!);
                    s["output"] = MapAccessor((int)s["output"]!);
                }
        }
        json["accessors"] = newAcc;
        json["bufferViews"] = newViews;
        while (newBin.Length % 4 != 0) newBin.WriteByte(0);
        json["buffers"] = new JsonArray(new JsonObject { ["byteLength"] = (int)newBin.Length });
        json.Remove("images");
        json.Remove("textures");
        json.Remove("samplers");
        var mats = new JsonArray();
        if (bySlot) for (int i = 0; i < slotCount; i++) mats.Add(new JsonObject { ["name"] = $"slot:{i}", ["pbrMetallicRoughness"] = new JsonObject { ["metallicFactor"] = 0, ["roughnessFactor"] = 0.9 } });
        else foreach (var (name, _) in materials) mats.Add(new JsonObject { ["name"] = name, ["pbrMetallicRoughness"] = new JsonObject { ["metallicFactor"] = 0, ["roughnessFactor"] = 0.9 } });
        if (mats.Count > 0) json["materials"] = mats;
        if (json["extensionsUsed"] is JsonArray used) { for (int i = used.Count - 1; i >= 0; i--) if (((string?)used[i])?.StartsWith("KHR_texture") == true) used.RemoveAt(i); }

        // GLB 쓰기
        var jsonBytes = Encoding.UTF8.GetBytes(json.ToJsonString());
        int jsonPad = (4 - jsonBytes.Length % 4) % 4;
        var binBytes = newBin.ToArray();
        using var o = new MemoryStream();
        void U32(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); o.Write(b); }
        U32(0x46546C67); U32(2); U32((uint)(12 + 8 + jsonBytes.Length + jsonPad + (binBytes.Length > 0 ? 8 + binBytes.Length : 0)));
        U32((uint)(jsonBytes.Length + jsonPad)); U32(0x4E4F534A); o.Write(jsonBytes); for (int i = 0; i < jsonPad; i++) o.WriteByte(0x20);
        if (binBytes.Length > 0) { U32((uint)binBytes.Length); U32(0x004E4942); o.Write(binBytes); }
        return new Stripped(o.ToArray(), materials, bySlot);
    }
}
