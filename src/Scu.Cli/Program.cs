using System.Diagnostics;
using System.Security.Cryptography;
using Scu.Core;
using UAssetAPI;
using UAssetAPI.UnrealTypes;

// scu roundtrip <input.umap> <output.umap>            umap -> UAsset -> umap, byte-for-byte compare
// scu dump-json <input.umap> <out.json> [shift]        UAssetAPI JSON of the asset, optionally after a deterministic index shift
// scu validate-level <input.umap>                      composer.validate_level
if (args.Length < 1 || (args.Length < 2 && args[0] != "build")) return Usage();

switch (args[0])
{
    case "roundtrip" when args.Length >= 3: return Roundtrip(args[1], args[2]);
    case "dump-json" when args.Length >= 3: return DumpJson(args[1], args[2], args.Length > 3 && args[3] == "shift");
    case "validate-level": return ValidateLevel(args[1]);
    case "props" when args.Length >= 3:
    {
        // scu props <umap> <exportName>: top-level property names/types of an export
        var a = Asset.Load(args[1]);
        foreach (var e in a.Exports.Where(x => x.ObjectName.ToString() == args[2]))
        {
            Console.WriteLine($"{e.GetType().Name} {e.ObjectName} class={a.ObjectName(e.ClassIndex.Index)}");
            if (e is UAssetAPI.ExportTypes.NormalExport n)
                foreach (var p in n.Data) Console.WriteLine($"  {p.Name} {p.GetType().Name} {(p is UAssetAPI.PropertyTypes.Objects.ArrayPropertyData ap ? "n=" + ap.Value.Length : "")}");
        }
        return 0;
    }
    case "tiles" when args.Length >= 2:
    {
        // scu tiles <umap>: TiledPoint* and ArireRoot_* actors with their file pose (root component RelativeLocation/Rotation)
        var a = Asset.Load(args[1]);
        var rows = new List<(string Name, double X, double Y, double Z, double Yaw)>();
        for (int i = 1; i <= a.Exports.Count; i++)
        {
            var e = a.Exports[i - 1];
            var n = e.ObjectName.ToString();
            if (!n.StartsWith("TiledPoint") && !n.StartsWith("ArireRoot_") || e is not UAssetAPI.ExportTypes.NormalExport) continue;
            int rc = Props.Ref(e, "RootComponent");
            double x = 0, y = 0, z = 0, yaw = 0;
            if (rc > 0)
            {
                var p = Props.Of(a.Export(rc));
                if (p.TryGetValue("RelativeLocation", out var loc) && loc is UAssetAPI.PropertyTypes.Structs.StructPropertyData ls && ls.Value.FirstOrDefault() is UAssetAPI.PropertyTypes.Structs.VectorPropertyData v) { x = v.Value.X; y = v.Value.Y; z = v.Value.Z; }
                if (p.TryGetValue("RelativeRotation", out var rot) && rot is UAssetAPI.PropertyTypes.Structs.StructPropertyData rs && rs.Value.FirstOrDefault() is UAssetAPI.PropertyTypes.Structs.RotatorPropertyData r) yaw = r.Value.Yaw;
            }
            rows.Add((n, x, y, z, yaw));
        }
        foreach (var r in rows.OrderBy(r => r.Name)) Console.WriteLine($"{r.Name,-28} {r.X,9:0} {r.Y,9:0} {r.Z,7:0} yaw={r.Yaw:0}");
        return 0;
    }
    case "actors" when args.Length >= 2:
    {
        // scu actors <umap>: every actor with a root component: class, name, root location/scale/yaw, attach parent, mesh (StaticMeshActor)
        var a = Asset.Load(args[1]);
        for (int i = 1; i <= a.Exports.Count; i++)
        {
            var e = a.Exports[i - 1];
            if (e is not UAssetAPI.ExportTypes.NormalExport) continue;
            int rc = Props.Ref(e, "RootComponent");
            if (rc <= 0) continue;
            var p = Props.Of(a.Export(rc));
            double x = 0, y = 0, z = 0, yaw = 0, sx = 1, sy = 1, sz = 1;
            if (p.TryGetValue("RelativeLocation", out var loc) && loc is UAssetAPI.PropertyTypes.Structs.StructPropertyData ls && ls.Value.FirstOrDefault() is UAssetAPI.PropertyTypes.Structs.VectorPropertyData v) { x = v.Value.X; y = v.Value.Y; z = v.Value.Z; }
            if (p.TryGetValue("RelativeRotation", out var rot) && rot is UAssetAPI.PropertyTypes.Structs.StructPropertyData rs && rs.Value.FirstOrDefault() is UAssetAPI.PropertyTypes.Structs.RotatorPropertyData r) yaw = r.Value.Yaw;
            if (p.TryGetValue("RelativeScale3D", out var sc) && sc is UAssetAPI.PropertyTypes.Structs.StructPropertyData ss && ss.Value.FirstOrDefault() is UAssetAPI.PropertyTypes.Structs.VectorPropertyData sv) { sx = sv.Value.X; sy = sv.Value.Y; sz = sv.Value.Z; }
            int parent = Props.Ref(a.Export(rc), "AttachParent");
            string mesh = "";
            int smc = Props.Ref(e, "StaticMeshComponent");
            if (smc > 0) { int m = Props.Ref(a.Export(smc), "StaticMesh"); if (m < 0) mesh = a.ObjectName(m); }
            string cls = a.ObjectName(e.ClassIndex.Index);
            string par = parent > 0 ? (a.Export(parent).OuterIndex.Index > 0 ? a.Export(a.Export(parent).OuterIndex.Index).ObjectName.ToString() : "?") : "";
            Console.WriteLine($"{x,9:0} {y,9:0} {z,7:0} yaw={yaw,5:0} s=({sx:0.##},{sy:0.##},{sz:0.##}) {cls} {e.ObjectName}{(par != "" ? " ^" + par : "")}{(mesh != "" ? " mesh=" + mesh : "")}");
        }
        return 0;
    }
    case "door-types" when args.Length >= 2:
    {
        // scu door-types <maps dir>: per stage, swing door (BP_DoorActor_Push) DoorType counts and their component meshes
        foreach (var (stage, package) in HostComposer.Assets)
        {
            var a = Asset.Load(Path.Combine(args[1], package + ".umap"));
            var counts = new Dictionary<string, int>();
            for (int i = 1; i <= a.Exports.Count; i++)
            {
                var e = a.Exports[i - 1];
                if (e is not UAssetAPI.ExportTypes.NormalExport ne || a.ObjectName(e.ClassIndex.Index) != "BP_DoorActor_Push_C") continue;
                var p = Props.Of(ne);
                int type = p.TryGetValue("DoorType", out var dt) && dt is UAssetAPI.PropertyTypes.Objects.IntPropertyData ip ? ip.Value : 1;
                var meshes = string.Join(",", a.Exports.Where(c => c.OuterIndex.Index == i && c is UAssetAPI.ExportTypes.NormalExport)
                    .Select(c => (c.ObjectName.ToString(), Props.Of(c).TryGetValue("StaticMesh", out var sm) && sm is UAssetAPI.PropertyTypes.Objects.ObjectPropertyData so && so.Value.Index != 0 ? a.ObjectName(so.Value.Index) : null))
                    .Where(x => x.Item2 != null).Select(x => x.Item1 + "=" + x.Item2));
                var key = $"type {type}: {meshes}";
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
            Console.WriteLine(stage);
            foreach (var (k, n) in counts) Console.WriteLine($"  x{n} {k}");
        }
        return 0;
    }
    case "survey-looks" when args.Length >= 3:
    {
        // scu survey-looks <dir with Random5x5/Extra5x5/Stage5x5/Stage6x5.umap> <out.json>: per stage, materials on each room static mesh
        var survey = LookSurvey.Run(args[1]);
        File.WriteAllText(args[2], LookSurvey.Json(survey));
        var table = LookSurvey.Dominant(survey);
        var output = new Dictionary<string, Dictionary<string, string[]>>(table);
        foreach (var (key, row) in LookSurvey.Variants(survey, table)) output[key] = row;
        var tablePath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[2]))!, "SCULooks.json");
        File.WriteAllText(tablePath, LookSurvey.Json(output));
        Console.WriteLine($"meshes={survey.Count} -> {args[2]}; look table meshes={table.Count} -> {tablePath}");
        return 0;
    }
    case "split-rooms" when args.Length >= 4:
    {
        // scu split-rooms <base.umap[;base2.umap...]> <slots: X3,T1 | all> <outDir> [<randomizerRoot with tools/repak> <out.pak>]
        // SCU: each district as its own level package (/Game/SCU/Rooms/SCURoom_<base>_<slot>), packed into a pak that replaces no game file.
        // Several base maps (';') go into one manifest and one pak.
        var total = Stopwatch.StartNew();
        var mapsDir = Path.Combine(args[3], "rooms");
        var results = new List<RoomSplitResult>();
        foreach (var src in args[1].Split(';', StringSplitOptions.RemoveEmptyEntries))
        foreach (var slot in args[2] == "all"
            ? HostComposer.Roots(Asset.Load(src)).Keys.OrderBy(k => k)
                .Concat(RoomSplit.Spaces.Where(s => s.Map == Path.GetFileNameWithoutExtension(src)).Select(s => "space:" + s.Room)).ToList()
            : args[2].Split(',').ToList())
        {
            var sw = Stopwatch.StartNew();
            var r = RoomSplit.RunJob(src, slot, mapsDir);
            results.Add(r);
            Console.WriteLine($"{r.Package}: actors={r.RoomActors} exports={r.Exports} removed={r.RemovedExports} at=({r.X:F0},{r.Y:F0},{r.Z:F0}) yaw={r.Yaw:F0} nulledRefs={r.NulledRefs} " +
                $"umap={new FileInfo(r.Umap).Length / 1024}KB uexp={new FileInfo(r.Uexp).Length / 1024}KB {sw.Elapsed.TotalSeconds:F1}s");
            foreach (var s in r.NulledSamples) Console.WriteLine("    nulled " + s);
            Console.WriteLine($"    look ({r.SourceStage}): " + string.Join(" ", r.Looks.Select(kv => $"{kv.Key}={kv.Value.Count}")) + (r.KeepLook.Count > 0 ? $" keepLook={r.KeepLook.Count}" : ""));
        }
        var manifest = Path.Combine(args[3], "rooms.json");
        File.WriteAllText(manifest, RoomSplit.ManifestJson(results));
        if (args.Length >= 6)
        {
            var files = new Dictionary<string, string>();
            foreach (var r in results)
            {
                files[RoomSplit.ContentDirectory + r.Package + ".umap"] = r.Umap;
                files[RoomSplit.ContentDirectory + r.Package + ".uexp"] = r.Uexp;
            }
            var sha = PakTools.PackMaps(args[4], args[5], files, Path.Combine(args[3], "stage"));
            Console.WriteLine($"pak {args[5]} size={new FileInfo(args[5]).Length} sha256={sha}");
        }
        Console.WriteLine($"manifest {manifest}  total {total.Elapsed.TotalSeconds:F1}s");
        return 0;
    }
    case "inspect" when args.Length >= 3:
    {
        var a = Asset.Load(args[1]);
        var e = a.Exports[int.Parse(args[2]) - 1];
        Console.WriteLine($"{e.GetType().Name} {e.ObjectName} class={a.ObjectName(e.ClassIndex.Index)} serialOffset={e.SerialOffset} serialSize={e.SerialSize} extras={e.Extras?.Length} props={(e as UAssetAPI.ExportTypes.NormalExport)?.Data.Count}");
        return 0;
    }
    case "diagnose-write" when args.Length >= 6:
    {
        // transplant, write once, and report why exports degrade to RawExport on re-read
        var merged = Asset.Load(args[2]);
        var host = Asset.Load(args[3]);
        var (res, _, _) = RetainHost.Transplant(merged, args[1], host, args[4]);
        var path = Path.Combine(args[5], "diag.umap");
        Directory.CreateDirectory(args[5]);
        res.Raw.Write(path);
        var back = Asset.Load(path);
        var bad = back.Exports.Select((e, i) => (e, i)).Where(x => x.e is UAssetAPI.ExportTypes.RawExport && res.Exports[x.i] is not UAssetAPI.ExportTypes.RawExport).ToList();
        Console.WriteLine($"degraded exports: {bad.Count}");
        foreach (var (e, i) in bad.Take(3))
        {
            var before = res.Exports[i];
            Console.WriteLine($"#{i + 1} {before.GetType().Name} {before.ObjectName} serialSize before={before.SerialSize} after={e.SerialSize}");
            Console.WriteLine(res.Raw.SerializeJsonObject(before, Newtonsoft.Json.Formatting.Indented));
        }
        return 0;
    }
    case "build-base" when args.Length >= 6:
    {
        // scu build-base <base> <merged.umap> <host.umap> <randomizerRoot> <outDir>: transplant + save + pak
        string baseStage = args[1], root = args[4], outDir = args[5];
        var total = Stopwatch.StartNew();
        var (result, native, _) = RetainHost.Transplant(Asset.Load(args[2]), baseStage, Asset.Load(args[3]), root);
        var package = HostComposer.Assets[baseStage];
        var saved = HostSerialization.Serialize(result, native, Path.Combine(outDir, "map"), package);
        var pak = Path.Combine(outDir, "Kageroh-SCUMapShuffle_0_P.pak");
        var files = new Dictionary<string, string>
        {
            [PakTools.MapDirectory + package + ".umap"] = saved.Umap,
            [PakTools.MapDirectory + package + ".uexp"] = saved.Uexp,
        };
        var sha = PakTools.PackMaps(root, pak, files, Path.Combine(outDir, "stage"));
        Console.WriteLine($"pak {pak}  size={new FileInfo(pak).Length} sha256={sha}  total {total.Elapsed.TotalSeconds:F1}s");
        return 0;
    }
    case "compose" when args.Length >= 4:
    {
        // scu compose <base.umap (prepared all-Sanctuary Random5x5)> <host.umap (pristine Random5x5)> <out.json>
        var sw = Stopwatch.StartNew();
        var (data, native, plan) = Compose.Run(Asset.Load(args[1]), Asset.Load(args[2]), Array.Empty<int>(), Enumerable.Range(1, 11));
        Console.WriteLine($"compose {sw.Elapsed.TotalSeconds:F1}s exports={data.Exports.Count} native={native.Count} removed={plan.RemovedExports} added={plan.AddedExports} cleared={plan.ClearedCallbackFields.Count}");
        File.WriteAllText(args[3], data.Raw.SerializeJson(Newtonsoft.Json.Formatting.None));
        return 0;
    }
    case "stages" when args.Length >= 3:
    {
        // scu stages <randomizerRoot> <outDir> [upTo=abyss]: run the merge stages and dump each stage as JSON for comparison
        string root = args[1], outDir = args[2], upTo = args.Length > 3 ? args[3] : "abyss";
        Directory.CreateDirectory(outDir);
        string rtm = Path.Combine(root, "extracted/Kageroh/Content/Levels/RundomMapTiles");
        var total = Stopwatch.StartNew();
        var sw = Stopwatch.StartNew();
        var (data, native, plan) = Compose.Run(
            Asset.Load(Path.Combine(root, "reports/tile-reference-swap/expansion-candidates/sanctuary-all-X-trapstatefix/Random5x5.umap")),
            Asset.Load(Path.Combine(rtm, "Random5x5.umap")), Array.Empty<int>(), Enumerable.Range(1, 11));
        Console.WriteLine($"compose  {sw.Elapsed.TotalSeconds,6:F1}s exports={data.Exports.Count}");
        void Dump(string name) { Names.Finalize(data, addMissing: true); File.WriteAllText(Path.Combine(outDir, name + ".json"), data.Raw.SerializeJson(Newtonsoft.Json.Formatting.None)); }
        if (upTo == "compose") { Dump("1-compose"); return 0; }
        sw.Restart();
        var abyss = Enumerable.Range(1, 10).ToHashSet();
        var (rows, callbacks) = AbyssBundles.Inject(data, Path.Combine(rtm, "Extra5x5.umap"), abyss, abyss.ToDictionary(n => n, n => n), retain: true);
        Console.WriteLine($"abyss    {sw.Elapsed.TotalSeconds,6:F1}s exports={data.Exports.Count} callbacks={callbacks.Count}");
        Dump("2-abyss");
        if (upTo == "abyss") { Console.WriteLine($"total {total.Elapsed.TotalSeconds:F1}s peak={Process.GetCurrentProcess().PeakWorkingSet64 / 1048576}MB"); return 0; }
        sw.Restart();
        var soul = Enumerable.Range(1, 10).ToHashSet();
        var soulRows = SoulBundles.Inject(data, new SoulPaths(root), soul, BundleInjector.SoulSlots, retain: true);
        Console.WriteLine($"soul     {sw.Elapsed.TotalSeconds,6:F1}s exports={data.Exports.Count} rows={soulRows.Count}");
        Dump("3-soul");
        if (upTo == "soul") { Console.WriteLine($"total {total.Elapsed.TotalSeconds:F1}s peak={Process.GetCurrentProcess().PeakWorkingSet64 / 1048576}MB"); return 0; }
        var lt = LtBundles.AllDistricts;
        var identity = lt.ToDictionary(n => n, n => n);
        sw.Restart();
        var (soulLtRows, soulLtMap, soulLtCallbacks) = LtStages.InjectSoul(data, new SoulPaths(root), lt, identity, retain: true);
        Console.WriteLine($"soul-lt  {sw.Elapsed.TotalSeconds,6:F1}s exports={data.Exports.Count} callbacks={soulLtCallbacks.Count}");
        Dump("4-soul-lt");
        if (upTo == "soul-lt") { Console.WriteLine($"total {total.Elapsed.TotalSeconds:F1}s"); return 0; }
        sw.Restart();
        var (abyssLtRows, abyssLtMap, abyssLtCallbacks) = LtStages.InjectAbyss(data, Path.Combine(rtm, "Extra5x5.umap"), lt, identity, retain: true);
        Console.WriteLine($"abyss-lt {sw.Elapsed.TotalSeconds,6:F1}s exports={data.Exports.Count} callbacks={abyssLtCallbacks.Count}");
        Dump("5-abyss-lt");
        if (upTo == "abyss-lt") { Console.WriteLine($"total {total.Elapsed.TotalSeconds:F1}s peak={Process.GetCurrentProcess().PeakWorkingSet64 / 1048576}MB"); return 0; }
        sw.Restart();
        var cache = Path.Combine(Path.GetFullPath(outDir), "cache");
        var (sancRows, sancMap) = SanctuaryLt.Inject(data, new SanctuaryLtPaths(root, cache), lt, identity, retain: true);
        Console.WriteLine($"sanctuary-lt {sw.Elapsed.TotalSeconds,6:F1}s exports={data.Exports.Count}");
        Dump("6-sanctuary-lt");
        if (upTo == "sanctuary-lt") { Console.WriteLine($"total {total.Elapsed.TotalSeconds:F1}s peak={Process.GetCurrentProcess().PeakWorkingSet64 / 1048576}MB"); return 0; }
        sw.Restart();
        var (looked, summary) = DistrictLook.Apply(data, "cicada");
        Console.WriteLine($"look     {sw.Elapsed.TotalSeconds,6:F1}s exports={data.Exports.Count} summary={(summary == null ? "none" : $"actors={summary.Actors} leaves={summary.ChangedDoorLeaves} walls={summary.ChangedDoorWalls} furniture={summary.ChangedFurniture} targets={summary.RuntimeTargets}")}");
        Dump("7-cicada-look");
        Console.WriteLine($"total {total.Elapsed.TotalSeconds:F1}s peak={Process.GetCurrentProcess().PeakWorkingSet64 / 1048576}MB");
        return 0;
    }
    case "json2umap" when args.Length >= 3:
    {
        // scu json2umap <in.json> <out.umap>: convert a UAssetAPI JSON package to a binary package (and report timing)
        var sw = Stopwatch.StartNew();
        var asset = Asset.LoadJson(args[1]);
        Console.WriteLine($"json load {sw.Elapsed.TotalSeconds:F1}s exports={asset.Exports.Count} imports={asset.Imports.Count}");
        sw.Restart();
        Names.Finalize(asset);
        asset.Raw.Write(args[2]);
        Console.WriteLine($"write {sw.Elapsed.TotalSeconds:F1}s peak={Process.GetCurrentProcess().PeakWorkingSet64 / 1048576}MB");
        return 0;
    }
    case "build":
    {
        // scu build --randomizer <dir> --game <dir> --out <dir> [--cache dir] [--stages a,b] [--bases cicada,..] [--profiles original] [--parallel n] [--work dir] [--keep-work] [--base-maps dir] [--rooms]
        // --rooms: also the grid room pak (Kageroh-SCURooms_0_P.pak) and its manifest (SCURooms.json) in --out
        // --rooms-only: only the grid room pak (+ the difficulty paks with --profiles ...,transcendent), not the extra-district map patch
        string Opt(string name, string? fallback = null)
        {
            int i = Array.IndexOf(args, name);
            if (i >= 0 && i + 1 < args.Length) return args[i + 1];
            return fallback ?? throw new ArgumentException("missing " + name);
        }
        string[] List(string value) => value.Split(',', StringSplitOptions.RemoveEmptyEntries);
        var bases = new[] { "cicada" }.Concat(List(Opt("--bases", "cicada")).Where(b => b != "cicada")).ToArray();
        return Builder.Run(new BuildOptions(Opt("--randomizer"), Opt("--game"), Opt("--out"),
            List(Opt("--stages", string.Join(',', Builder.AllStages))), bases, List(Opt("--profiles", "original")),
            args.Contains("--work") ? Opt("--work") : null, args.Contains("--keep-work"), int.Parse(Opt("--parallel", "1")), !args.Contains("--no-validate"), args.Contains("--strict-verify"),
            args.Contains("--cache") ? Opt("--cache") : null, args.Contains("--base-maps") ? Opt("--base-maps") : null,
            args.Contains("--rooms") || args.Contains("--rooms-only"), args.Contains("--rooms-only")));
    }
    case "multi-pack":
    {
        // scu multi-pack --pack <official multi pack dir> --randomizer <dir> --game <dir> --out <new pack dir> [--cache dir] [--parallel n] [--work dir]
        string Opt(string name, string? fallback = null)
        {
            int i = Array.IndexOf(args, name);
            if (i >= 0 && i + 1 < args.Length) return args[i + 1];
            return fallback ?? throw new ArgumentException("missing " + name);
        }
        return MultiPack.Run(new MultiPack.Options(Opt("--pack"), Opt("--randomizer"), Opt("--game"), Opt("--out"),
            args.Contains("--cache") ? Opt("--cache") : null, args.Contains("--work") ? Opt("--work") : null, int.Parse(Opt("--parallel", "1"))));
    }
    case "prepare" when args.Length >= 3:
    {
        // scu prepare <randomizerRoot> <gameRoot>: extract the original maps and build the prepared donor packages
        var sw = Stopwatch.StartNew();
        Prepare.Run(args[1], args[2], n => Console.WriteLine($"[{sw.Elapsed.TotalSeconds,6:F1}s] {n}"));
        Console.WriteLine($"prepared in {sw.Elapsed.TotalSeconds:F1}s peak={Process.GetCurrentProcess().PeakWorkingSet64 / 1048576}MB");
        return 0;
    }
    case "serialize" when args.Length >= 6: return SerializeCmd(args[1], args[2], args[3], args[4], args[5]);
    case "transplant" when args.Length >= 6: return Transplant(args[1], args[2], args[3], args[4], args[5]);
    default: return Usage();
}

