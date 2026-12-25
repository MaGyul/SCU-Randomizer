using System.Security.Cryptography;
using System.Text.Json.Nodes;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Engine;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Assets.Exports.SkeletalMesh;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;
using CUE4Parse.UE4.Objects.Core.Math;
using CUE4Parse.UE4.Objects.Engine;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse_Conversion;
using CUE4Parse_Conversion.Options;
using CUE4Parse_Conversion.Textures;
using SkiaSharp;

namespace Scu.Assets;

/// <summary>
/// 구역 JSON들이 쓰는 메시(StaticMeshActor의 mesh, BP의 SCS 메시 컴포넌트)를 GLB로 뽑아 캐시를 만든다.
///   <out>/meshes/<게임 경로>.glb       메시(위치·법선·UV0) + 재질 이름. 텍스처는 빼고 카탈로그로 잇는다 (Glb.Strip)
///   <out>/textures/<sha1>.webp         베이스 컬러 텍스처, 내용이 같으면 한 번만, 긴 변 maxTexture 이하
///   <out>/catalog.json                 { meshes: { 경로: { glb, bounds, slots:[재질 경로] } }, materials: { 재질 경로: { texture, color } }, blueprints: { 클래스: { parts:[...] } } }
/// GLB 재질 이름은 "slot:N"이다. 그리는 쪽은 액터(또는 BP 부품)의 materials[N] ?? slots[N]으로 재질을 고르고 catalog.materials에서 텍스처를 찾는다.
/// (섹션 수가 맞지 않아 슬롯으로 못 바꾼 메시는 원래 재질 이름과 그 텍스처를 meshes[].materials에 둔다)
/// </summary>
public static class MeshCache {
    public sealed class Stats {
        public int Meshes, MeshFail, Blueprints, BlueprintFail, Materials, MaterialFail, Textures, TexturesReused;
        public long TextureBytes, MeshBytes;
        public override string ToString() => $"meshes={Meshes} meshFail={MeshFail} blueprints={Blueprints} bpFail={BlueprintFail} materials={Materials} matFail={MaterialFail} textures={Textures} (reused {TexturesReused}) size: meshes {MeshBytes / 1024 / 1024}MB, textures {TextureBytes / 1024 / 1024}MB";
    }

    /// <summary>에디터에서 종류를 고를 수 있는 BP: 변수와 가장 큰 번호(1부터)</summary>
    static readonly Dictionary<string, (string Var, int Max)> EditorChoices = new() {
        ["BP_EquipItem_C"] = ("EquipItemeType", 12), ["BP_Heal_C"] = ("Type", 2), ["BP_DoorActor_Push_C"] = ("DoorType", 2),
    };

