using System.Text.Json.Nodes;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Objects.Engine;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse.UE4.Objects.Core.i18N;

namespace Scu.Assets;

/// <summary>
/// 에디터 팔레트 자료(zone-palette.json): 템플릿에 나온 액터 클래스와 메시, 그리고 BP 클래스 정의에서 읽은 변수 목록.
/// - 클래스: 개수·맵별 개수, 레벨에서 편집 가능한 변수(타입, 기본값, 열거형 이름, 참조 클래스), 템플릿에 나온 값 분포,
///   디스패처(BlueprintAssignable), 호출 가능한 함수, 컴포넌트, 겉모양 변형 입력
/// - 메시: 개수·맵별 개수, 분류 추정, 크기, 기본 재질 슬롯, 나온 덮어쓰기 재질·충돌·크기 배율
/// 템플릿 vars에는 기본값과 다른 값만 저장되므로 기본값은 CDO에서 읽는다.
/// </summary>
public static class Palette {
    public static JsonObject Build(GameFiles game, IEnumerable<string> templateFiles, string catalogFile) {
        var catalog = Json.Read(catalogFile);
        var classes = new Dictionary<string, ClassUse>(StringComparer.Ordinal);
        var meshes = new Dictionary<string, MeshUse>(StringComparer.Ordinal);
        var looks = new Dictionary<string, Dictionary<string, Dictionary<string, int>>>(StringComparer.Ordinal);   // 맵 -> 메시·클래스 -> 모양 -> 개수
        foreach (var file in templateFiles.OrderBy(f => f, StringComparer.Ordinal)) {
            var zone = Json.Read(file);
            if ((bool?)zone["source"]?["space"] == true) continue;
            var map = (string?)zone["source"]?["stage"] ?? "?";
            var room = Path.GetFileNameWithoutExtension(file);
            foreach (var a in zone["actors"]!.AsArray()) {
                var cls = (string)a!["class"]!;
                var cu = classes.TryGetValue(cls, out var c0) ? c0 : classes[cls] = new ClassUse();
                cu.Count++;
                cu.Maps[map] = cu.Maps.GetValueOrDefault(map) + 1;
                cu.Rooms.Add(room);
                {
                    var of = looks.TryGetValue(map, out var l0) ? l0 : looks[map] = new(StringComparer.Ordinal);
                    var key = (string?)a["mesh"] ?? cls;
                    if (a["mesh"] != null && RoomRules.Category(key) == "floor" && (double)a["loc"]![2]! > 200) key += "#ceiling";   // 천장은 바닥 메시를 다른 재질로 깐다
                    var counts = of.TryGetValue(key, out var l1) ? l1 : of[key] = [];
                    var look = Look(a, catalog["blueprints"]?[cls]?["inputs"] as JsonObject).ToJsonString();
                    counts[look] = counts.GetValueOrDefault(look) + 1;
                }
                foreach (var (k, v) in a["vars"]?.AsObject() ?? []) {
                    var vals = cu.Values.TryGetValue(k, out var v0) ? v0 : cu.Values[k] = [];
                    var key = v?.ToJsonString() ?? "null";
                    if (key.StartsWith("\"@")) key = "\"@<actor>\"";   // 같은 방 액터 참조는 묶는다
                    vals[key] = vals.GetValueOrDefault(key) + 1;
                }
                if ((string?)a["mesh"] is { } mesh) {
                    var mu = meshes.TryGetValue(mesh, out var m0) ? m0 : meshes[mesh] = new MeshUse();
                    mu.Count++;
                    mu.Maps[map] = mu.Maps.GetValueOrDefault(map) + 1;
                    var mats = a["materials"]?.ToJsonString() ?? "default";
                    mu.MaterialSets[mats] = mu.MaterialSets.GetValueOrDefault(mats) + 1;
                    var col = (string?)a["collision"] ?? "BlockAll";
                    mu.Collisions[col] = mu.Collisions.GetValueOrDefault(col) + 1;
                    if (a["scale"] is JsonArray s) mu.Scaled++;
                }
            }
        }

        var classesJson = new JsonObject();
        foreach (var (cls, use) in classes.OrderByDescending(kv => kv.Value.Count).ThenBy(kv => kv.Key, StringComparer.Ordinal)) {
            var o = new JsonObject {
                ["name"] = cls[(cls.LastIndexOf('.') + 1)..],
                ["count"] = use.Count,
                ["rooms"] = use.Rooms.Count,
                ["maps"] = MapCounts(use.Maps),
            };
            if (cls.StartsWith("/Game/")) {
                try { Describe(game, cls, use, o); }
                catch (Exception e) { o["error"] = e.Message; }
                var bp = catalog["blueprints"]?[cls];
                if (bp?["parts"] is JsonArray parts)
                    o["components"] = new JsonArray(parts.Select(p => (JsonNode)new JsonObject {
                        ["name"] = (string?)p!["name"], ["class"] = (string?)p["class"], ["mesh"] = (string?)p["mesh"], ["hidden"] = (bool?)p["hidden"],
                    }).ToArray());
                if (bp?["inputs"] is JsonObject inputs) o["appearanceInputs"] = inputs.DeepClone();
                if (bp?["variants"] is JsonArray vs) o["appearanceVariants"] = vs.Count;
            } else {
                o["kind"] = "native";
                if (use.Values.Count > 0) o["seen"] = SeenJson(use.Values);
            }
            classesJson[cls] = o;
        }

        var meshesJson = new JsonObject();
        foreach (var (path, use) in meshes.OrderByDescending(kv => kv.Value.Count).ThenBy(kv => kv.Key, StringComparer.Ordinal)) {
            var entry = catalog["meshes"]?[path];
            meshesJson[path] = new JsonObject {
                ["name"] = path[(path.LastIndexOf('.') + 1)..],
                ["category"] = RoomRules.Category(path),
                ["count"] = use.Count,
                ["maps"] = MapCounts(use.Maps),
                ["bounds"] = entry?["bounds"]?.DeepClone(),
                ["slots"] = entry?["slots"]?.DeepClone(),
                ["materialSets"] = Top(use.MaterialSets, 6, s => s == "default" ? null : JsonNode.Parse(s)),
                ["collisions"] = new JsonObject(use.Collisions.OrderByDescending(kv => kv.Value).Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))),
                ["scaled"] = use.Scaled,
            };
        }
        return new JsonObject {
            ["format"] = "scu-zone-palette",
            ["version"] = 1,
            ["created"] = DateTime.UtcNow.ToString("o"),
            ["classes"] = classesJson,
            ["meshes"] = meshesJson,
            // 맵마다 자주 쓰는 모양(많이 나온 순). 에디터 팔레트가 이대로 놓는다
            ["looks"] = new JsonObject(looks.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(m => KeyValuePair.Create(m.Key, (JsonNode?)new JsonObject(
                m.Value.OrderByDescending(kv => kv.Value.Values.Sum()).ThenBy(kv => kv.Key, StringComparer.Ordinal)
                    .Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)Top(kv.Value, 4, s => JsonNode.Parse(s)))))))),
        };
    }

    // 놓은 자리와 게임 규칙에 따라 달라지는 값은 모양이 아니다
    static readonly string[] NotLook = ["Locked", "HardLocked", "StandAlone", "MapArear_ManualSelect", "ConformItemType_1", "ConformItemType_2", "ConformItemType_3", "StartPositionIsUp"];

    /// <summary>액터의 겉모양: 메시의 재질·충돌·그리기 거리, BP의 부품 재질과 겉모양 변수</summary>
    static JsonObject Look(JsonNode a, JsonObject? inputs) {
        var o = new JsonObject();
        foreach (var k in new[] { "materials", "collision", "cull" }) if (a[k] is { } v) o[k] = v.DeepClone();
        var vars = new JsonObject();
        foreach (var (k, v) in a["vars"]?.AsObject() ?? [])
            if (inputs?.ContainsKey(k) == true && !NotLook.Contains(k) && v is JsonValue) vars[k] = v.DeepClone();
        if (vars.Count > 0) o["vars"] = vars;
        var parts = new JsonObject();
        foreach (var (k, v) in a["parts"]?.AsObject() ?? []) if (v?["materials"] is { } m) parts[k] = new JsonObject { ["materials"] = m.DeepClone() };
        if (parts.Count > 0) o["parts"] = parts;
        return o;
    }

    sealed class ClassUse {
        public int Count;
        public Dictionary<string, int> Maps = [];
        public HashSet<string> Rooms = [];
        public Dictionary<string, Dictionary<string, int>> Values = [];
    }
    sealed class MeshUse {
        public int Count, Scaled;
        public Dictionary<string, int> Maps = [];
        public Dictionary<string, int> MaterialSets = [];
        public Dictionary<string, int> Collisions = [];
    }

    static JsonObject MapCounts(Dictionary<string, int> m) => new(m.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value)));

    static JsonArray Top(Dictionary<string, int> m, int n, Func<string, JsonNode?> value) =>
        new(m.OrderByDescending(kv => kv.Value).Take(n).Select(kv => (JsonNode)new JsonObject { ["value"] = value(kv.Key), ["count"] = kv.Value }).ToArray());

    static JsonObject SeenJson(Dictionary<string, Dictionary<string, int>> values) {
        var o = new JsonObject();
        foreach (var (k, vals) in values.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            o[k] = new JsonObject { ["actors"] = vals.Values.Sum(), ["values"] = Top(vals, 8, s => JsonNode.Parse(s)) };
        return o;
    }

    /// <summary>BP 클래스 사슬(부모 BP 포함)의 변수·디스패처·함수</summary>
    static void Describe(GameFiles game, string cls, ClassUse use, JsonObject o) {
        var chain = new List<UBlueprintGeneratedClass>();
        UStruct? nativeParent = null;
        for (var c = game.Provider.LoadPackageObject<UBlueprintGeneratedClass>(cls); c != null;) {
            chain.Add(c);
            var sup = c.SuperStruct?.Load();
            if (sup is UBlueprintGeneratedClass b) c = b;
            else { nativeParent = sup as UStruct; break; }
        }
        o["kind"] = "blueprint";
        o["parents"] = new JsonArray(chain.Skip(1).Select(c => (JsonNode)c.Name).Append(nativeParent?.Name ?? "?").ToArray());

        EnumValues.Register(chain[0]);
        // CDO 값: 부모부터 덮어쓴다
        var defaults = new Dictionary<string, FPropertyTag>();
        foreach (var c in Enumerable.Reverse(chain))
            if (c.ClassDefaultObject.Load() is UObject cdo) foreach (var p in cdo.Properties) defaults[p.Name.Text] = p;

        var props = new JsonArray();
        var dispatchers = new JsonArray();
        var functions = new JsonArray();
        var componentNames = MeshCache.ComponentNames(chain).ToHashSet();
        foreach (var c in chain) {
            var owner = c.Name;
            foreach (var e in c.Owner!.GetExports()) {
                if (e.Outer?.Name != owner) continue;
                if (e is UFunction fn) {
                    var flags = fn.FunctionFlags;
                    if (fn.Name.StartsWith("ExecuteUbergraph") || fn.Name == "UserConstructionScript" || fn.Name.Contains("__")) continue;
                    if (!flags.HasFlag(EFunctionFlags.FUNC_BlueprintCallable) && !flags.HasFlag(EFunctionFlags.FUNC_BlueprintEvent)) continue;
                    functions.Add(new JsonObject { ["name"] = fn.Name, ["owner"] = owner, ["event"] = flags.HasFlag(EFunctionFlags.FUNC_BlueprintEvent) ? true : null });
                    continue;
                }
                if (e is not UProperty prop) continue;
                var name = prop.Name;
                if (componentNames.Contains(name) || name == "UberGraphFrame" || name.Contains("__")) continue;
                var pf = prop.PropertyFlags;
                if (e.ExportType == "MulticastDelegateProperty") {
                    if (pf.HasFlag(EPropertyFlags.BlueprintAssignable)) dispatchers.Add(new JsonObject { ["name"] = name, ["owner"] = owner });
                    continue;
                }
                var editable = pf.HasFlag(EPropertyFlags.Edit) && !pf.HasFlag(EPropertyFlags.DisableEditOnInstance);
                var seen = use.Values.ContainsKey(name);
                if (!editable && !seen) continue;   // 레벨에서 못 바꾸고 템플릿에도 없는 변수(내부 상태)는 뺀다
                var j = new JsonObject { ["name"] = name, ["owner"] = owner };
                TypeOf(prop, j);
                j["default"] = defaults.TryGetValue(name, out var tag) ? DefaultValue(tag) : null;
                if (!editable) j["editable"] = false;
                if (pf.HasFlag(EPropertyFlags.ExposeOnSpawn)) j["exposeOnSpawn"] = true;
                if (use.Values.TryGetValue(name, out var vals)) j["seen"] = new JsonObject { ["actors"] = vals.Values.Sum(), ["values"] = Top(vals, 8, s => JsonNode.Parse(s)) };
                props.Add(j);
            }
        }
        // 템플릿에 나왔지만 BP 변수로 찾지 못한 것(네이티브 부모 속성 등)
        var known = props.Select(p => (string?)p!["name"]).ToHashSet();
        foreach (var (k, vals) in use.Values.Where(kv => !known.Contains(kv.Key)).OrderBy(kv => kv.Key, StringComparer.Ordinal))
            props.Add(new JsonObject { ["name"] = k, ["owner"] = nativeParent?.Name ?? "?", ["type"] = "native", ["seen"] = new JsonObject { ["actors"] = vals.Values.Sum(), ["values"] = Top(vals, 8, s => JsonNode.Parse(s)) } });
        o["properties"] = props;
        if (dispatchers.Count > 0) o["dispatchers"] = dispatchers;
        if (functions.Count > 0) o["functions"] = functions;
    }

    static void TypeOf(UProperty prop, JsonObject j) {
        j["type"] = prop.ExportType.Replace("Property", "").ToLowerInvariant();
        UEnum? en = prop switch {
            UByteProperty b when b.Enum is { IsNull: false } bi => bi.Load<UEnum>(),
            UEnumProperty ep when ep.Enum is { IsNull: false } ei => ei.Load<UEnum>(),
            _ => null,
        };
        if (en != null) {
            j["type"] = "enum";
            j["enum"] = en.Name;
            var names = new JsonObject();
            var display = DisplayNames(en);
            foreach (var (n, v) in en.Names) {
                var shortName = n.Text[(n.Text.LastIndexOf(':') + 1)..];
                if (shortName.EndsWith("_MAX")) continue;
                names[v.ToString()] = display.GetValueOrDefault(n.Text) ?? shortName;
            }
            j["values"] = names;
        }
        if (prop is UObjectPropertyBase op && op.PropertyClass is { IsNull: false } pc) j["class"] = pc.Name;
        if (prop is UStructProperty sp && sp.Struct is { IsNull: false } st) j["struct"] = st.Name;
        if (prop is UArrayProperty ap && ap.Inner is { IsNull: false } inner && inner.Load() is UProperty ip) {
            var ij = new JsonObject();
            TypeOf(ip, ij);
            j["inner"] = ij;
        }
    }

    /// <summary>사용자 정의 열거형(UserDefinedEnum)의 표시 이름. 쿠킹 데이터에 남아 있으면 쓴다</summary>
    static Dictionary<string, string> DisplayNames(UEnum en) {
        var map = new Dictionary<string, string>();
        try {
            if (en.GetOrDefault<UScriptMap>("DisplayNameMap") is { } dm)
                foreach (var (k, v) in dm.Properties)
                    if (k?.GenericValue is FName kn && v?.GenericValue is FText t) map[kn.Text.Contains("::") ? kn.Text : en.Name + "::" + kn.Text] = t.Text;
        } catch { /* 표시 이름이 없으면 내부 이름을 쓴다 */ }
        return map;
    }

    static JsonNode? DefaultValue(FPropertyTag tag) => tag.Tag?.GenericValue switch {
        bool b => b,
        int i => i,
        byte by => (int)by,
        float f => Math.Round(f, 3),
        double d => Math.Round(d, 3),
        string s => s,
        FName n => EnumValues.Find(n.Text) is { } en ? en : n.Text,
        FText t => t.Text,
        FPackageIndex pi => pi.IsNull ? null : "#" + pi.Name,
        UScriptArray arr => $"[{arr.Properties.Count}]",
        _ => "?",
    };
}