// scu transplant <base> <merged.umap> <host.umap> <randomizerRoot> <out.json>
static int Transplant(string baseStage, string mergedPath, string hostPath, string root, string outJson)
{
    var total = Stopwatch.StartNew();
    var sw = Stopwatch.StartNew();
    var merged = Asset.Load(mergedPath);
    var host = Asset.Load(hostPath);
    Console.WriteLine($"load       {sw.Elapsed.TotalSeconds,7:F2}s  merged={merged.Exports.Count} host={host.Exports.Count}");
    sw.Restart();
    var (result, native, proof) = RetainHost.Transplant(merged, baseStage, host, root);
    Console.WriteLine($"transplant {sw.Elapsed.TotalSeconds,7:F2}s  exports={result.Exports.Count} native={native.Count} renamed={proof.RenamedHostActors} imported={proof.ImportedActors}/{proof.AddedExports}");
    sw.Restart();
    File.WriteAllText(outJson, result.Raw.SerializeJson(Newtonsoft.Json.Formatting.None));
    Console.WriteLine($"json       {sw.Elapsed.TotalSeconds,7:F2}s  total={total.Elapsed.TotalSeconds:F2}s peak={Process.GetCurrentProcess().PeakWorkingSet64 / 1048576}MB");
    return 0;
}