    public static async Task<JsonObject> Build(GameFiles game, IEnumerable<string> zoneFiles, string outDir, int maxTexture, Stats st, Action<string, double>? progress = null) {
        outDir = Path.GetFullPath(outDir);
        var meshes = new SortedSet<string>(StringComparer.Ordinal);
        var classes = new SortedSet<string>(StringComparer.Ordinal);
        var materialPaths = new SortedSet<string>(StringComparer.Ordinal);
        var bpActors = new Dictionary<string, List<(JsonObject? Vars, int Stage)>>(StringComparer.Ordinal);
        foreach (var f in zoneFiles) {
            var zone = Json.Read(f);
            var stageNo = BpEval.StageNumbers.GetValueOrDefault((string?)zone["source"]?["stage"] ?? "", 0);
            foreach (var a in zone["actors"]!.AsArray()) {
                if ((string?)a!["class"] is { } bc && bc.StartsWith("/Game/"))
                    (bpActors.TryGetValue(bc, out var l) ? l : bpActors[bc] = []).Add((a["vars"]?.AsObject(), stageNo));
                if ((string?)a!["mesh"] is { } m) meshes.Add(m);
                foreach (var mat in a["materials"]?.AsArray() ?? []) if ((string?)mat is { } mp) materialPaths.Add(mp);
                foreach (var (_, pv) in a["parts"]?.AsObject() ?? []) {
                    if ((string?)pv!["mesh"] is { } pm) meshes.Add(pm);
                    foreach (var mat in pv["materials"]?.AsArray() ?? []) if ((string?)mat is { } mp) materialPaths.Add(mp);
                }
                if ((string?)a["class"] is { } c && (c.StartsWith("/Game/") || c.StartsWith("/Engine/"))) classes.Add(c);
            }
        }

        // 에디터에서는 템플릿에 없던 조합도 고를 수 있으므로, 모든 스테이지와 고를 수 있는 종류의 겉모양을 더한다
        foreach (var cls in classes.Where(c => c.StartsWith("/Game/"))) {
            var uses = bpActors.TryGetValue(cls, out var l) ? l : bpActors[cls] = [];
            foreach (var stage in BpEval.StageNumbers.Values) {
                uses.Add((null, stage));
                if (!EditorChoices.TryGetValue(cls[(cls.LastIndexOf('.') + 1)..], out var choice)) continue;
                for (var v = 1; v <= choice.Max; v++) uses.Add((new JsonObject { [choice.Var] = v }, stage));
            }
        }

        // BP: SCS 부품
        var blueprints = new JsonObject();
        var step = 0;
        foreach (var cls in classes) {
            progress?.Invoke("blueprints", 0.2 * step++ / classes.Count);
            try {
                var parts = BlueprintParts(game, cls, out var notes);
                foreach (var p in parts) {
                    if ((string?)p!["mesh"] is { } m) meshes.Add(m);
                    foreach (var mat in p["materials"]?.AsArray() ?? []) if ((string?)mat is { } mp) materialPaths.Add(mp);
                }
                var bp = new JsonObject { ["parts"] = parts };
                if (Spawned.Parts(game, cls) is { } spawn) {
                    bp["spawn"] = spawn;
                    foreach (var p in spawn) {
                        if ((string?)p!["mesh"] is { } sm) meshes.Add(sm);
                        if ((string?)p["decal"] is { } dm) materialPaths.Add(dm);
                    }
                }
                var variants = Variants(game, cls, bpActors.GetValueOrDefault(cls) ?? [], notes, out var inputs);
                SkeletalPose.AddVariants(game, cls, parts, variants, inputs);
                if (variants.Count > 0) {
                    bp["inputs"] = inputs;
                    bp["variants"] = variants;
                    foreach (var v in variants) foreach (var (_, pv) in v!["parts"]!.AsObject()) {
                        if ((string?)pv!["mesh"] is { } vm) meshes.Add(vm);
                        foreach (var mat in pv["materials"]?.AsArray() ?? []) if ((string?)mat is { } mp) materialPaths.Add(mp);
                    }
                }
                if (notes.Count > 0) bp["notes"] = notes;
                blueprints[cls] = bp;
                st.Blueprints++;
            } catch (Exception e) {
                Console.Error.WriteLine($"  bp {cls}: {e.Message}");
                blueprints[cls] = new JsonObject { ["error"] = e.Message };
                st.BlueprintFail++;
            }
        }

        // 메시: CUE4Parse 세션으로 GLB를 임시 폴더에 뽑은 뒤 텍스처를 떼어 낸다
        var raw = Path.Combine(outDir, ".raw");
        var session = new ExportSession(null!);
        var loaded = new Dictionary<string, UObject>();
        var added = new HashSet<string>();
        var catalog = new JsonObject();
        foreach (var path in meshes) {
            try {
                var source = path.Split('#')[0];   // "#자세"는 같은 스켈레탈 메시를 다른 자세로 굳힌 것
                var mesh = game.Provider.LoadPackageObject<UObject>(source);
                if (mesh is not (UStaticMesh or USkeletalMesh)) throw new InvalidDataException($"unsupported mesh class {mesh.ExportType}");
                loaded[path] = mesh;
                if (added.Add(source)) session.Add(mesh);
            } catch (Exception e) {
                Console.Error.WriteLine($"  mesh {path}: {e.Message}");
                catalog[path] = new JsonObject { ["error"] = e.Message };
                st.MeshFail++;
            }
        }
        progress?.Invoke("meshes", 0.2);
        var results = await session.RunAsync(raw, Options, null!, CancellationToken.None);
        var glbByObject = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in results) {
            var glb = r.DiskFilePaths?.FirstOrDefault(p => p.EndsWith(".glb", StringComparison.OrdinalIgnoreCase));
            if (r.Success && glb != null) glbByObject[RoomExport.ToGame(r.ObjectPath)] = glb;
        }
        var texDir = Path.Combine(outDir, "textures");
        Directory.CreateDirectory(texDir);
        foreach (var (path, mesh) in loaded) {
            var entry = new JsonObject();
            try {
                if (!glbByObject.TryGetValue(path.Split('#')[0], out var rawGlb)) throw new InvalidDataException("no glb exported");
                var sm = mesh as UStaticMesh;
                var sk = mesh as USkeletalMesh;
                var slots = (sm != null
                    ? sm.StaticMaterials?.Select(s => s.MaterialInterface is { IsNull: false } mi ? RoomExport.ToGame(FullName(mi)) : null).ToArray()
                    : sk!.SkeletalMaterials?.Select(s => s.MaterialInterface is { IsNull: false } mi ? RoomExport.ToGame(FullName(mi)) : null).ToArray()) ?? [];
                var sections = sm != null
                    ? sm.RenderData?.LODs?.FirstOrDefault()?.Sections?.Select(s => s.MaterialIndex).ToArray()
                    : sk!.LODModels?.FirstOrDefault()?.Sections?.Select(s => (int)s.MaterialIndex).ToArray();
                var rawBytes = File.ReadAllBytes(rawGlb);
                var clip = SkeletalPose.IsClip(path);
                if (sk != null) rawBytes = clip ? SkeletalPose.Animate(game, sk, rawBytes, path) : SkeletalPose.Bake(game, sk, rawBytes, path.Contains('#') ? path.Split('#')[1] : null);
                var stripped = Glb.Strip(rawBytes, sections, slots.Length, clip);
                if (clip) entry["animated"] = true;
                if (stripped.BySlot) {
                    foreach (var s in slots) if (s != null) materialPaths.Add(s);
                    entry["slots"] = new JsonArray(slots.Select(s => (JsonNode?)s).ToArray());
                } else {
                    var mats = new JsonArray();
                    foreach (var (name, color) in stripped.Materials)
                        mats.Add(new JsonObject { ["name"] = name, ["texture"] = color == null ? null : "textures/" + SaveTexture(color, texDir, maxTexture, st) });
                    entry["materials"] = mats;
                    Console.Error.WriteLine($"  mesh {path}: sections do not match primitives, kept material names");
                }
                var rel = "meshes/" + path.TrimStart('/').Split('.')[0] + (path.Contains('#') ? "_" + path.Split('#')[1] : "") + ".glb";
                var file = Path.Combine(outDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllBytes(file, stripped.Bytes);
                st.MeshBytes += new FileInfo(file).Length;
                entry["glb"] = rel;
                if ((sm?.RenderData?.Bounds ?? sk?.ImportedBounds) is { } b)
                    entry["bounds"] = new JsonArray(UeMath.Round2(b.Origin.X), UeMath.Round2(b.Origin.Y), UeMath.Round2(b.Origin.Z), UeMath.Round2(b.BoxExtent.X), UeMath.Round2(b.BoxExtent.Y), UeMath.Round2(b.BoxExtent.Z));
                st.Meshes++;
            } catch (Exception e) {
                Console.Error.WriteLine($"  mesh {path}: {e.Message}");
                entry["error"] = e.Message;
                st.MeshFail++;
            }
            catalog[path] = entry;
        }
        // 재질: 베이스 컬러 텍스처와 색
        var materials = new JsonObject();
        step = 0;
        foreach (var mp in materialPaths) {
            progress?.Invoke("materials", 0.5 + 0.5 * step++ / materialPaths.Count);
            var me = new JsonObject();
            try {
                var mat = game.Provider.LoadPackageObject<UMaterialInterface>(mp);
                var prm = new CMaterialParams2();
                mat.GetParams(prm, EMaterialDepth.AllLayers);
                if (BaseColorTexture(prm) is { } t2) {
                    var decoded = TextureDecoder.Decode(t2, Options, CancellationToken.None);
                    if (decoded != null) {
                        using var bmp = TextureEncoder.ToSkBitmap(decoded);
                        using var masked = mat.GetOrDefault<FName>("MaterialDomain").Text == "MD_DeferredDecal" ? WithOpacity(bmp, prm) : null;
                        using var img = SKImage.FromBitmap(masked ?? bmp);
                        using var png = img.Encode(SKEncodedImageFormat.Png, 100);
                        me["texture"] = "textures/" + SaveTexture(png.ToArray(), texDir, maxTexture, st);
                    }
                }
                FLinearColor? color = prm.TryGetLinearColor(out var dc, CMaterialParams2.DiffuseColors[0]) ? dc : null;
                foreach (var (k, v) in prm.Colors) if (color == null && k.Contains("Color", StringComparison.OrdinalIgnoreCase)) color = v;
                if (color is { } c) me["color"] = new JsonArray(UeMath.Round2(c.R), UeMath.Round2(c.G), UeMath.Round2(c.B));
                if (mat.GetOrDefault<FName>("BlendMode").Text is { } blend && blend != "None") me["blend"] = blend.Replace("EBlendMode::", "");
                st.Materials++;
            } catch (Exception e) {
                me["error"] = e.Message;
                st.MaterialFail++;
            }
            materials[mp] = me;
        }

        if (Environment.GetEnvironmentVariable("SCU_KEEP_RAW") != "1")
        try { Directory.Delete(raw, true); } catch { /* 임시 폴더: 남아도 다음 실행이 덮어쓴다 */ }

        var result = new JsonObject {
            ["format"] = "scu-zone-catalog",
            ["version"] = 1,
            ["created"] = DateTime.UtcNow.ToString("o"),
            ["maxTexture"] = maxTexture,
            ["meshes"] = catalog,
            ["materials"] = materials,
            ["blueprints"] = blueprints,
        };
        Json.Write(Path.Combine(outDir, "catalog.json"), result);
        return result;
    }

