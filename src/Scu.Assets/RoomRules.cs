using System.Numerics;
using System.Text.Json.Nodes;

namespace Scu.Assets;

/// <summary>
/// 템플릿(export-rooms)과 메시 카탈로그(export-meshes)로 구역 규칙(zone-rules.json)을 잰다.
/// 좌표는 루트 기준. 칸 3250, 가장자리 ±1625. 변 이름: E(+X), W(-X), N(+Y), S(-Y).
/// - 바닥: 이름이 Floor로 시작하고 두께가 얇은 메시 중 윗면이 z 0 근처(-60~60)인 것 (천장도 같은 메시를 z 300대에 깐다)
/// - 출입구: 바닥이 변에 닿는 구간 중 변 가운데(0)를 포함하는 연속 구간
/// - 천장: 얇은 Floor 메시 중 윗면이 200 위인 것의 가장 흔한 높이
/// </summary>
public static class RoomRules {
    const double Half = 1625, EdgeSlack = 130;
    static readonly Dictionary<string, string[]> CanonicalOpenings = new() { ["X"] = ["E", "W", "N", "S"], ["T"] = ["E", "W", "N"], ["L"] = ["W", "N"] };

    public static JsonObject Measure(IEnumerable<string> templateFiles, string catalogFile) {
        var meshes = Json.Read(catalogFile)["meshes"]!.AsObject();
        var rooms = new JsonObject();
        var byMapType = new Dictionary<(string Map, string Type), List<JsonObject>>();
        var meshUse = new Dictionary<string, Dictionary<string, int>>();   // 맵 -> 메시 -> 개수
        var classUse = new Dictionary<string, Dictionary<string, int>>();

        foreach (var file in templateFiles.OrderBy(f => f, StringComparer.Ordinal)) {
            var zone = Json.Read(file);
            var src = zone["source"]!;
            if ((bool?)src["space"] == true) continue;   // 격자 밖 공간은 칸 규칙 대상이 아니다
            var map = (string?)src["stage"] ?? (string?)src["map"] ?? "?";
            var type = (string?)src["type"] ?? "?";
            var floors = new List<(Vector3 Min, Vector3 Max)>();
            var ceilings = new List<double>();
            var all = new List<(Vector3 Min, Vector3 Max)>();
            var blockers = new List<(Vector3 Min, Vector3 Max)>();
            var mu = meshUse.TryGetValue(map, out var m0) ? m0 : meshUse[map] = [];
            var cu = classUse.TryGetValue(map, out var c0) ? c0 : classUse[map] = [];
            foreach (var a in zone["actors"]!.AsArray()) {
                var cls = (string?)a!["class"] ?? "";
                cu[cls] = cu.GetValueOrDefault(cls) + 1;
                if ((string?)a["mesh"] is not { } mesh) continue;
                mu[mesh] = mu.GetValueOrDefault(mesh) + 1;
                if (meshes[mesh]?["bounds"] is not JsonArray b) continue;
                var box = Aabb(a.AsObject(), b);
                all.Add(box);
                var name = mesh[(mesh.LastIndexOf('/') + 1)..];
                if (box.Max.Z - box.Min.Z > 150 && box.Min.Z < 100) blockers.Add(box);   // 벽·기둥처럼 사람 키를 넘는 것
                if (name.StartsWith("Floor", StringComparison.OrdinalIgnoreCase) && box.Max.Z - box.Min.Z < 60) {
                    if (box.Max.Z is > -60 and < 60) floors.Add(box);
                    else if (box.Max.Z > 200) ceilings.Add(Math.Round(box.Max.Z));
                }
            }
            var openings = new JsonObject();
            var blocked = new List<string>();
            foreach (var (edge, axis, sign) in new[] { ("E", 0, 1), ("W", 0, -1), ("N", 1, 1), ("S", 1, -1) }) {
                var other = 1 - axis;
                var segs = floors.Where(f => sign > 0 ? Get(f.Max, axis) >= Half - EdgeSlack : Get(f.Min, axis) <= -Half + EdgeSlack)
                                 .Select(f => (Lo: (double)Get(f.Min, other), Hi: (double)Get(f.Max, other))).OrderBy(s => s.Lo).ToList();
                // 0을 포함하는 연속 구간 (5 이하 틈은 이어진 것으로 본다)
                double? lo = null, hi = null;
                foreach (var s in segs) {
                    if (hi == null || s.Lo > hi + 5) { if (lo <= 0 && hi >= 0) break; lo = s.Lo; hi = s.Hi; }
                    else hi = Math.Max(hi.Value, s.Hi);
                }
                if (!(lo <= 0 && hi >= 0)) continue;
                // 변 가운데 통로(폭 200, 변에서 안쪽 120, 높이 50~180)를 벽이 가로막으면 출입구가 아니다 (바닥만 가장자리까지 깔린 방)
                var pMin = new Vector3(); var pMax = new Vector3();
                SetAxis(ref pMin, other, -100); SetAxis(ref pMax, other, 100);
                SetAxis(ref pMin, axis, sign > 0 ? (float)(Half - 120) : (float)-Half); SetAxis(ref pMax, axis, sign > 0 ? (float)Half : (float)(-Half + 120));
                pMin.Z = 50; pMax.Z = 180;
                if (blockers.Any(w => w.Min.X < pMax.X && w.Max.X > pMin.X && w.Min.Y < pMax.Y && w.Max.Y > pMin.Y && w.Min.Z < pMax.Z && w.Max.Z > pMin.Z)) { blocked.Add(edge); continue; }
                openings[edge] = new JsonArray(Math.Round(lo!.Value), Math.Round(hi!.Value));
            }
            var floorZ = floors.Count > 0 ? floors.GroupBy(f => Math.Round(f.Max.Z)).OrderByDescending(g => g.Count()).First().Key : (double?)null;
            var ceilingZ = ceilings.Count > 0 ? ceilings.GroupBy(z => z).OrderByDescending(g => g.Count()).First().Key : (double?)null;
            var lo3 = all.Count > 0 ? new Vector3(all.Min(x => x.Min.X), all.Min(x => x.Min.Y), all.Min(x => x.Min.Z)) : Vector3.Zero;
            var hi3 = all.Count > 0 ? new Vector3(all.Max(x => x.Max.X), all.Max(x => x.Max.Y), all.Max(x => x.Max.Z)) : Vector3.Zero;
            var open = openings.Select(kv => kv.Key).ToHashSet();
            var canonical = CanonicalOpenings.GetValueOrDefault(type) ?? [];
            var notes = new JsonArray();
            if (!open.SetEquals(canonical)) notes.Add($"openings {string.Join("", open.Order())} != canonical {string.Join("", canonical.Order())}");
            if (lo3.X < -Half - 20 || lo3.Y < -Half - 20 || hi3.X > Half + 20 || hi3.Y > Half + 20) notes.Add("geometry outside cell");
            var r = new JsonObject {
                ["map"] = map, ["type"] = type, ["actors"] = zone["actors"]!.AsArray().Count,
                ["openings"] = openings, ["floorZ"] = floorZ, ["ceilingZ"] = ceilingZ,
                ["bounds"] = new JsonArray(Math.Round(lo3.X), Math.Round(lo3.Y), Math.Round(lo3.Z), Math.Round(hi3.X), Math.Round(hi3.Y), Math.Round(hi3.Z)),
            };
            if (blocked.Count > 0) r["blockedEdges"] = new JsonArray(blocked.Select(x => (JsonNode)x).ToArray());
            if (notes.Count > 0) r["notes"] = notes;
            rooms[Path.GetFileNameWithoutExtension(file)] = r;
            (byMapType.TryGetValue((map, type), out var l) ? l : byMapType[(map, type)] = []).Add(r);
        }

        // 맵별 요약
        var maps = new JsonObject();
        foreach (var map in byMapType.Keys.Select(k => k.Map).Distinct().Order()) {
            var types = new JsonObject();
            foreach (var ((m, t), list) in byMapType.Where(kv => kv.Key.Map == map).OrderBy(kv => kv.Key.Type)) {
                var widths = list.SelectMany(r => r["openings"]!.AsObject().Select(o => (double)o.Value![1]! - (double)o.Value[0]!)).ToList();
                types[t] = new JsonObject {
                    ["rooms"] = list.Count,
                    ["canonical"] = list.Count(r => r["notes"] == null),
                    ["openingWidth"] = widths.Count > 0 ? new JsonArray(widths.Min(), widths.GroupBy(w => w).OrderByDescending(g => g.Count()).First().Key, widths.Max()) : null,
                };
            }
            var all = byMapType.Where(kv => kv.Key.Map == map).SelectMany(kv => kv.Value).ToList();
            maps[map] = new JsonObject {
                ["types"] = types,
                ["floorZ"] = Mode(all.Select(r => (double?)r["floorZ"])),
                ["ceilingZ"] = Mode(all.Select(r => (double?)r["ceilingZ"])),
                ["meshes"] = new JsonArray(meshUse[map].OrderByDescending(kv => kv.Value).Select(kv => (JsonNode)new JsonObject { ["mesh"] = kv.Key, ["count"] = kv.Value, ["category"] = Category(kv.Key) }).ToArray()),
                ["classes"] = new JsonArray(classUse[map].Where(kv => !kv.Key.EndsWith("StaticMeshActor")).OrderByDescending(kv => kv.Value).Select(kv => (JsonNode)new JsonObject { ["class"] = kv.Key, ["count"] = kv.Value, ["category"] = Category(kv.Key) }).ToArray()),
            };
        }
        return new JsonObject {
            ["format"] = "scu-zone-rules",
            ["version"] = 1,
            ["cell"] = Half * 2,
            ["edges"] = new JsonObject { ["E"] = "+X", ["W"] = "-X", ["N"] = "+Y", ["S"] = "-Y" },
            ["canonicalOpenings"] = new JsonObject(CanonicalOpenings.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)new JsonArray(kv.Value.Select(x => (JsonNode)x).ToArray())))),
            ["maps"] = maps,
            ["rooms"] = rooms,
        };
    }

    static double? Mode(IEnumerable<double?> xs) => xs.Where(x => x != null).GroupBy(x => x).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key;

    /// <summary>팔레트 분류 초안 (사람이 고칠 것)</summary>
    public static string Category(string path) {
        var n = path[(path.LastIndexOf('/') + 1)..].ToLowerInvariant();
        if (n.Contains("door") || n.Contains("syouzi") || n.Contains("husuma")) return "door";
        if (n.StartsWith("floor") || n.Contains("tatami")) return "floor";
        if (n.Contains("wall") || n.Contains("kabe")) return "wall";
        if (n.Contains("roof") || n.Contains("ceil") || n.Contains("tenjo")) return "ceiling";
        if (n.Contains("stair") || n.Contains("kaidan") || n.Contains("bridge")) return n.Contains("tesuri") ? "railing" : "stairs";
        if (n.Contains("tesuri") || n.Contains("fence")) return "railing";
        if (n.Contains("woodflame")) return "door";   // 부서진 문틀
        if (n.Contains("lack") || n.Contains("desk") || n.Contains("bigbox") || n.Contains("tans") || n.Contains("steelbox")) return "furniture";
        if (n.Contains("hasira") || n.Contains("pillar")) return "pillar";
        if (n.Contains("light") || n.Contains("lamp") || n.Contains("tourou") || n.Contains("syokudai")) return "light";
        if (n.Contains("raver") || n.Contains("rever") || n.Contains("lever")) return "lever";
        if (n.Contains("spawner") || n.Contains("enemy") || n.Contains("bug_")) return "enemy";
        return "prop";
    }

    static void SetAxis(ref Vector3 v, int axis, float value) { if (axis == 0) v.X = value; else if (axis == 1) v.Y = value; else v.Z = value; }

    static float Get(Vector3 v, int axis) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;

    static (Vector3 Min, Vector3 Max) Aabb(JsonObject a, JsonArray b) {
        double[] Arr(string k, double d) => a[k] is JsonArray x ? x.Select(v => (double)v!).ToArray() : [d, d, d];
        var l = Arr("loc", 0); var r = Arr("rot", 0); var s = Arr("scale", 1);
        var m = UeMath.Compose(l[0], l[1], l[2], r[0], r[1], r[2], s[0], s[1], s[2]);
        var o = new Vector3((float)(double)b[0]!, (float)(double)b[1]!, (float)(double)b[2]!);
        var e = new Vector3((float)(double)b[3]!, (float)(double)b[4]!, (float)(double)b[5]!);
        var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
        for (int i = 0; i < 8; i++) {
            var p = Vector3.Transform(o + new Vector3((i & 1) == 0 ? -e.X : e.X, (i & 2) == 0 ? -e.Y : e.Y, (i & 4) == 0 ? -e.Z : e.Z), m);
            min = Vector3.Min(min, p); max = Vector3.Max(max, p);
        }
        return (min, max);
    }
}
