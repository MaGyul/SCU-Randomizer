using System.Text.Json;
using UAssetAPI.ExportTypes;
using UAssetAPI.PropertyTypes.Objects;
using UAssetAPI.PropertyTypes.Structs;
using UAssetAPI.UnrealTypes;

namespace Scu.Core;

public sealed record RoomSplitResult(
    string Package, string Umap, string Uexp, string Slot, string RootName,
    double X, double Y, double Z, double Yaw,
    int Exports, int RemovedExports, int RoomActors, int NulledRefs, List<string> NulledSamples,
    string SourceStage, Dictionary<string, List<LookTarget>> Looks);

/// <summary>Material to put back on one component slot so the room keeps its own stage's look (doors, shelves).</summary>
public sealed record LookTarget(string Actor, string Component, int Slot, string Material);

/// <summary>
/// SCU: one district (tile room) of a base map as its own level package, for SUC to stream in with LoadLevelInstance.
/// Subtractive: start from the base map and remove every level actor that is not part of the room (entrance, exit, other rooms,
/// the level script actor and its Blueprint class, streaming sub-levels). The level object, its model and lighting data stay.
/// References from the room to removed objects (for example a door paired with a neighbouring room) are set to None and reported.
/// The package never replaces a game file, so the pak can stay installed.
/// </summary>
public static class RoomSplit
{
    public const string ContentDirectory = "Kageroh/Content/SCU/Rooms/";
    public const string GamePath = "/Game/SCU/Rooms/";

    static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    public static string PackageName(string basePackage, string slot) => $"SCURoom_{basePackage}_{slot}";

