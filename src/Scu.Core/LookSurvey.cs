using System.Text.Json;
using UAssetAPI.ExportTypes;
using UAssetAPI.PropertyTypes.Objects;

namespace Scu.Core;

/// <summary>
/// SCU (room umaps, "follow the map's look"): which materials each stage puts on each static mesh inside its rooms.
/// StaticMeshActor components of tile rooms are keyed by mesh path; components of door and furniture Blueprints by "Class:Component"
/// (some stages paint them in the map file instead of recoloring at runtime, for example Sanctuary door walls).
/// Result: key -> stage -> material list ("" = default) -> count.
/// </summary>
public static class LookSurvey
{
    public sealed record Usage(string Materials, int Count);

    static readonly HashSet<string> BlueprintClasses = new()
    {
        "BP_DoorActor_Slide1_C", "BP_DoorActor_Slide2_C", "BP_DoorActor_Slide3_C", "BP_DoorActor_Push_C", "BP_Rack_C", "BP_Tans_Low_C",
    };

    public static Dictionary<string, Dictionary<string, List<Usage>>> Run(string mapsDirectory)
    {
        var result = new Dictionary<string, Dictionary<string, Dictionary<string, int>>>();
        foreach (var (stage, package) in HostComposer.Assets)
        {
            var a = Asset.Load(Path.Combine(mapsDirectory, package + ".umap"));
            var (_, groups) = HostComposer.Groups(a);
            var roomActors = groups.Values.SelectMany(s => s).ToHashSet();
            for (int i = 1; i <= a.Exports.Count; i++)
            {
                var e = a.Exports[i - 1];
                if (e is not NormalExport ne || a.ObjectName(e.ClassIndex.Index) != "StaticMeshComponent") continue;
                int owner = e.OuterIndex.Index;
                if (!roomActors.Contains(owner)) continue;
                var ownerClass = a.ObjectName(a.Export(owner).ClassIndex.Index);
                var props = Props.Of(e);
                string mesh;
                if (ownerClass == "StaticMeshActor")
                {
                    int meshRef = props.TryGetValue("StaticMesh", out var m) && m is ObjectPropertyData mo ? mo.Value.Index : 0;
                    if (meshRef == 0) continue;
                    mesh = a.Path(meshRef);
                }
                else if (BlueprintClasses.Contains(ownerClass)) mesh = ownerClass + ":" + e.ObjectName;
                else continue;
                var mats = props.TryGetValue("OverrideMaterials", out var om) && om is ArrayPropertyData arr
                    ? string.Join("|", arr.Value.Select(v => v is ObjectPropertyData o && o.Value.Index != 0 ? a.Path(o.Value.Index) : ""))
                    : "";
                if (!result.TryGetValue(mesh, out var byStage)) result[mesh] = byStage = new();
                if (!byStage.TryGetValue(stage, out var counts)) byStage[stage] = counts = new();
                counts[mats] = counts.GetValueOrDefault(mats) + 1;
            }
        }
        return result.ToDictionary(kv => kv.Key, kv => kv.Value.ToDictionary(s => s.Key,
            s => s.Value.OrderByDescending(c => c.Value).Select(c => new Usage(c.Key, c.Value)).ToList()));
    }

