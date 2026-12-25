using System.Text.Json.Nodes;
using CUE4Parse.UE4.Objects.Core.Math;
using CUE4Parse.UE4.Objects.UObject;

namespace Scu.Assets;

/// <summary>
/// 스포너가 게임에서 내는 것의 모습. 스포너에는 모양이 없으므로, 뷰어는 카탈로그의 blueprints[클래스].spawn을 스포너 자리에 그린다.
///   메시: { mesh: "메시#동작", loc, rot, scale, rate }   바닥 무늬: { decal: 재질, size: [깊이, 너비, 높이], loc, rot }
/// 이것이 없는 자료(이전 도구로 만든 것)에서는 뷰어가 빨간 표식을 그린다.
/// </summary>
public static class Spawned {
    /// <summary>모습을 가진 BP의 패키지와, 그릴 부품 -> 동작 이름(무늬는 null)</summary>
    sealed record Source(string Package, (string Component, string? Clip)[] Parts);

    static readonly Dictionary<string, Source> Sources = new() {
        // 뷰어는 제자리에서 우는 배회자를 내는 스포너에만 쓴다
        ["/Game/Blueprints/Enemy/BP_EnemySpawner.BP_EnemySpawner_C"] = new("/Game/Blueprints/Enemy/EG_WichPawn", [("CharacterMesh0", "Crying")]),
        ["/Game/Blueprints/Enemy/BP_DamageFloorSpawner.BP_DamageFloorSpawner_C"] = new("/Game/Blueprints/Enemy/BP_DamageFloorBody", [
            ("Worm1_GEN_VARIABLE", "Uneune"), ("Worm2_GEN_VARIABLE", "Uneune"), ("Worm3_GEN_VARIABLE", "Uneune"),
            ("Decal_GEN_VARIABLE", null), ("Decal1_GEN_VARIABLE", null), ("Decal2_GEN_VARIABLE", null),
        ]),
        // 벌레는 나올 때 벽의 자리로 옮겨진다
        ["/Game/Blueprints/Enemy/BP_Bug_Fly_Position.BP_Bug_Fly_Position_C"] = new("/Game/Blueprints/Enemy/BP_Bug_Fly_Position", [("MenBug_GEN_VARIABLE", "Waiting")]),
    };

    public static JsonArray? Parts(GameFiles game, string cls) {
        if (!Sources.TryGetValue(cls, out var source)) return null;
        var exports = game.Provider.LoadPackage(source.Package).GetExports().ToList();
        var parts = new JsonArray();
        foreach (var (component, clip) in source.Parts) {
            var c = exports.First(e => e.Name == component);
            var loc = c.GetOrDefault("RelativeLocation", new FVector(0, 0, 0));
            var rot = c.GetOrDefault("RelativeRotation", new FRotator(0, 0, 0));
            var scale = c.GetOrDefault("RelativeScale3D", new FVector(1, 1, 1));
            var part = new JsonObject {
                ["loc"] = new JsonArray(UeMath.Round2(loc.X), UeMath.Round2(loc.Y), UeMath.Round2(loc.Z)),
                ["rot"] = new JsonArray(UeMath.Round2(rot.Pitch), UeMath.Round2(rot.Yaw), UeMath.Round2(rot.Roll)),
            };
            if (clip != null) {
                part["mesh"] = RoomExport.ToGame(MeshCache.FullName(c.Get<FPackageIndex>("SkeletalMesh"))) + "#" + clip;
                part["scale"] = new JsonArray(UeMath.Round2(scale.X), UeMath.Round2(scale.Y), UeMath.Round2(scale.Z));
                part["rate"] = UeMath.Round2(c.GetOrDefault("GlobalAnimRateScale", 1f));
            } else {
                var size = c.GetOrDefault("DecalSize", new FVector(128, 256, 256));   // 가운데에서 끝까지의 거리
                part["decal"] = RoomExport.ToGame(MeshCache.FullName(c.Get<FPackageIndex>("DecalMaterial")));
                part["size"] = new JsonArray(UeMath.Round2(size.X * scale.X * 2), UeMath.Round2(size.Y * scale.Y * 2), UeMath.Round2(size.Z * scale.Z * 2));
            }
            parts.Add(part);
        }
        return parts;
    }
}
