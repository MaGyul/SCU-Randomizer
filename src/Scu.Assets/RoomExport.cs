using System.Numerics;
using System.Text.Json.Nodes;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Assets.Objects.Properties;
using CUE4Parse.UE4.Objects.Core.Math;
using CUE4Parse.UE4.Objects.UObject;

namespace Scu.Assets;

/// <summary>
/// 구역 umap(split-rooms가 만든 SCURoom_*) → scu-zone v1 템플릿 JSON (SUC.dll ZoneLayout 형식, docs/zone-layout-format.md).
/// 좌표는 방 루트(ArireRoot_*) 기준. 액터 export에 저장된 속성은 원형(BP 기본값)과 다른 값뿐이라 그대로 vars가 된다.
/// </summary>
public static class RoomExport {
    // 액터 export에 붙지만 BP 변수가 아닌 것
    static readonly HashSet<string> NativeActorProps = [
        "RootComponent", "BlueprintCreatedComponents", "InstanceComponents", "Tags", "bHidden", "bCanBeDamaged", "Owner", "Instigator",
        "UberGraphFrame", "StaticMeshComponent", "LightComponent", "PointLightComponent", "SpotLightComponent", "AudioComponent", "SpriteComponent",
        "ArrowComponent", "BrushComponent", "Brush", "BrushType", "BrushBuilder", "bActorLabelEditable", "CreationTime", "NetDormancy", "InputPriority",
        "RemoteRole", "Role", "ReplicatedMovement", "bReplicates", "bNetLoadOnClient", "SpawnCollisionHandlingMethod", "bAllowTickBeforeBeginPlay",
    ];

    public sealed class Stats {
        public int Actors, SkippedClass, Vars, Refs, Lights, Links, Warnings;
        public override string ToString() => $"actors={Actors} skippedClass={SkippedClass} vars={Vars} refs={Refs} lights={Lights} links={Links} warnings={Warnings}";
    }

