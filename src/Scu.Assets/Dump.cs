using CUE4Parse.UE4.Assets;

namespace Scu.Assets;

/// <summary>조사용: 패키지의 export 목록(이름, 클래스, outer, 속성 이름)</summary>
public static class Dump {
    public static void Package(GameFiles game, string package) {
        var pkg = game.Provider.LoadPackage(package);
        var exports = pkg.GetExports().ToList();
        Console.WriteLine($"{package}: {exports.Count} exports");
        foreach (var e in exports) {
            var props = string.Join(",", e.Properties.Select(p => p.Name.Text));
            Console.WriteLine($"{e.ExportType,-36} {e.Name,-40} outer={e.Outer?.Name} [{props}]");
        }
    }
}