    public static RoomSplitResult Run(string sourceUmap, string slot, string outDir)
    {
        var a = Asset.Load(sourceUmap);
        var basePackage = Path.GetFileNameWithoutExtension(sourceUmap);
        var package = PackageName(basePackage, slot);
        var ids = HostComposer.LevelIds(a);
        var (roots, groups) = HostComposer.Groups(a);
        Require(roots.ContainsKey(slot), "unknown room slot " + slot + " (have " + string.Join(",", roots.Keys.OrderBy(k => k)) + ")");
        int root = roots[slot];
        var room = new HashSet<int>(groups[slot]) { root };

        var level = (LevelExport)a.Export(ids.Level);
        var keepActors = new HashSet<int>(room);
        foreach (var p in level.Actors)
            if (p.Index > 0 && a.ObjectName(a.Export(p.Index).ClassIndex.Index) == "WorldSettings") keepActors.Add(p.Index);

        // removed: other level actors (+ the script actor), the level script class and its CDO, streaming sub-level objects
        var removeRoots = level.Actors.Where(p => p.Index > 0 && !keepActors.Contains(p.Index)).Select(p => p.Index).ToList();
        removeRoots.Add(ids.Script);
        removeRoots.Add(ids.Class);
        removeRoots.Add(ids.Cdo);
        for (int i = 1; i <= a.Exports.Count; i++)
            if (a.ObjectName(a.Exports[i - 1].ClassIndex.Index).StartsWith("LevelStreaming", StringComparison.Ordinal)) removeRoots.Add(i);
        // the level's BSP (ModelComponents): a room has none, and a copy level drew the whole stage BSP (Sanctuary exit's white blocks,
        // Soul's stone walls) again at its own transform. The Model itself stays (the level needs one) but nothing draws or collides with it.
        foreach (var p in level.ModelComponents)
            if (p.Index > 0) removeRoots.Add(p.Index);
        level.ModelComponents.Clear();
        foreach (var p in level.Data.OfType<ArrayPropertyData>().Where(p => p.Name.ToString() == "ModelComponents"))
            p.Value = Array.Empty<PropertyData>();
        var ret = a.Closure(removeRoots);
        Require(!ret.Contains(ids.Level) && !ret.Contains(root), "room or level would be removed");

        // world: no streaming sub-levels
        int world = level.OuterIndex.Index;
        if (world > 0 && a.Export(world) is NormalExport worldExport)
            foreach (var p in worldExport.Data.OfType<ArrayPropertyData>().Where(p => p.Name.ToString() == "StreamingLevels"))
                p.Value = Array.Empty<PropertyData>();

        // compact
        var survivors = Enumerable.Range(1, a.Exports.Count).Where(i => !ret.Contains(i)).ToList();
        var move = new Dictionary<int, int>();
        for (int j = 0; j < survivors.Count; j++) move[survivors[j]] = j + 1;
        int nulled = 0;
        var samples = new List<string>();
        string holder = "";
        int Remap(int v)
        {
            if (v <= 0) return v;
            if (move.TryGetValue(v, out int m)) return m;
            nulled++;
            if (samples.Count < 20) samples.Add(holder + " -> " + a.ObjectName(v));
            return 0;
        }

        var names = a.Raw.GetNameMapIndexList().Select(n => n.ToString()).ToList();
        var newExports = new List<Export>();
        var newDepends = new List<int[]>();
        foreach (int i in survivors)
        {
            var e = a.Export(i);
            holder = e.ObjectName.ToString();
            foreach (var list in new[] { e.SerializationBeforeSerializationDependencies, e.CreateBeforeSerializationDependencies, e.SerializationBeforeCreateDependencies, e.CreateBeforeCreateDependencies })
                list.RemoveAll(v => ret.Contains(v.Index));
            var deps = (a.Raw.DependsMap[i - 1] ?? Array.Empty<int>()).Where(v => !ret.Contains(v)).ToArray();
            if (e.GetType() == typeof(NormalExport) && e.Extras != null && e.Extras.Any(x => x != 0))
            {
                var raw = (byte[])e.Extras.Clone();
                var cls = a.ObjectName(e.ClassIndex.Index);
                foreach (var r in NativePayload.Parse(cls, raw, names).Refs)
                    RetainHost.WriteInt(raw, r.Offset, Remap(r.Value));
                e.Extras = raw;
            }
            Refs.RewriteNormal(e, Remap, _ => { });
            Refs.RewriteExtra(e, Remap);
            if (e is LevelExport lv)
            {
                lv.Actors = lv.Actors.Where(p => p.Index <= 0 || move.ContainsKey(p.Index)).ToList();
                foreach (var p in lv.Actors) p.Index = Remap(p.Index);
                lv.CreateBeforeSerializationDependencies.RemoveAll(p => p.Index == 0);
            }
            newExports.Add(e);
            newDepends.Add(deps.Select(v => Remap(v)).ToArray());
        }
        a.Raw.Exports.Clear(); a.Raw.Exports.AddRange(newExports);
        a.Raw.DependsMap.Clear(); a.Raw.DependsMap.AddRange(newDepends);
        a.InvalidateIndex();

        // world object takes the package's short name
        if (world > 0)
        {
            a.Raw.AddNameReference(new UAssetAPI.UnrealTypes.FString(package));
            a.Export(move[world]).ObjectName = Names.Make(a, package);
        }
        Compose.UpdateGenerations(a);
        foreach (var e in a.Exports)
            foreach (int v in HostComposer.CollectRefs(e))
                Require(-a.Imports.Count <= v && v <= a.Exports.Count, "invalid package index");

        // own-stage look for doors and shelves, per host stage (the door BPs recolor themselves to the host stage on BeginPlay)
        var sourceStage = HostComposer.Assets.First(kv => kv.Value == basePackage).Key;
        var finalLevel = (LevelExport)a.Export(move[ids.Level]);
        var roomActors = finalLevel.Actors.Where(p => p.Index > 0).Select(p => p.Index).ToList();
        var looks = new Dictionary<string, List<LookTarget>>();
        foreach (var host in HostComposer.Assets.Keys.Where(h => h != sourceStage))
        {
            var list = new List<LookTarget>();
            foreach (var (component, slots) in DistrictLook.RuntimeTargetsFor(a, roomActors, sourceStage, host).OrderBy(kv => kv.Key))
            {
                var ce = a.Export(component);
                foreach (var (slotIndex, material) in slots)
                    list.Add(new LookTarget(a.ObjectName(ce.OuterIndex.Index), ce.ObjectName.ToString(), slotIndex, material));
            }
            looks[host] = list;
        }

        // root pose (for SUC: where the room sits in the source map)
        int newRoot = move[root];
        int rc = Props.Ref(a.Export(newRoot), "RootComponent");
        double x = 0, y = 0, z = 0, yaw = 0;
        if (rc > 0)
        {
            var props = Props.Of(a.Export(rc));
            if (props.TryGetValue("RelativeLocation", out var loc) && loc is StructPropertyData ls && ls.Value.FirstOrDefault() is VectorPropertyData v)
            { x = v.Value.X; y = v.Value.Y; z = v.Value.Z; }
            if (props.TryGetValue("RelativeRotation", out var rot) && rot is StructPropertyData rs && rs.Value.FirstOrDefault() is RotatorPropertyData r)
                yaw = r.Value.Yaw;
        }

        // write twice (bulk-data pointers inside opaque payloads need the final offsets), then re-read
        Directory.CreateDirectory(outDir);
        string umap = Path.Combine(outDir, package + ".umap"), uexp = Path.ChangeExtension(umap, ".uexp");
        Names.Finalize(a);
        var native = RetainHost.Native(a);
        a.Raw.Write(umap);
        foreach (var entry in native)
        {
            if (entry.Class is not ("BodySetup" or "Texture2D")) continue;
            var e = a.Exports[entry.Index - 1];
            long extrasStart = e.SerialOffset + e.SerialSize - e.Extras.Length;
            e.Extras = HostSerialization.Rebase(e.Extras, entry.Info, extrasStart);
        }
        a.Raw.Write(umap);
        var back = Asset.Load(umap);
        var degraded = back.Exports.Select((e, i) => (e, i)).Where(t => t.e is RawExport && a.Exports[t.i] is not RawExport).Take(5).ToList();
        Require(degraded.Count == 0, "exports unreadable after write: " + string.Join("; ", degraded.Select(t => $"{t.i + 1} {a.Exports[t.i].ObjectName}")));
        Require(back.Exports.Count == a.Exports.Count, "export count changed on roundtrip");

        return new RoomSplitResult(package, umap, uexp, slot, a.Export(newRoot).ObjectName.ToString(), x, y, z, yaw,
            a.Exports.Count, ret.Count, room.Count, nulled, samples, sourceStage, looks);
    }