    public static JsonObject Export(GameFiles game, string package, string? rootName, Stats st, JsonObject? extraSource = null) {
        var pkg = game.Provider.LoadPackage(package);
        var exports = pkg.GetExports().ToList();
        var level = exports.FirstOrDefault(e => e.ExportType == "Level") ?? throw new InvalidDataException("no Level export");
        var levelScript = level.GetOrDefault<FPackageIndex>("LevelScriptActor");
        var actors = exports.Where(e => e.Outer?.Name.Text == level.Name && e.ExportType is not ("WorldSettings" or "Model" or "Level")
                                        && !(levelScript is { IsNull: false } && levelScript.Name == e.Name)).ToList();
        var root = rootName != null ? actors.FirstOrDefault(a => a.Name == rootName) : actors.FirstOrDefault(a => a.Name.StartsWith("ArireRoot_"));
        if (root == null) throw new InvalidDataException($"room root not found in {package}");

        var rootWorld = WorldOf(root) ?? Matrix4x4.Identity;
        Matrix4x4.Invert(rootWorld, out var toRoot);
        var rootPose = UeMath.Decompose(rootWorld);
        var names = new HashSet<string>(actors.Select(a => a.Name));
        var componentsOf = exports.Where(x => x.ExportType.EndsWith("Component") && x.Outer != null).ToLookup(x => x.Outer!.Name.Text);

        var links = new LevelLinks(exports, levelScript is { IsNull: false } ? levelScript.Load() : null);

        var list = new JsonArray();
        foreach (var a in actors) {
            if (a == root) continue;
            var rootComp = Comp(a, "RootComponent");
            // 브러시 볼륨(트리거/오디오/라이트매스 볼륨)과 트리거 액터: 레벨 스크립트 없이는 쓸모가 없고 모양도 브러시다 (DLL 내보내기와 같은 규칙)
            if (rootComp?.ExportType == "BrushComponent" || a.ExportType is "TriggerBox" or "TriggerSphere" or "TriggerCapsule") { st.SkippedClass++; continue; }
            var world = WorldOf(a);
            if (world == null) { st.SkippedClass++; continue; }   // 위치가 없는 논리 액터
            var p = UeMath.Decompose(world.Value * toRoot);
            var e = new JsonObject {
                ["id"] = a.Name,
                ["class"] = ClassPath(a),
                ["loc"] = Vec(p.X, p.Y, p.Z),
                ["rot"] = Vec(p.Pitch, p.Yaw, p.Roll),
            };
            if (Math.Abs(p.SX - 1) > 1e-4 || Math.Abs(p.SY - 1) > 1e-4 || Math.Abs(p.SZ - 1) > 1e-4) e["scale"] = Vec(p.SX, p.SY, p.SZ);
            if (a.GetOrDefault("bHidden", false)) e["hidden"] = true;

            // 스태틱 메시 액터
            if (a.ExportType == "StaticMeshActor" && rootComp != null) {
                var mesh = rootComp.GetOrDefault<FPackageIndex>("StaticMesh");
                if (mesh is { IsNull: false }) e["mesh"] = GamePath(mesh);
                var mats = rootComp.GetOrDefault<FPackageIndex[]>("OverrideMaterials");
                if (mats is { Length: > 0 }) e["materials"] = new JsonArray(mats.Select(m => m.IsNull ? null : (JsonNode?)GamePath(m)).ToArray());
                var body = rootComp.GetOrDefault<FStructFallback>("BodyInstance");
                var profile = body?.GetOrDefault<FName>("CollisionProfileName").Text;
                if (!string.IsNullOrEmpty(profile) && profile != "None" && profile != "BlockAll") e["collision"] = profile;
                var cull = rootComp.GetOrDefault("LDMaxDrawDistance", 0f);
                if (cull > 0) e["cull"] = UeMath.Round2(cull);
                if (rootComp.GetOrDefault("bHiddenInGame", false) || !rootComp.GetOrDefault("bVisible", true)) e["compHidden"] = true;
            }
            // 엔진 조명 액터
            if (a.ExportType is "PointLight" or "SpotLight" && Comp(a, "LightComponent") is { } lc) {
                var l = new JsonObject();
                if (lc.Properties.Any(t => t.Name.Text == "Intensity")) l["intensity"] = UeMath.Round2(lc.GetOrDefault("Intensity", 0f));
                if (lc.Properties.Any(t => t.Name.Text == "LightColor")) { var c = lc.GetOrDefault<FColor>("LightColor"); l["color"] = new JsonArray(c.R, c.G, c.B); }
                if (lc.Properties.Any(t => t.Name.Text == "AttenuationRadius")) l["radius"] = UeMath.Round2(lc.GetOrDefault("AttenuationRadius", 0f));
                if (lc.Properties.Any(t => t.Name.Text == "CastShadows")) l["shadows"] = lc.GetOrDefault("CastShadows", true);
                e["light"] = l;
                st.Lights++;
            }
            // BP 변수: 액터 export에 저장된 단순 값과 참조
            if (a.ExportType.EndsWith("_C")) {
                var vars = new JsonObject();
                foreach (var tag in a.Properties) {
                    var name = tag.Name.Text;
                    if (NativeActorProps.Contains(name) || tag.ArrayIndex != 0) continue;
                    var v = VarValue(tag, a, names, st);
                    if (v == null) continue;
                    vars[name] = v;
                    st.Vars++;
                }
                if (vars.Count > 0) e["vars"] = vars;
                if (PartOverrides(a, rootComp, componentsOf[a.Name]) is { Count: > 0 } parts) e["parts"] = parts;
                var pulls = links.PullTargets(a).Where(l => names.Contains(l.Target)).ToList();
                if (pulls.Count > 0) {
                    e["onPull"] = new JsonArray(pulls.Select(l => (JsonNode)new JsonObject { ["target"] = l.Target, ["call"] = l.Call }).ToArray());
                    st.Links += pulls.Count;
                }
            }
            list.Add(e);
            st.Actors++;
        }

        var source = extraSource ?? new JsonObject();
        source["package"] = package;
        source["room"] = root.Name;
        source["rootYaw"] = UeMath.Round2(rootPose.Yaw);
        if (root.Name.StartsWith("ArireRoot_") && root.Name.Length > 10) source["type"] = root.Name[10].ToString();
        return new JsonObject {
            ["format"] = "scu-zone",
            ["version"] = 1,
            ["name"] = source["map"] is { } m ? $"{m} {root.Name[Math.Min(10, root.Name.Length)..]}" : root.Name,
            ["source"] = source,
            ["actors"] = list,
        };
    }

    /// <summary>
    /// 맵에 놓은 BP 액터마다 따로 지정한 부품 값(메시, 재질, 보임, 상대 위치). 저장된 속성은 BP 기본값과 다른 것뿐이다.
    /// 예: 성역의 문은 Mesh_Wall 재질을 액터마다 M_SikkuiWhite로 바꿔 두었다. 루트의 위치는 액터 위치이므로 뺀다.
    /// </summary>
    static JsonObject PartOverrides(UObject actor, UObject? rootComp, IEnumerable<UObject> components) {
        var result = new JsonObject();
        foreach (var c in components) {
            var o = new JsonObject();
            bool Has(string n) => c.Properties.Any(t => t.Name.Text == n);
            if (c.ExportType == "StaticMeshComponent") {
                if (c.GetOrDefault<FPackageIndex>("StaticMesh") is { IsNull: false } m) o["mesh"] = GamePath(m);
                // 실행 중에 만든 재질(MaterialInstanceDynamic)은 맵 안에만 있어 참조할 수 없다
                if (c.GetOrDefault<FPackageIndex[]>("OverrideMaterials") is { Length: > 0 } mats) {
                    var list = mats.Select(x => x.IsNull || x.ResolvedObject?.Class?.Name.Text == "MaterialInstanceDynamic" ? null : GamePath(x)).ToArray();
                    if (list.Any(x => x != null)) o["materials"] = new JsonArray(list.Select(x => (JsonNode?)x).ToArray());
                }
            }
            if (c.ExportType is "StaticMeshComponent" or "SkeletalMeshComponent" or "SceneComponent") {
                if (Has("bVisible")) o["visible"] = c.GetOrDefault("bVisible", true);
                if (Has("bHiddenInGame")) o["hiddenInGame"] = c.GetOrDefault("bHiddenInGame", false);
                if (c != rootComp) {
                    if (Has("RelativeLocation")) { var v = c.GetOrDefault<FVector>("RelativeLocation"); o["loc"] = Vec(v.X, v.Y, v.Z); }
                    if (Has("RelativeRotation")) { var v = c.GetOrDefault<FRotator>("RelativeRotation"); o["rot"] = Vec(v.Pitch, v.Yaw, v.Roll); }
                    if (Has("RelativeScale3D")) { var v = c.GetOrDefault<FVector>("RelativeScale3D"); o["scale"] = Vec(v.X, v.Y, v.Z); }
                }
            }
            if (o.Count > 0) result[c.Name] = o;
        }
        return result;
    }