// scu serialize <base> <merged.umap> <host.umap> <randomizerRoot> <outDir>: transplant then two-pass save + verification
static int SerializeCmd(string baseStage, string mergedPath, string hostPath, string root, string outDir)
{
    var total = Stopwatch.StartNew();
    var merged = Asset.Load(mergedPath);
    var host = Asset.Load(hostPath);
    var sw = Stopwatch.StartNew();
    var (result, native, proof) = RetainHost.Transplant(merged, baseStage, host, root);
    Console.WriteLine($"transplant {sw.Elapsed.TotalSeconds,7:F2}s");
    sw.Restart();
    var saved = HostSerialization.Serialize(result, native, outDir, HostComposer.Assets[baseStage]);
    Console.WriteLine($"serialize  {sw.Elapsed.TotalSeconds,7:F2}s");
    foreach (var (name, sha) in saved.Members) Console.WriteLine($"  {name} {sha}");
    Console.WriteLine($"total      {total.Elapsed.TotalSeconds,7:F2}s peak={Process.GetCurrentProcess().PeakWorkingSet64 / 1048576}MB");
    return 0;
}

static int Usage()
{
    Console.Error.WriteLine("usage: scu roundtrip <in.umap> <out.umap> | dump-json <in.umap> <out.json> [shift] | validate-level <in.umap>");
    return 2;
}

