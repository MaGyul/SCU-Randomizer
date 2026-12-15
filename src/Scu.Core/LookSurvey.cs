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
        var wall2 = table.Keys.FirstOrDefault(k => k.EndsWith(".JinjyaWall_2", StringComparison.Ordinal));
        if (wall2 != null && table[wall2].TryGetValue("sanctuary", out var sanctuaryWall2))
            table["BP_DoorActor_Push_C:Mesh_Wall"] = new() { ["sanctuary"] = sanctuaryWall2 };
        table["BP_DoorActor_Push_C:Mesh_Door"] = new() { ["soul"] = new[] { vineBase, vineLattice, vineBase, "" } };
        table["BP_DoorActor_Push_C:WoodDoor4_DM"] = new() { ["soul"] = new[] { vineBase, vineLattice, vineBase, "", vineBase } };
        return table;
    }

    public static string Json<T>(T value) => JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true });

    public static string Json(Dictionary<string, Dictionary<string, List<Usage>>> survey)
        => JsonSerializer.Serialize(survey, new JsonSerializerOptions { WriteIndented = true });
}
