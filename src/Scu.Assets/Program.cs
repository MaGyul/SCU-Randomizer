using Scu.Assets;

// Scu.Assets: 구역 에디터용 에셋 도구. 모든 명령은 유저 PC의 pak만 읽고, 결과는 그 PC에만 둔다.
//   licenses      (함께 배포하는 라이브러리의 고지문)
//   dump-package  --paks <Paks 폴더> --package <패키지 경로>                 (조사용) export 목록
//   export-room   --paks <Paks> --package <구역 umap> [--root <루트 이름>] --out <파일>
//   export-rooms  --paks <Paks> --manifest <SCURooms.json> --out <폴더>
//   prepare       --paks <Paks> --rooms-pak <구역 pak> --manifest <SCURooms.json> --out <zones 폴더>   (앱이 쓴다) 아래 넷을 한 번에. 진행률은 한 줄 JSON
//   export-meshes --paks <Paks> --zones <JSON 또는 폴더>... --out <캐시 폴더> [--max-texture 1024]
//   palette --paks <Paks> --templates <폴더> --catalog <캐시/catalog.json> --out <zone-palette.json>
//   measure-rooms --templates <폴더> --catalog <캐시/catalog.json> --out <zone-rules.json>
static Dictionary<string, List<string>> ParseArgs(string[] args) {
    var map = new Dictionary<string, List<string>>();
    string? key = null;
    foreach (var a in args.Skip(1)) {
        if (a.StartsWith("--")) { key = a[2..]; map.TryAdd(key, []); }
        else if (key != null) map[key].Add(a);
    }
    return map;
}

// 매니페스트의 모든 방을 템플릿 JSON으로 뽑는다
static (int Ok, int Fail) ExportRooms(GameFiles game, string manifestFile, string outDir, Action<int, int>? progress, Action<string> log) {
    var manifest = Json.Read(manifestFile).AsArray();
    int ok = 0, fail = 0, n = 0;
    foreach (var room in manifest) {
        progress?.Invoke(n++, manifest.Count);
        var package = (string?)room?["package"];
        if (package == null) continue;
        var st = new RoomExport.Stats();
        try {
            // 패키지 이름 SCURoom_<맵>_<칸>
            var tail = package[(package.LastIndexOf('/') + 1)..];
            var parts = tail.Split('_');
            var source = new System.Text.Json.Nodes.JsonObject { ["map"] = parts.Length >= 3 ? parts[1] : null, ["slot"] = (string?)room!["slot"], ["stage"] = (string?)room["stage"] };
            var zone = RoomExport.Export(game, package, (string?)room["root"], st, source);
            // 격자 밖 공간(SCUSpace_)은 같은 칸의 방(SCURoom_)과 이름이 겹치므로 _space를 붙인다
            var space = parts[0] == "SCUSpace";
            if (space) zone["source"]!["space"] = true;
            Json.Write(Path.Combine(outDir, $"{parts[1]}_{parts[2]}{(space ? "_space" : "")}.json"), zone);
            log($"ok  {tail}: {st}");
            ok++;
        } catch (Exception e) {
            log($"ERR {package}: {e.Message}");
            fail++;
        }
    }
    return (ok, fail);
}