    static JsonNode? VarValue(FPropertyTag tag, UObject actor, HashSet<string> actorNames, Stats st) {
        switch (tag.Tag) {
            case BoolProperty b: return b.Value;
            case IntProperty i: return i.Value;
            case FloatProperty f: return UeMath.Round2(f.Value);
            case NameProperty n: return n.Value.Text;
            case StrProperty s: return s.Value;
            case ByteProperty by: return by.Value;
            case EnumProperty en: {
                // BP 열거형 값은 이름으로 저장된다("E::NewEnumerator2"). DLL은 1바이트 숫자로 넣으므로 실제 값으로 바꾼다
                var text = en.Value.Text;
                EnumValues.Register(actor.Class?.Load<UStruct>());
                if (EnumValues.TryGet(text, out var num)) return num;
                st.Warnings++;
                Console.Error.WriteLine($"  warn: {actor.Name}.{tag.Name.Text}: enum value {text} not converted");
                return null;
            }
            case ObjectProperty o: {
                var idx = o.Value;
                if (idx == null || idx.IsNull) return null;
                var res = idx.ResolvedObject;
                if (res == null) return null;
                if (idx.IsExport) {
                    // 같은 레벨의 액터만 (자기 컴포넌트 등은 뺀다)
                    if (res.Outer?.Name.Text == actor.Outer?.Name.Text && actorNames.Contains(res.Name.Text)) { st.Refs++; return "@" + res.Name.Text; }
                    return null;
                }
                return "#" + GamePath(idx);
            }
            default: return null;   // 구조체, 배열, 델리게이트 등은 v1에서 다루지 않는다
        }
    }

    static UObject? Comp(UObject o, string prop) {
        var idx = o.GetOrDefault<FPackageIndex>(prop);
        return idx is { IsNull: false } ? idx.Load() : null;
    }

    /// <summary>루트 컴포넌트에서 AttachParent를 따라 올라가며 월드 행렬을 만든다</summary>
    static Matrix4x4? WorldOf(UObject actor) {
        var comp = Comp(actor, "RootComponent");
        if (comp == null) return null;
        var m = Matrix4x4.Identity;
        for (int guard = 0; comp != null && guard < 64; guard++) {
            m *= Relative(comp);
            comp = Comp(comp, "AttachParent");
        }
        return m;
    }

    static Matrix4x4 Relative(UObject comp) {
        var l = comp.GetOrDefault("RelativeLocation", new FVector(0, 0, 0));
        var r = comp.GetOrDefault("RelativeRotation", new FRotator(0, 0, 0));
        var s = comp.GetOrDefault("RelativeScale3D", new FVector(1, 1, 1));
        return UeMath.Compose(l.X, l.Y, l.Z, r.Pitch, r.Yaw, r.Roll, s.X, s.Y, s.Z);
    }

    static string ClassPath(UObject a) => a.Class is { } cls ? FullPath(cls) : a.ExportType;

    static string GamePath(FPackageIndex idx) => FullPath(idx.ResolvedObject!);

    /// <summary>Outer 체인으로 "/패키지.객체[:하위]" 경로를 만든다. 가장 바깥이 패키지 이름(/Game/..., /Script/Engine)</summary>
    static string FullPath(CUE4Parse.UE4.Assets.ResolvedObject o) {
        var chain = new List<string>();
        for (var x = o; x != null; x = x.Outer) chain.Add(x.Name.Text);
        chain.Reverse();
        var pkg = ToGame(chain[0]);
        if (chain.Count == 1) return pkg;
        var path = pkg + "." + chain[1];
        for (int i = 2; i < chain.Count; i++) path += ":" + chain[i];
        return path;
    }

    /// <summary>"Kageroh/Content/X/Y.Y" → "/Game/X/Y.Y", "Engine/Content/X" → "/Engine/X". 이미 "/"로 시작하면 그대로</summary>
    public static string ToGame(string path) {
        if (path.StartsWith('/')) return path;
        var i = path.IndexOf("/Content/", StringComparison.Ordinal);
        if (i < 0) return "/" + path;
        var mount = path[..i];
        var rest = path[(i + 9)..];
        return mount == "Engine" ? "/Engine/" + rest : "/Game/" + rest;
    }

    static JsonArray Vec(double a, double b, double c) => new(UeMath.Round2(a), UeMath.Round2(b), UeMath.Round2(c));
}