    public const string PakName = "Kageroh-SCURooms_0_P.pak";
    public const string ManifestName = "SCURooms.json";
    /// <summary>Base maps whose districts become room packages (SUC grid copies): cicada, abyss, soul, sanctuary.</summary>
    public static readonly string[] BaseMaps = { "Random5x5", "Extra5x5", "Stage5x5", "Stage6x5" };

    /// <summary>
    /// Every district of every base map found under <paramref name="randomizerRoot"/>/extracted, packed into one pak that replaces no game file,
    /// plus the manifest SUC reads (root positions, own-stage looks). Returns the rooms in manifest order.
    /// </summary>
    public static List<RoomSplitResult> BuildAll(string randomizerRoot, string workDir, string pakPath, string manifestPath, Action<int, int>? progress = null)
    {
        var mapDir = Path.Combine(randomizerRoot, "extracted", PakTools.MapDirectory.Replace('/', Path.DirectorySeparatorChar));
        var jobs = new List<(string Src, string Slot)>();
        foreach (var name in BaseMaps)
        {
            var src = Path.Combine(mapDir, name + ".umap");
            if (!File.Exists(src)) continue;
            foreach (var slot in HostComposer.Roots(Asset.Load(src)).Keys.OrderBy(k => k, StringComparer.Ordinal)) jobs.Add((src, slot));
        }
        if (jobs.Count == 0) throw new InvalidOperationException("no base maps under " + mapDir);
        var roomsDir = Path.Combine(workDir, "rooms");
        // one at a time: in parallel it was slower (memory) and the base map files were opened by several readers at once
        var results = new RoomSplitResult[jobs.Count];
        for (int i = 0; i < jobs.Count; i++)
        {
            results[i] = Run(jobs[i].Src, jobs[i].Slot, roomsDir);
            progress?.Invoke(i + 1, jobs.Count);
        }
        File.WriteAllText(manifestPath, ManifestJson(results));
        var files = new Dictionary<string, string>();
        foreach (var r in results)
        {
            files[ContentDirectory + r.Package + ".umap"] = r.Umap;
            files[ContentDirectory + r.Package + ".uexp"] = r.Uexp;
        }
        PakTools.PackMaps(randomizerRoot, pakPath, files, Path.Combine(workDir, "rooms-stage"));
        return results.ToList();
    }

    public static string ManifestJson(IEnumerable<RoomSplitResult> rooms) => JsonSerializer.Serialize(rooms.Select(r => new
    {
        package = GamePath + r.Package,
        slot = r.Slot,
        root = r.RootName,
        x = r.X, y = r.Y, z = r.Z, yaw = r.Yaw,
        actors = r.RoomActors,
        exports = r.Exports,
        nulledRefs = r.NulledRefs,
        stage = r.SourceStage,
        looks = r.Looks.ToDictionary(kv => kv.Key, kv => kv.Value.Select(t => new { actor = t.Actor, component = t.Component, slot = t.Slot, material = t.Material })),
    }), new JsonSerializerOptions { WriteIndented = true });
}