    /// <summary>
    /// The look table SUC uses for "follow the map": mesh -> stage -> that stage's dominant material list ("" entries = mesh default),
    /// kept only when it covers at least <paramref name="minShare"/> of the mesh's uses in that stage. A room piece is recolored only
    /// when it wears its own stage's dominant list, so specially painted pieces stay as they are.
    /// </summary>
    public static Dictionary<string, Dictionary<string, string[]>> Dominant(Dictionary<string, Dictionary<string, List<Usage>>> survey, double minShare = 0.5, int minUses = 10)
    {
        var table = new Dictionary<string, Dictionary<string, string[]>>();
        foreach (var (mesh, byStage) in survey)
        {
            var row = new Dictionary<string, string[]>();
            foreach (var (stage, uses) in byStage)
            {
                int total = uses.Sum(u => u.Count);
                var top = uses[0];
                // too few uses to trust (for example one lattice wall in Sanctuary): the role fallback below fills it instead
                if (top.Count < minShare * total || total < minUses) continue;
                row[stage] = top.Materials.Length == 0 ? Array.Empty<string>() : top.Materials.Split('|');
            }
            // a stage that leaves this mesh at its default materials needs no count: SUC resets such slots (for example Cicada's few
            // handrails, so blood handrails from Soul rooms turn back to plain wood in a Cicada map). Wall meshes get the role fallback below instead.
            var isWall = DistrictLook.WallSlotRoles.ContainsKey(mesh[(mesh.LastIndexOf('.') + 1)..]);
            foreach (var (stage, uses) in byStage)
                if (!isWall && !row.ContainsKey(stage) && uses[0].Materials.Length == 0 && uses[0].Count >= minShare * uses.Sum(u => u.Count)) row[stage] = Array.Empty<string>();
            if (row.Count >= 2) table[mesh] = row;
        }
        // a stage with too few uses is left out above; drop the rows of wall meshes such a stage had so the fallback recomputes them

        // Role fallback for wall meshes a stage never uses (for example Cicada's lattice wall JinjyaWall_3 in Sanctuary): learn each stage's
        // material per role (frame, panel, plank, lattice, ...) from the wall meshes it does use, then paint the missing ones by role.
        var roles = new Dictionary<string, Dictionary<string, Dictionary<string, int>>>();   // stage -> role -> material -> votes
        foreach (var (mesh, row) in table)
        {
            var shortName = mesh[(mesh.LastIndexOf('.') + 1)..];
            if (!DistrictLook.WallSlotRoles.TryGetValue(shortName, out var slots)) continue;
            int uses(string stage) => survey[mesh].TryGetValue(stage, out var u) ? u.Sum(x => x.Count) : 0;
            foreach (var (stage, mats) in row)
                for (int i = 0; i < slots.Length; i++)
                {
                    // JinjyaWall_1's first slot is the wall's outer boards, which Abyss paints red with the panel: it would make every fallback frame red
                    // (Sanctuary windows JinjyaWall_5, Cicada's round window JinjyaWall_1-2 in an Abyss map). Frames come from the other walls.
                    if (shortName == "JinjyaWall_1" && slots[i].Role == "frame") continue;
                    var material = i < mats.Length && mats[i].Length > 0 ? mats[i] : slots[i].Path;
                    if (!roles.TryGetValue(stage, out var byRole)) roles[stage] = byRole = new();
                    if (!byRole.TryGetValue(slots[i].Role, out var votes)) byRole[slots[i].Role] = votes = new();
                    votes[material] = votes.GetValueOrDefault(material) + uses(stage);
                }
        }
        var stages = HostComposer.Assets.Keys.ToList();
        foreach (var (shortName, slots) in DistrictLook.WallSlotRoles)
        {
            var mesh = table.Keys.Concat(survey.Keys).FirstOrDefault(k => k.EndsWith("." + shortName, StringComparison.Ordinal));
            if (mesh == null) continue;
            if (!table.TryGetValue(mesh, out var row)) table[mesh] = row = new();
            foreach (var stage in stages)
            {
                if (row.ContainsKey(stage) || !roles.TryGetValue(stage, out var byRole)) continue;
                row[stage] = slots.Select(s => byRole.TryGetValue(s.Role, out var v) ? v.OrderByDescending(x => x.Value).First().Key : s.Path)
                    .Select((path, i) => path == slots[i].Path ? "" : path).ToArray();
            }
        }

        // Soul (영혼 집합소) paints wood with blood (M_BlodVineBase) but leaves the grey plank slot of a few walls at the default and
        // has no swing doors at all. Rooms from other stages look out of place there, so: plank slots and the swing door (WoodDoor4:
        // wood, lattice, wood, masked wood) get Soul's blood wood / blood lattice. The masked wood slot keeps its default (it has holes).
        const string vineBase = "/Game/Arcitectuers/Materials/M_BlodVineBase.M_BlodVineBase", vineLattice = "/Game/Arcitectuers/Materials/M_BlodVine_Kousi.M_BlodVine_Kousi";
        foreach (var (mesh, row) in table)
        {
            var shortName = mesh[(mesh.LastIndexOf('.') + 1)..];
            if (!DistrictLook.WallSlotRoles.TryGetValue(shortName, out var slots) || !row.TryGetValue("soul", out var soul)) continue;
            var mats = Enumerable.Range(0, slots.Length).Select(i => i < soul.Length ? soul[i] : "").ToArray();
            for (int i = 0; i < slots.Length; i++) if (slots[i].Role == "plank" && mats[i].Length == 0) mats[i] = vineBase;
            row["soul"] = mats;
        }
        // Sanctuary has (almost) no swing doors either (its swing doors are another door, DoorType 2): paint the swing door's wall
        // (JinjyaWall_2) like Sanctuary's own JinjyaWall_2 and keep the door itself.
        // Soul paints the swing door's wall like its own JinjyaWall_2 too (Sanctuary doors in Soul get blood walls, not only a blood door).
        // Cicada and Abyss recolor their swing doors at BeginPlay: their columns stay default, so SUC only resets other stages' paint there.
        var wall2 = table.Keys.FirstOrDefault(k => k.EndsWith(".JinjyaWall_2", StringComparison.Ordinal));
        if (wall2 != null)
        {
            var pushWall = new Dictionary<string, string[]> { ["cicada"] = Array.Empty<string>(), ["abyss"] = Array.Empty<string>() };
            foreach (var stage in new[] { "soul", "sanctuary" }) if (table[wall2].TryGetValue(stage, out var m)) pushWall[stage] = m;
            table["BP_DoorActor_Push_C:Mesh_Wall"] = pushWall;
        }
        // Pieces only Soul paints with blood (WoodFence_250x200 struts, WoodPanel ramps) have no row: in other stages they take that stage's wall frame.
        string FrameOf(string stage) => roles.TryGetValue(stage, out var r) && r.TryGetValue("frame", out var v) ? v.OrderByDescending(x => x.Value).First().Key : FrameMaterial;
        foreach (var (mesh, byStage) in survey)
        {
            if (table.ContainsKey(mesh) || !byStage.TryGetValue("soul", out var soulUses) || soulUses[0].Count < 3) continue;
            var soulMats = soulUses[0].Materials.Split('|');
            if (!soulMats.All(m => m == vineBase)) continue;
            var row = new Dictionary<string, string[]> { ["soul"] = soulMats };
            foreach (var stage in stages) if (stage != "soul") row[stage] = soulMats.Select(_ => FrameOf(stage)).ToArray();
            table[mesh] = row;
        }
        table["BP_DoorActor_Push_C:Mesh_Door"] = new() { ["soul"] = new[] { vineBase, vineLattice, vineBase, "" } };
        table["BP_DoorActor_Push_C:WoodDoor4_DM"] = new() { ["soul"] = new[] { vineBase, vineLattice, vineBase, "", vineBase } };
        return table;
    }