// 구역 뷰어/에디터가 쓰는 자료를 한 번에 만든다: templates/, cache/, zone-rules.json, zone-palette.json.
// 임시 폴더에 다 만든 뒤 바꿔 넣어서, 도중에 멈춰도 이전 자료가 깨지지 않는다.
// stdout: {"event":"progress","stage":...,"percent":N} / {"event":"done",...} / {"event":"error",...}
static async Task<int> Prepare(string paks, string roomsPak, string manifest, string outDir, int maxTexture) {
    static void Emit(System.Text.Json.Nodes.JsonObject o) { Console.WriteLine(o.ToJsonString()); Console.Out.Flush(); }
    var last = -1;
    void Progress(string stage, int percent) {
        if (percent == last) return;
        last = percent;
        Emit(new() { ["event"] = "progress", ["stage"] = stage, ["percent"] = percent });
    }
    outDir = Path.GetFullPath(outDir);
    var tmp = Path.Combine(outDir, ".prepare");
    try {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Progress("open", 0);
        if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        var templates = Path.Combine(tmp, "templates");
        var cache = Path.Combine(tmp, "cache");
        Directory.CreateDirectory(templates);
        using var game = GameFiles.OpenBase(paks, roomsPak);
        game.Provider.ReadScriptData = true;   // 레버 연결(LevelLinks)과 BP 겉모양(BpEval)에 바이트코드가 필요하다
        // 비율은 걸린 시간 기준(방이 3분의 2)
        var (ok, fail) = ExportRooms(game, manifest, templates, (i, n) => Progress("rooms", 1 + i * 64 / Math.Max(1, n)), s => { if (s.StartsWith("ERR")) Console.Error.WriteLine(s); });
        if (ok == 0) throw new InvalidDataException("no rooms exported");
        var files = Directory.GetFiles(templates, "*.json");
        var st = new MeshCache.Stats();
        await MeshCache.Build(game, files, cache, maxTexture, st, (stage, f) => Progress(stage, 65 + (int)(f * 31)));
        var catalog = Path.Combine(cache, "catalog.json");
        Progress("rules", 96);
        Json.Write(Path.Combine(tmp, "zone-rules.json"), RoomRules.Measure(files, catalog));
        Json.Write(Path.Combine(tmp, "zone-palette.json"), Palette.Build(game, files, catalog));
        Progress("install", 99);
        foreach (var name in new[] { "templates", "cache" }) {
            var target = Path.Combine(outDir, name);
            if (Directory.Exists(target)) Directory.Delete(target, true);
            Directory.Move(Path.Combine(tmp, name), target);
        }
        foreach (var name in new[] { "zone-rules.json", "zone-palette.json" }) File.Move(Path.Combine(tmp, name), Path.Combine(outDir, name), true);
        Directory.Delete(tmp, true);
        Emit(new() { ["event"] = "done", ["rooms"] = ok, ["roomsFailed"] = fail, ["meshes"] = st.Meshes, ["meshesFailed"] = st.MeshFail + st.BlueprintFail + st.MaterialFail, ["seconds"] = (int)sw.Elapsed.TotalSeconds });
        return 0;
    } catch (Exception e) {
        try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { /* 다음 실행 때 지운다 */ }
        Console.Error.WriteLine(e);
        Emit(new() { ["event"] = "error", ["code"] = e is DirectoryNotFoundException or FileNotFoundException ? "input_missing" : e is IOException or UnauthorizedAccessException ? "io_failed" : "prepare_failed", ["message"] = e.Message });
        return 1;
    }
}

if (args.Length == 0) {
    Console.Error.WriteLine("usage: Scu.Assets <prepare|dump-package|export-room|export-rooms|export-meshes|measure-rooms> --paks <dir> ...");
    return 2;
}
var opts = ParseArgs(args);
string Need(string k) => opts.TryGetValue(k, out var v) && v.Count > 0 ? v[0] : throw new ArgumentException($"--{k} is required");
string? Opt(string k) => opts.TryGetValue(k, out var v) && v.Count > 0 ? v[0] : null;