static int Roundtrip(string input, string output)
{
    var total = Stopwatch.StartNew();
    var sw = Stopwatch.StartNew();
    var asset = new UAsset(input, EngineVersion.VER_UE4_22);
    Console.WriteLine($"load      {sw.Elapsed.TotalSeconds,7:F2}s  exports={asset.Exports.Count} imports={asset.Imports.Count}");
    sw.Restart();
    asset.Write(output);
    Console.WriteLine($"write     {sw.Elapsed.TotalSeconds,7:F2}s");
    bool umapSame = Sha(input) == Sha(output);
    bool uexpSame = Sha(Path.ChangeExtension(input, ".uexp")) == Sha(Path.ChangeExtension(output, ".uexp"));
    Console.WriteLine($"compare   umap={(umapSame ? "SAME" : "DIFF")} uexp={(uexpSame ? "SAME" : "DIFF")}");
    Console.WriteLine($"total     {total.Elapsed.TotalSeconds,7:F2}s  peakWorkingSet={Process.GetCurrentProcess().PeakWorkingSet64 / 1048576}MB");
    return umapSame && uexpSame ? 0 : 1;
}

static int DumpJson(string input, string output, bool shift)
{
    var a = Asset.Load(input);
    if (shift)
    {
        // deterministic remap used to compare against the Python rewrite_normal/rewrite_extra
        static int Fn(int v) => v > 0 ? v + 7 : v < 0 ? v - 3 : 0;
        var sw = Stopwatch.StartNew();
        foreach (var e in a.Exports) { Refs.RewriteNormal(e, Fn, Refs.AllowedStreamingWorld); Refs.RewriteExtra(e, Fn); }
        Console.WriteLine($"rewrite   {sw.Elapsed.TotalSeconds,7:F2}s  exports={a.Exports.Count}");
    }
    File.WriteAllText(output, a.Raw.SerializeJson(Newtonsoft.Json.Formatting.None));
    return 0;
}

static int ValidateLevel(string input)
{
    var check = LevelChecks.Validate(Asset.Load(input));
    Console.WriteLine($"level={check.Level} script={check.Script} model={check.Model} passed={check.Passed}");
    return 0;
}

static string Sha(string path)
{
    using var f = File.OpenRead(path);
    return Convert.ToHexString(SHA256.HashData(f));
}
