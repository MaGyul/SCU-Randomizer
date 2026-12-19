using System.Text.Json;
using UAssetAPI.ExportTypes;
using UAssetAPI.Kismet.Bytecode;
using UAssetAPI.Kismet.Bytecode.Expressions;
using UAssetAPI.PropertyTypes.Objects;
using UAssetAPI.PropertyTypes.Structs;
using UAssetAPI.UnrealTypes;

namespace Scu.Core;

public sealed record RoomSplitResult(
    string Package, string Umap, string Uexp, string Slot, string RootName,
    double X, double Y, double Z, double Yaw,
    int Exports, int RemovedExports, int RoomActors, int NulledRefs, List<string> NulledSamples,
    string SourceStage, Dictionary<string, List<LookTarget>> Looks, List<string> KeepLook, bool LowStairs)
{
    /// <summary>Set for an off-grid space package (SCUSpace_...), not a room.</summary>
    public SpaceDef? Space { get; init; }
}

/// <summary>
/// An off-grid space of a base map that a room's mirror warps into (Soul X3: BP_GoalMirror_54 -> WrapPoint_X3, a shrine corridor far west of the grid
/// with a lever, two doors, spawners and a magatama). The space is not attached to any room root, so a room copy loses it; SUC loads this package
/// next to each copy (off the grid) and points the copy's mirror at the space's entry. Actors: every level actor outside the rooms whose
/// position lies in the box (source map coordinates). The package's "root" is the entry point.
/// </summary>
public sealed record SpaceDef(string Map, string Room, double MinX, double MaxX, double MinY, double MaxY, string Entry, string Mirror);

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
    public static string SpacePackageName(string basePackage, string room) => $"SCUSpace_{basePackage}_{room}";

    /// <summary>Off-grid spaces reached through a room's mirror (see SpaceDef).</summary>
    public static readonly SpaceDef[] Spaces =
    {
        new("Stage5x5", "X3", -14300, -11700, 3700, 7100, "WrapPoint_X3", "BP_GoalMirror_54"),
        new("Stage5x5", "T3", -14300, -11700, -3200, 2200, "WrapPoint_X4", "BP_GoalMirror3_62"),
        new("Stage6x5", "T3", -15500, -9800, -1700, 3700, "TargetPoint_2", "BP_GoalMirror2_148"),
    };

    /// <summary>
    /// Mirrors of a room whose target in a copy is another point of the same room (SUC sets WarpTarget after the copy is visible).
    /// Soul X6: BP_GoalMirror2_118 warps into the special goal zone that opens the Sanctuary chapter, which only the Soul map's own X6 may reach;
    /// a copy's mirror goes to the room's own return point instead.
    /// </summary>
    public static readonly Dictionary<(string Map, string Slot), (string Mirror, string Target)[]> Relinks = new()
    {
        [("Stage5x5", "X6")] = new[] { ("BP_GoalMirror2_118", "SpesialGoalZone_WarpPoint_Back") },
    };

    /// <summary>Level actors of the space: not part of any room, position (of the top of its attachment chain) inside the box.</summary>
    static HashSet<int> SpaceActors(Asset a, HostComposer.LevelIdSet ids, Dictionary<string, HashSet<int>> groups, SpaceDef space)
    {
        var inRooms = new HashSet<int>(groups.Values.SelectMany(g => g));
        var level = (LevelExport)a.Export(ids.Level);
        var set = new HashSet<int>();
        foreach (var p in level.Actors)
        {
            if (p.Index <= 0 || p.Index == ids.Script || inRooms.Contains(p.Index)) continue;
            var e = a.Export(p.Index);
            var cls = a.ObjectName(e.ClassIndex.Index);
            if (cls is "WorldSettings" || cls.StartsWith("LevelStreaming", StringComparison.Ordinal) || e.ObjectName.ToString() == "PlayerStartForDebug") continue;
            int c = Props.Ref(e, "RootComponent");
            for (int guard = 0; c > 0 && guard < 64 && Props.Ref(a.Export(c), "AttachParent") is var up and > 0; guard++) c = up;
            if (c <= 0) continue;
            var props = Props.Of(a.Export(c));
            if (!props.TryGetValue("RelativeLocation", out var lp) || lp is not StructPropertyData ls || ls.Value.FirstOrDefault() is not VectorPropertyData v) continue;
            if (v.Value.X >= space.MinX && v.Value.X <= space.MaxX && v.Value.Y >= space.MinY && v.Value.Y <= space.MaxY) set.Add(p.Index);
        }
        return set;
    }

    public static RoomSplitResult Run(string sourceUmap, string slot, string outDir, SpaceDef? space = null)
    {
        var a = Asset.Load(sourceUmap);
        var basePackage = Path.GetFileNameWithoutExtension(sourceUmap);
        var package = space != null ? SpacePackageName(basePackage, space.Room) : PackageName(basePackage, slot);
        var ids = HostComposer.LevelIds(a);
        var (roots, groups) = HostComposer.Groups(a);
        int root;
        HashSet<int> room;
        if (space != null)
        {
            room = SpaceActors(a, ids, groups, space);
            root = room.FirstOrDefault(i => a.Export(i).ObjectName.ToString() == space.Entry);
            Require(root > 0, "space entry " + space.Entry + " not found in the box");
        }
        else
        {
            Require(roots.ContainsKey(slot), "unknown room slot " + slot + " (have " + string.Join(",", roots.Keys.OrderBy(k => k)) + ")");
            root = roots[slot];
            room = new HashSet<int>(groups[slot]) { root };
        }

        var level = (LevelExport)a.Export(ids.Level);
        var keepActors = new HashSet<int>(room);
        foreach (var p in level.Actors)
            if (p.Index > 0 && a.ObjectName(a.Export(p.Index).ClassIndex.Index) == "WorldSettings") keepActors.Add(p.Index);

        // the level script stays: its bound events run the room's traps (a trigger box in the room -> SpawnEnemy on the room's spawner,
        // BreakFarst on a room wall). It must not run the map's start (room generator, streaming), see NeuterLevelScript.
        keepActors.Add(ids.Script);
        var keepLook = StoneFloorsUnderStoneSound(a, ids, room);
        bool lowStairs = space == null && basePackage != "Stage6x5" && HasLowStairs(a, room);
        int boundEvents = BindRoomDispatchers(a, ids, room);
        NeuterLevelScript(a, ids);

        // root pose (for SUC: where the room sits in the source map; the generator moves the room from there into its cell)
        double x = 0, y = 0, z = 0, yaw = 0;
        if (Props.Ref(a.Export(root), "RootComponent") is var rc && rc > 0)
        {
            var props = Props.Of(a.Export(rc));
            if (props.TryGetValue("RelativeLocation", out var loc) && loc is StructPropertyData ls && ls.Value.FirstOrDefault() is VectorPropertyData v)
            { x = v.Value.X; y = v.Value.Y; z = v.Value.Z; }
            if (props.TryGetValue("RelativeRotation", out var rot) && rot is StructPropertyData rs && rs.Value.FirstOrDefault() is RotatorPropertyData r)
                yaw = r.Value.Yaw;
        }

        // Sanctuary: one water plane under the whole map (BP_Water_64) shows in its sunken rooms (L3 ...). A copy keeps it, cut to its own cell
        // around the room root and named SCURoomWater (SUC removes it where the host's own water already covers the cell).
        if (space == null && KeepRoomWater(a, level, x, y) is int water && water > 0) keepActors.Add(water);
        if (Environment.GetEnvironmentVariable("SCU_DEBUG_SPLIT") != null) Console.WriteLine($"  {slot}: bound dispatchers={boundEvents}");

        // removed: other level actors, streaming sub-level objects
        var removeRoots = level.Actors.Where(p => p.Index > 0 && !keepActors.Contains(p.Index)).Select(p => p.Index).ToList();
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
        // 외연(DLCMap)은 섞지 않으므로 다른 맵 외형 표가 필요 없다
        var sourceStage = HostComposer.Assets.FirstOrDefault(kv => kv.Value == basePackage).Key ?? (basePackage == "DLCMap" ? "dlc" : throw new InvalidOperationException("unknown base map " + basePackage));
        var finalLevel = (LevelExport)a.Export(move[ids.Level]);
        var roomActors = finalLevel.Actors.Where(p => p.Index > 0).Select(p => p.Index).ToList();
        var looks = new Dictionary<string, List<LookTarget>>();
        foreach (var host in HostComposer.Assets.Keys.Where(h => h != sourceStage && sourceStage != "dlc"))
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

        int newRoot = move[root];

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
            a.Exports.Count, ret.Count, room.Count, nulled, samples, sourceStage, looks, keepLook, lowStairs) { Space = space };
    }

    /// <summary>
    /// Stairs that go down below the corridor floor (Z under -100 from the room root; Soul rooms reach their lower floor at -300..-400 with
    /// water below). Sanctuary's own water (-23 and rising) would flood such a room in a Sanctuary grid, so SUC leaves those cells out of
    /// the cell water there and the room keeps its own water under the stairs. Sanctuary rooms are never flagged (their sunken parts are meant to be wet).
    /// </summary>
    static bool HasLowStairs(Asset a, HashSet<int> room)
    {
        foreach (int actor in room)
        {
            if (a.ObjectName(a.Export(actor).ClassIndex.Index) != "StaticMeshActor" || Props.Ref(a.Export(actor), "RootComponent") is not (var rc and > 0)) continue;
            var mesh = Props.Ref(a.Export(rc), "StaticMesh") is var m and not 0 ? a.ObjectName(m) : "";
            if (!mesh.Contains("Stair", StringComparison.Ordinal)) continue;
            var props = Props.Of(a.Export(rc));
            if (props.TryGetValue("RelativeLocation", out var lp) && lp is StructPropertyData ls && ls.Value.FirstOrDefault() is VectorPropertyData loc && loc.Value.Z < -100)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Lever dispatchers: the level script binds its handlers at BeginPlay (BP_GimikRaver.PullRever += PullRever_イベント_N, which opens the
    /// room's gates and hatches). A room copy never runs BeginPlay (see NeuterLevelScript), so each binding whose target is an actor of this room
    /// is written into that actor as a serialized delegate, the way the map already binds trigger boxes (OnActorBeginOverlap -> BndEvt__...).
    /// </summary>
    static int BindRoomDispatchers(Asset a, HostComposer.LevelIdSet ids, HashSet<int> room)
    {
        if (a.Export(ids.Class) is not ClassExport cls || a.Export(ids.Script) is not NormalExport script) return 0;
        var refs = script.Data.Concat(a.Export(ids.Cdo) is NormalExport cdo ? cdo.Data : Enumerable.Empty<PropertyData>()).ToList();   // actor refs live on the CDO
        var uber = cls.FuncMap.Values.Where(v => v.Index > 0).Select(v => a.Export(v.Index)).OfType<FunctionExport>()
            .FirstOrDefault(f => f.ObjectName.ToString().StartsWith("ExecuteUbergraph", StringComparison.Ordinal));
        if (uber?.ScriptBytecode == null) return 0;
        var created = new Dictionary<int, FName>();   // delegate local -> script function bound into it (BindDelegate FunctionName, Self)
        int added = 0;
        foreach (var x in uber.ScriptBytecode)
        {
            if (x is EX_BindDelegate bind && bind.ObjectTerm is EX_Self && bind.Delegate is EX_LocalVariable local && local.Variable?.Old != null)
            {
                created[local.Variable.Old.Index] = bind.FunctionName;
                continue;
            }
            if (x is not EX_AddMulticastDelegate add || add.DelegateToAdd is not EX_LocalVariable source || source.Variable?.Old == null
                || !created.TryGetValue(source.Variable.Old.Index, out var function)
                || add.Delegate is not EX_Context ctx || ctx.ObjectExpression is not EX_InstanceVariable holder || ctx.ContextExpression is not EX_InstanceVariable dispatcher
                || holder.Variable?.Old == null || dispatcher.Variable?.Old == null) continue;
            // the script actor's reference property (<actor>_ExecuteUbergraph_<map>_RefProperty) names the target actor
            var refName = a.ObjectName(holder.Variable.Old.Index);
            if (refs.FirstOrDefault(p => p.Name.ToString() == refName) is not ObjectPropertyData target || !room.Contains(target.Value.Index)
                || a.Export(target.Value.Index) is not NormalExport actor) continue;
            var propName = a.ObjectName(dispatcher.Variable.Old.Index);
            var entry = new FDelegate(new FPackageIndex(ids.Script), function);
            var existing = actor.Data.OfType<MulticastDelegatePropertyData>().FirstOrDefault(p => p.Name.ToString() == propName);
            if (existing == null) actor.Data.Add(new MulticastDelegatePropertyData(Names.Make(a, propName)) { Value = new[] { entry } });
            else if (!existing.Value.Any(d => d.Object.Index == ids.Script && d.Delegate.ToString() == function.ToString()))
                existing.Value = existing.Value.Append(entry).ToArray();
            else continue;
            // the delegate points at the script actor: it must exist before the actor is serialized, like the trigger boxes the map binds
            // (without it the engine stops loading the room: "Missing Dependency ... Stage6x5_C_1 but it was still waiting for creation")
            if (!actor.CreateBeforeSerializationDependencies.Any(d => d.Index == ids.Script))
                actor.CreateBeforeSerializationDependencies.Add(new FPackageIndex(ids.Script));
            int self = target.Value.Index;
            var depends = a.Raw.DependsMap[self - 1] ?? Array.Empty<int>();
            if (!depends.Contains(ids.Script)) a.Raw.DependsMap[self - 1] = depends.Append(ids.Script).ToArray();
            added++;
        }
        return added;
    }

    static readonly string[] StoneMaterials = { "/M_BrickWall.", "/M_RockyDart.", "/M_RockyDart_Puddle.", "/M_WallMain2.", "/M_CrackRock." };

    /// <summary>
    /// Stone floors and stairs (brick, rocky dirt, concrete) of the room that lie in a trigger volume whose overlap makes the player's steps sound like stone
    /// (the level script sets EG_PlayerPawn.OnAspalt; Sanctuary T4's paved yard). SUC keeps their look ("follow map design" would paint them
    /// as the host's wooden floor while the steps still sound like stone). Names of the StaticMeshActors.
    /// </summary>
    static List<string> StoneFloorsUnderStoneSound(Asset a, HostComposer.LevelIdSet ids, HashSet<int> room)
    {
        var keep = new List<string>();
        if (a.Export(ids.Class) is not ClassExport cls) return keep;
        var functions = cls.FuncMap.Values.Where(v => v.Index > 0).Select(v => a.Export(v.Index)).OfType<FunctionExport>().ToList();
        var uber = functions.FirstOrDefault(f => f.ObjectName.ToString().StartsWith("ExecuteUbergraph", StringComparison.Ordinal));
        if (uber?.ScriptBytecode == null) return keep;
        bool Named(KismetPropertyPointer p, string name) => p.Old != null && p.Old.Index != 0 && a.ObjectName(p.Old.Index) == name;
        // bound-event "OtherActor" variables whose handler sets OnAspalt = true (the handler reads its OtherActor right before: ActorHasTag, cast)
        var stoneEvents = new HashSet<int>();
        int lastOther = 0;
        foreach (var x in uber.ScriptBytecode)
        {
            foreach (var p in KismetOps.Find<KismetPropertyPointer>(x))
                if (p.Old != null && p.Old.Index != 0 && a.ObjectName(p.Old.Index).StartsWith("K2Node_ActorBoundEvent_OtherActor", StringComparison.Ordinal)) lastOther = p.Old.Index;
            if (x is EX_LetBool let && let.AssignmentExpression is EX_True && lastOther != 0
                && KismetOps.Find<KismetPropertyPointer>(let.VariableExpression).Any(p => Named(p, "OnAspalt")))
                stoneEvents.Add(lastOther);
        }
        if (stoneEvents.Count == 0) return keep;
        // their trigger actors: the bound-event stub BndEvt__<actor>_K2Node_ActorBoundEvent_... stores OtherActor into that variable
        var triggers = new HashSet<string>();
        foreach (var f in functions)
        {
            var name = f.ObjectName.ToString();
            int cut = name.IndexOf("_K2Node_ActorBoundEvent_", StringComparison.Ordinal);
            if (!name.StartsWith("BndEvt__", StringComparison.Ordinal) || cut < 0 || f.ScriptBytecode == null) continue;
            if (f.ScriptBytecode.OfType<EX_LetValueOnPersistentFrame>().Any(l => l.DestinationProperty?.Old != null && stoneEvents.Contains(l.DestinationProperty.Old.Index)))
                triggers.Add(name[8..cut]);
        }
        // boxes of those volumes in this room (brush vertices * scale + location; no rotation on these volumes), relative to their attach parent
        // (room pieces hang off the room root: pieces with the same parent compare in the same space)
        static FVector? Vec(Dictionary<string, PropertyData> props, string name) =>
            props.TryGetValue(name, out var p) && p is StructPropertyData s && s.Value.FirstOrDefault() is VectorPropertyData v ? v.Value : null;
        var boxes = new List<(int Parent, double MinX, double MaxX, double MinY, double MaxY, double MinZ, double MaxZ)>();
        foreach (int actor in room)
        {
            if (!triggers.Contains(a.ObjectName(actor)) || Props.Ref(a.Export(actor), "RootComponent") is not (var rc and > 0)) continue;
            var props = Props.Of(a.Export(rc));
            if (props.ContainsKey("RelativeRotation") || Props.Ref(a.Export(rc), "BrushBodySetup") is not (var body and > 0)) continue;
            var loc = Vec(props, "RelativeLocation") ?? new FVector(0, 0, 0);
            var scale = Vec(props, "RelativeScale3D") ?? new FVector(1, 1, 1);
            var verts = KismetOps.Find<VectorPropertyData>(((NormalExport)a.Export(body)).Data).Select(v => v.Value).ToList();
            if (verts.Count == 0) continue;
            boxes.Add((Props.Ref(a.Export(rc), "AttachParent"), loc.X + verts.Min(v => v.X * scale.X), loc.X + verts.Max(v => v.X * scale.X), loc.Y + verts.Min(v => v.Y * scale.Y), loc.Y + verts.Max(v => v.Y * scale.Y),
                loc.Z + verts.Min(v => v.Z * scale.Z), loc.Z + verts.Max(v => v.Z * scale.Z)));
        }
        foreach (int actor in room)
        {
            if (a.ObjectName(a.Export(actor).ClassIndex.Index) != "StaticMeshActor" || Props.Ref(a.Export(actor), "RootComponent") is not (var rc and > 0)) continue;
            var props = Props.Of(a.Export(rc));
            if (Vec(props, "RelativeLocation") is not FVector p) continue;
            int parent = Props.Ref(a.Export(rc), "AttachParent");
            var mesh = Props.Ref(a.Export(rc), "StaticMesh") is var m and not 0 ? a.ObjectName(m) : "";
            bool floor = mesh.StartsWith("Floor", StringComparison.Ordinal) || mesh.Contains("Stair", StringComparison.Ordinal);   // walls follow the host as before
            bool stone = floor && props.TryGetValue("OverrideMaterials", out var om) && om is ArrayPropertyData arr
                && arr.Value.Any(v => v is ObjectPropertyData o && o.Value.Index != 0 && StoneMaterials.Any(s => a.Path(o.Value.Index).Contains(s, StringComparison.Ordinal)));
            // floors sit up to a few hundred units below the volume (it starts above the ground); 150 of slack for pieces whose pivot is an edge
            if (stone && boxes.Any(b => b.Parent == parent && p.X >= b.MinX - 150 && p.X <= b.MaxX + 150 && p.Y >= b.MinY - 150 && p.Y <= b.MaxY + 150 && p.Z >= b.MinZ - 400 && p.Z <= b.MaxZ))
                keep.Add(a.ObjectName(actor));
        }
        return keep;
    }

    /// <summary>Cell size of the tile grid (room roots are cell centers).</summary>
    const double Cell = 3250.0;

    /// <summary>
    /// The kept level script must not start the map: ReceiveBeginPlay (the room generator, Goal streaming, map setup) and ReceiveTick are renamed
    /// so the engine never calls them (the native events have no script), and the generator root fields are dropped so the script is not
    /// taken for a stage script (SUC looks for ArireRoot_ references). Everything else, bound events and timelines, stays.
    /// </summary>
    static void NeuterLevelScript(Asset a, HostComposer.LevelIdSet ids)
    {
        var cls = (ClassExport)a.Export(ids.Class);
        var renamed = new Dictionary<string, string> { ["ReceiveBeginPlay"] = "SCURoomNoBeginPlay", ["ReceiveTick"] = "SCURoomNoTick" };
        var map = new TMap<FName, FPackageIndex>();
        foreach (var key in cls.FuncMap.Keys.ToList())
        {
            var name = key.ToString();
            if (renamed.TryGetValue(name, out var to))
            {
                a.Export(cls.FuncMap[key].Index).ObjectName = Names.Make(a, to);
                map.Add(Names.Make(a, to), cls.FuncMap[key]);
            }
            else map.Add(key, cls.FuncMap[key]);
        }
        cls.FuncMap = map;
        foreach (int holder in new[] { ids.Script, ids.Cdo })
            if (a.Export(holder) is NormalExport ne)
                ne.Data.RemoveAll(p => p.Name.ToString().StartsWith("ArireRoot_", StringComparison.Ordinal));
    }

    /// <summary>Sanctuary's map-wide water plane (a BP_Water_C whose plane spans many cells), moved and cut to the cell around (x, y). 0 if none.</summary>
    static int KeepRoomWater(Asset a, LevelExport level, double x, double y)
    {
        foreach (var p in level.Actors)
        {
            if (p.Index <= 0 || a.ObjectName(a.Export(p.Index).ClassIndex.Index) != "BP_Water_C") continue;
            int rc = Props.Ref(a.Export(p.Index), "RootComponent");
            if (rc <= 0) continue;
            var props = Props.Of(a.Export(rc));
            if (!props.TryGetValue("RelativeScale3D", out var sp) || sp is not StructPropertyData ss || ss.Value.FirstOrDefault() is not VectorPropertyData scale) continue;
            if (scale.Value.X * 100 < Cell * 3 || scale.Value.Y * 100 < Cell * 3) continue;   // a room's own pool (Soul X8), not the map-wide plane
            if (!props.TryGetValue("RelativeLocation", out var lp) || lp is not StructPropertyData ls || ls.Value.FirstOrDefault() is not VectorPropertyData loc) continue;
            loc.Value = new FVector(x, y, loc.Value.Z);
            scale.Value = new FVector(Cell / 100, Cell / 100, scale.Value.Z);   // the engine plane is 100 x 100
            a.Export(p.Index).ObjectName = Names.Make(a, "SCURoomWater");
            return p.Index;
        }
        return 0;
    }

    public const string PakName = "Kageroh-SCURooms_0_P.pak";
    public const string ManifestName = "SCURooms.json";
    /// <summary>Base maps whose districts become room packages (SUC grid copies): cicada, abyss, soul, sanctuary.</summary>
    public static readonly string[] BaseMaps = { "Random5x5", "Extra5x5", "Stage5x5", "Stage6x5" };

    /// <summary>
    /// Every district of every base map found under <paramref name="randomizerRoot"/>/extracted, packed into one pak that replaces no game file,
    /// plus the manifest SUC reads (root positions, own-stage looks). Returns the rooms in manifest order.
    /// </summary>
    public static List<RoomSplitResult> BuildAll(string randomizerRoot, string workDir, string pakPath, string manifestPath, Action<int, int>? progress = null, string? gameRoot = null)
    {
        var mapDir = Path.Combine(randomizerRoot, "extracted", PakTools.MapDirectory.Replace('/', Path.DirectorySeparatorChar));
        var jobs = new List<(string Src, string Slot)>();
        var sources = BaseMaps.Select(name => Path.Combine(mapDir, name + ".umap")).ToList();
        // 외연(DLC): 따로 된 KagerohDLC.pak에 있다(DLC가 없으면 건너뛴다). 섞지 않고 격자 크기 늘리기의 사본에만 쓴다
        var dlc = gameRoot != null ? ExtractDlcMap(randomizerRoot, gameRoot, Path.Combine(workDir, "dlc")) : null;
        if (dlc != null) sources.Add(dlc);
        foreach (var src in sources)
        {
            var name = Path.GetFileNameWithoutExtension(src);
            if (!File.Exists(src)) continue;
            foreach (var slot in HostComposer.Roots(Asset.Load(src)).Keys.OrderBy(k => k, StringComparer.Ordinal)) jobs.Add((src, slot));
            foreach (var space in Spaces.Where(s => s.Map == name)) jobs.Add((src, "space:" + space.Room));
        }
        if (jobs.Count == 0) throw new InvalidOperationException("no base maps under " + mapDir);
        var roomsDir = Path.Combine(workDir, "rooms");
        // one at a time: in parallel it was slower (memory) and the base map files were opened by several readers at once
        var results = new RoomSplitResult[jobs.Count];
        for (int i = 0; i < jobs.Count; i++)
        {
            results[i] = RunJob(jobs[i].Src, jobs[i].Slot, roomsDir);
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

    public const string DlcPakRelative = "Kageroh/Content/Paks/KagerohDLC.pak";
    public const string DlcMapEntry = "Kageroh/Content/DLC/DLCMap";

    /// <summary>DLCMap.umap/.uexp from the game's DLC pak into <paramref name="dir"/>; null when the DLC is not installed or extraction failed.</summary>
    public static string? ExtractDlcMap(string randomizerRoot, string gameRoot, string dir)
    {
        var pak = Path.Combine(gameRoot, DlcPakRelative);
        if (!File.Exists(pak)) return null;
        var umap = Path.Combine(dir, "DLCMap.umap");
        foreach (var ext in new[] { ".umap", ".uexp" })
            if (!PakTools.Extract(randomizerRoot, pak, DlcMapEntry + ext, Path.Combine(dir, "DLCMap" + ext))) return null;
        return umap;
    }

    /// <summary>One split job: a room slot ("X3") or an off-grid space ("space:X3").</summary>
    public static RoomSplitResult RunJob(string sourceUmap, string job, string outDir)
    {
        if (!job.StartsWith("space:", StringComparison.Ordinal)) return Run(sourceUmap, job, outDir);
        var basePackage = Path.GetFileNameWithoutExtension(sourceUmap);
        var space = Spaces.FirstOrDefault(s => s.Map == basePackage && s.Room == job[6..]) ?? throw new InvalidOperationException("unknown space " + job);
        return Run(sourceUmap, space.Room, outDir, space);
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
        keepLook = r.KeepLook,
        lowStairs = r.LowStairs,
        // off-grid space (SCUSpace_...): SUC loads it next to a copy of `room` and points the copy's `mirror` at `entry`
        space = r.Space == null ? null : new { room = r.Space.Room, entry = r.Space.Entry, mirror = r.Space.Mirror, minX = r.Space.MinX, maxX = r.Space.MaxX, minY = r.Space.MinY, maxY = r.Space.MaxY },
        relink = r.Space != null || !Relinks.TryGetValue((r.Package.Split('_')[1], r.Slot), out var links) ? null : links.Select(l => new { mirror = l.Mirror, target = l.Target }).ToArray(),
        looks = r.Looks.ToDictionary(kv => kv.Key, kv => kv.Value.Select(t => new { actor = t.Actor, component = t.Component, slot = t.Slot, material = t.Material })),
    }), new JsonSerializerOptions { WriteIndented = true });
}