try {
    switch (args[0]) {
        case "licenses": {
            using var notices = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("THIRD-PARTY-NOTICES.txt")!;
            using var stdout = Console.OpenStandardOutput();
            notices.CopyTo(stdout);
            return 0;
        }
        case "dump-package": {
            using var game = GameFiles.Open(Need("paks"));
            Dump.Package(game, Need("package"));
            return 0;
        }
        case "dump-object": {
            // 조사용: 패키지에서 이름이 맞는 export들의 저장된 속성
            using var game = GameFiles.Open(Need("paks"));
            foreach (var e in game.Provider.LoadPackage(Need("package")).GetExports().Where(e => opts["names"].Contains(e.Name)))
                Console.WriteLine($"{e.ExportType} {e.Name}" + string.Concat(e.Properties.Select(p => $"\n  {p.Name.Text} = {Newtonsoft.Json.JsonConvert.SerializeObject(p.Tag?.GenericValue)}")));
            return 0;
        }
        case "export-room": {
            using var game = GameFiles.Open(Need("paks"));
            game.Provider.ReadScriptData = true;
            var st = new RoomExport.Stats();
            var zone = RoomExport.Export(game, Need("package"), Opt("root"), st);
            Json.Write(Need("out"), zone);
            Console.WriteLine($"{Need("package")}: {st}");
            return 0;
        }
        case "export-rooms": {
            using var game = GameFiles.Open(Need("paks"));
            game.Provider.ReadScriptData = true;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var (ok, fail) = ExportRooms(game, Need("manifest"), Need("out"), null, Console.WriteLine);
            Console.WriteLine($"export-rooms: {ok} ok, {fail} failed ({sw.ElapsedMilliseconds}ms) -> {Need("out")}");
            return fail == 0 ? 0 : 1;
        }
        case "prepare": return await Prepare(Need("paks"), Need("rooms-pak"), Need("manifest"), Need("out"), int.Parse(Opt("max-texture") ?? "1024"));
        case "export-meshes": {
            using var game = GameFiles.Open(Need("paks"));
            var files = new List<string>();
            foreach (var z in opts.GetValueOrDefault("zones") ?? throw new ArgumentException("--zones is required"))
                files.AddRange(Directory.Exists(z) ? Directory.GetFiles(z, "*.json") : [z]);
            var st = new MeshCache.Stats();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            game.Provider.ReadScriptData = true;   // BP 겉모양 변형(BpEval)에 바이트코드가 필요하다
            await MeshCache.Build(game, files, Need("out"), int.Parse(Opt("max-texture") ?? "1024"), st);
            Console.WriteLine($"export-meshes: {files.Count} zones, {st} ({sw.ElapsedMilliseconds}ms) -> {Need("out")}");
            return st.MeshFail == 0 && st.BlueprintFail == 0 ? 0 : 1;
        }
        case "dump-material": {
            using var game = GameFiles.Open(Need("paks"));
            foreach (var mp in Need("material").Split(',')) {
                var mat = game.Provider.LoadPackageObject<CUE4Parse.UE4.Assets.Exports.Material.UMaterialInterface>(mp);
                var prm = new CUE4Parse.UE4.Assets.Exports.Material.CMaterialParams2();
                mat.GetParams(prm, CUE4Parse.UE4.Assets.Exports.Material.EMaterialDepth.AllLayers);
                Console.WriteLine($"{mp} ({mat.ExportType})");
                foreach (var (k, v) in prm.Textures) Console.WriteLine($"  tex {k} = {v}");
                foreach (var (k, v) in prm.Colors) Console.WriteLine($"  color {k} = {v}");
                Console.WriteLine($"  regex {CUE4Parse.UE4.Assets.Exports.Material.CMaterialParams2.RegexDiffuse} fallback {CUE4Parse.UE4.Assets.Exports.Material.CMaterialParams2.FallbackDiffuse}");
            }
            return 0;
        }
        case "dump-function": {
            using var game = GameFiles.Open(Need("paks"));
            game.Provider.ReadScriptData = true;
            var fn = game.Provider.LoadPackageObject<CUE4Parse.UE4.Objects.UObject.UFunction>(Need("function"));
            Console.WriteLine(Newtonsoft.Json.JsonConvert.SerializeObject(fn.ScriptBytecode, Newtonsoft.Json.Formatting.Indented));
            return 0;
        }
        case "dump-bp-scripts": {
            // 조사용: BP 클래스(상속 사슬 포함)의 모든 함수 바이트코드를 <out>/<클래스>.<함수>.json으로
            using var game = GameFiles.Open(Need("paks"));
            game.Provider.ReadScriptData = true;
            var outDir = Need("out");
            Directory.CreateDirectory(outDir);
            foreach (var cls in File.ReadAllLines(Need("classes")).Where(l => l.Trim().Length > 0)) {
                try {
                    for (var c = game.Provider.LoadPackageObject<CUE4Parse.UE4.Objects.Engine.UBlueprintGeneratedClass>(cls.Trim()); c != null; c = c.SuperStruct?.Load() as CUE4Parse.UE4.Objects.Engine.UBlueprintGeneratedClass) {
                        foreach (var fn in c.Owner!.GetExports().OfType<CUE4Parse.UE4.Objects.UObject.UFunction>()) {
                            if (fn.ScriptBytecode is not { Length: > 0 }) continue;
                            File.WriteAllText(Path.Combine(outDir, string.Concat($"{c.Name}.{fn.Name}.json".Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch))), Newtonsoft.Json.JsonConvert.SerializeObject(fn.ScriptBytecode));
                        }
                    }
                } catch (Exception e) { Console.Error.WriteLine($"{cls}: {e.Message}"); }
            }
            return 0;
        }
        case "eval-bp": {
            // 조사용: BP 하나를 변수·스테이지로 실행해 겉모양 변경을 출력
            using var game = GameFiles.Open(Need("paks"));
            game.Provider.ReadScriptData = true;
            var chain = new List<CUE4Parse.UE4.Objects.Engine.UBlueprintGeneratedClass>();
            for (var c = game.Provider.LoadPackageObject<CUE4Parse.UE4.Objects.Engine.UBlueprintGeneratedClass>(Need("class")); c != null; c = c.SuperStruct?.Load() as CUE4Parse.UE4.Objects.Engine.UBlueprintGeneratedClass) chain.Add(c);
            var comps = MeshCache.ComponentNames(chain);
            var ev = new BpEval(chain, comps, int.Parse(Opt("stage") ?? "0"));
            Console.WriteLine("defaults: " + ev.DefaultsText);
            if (Opt("vars") is { } vj) foreach (var (k, v) in System.Text.Json.Nodes.JsonNode.Parse(vj)!.AsObject()) ev.SetVar(k, v);
            ev.Run();
            Console.WriteLine(ev.PartsJson().ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine("read: " + string.Join(",", ev.ReadVars));
            foreach (var n in ev.Notes) Console.WriteLine("note: " + n);
            return 0;
        }
        case "palette": {
            using var game = GameFiles.Open(Need("paks"));
            var pal = Palette.Build(game, Directory.GetFiles(Need("templates"), "*.json"), Need("catalog"));
            Json.Write(Need("out"), pal);
            Console.WriteLine($"palette: {pal["classes"]!.AsObject().Count} classes, {pal["meshes"]!.AsObject().Count} meshes -> {Need("out")}");
            return 0;
        }
        case "grep-assets": {
            // 조사용: 이름 테이블에 글자가 들어 있는 패키지 찾기 (예: 어떤 BP가 변수 이름 ItemIndex1을 쓰는가)
            using var game = GameFiles.Open(Need("paks"));
            var text = System.Text.Encoding.ASCII.GetBytes(Need("text"));
            var under = (Opt("under") ?? "Kageroh/Content/").TrimStart('/');
            foreach (var (path, file) in game.Provider.Files) {
                if (!path.EndsWith(".uasset") && !path.EndsWith(".umap")) continue;
                if (!path.StartsWith(under, StringComparison.OrdinalIgnoreCase)) continue;
                var bytes = file.Read();
                if (bytes.AsSpan().IndexOf(text) >= 0) Console.WriteLine(path);
            }
            return 0;
        }
        case "measure-rooms": {
            var dir = Need("templates");
            var rules = RoomRules.Measure(Directory.GetFiles(dir, "*.json"), Need("catalog"));
            Json.Write(Need("out"), rules);
            var rooms = rules["rooms"]!.AsObject();
            Console.WriteLine($"measure-rooms: {rooms.Count} rooms, {rooms.Count(r => r.Value!["notes"] != null)} with notes -> {Need("out")}");
            return 0;
        }
        default:
            Console.Error.WriteLine($"unknown command: {args[0]}");
            return 2;
    }
} catch (Exception e) {
    Console.Error.WriteLine($"error: {e}");
    return 1;
}