    /// <summary>
    /// Other combinations a stage uses often (at least <paramref name="minUses"/> times) besides its dominant one, as "variant:&lt;mesh&gt;" rows:
    /// stage -> joined material lists ("a|b", trailing defaults dropped). SUC's "follow map design" repaints those too (Sanctuary walls with
    /// a frame, M_Flam1|M_SikkuiWhite, are a quarter of its walls). Rare combinations stay special pieces. Older SUC skips these rows (no mesh has that name).
    /// </summary>
    const string FrameMaterial = "/Game/Arcitectuers/M_Flam1.M_Flam1";

    public static Dictionary<string, Dictionary<string, string[]>> Variants(Dictionary<string, Dictionary<string, List<Usage>>> survey,
        Dictionary<string, Dictionary<string, string[]>> table, int minUses = 10)
    {
        static string Joined(string materials) => materials.TrimEnd('|');
        var variants = new Dictionary<string, Dictionary<string, string[]>>();
        foreach (var (mesh, byStage) in survey)
        {
            if (!table.TryGetValue(mesh, out var row)) continue;
            var outRow = new Dictionary<string, string[]>();
            foreach (var (stage, uses) in byStage)
            {
                var dominant = row.TryGetValue(stage, out var d) ? Joined(string.Join('|', d)) : null;
                var list = uses.Where(u => u.Count >= minUses && Joined(u.Materials) != dominant).Select(u => Joined(u.Materials)).ToArray();   // "" = default material (e.g. Sanctuary's unpainted sunken floors)
                if (list.Length > 0) outRow[stage] = list;
            }
            if (outRow.Count > 0) variants["variant:" + mesh] = outRow;
        }
        return variants;
    }

    public static string Json<T>(T value) => JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true });

    public static string Json(Dictionary<string, Dictionary<string, List<Usage>>> survey)
        => JsonSerializer.Serialize(survey, new JsonSerializerOptions { WriteIndented = true });
}
