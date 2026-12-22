using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Vfs;
using CUE4Parse.UE4.Versions;

namespace Scu.Assets;

/// <summary>게임 Paks 폴더(본편, DLC, SCU가 만든 pak)를 4.22로 연다. 암호화 키는 필요 없다.</summary>
public sealed class GameFiles : IDisposable {
    public AbstractVfsFileProvider Provider { get; }

    private GameFiles(AbstractVfsFileProvider provider) => Provider = provider;

    public static GameFiles Open(string paksDir) {
        if (!Directory.Exists(paksDir)) throw new DirectoryNotFoundException(paksDir);
        var provider = new DefaultFileProvider(paksDir, SearchOption.TopDirectoryOnly, new VersionContainer(EGame.GAME_UE4_22));
        provider.Initialize();
        provider.Mount();
        return new GameFiles(provider);
    }

    /// <summary>
    /// 본편과 DLC pak, 그리고 따로 받은 구역 pak만 연다. Paks 폴더에는 원본을 덮어쓰는 모드 pak(멀티 등)이 있을 수 있고,
    /// 구역 pak은 그 폴더에 없을 수 있어서 앱은 이쪽을 쓴다.
    /// </summary>
    public static GameFiles OpenBase(string paksDir, string roomsPak) {
        var main = Path.Combine(paksDir, "Kageroh-WindowsNoEditor.pak");
        var dlc = Path.Combine(paksDir, "KagerohDLC.pak");
        foreach (var file in new[] { main, roomsPak }) if (!File.Exists(file)) throw new FileNotFoundException(file);
        var provider = new StreamedFileProvider("Kageroh", new VersionContainer(EGame.GAME_UE4_22));
        provider.RegisterVfs(main);
        if (File.Exists(dlc)) provider.RegisterVfs(dlc);
        provider.RegisterVfs(roomsPak);
        provider.Mount();
        return new GameFiles(provider);
    }

    /// <summary>게임 경로(/Game/X/Y.Y, /Engine/...)를 그대로 받는다.</summary>
    public static string ObjectPath(string path) => path;

    public void Dispose() => Provider.Dispose();
}