    /// <summary>
    /// 베이스 컬러 텍스처 고르기. 쿠킹된 UMaterial은 파라미터 이름이 없어 CUE4Parse가 텍스처 이름으로 추정한다:
    /// PM_Diffuse(추정 결과) → 이름이 베이스 컬러처럼 보이는 것 → 노멀·거칠기·마스크가 아닌 첫 텍스처
    /// </summary>
    static UTexture2D? BaseColorTexture(CMaterialParams2 prm) {
        UTexture2D? Load(string key) => prm.Textures.TryGetValue(key, out var o) ? o.Load() as UTexture2D : null;
        if (Load(CMaterialParams2.FallbackDiffuse) is { } t) return t;
        var regex = new System.Text.RegularExpressions.Regex(CMaterialParams2.RegexDiffuse, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var names = prm.Textures.Keys.Where(k => !k.StartsWith("PM_")).ToList();
        foreach (var k in names) if (regex.IsMatch(k) && Load(k) is { } r) return r;
        var notColor = new System.Text.RegularExpressions.Regex(@"(normal|_n$|rough|_r$|_m$|mask|_h$|height|ambient|_ao|occlusion|metal|spec|noise|emiss)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        foreach (var k in names) if (!notColor.IsMatch(k) && Load(k) is { } r) return r;
        return null;
    }

    /// <summary>데칼은 모양이 따로 있는 불투명도 텍스처로 정해진다. 색 텍스처의 알파에 넣는다</summary>
    static SKBitmap WithOpacity(SKBitmap color, CMaterialParams2 prm) {
        var result = color.Copy(SKColorType.Rgba8888);
        var name = prm.Textures.Keys.FirstOrDefault(k => k.Contains("Opacity", StringComparison.OrdinalIgnoreCase));
        if (name == null || prm.Textures[name].Load() is not UTexture2D texture || TextureDecoder.Decode(texture, Options, CancellationToken.None) is not { } decoded) return result;
        using var opacity = TextureEncoder.ToSkBitmap(decoded);
        for (int y = 0; y < result.Height; y++)
            for (int x = 0; x < result.Width; x++)
                result.SetPixel(x, y, result.GetPixel(x, y).WithAlpha(opacity.GetPixel(x * opacity.Width / result.Width, y * opacity.Height / result.Height).Red));
        return result;
    }

    static readonly ExportOptions Options = new(meshFormat: EMeshFormat.Gltf2, textureFormat: ETextureFormat.Png, exportMaterials: true);

    /// <summary>같은 원본은 한 번만: 원본 바이트의 sha1을 이름으로 쓴다. 긴 변을 maxTexture 이하로 줄여 WebP로 저장</summary>
    static string SaveTexture(byte[] png, string texDir, int maxTexture, Stats st) {
        var name = Convert.ToHexString(SHA1.HashData(png)).ToLowerInvariant()[..20] + ".webp";
        var file = Path.Combine(texDir, name);
        if (File.Exists(file)) { st.TexturesReused++; return name; }
        using var bmp = SKBitmap.Decode(png) ?? throw new InvalidDataException("texture decode failed");
        var scale = Math.Min(1.0, (double)maxTexture / Math.Max(bmp.Width, bmp.Height));
        using var sized = scale < 1.0 ? bmp.Resize(new SKImageInfo(Math.Max(1, (int)(bmp.Width * scale)), Math.Max(1, (int)(bmp.Height * scale))), SKFilterQuality.High) : null;
        using var image = SKImage.FromBitmap(sized ?? bmp);
        using var data = image.Encode(SKEncodedImageFormat.Webp, 85);
        File.WriteAllBytes(file, data.ToArray());
        st.Textures++;
        st.TextureBytes += data.Size;
        return name;
    }

    /// <summary>BP SCS의 컴포넌트 트리 (부모 BP부터). 루트 노드 자신의 상대 변환은 생성 위치가 덮으므로 0으로 둔다</summary>
    static JsonArray BlueprintParts(GameFiles game, string cls, out JsonArray notes) {
        var parts = new JsonArray();
        var localNotes = new JsonArray();
        var chain = new List<UBlueprintGeneratedClass>();
        for (var c = game.Provider.LoadPackageObject<UBlueprintGeneratedClass>(cls); c != null; c = c.SuperStruct?.Load() as UBlueprintGeneratedClass) chain.Add(c);
        chain.Reverse();
        var nameToIndex = new Dictionary<string, int>();
        foreach (var bgc in chain) {
            if (bgc.InheritableComponentHandler is { IsNull: false }) localNotes.Add($"{bgc.Name}: InheritableComponentHandler overrides ignored");
            if (bgc.SimpleConstructionScript?.Load() is not USimpleConstructionScript scs) continue;
            void Walk(USCS_Node node, int parent, bool isRoot) {
                var comp = node.GetComponentTemplate();
                var name = node.InternalVariableName.Text;
                var loc = comp?.GetOrDefault("RelativeLocation", new FVector(0, 0, 0)) ?? new FVector(0, 0, 0);
                var rot = comp?.GetOrDefault("RelativeRotation", new FRotator(0, 0, 0)) ?? new FRotator(0, 0, 0);
                var scale = comp?.GetOrDefault("RelativeScale3D", new FVector(1, 1, 1)) ?? new FVector(1, 1, 1);
                var part = new JsonObject {
                    ["name"] = name,
                    ["class"] = comp?.ExportType,
                    ["parent"] = parent,
                    ["loc"] = isRoot ? new JsonArray(0, 0, 0) : new JsonArray(UeMath.Round2(loc.X), UeMath.Round2(loc.Y), UeMath.Round2(loc.Z)),
                    ["rot"] = isRoot ? new JsonArray(0, 0, 0) : new JsonArray(UeMath.Round2(rot.Pitch), UeMath.Round2(rot.Yaw), UeMath.Round2(rot.Roll)),
                    ["scale"] = isRoot ? new JsonArray(1, 1, 1) : new JsonArray(UeMath.Round2(scale.X), UeMath.Round2(scale.Y), UeMath.Round2(scale.Z)),
                };
                if (comp != null && (comp.GetOrDefault("bHiddenInGame", false) || !comp.GetOrDefault("bVisible", true))) part["hidden"] = true;
                if (comp?.GetOrDefault<FPackageIndex>("StaticMesh") is { IsNull: false } mi) part["mesh"] = RoomExport.ToGame(FullName(mi));
                if (comp?.GetOrDefault<FPackageIndex>("SkeletalMesh") is { IsNull: false } ski) part["mesh"] = RoomExport.ToGame(FullName(ski));
                if (comp?.GetOrDefault<FPackageIndex[]>("OverrideMaterials") is { Length: > 0 } om)
                    part["materials"] = new JsonArray(om.Select(m => m.IsNull ? null : (JsonNode?)RoomExport.ToGame(FullName(m))).ToArray());
                var idx = parts.Count;
                parts.Add(part);
                nameToIndex[name] = idx;
                foreach (var child in node.GetChildNodes()) Walk(child, idx, false);
            }
            foreach (var root in scs.GetRootNodes()) {
                var parentName = root.GetOrDefault<FName>("ParentComponentOrVariableName").Text;
                var attached = parentName != "None" && nameToIndex.TryGetValue(parentName, out var pi) ? pi : -1;
                Walk(root, attached, attached < 0);
            }
        }
        notes = localNotes;
        return parts;
    }

    /// <summary>
    /// BP 겉모양 변형: 템플릿에 나온 (변수, 스테이지) 조합마다 BpEval을 돌려, 겉모양을 바꾸는 입력과 그 결과를 모은다.
    /// inputs: { 변수: 기본값, ..., "stage": true(스테이지를 읽으면) }. variants: [{ when: { 변수: 값, stage: n }, parts: { 컴포넌트: 변경 } }]
    /// 그리는 쪽은 액터 변수(없으면 기본값)와 방의 스테이지로 when이 모두 맞는 변형을 고른다.
    /// </summary>
    static JsonArray Variants(GameFiles game, string cls, List<(JsonObject? Vars, int Stage)> uses, JsonArray notes, out JsonObject inputs) {
        inputs = new JsonObject();
        var result = new JsonArray();
        var chain = new List<UBlueprintGeneratedClass>();
        for (var c = game.Provider.LoadPackageObject<UBlueprintGeneratedClass>(cls); c != null; c = c.SuperStruct?.Load() as UBlueprintGeneratedClass) chain.Add(c);
        var comps = ComponentNames(chain);
        var runs = new List<(JsonObject Vars, int Stage, BpEval Eval)>();
        var seen = new HashSet<string>();
        if (uses.Count == 0) uses = [(null, 0)];
        foreach (var (vars, stageNo) in uses) {
            var key = (vars?.ToJsonString() ?? "{}") + "|" + stageNo;
            if (!seen.Add(key)) continue;
            var ev = new BpEval(chain, comps, stageNo);
            foreach (var (k, v) in vars ?? []) ev.SetVar(k, v);
            ev.Run();
            foreach (var n in ev.Notes.Distinct()) if (!notes.Any(x => (string?)x == n)) notes.Add(n);
            runs.Add((vars ?? new JsonObject(), stageNo, ev));
        }
        var read = new SortedSet<string>(runs.SelectMany(r => r.Eval.ReadVars), StringComparer.Ordinal);
        var readStage = runs.Any(r => r.Eval.ReadStage);
        var first = runs[0].Eval;
        foreach (var n in read) inputs[n] = first.DefaultOf(n) switch {
            bool b => JsonValue.Create(b), int i => JsonValue.Create(i), double x => JsonValue.Create(x), float x => JsonValue.Create(x), string s => JsonValue.Create(s), _ => null,
        };
        if (readStage) inputs["stage"] = true;
        var inputsOf = inputs;
        // 겉모양을 바꾸지 않는 변수는 조건에서 뺀다(선반의 아이템 지정 등). 남겨 두면 템플릿에 없던 값을 고른 액터에 맞는 변형이 없다
        var looks = runs.Select(r => r.Eval.PartsJson().ToJsonString()).ToArray();
        string Key(int i, string without) => string.Join("|", read.Where(n => n != without).Select(n => (runs[i].Vars[n] ?? inputsOf[n])?.ToJsonString() ?? "null")) + "|" + (readStage ? runs[i].Stage : 0);
        foreach (var n in read.ToArray())
            if (Enumerable.Range(0, runs.Count).GroupBy(i => Key(i, n)).All(g => g.Select(i => looks[i]).Distinct().Count() == 1)) { read.Remove(n); inputs.Remove(n); }
        var byWhen = new Dictionary<string, JsonObject>();
        foreach (var (vars, stageNo, ev) in runs) {
            var parts = ev.PartsJson();
            if (parts.Count == 0) continue;
            var when = new JsonObject();
            foreach (var n in read) when[n] = vars[n]?.DeepClone() ?? inputs[n]?.DeepClone();
            if (readStage) when["stage"] = stageNo;
            var wk = when.ToJsonString();
            if (byWhen.ContainsKey(wk)) continue;
            byWhen[wk] = new JsonObject { ["when"] = when, ["parts"] = parts };
        }
        foreach (var v in byWhen.Values) result.Add(v);
        return result;
    }

    /// <summary>BP 사슬의 SCS 컴포넌트 변수 이름 전부</summary>
    public static List<string> ComponentNames(IEnumerable<UBlueprintGeneratedClass> chain) {
        var names = new List<string>();
        void Walk(USCS_Node n) { names.Add(n.InternalVariableName.Text); foreach (var c in n.GetChildNodes()) Walk(c); }
        foreach (var c in chain) if (c.SimpleConstructionScript?.Load() is USimpleConstructionScript scs) foreach (var r in scs.GetRootNodes()) Walk(r);
        return names;
    }

    internal static string FullName(FPackageIndex idx) {
        var chain = new List<string>();
        for (var x = idx.ResolvedObject; x != null; x = x.Outer) chain.Add(x.Name.Text);
        chain.Reverse();
        return chain.Count == 1 ? chain[0] : chain[0] + "." + string.Join(":", chain.Skip(1));
    }
}
