namespace Scu.Core;

/// <summary>
/// Transcendent also in the Magatama Challenge and Custom Game. Port of the randomizer's app/level_gate.py (0.40.0~0.40.4).
///
/// The rules assets and level scripts branch on
///   if not (Stage in {2,4,6,8} AND NOT (GameMode == 1)) goto transcendent
/// which becomes
///   if not (Stage in {2,4,6,8} AND GameMode in {0,2}) goto transcendent
/// so Challenger (1), Magatama Challenge (3) and Custom Game (4) play the transcendent rules; Beginner (0) and Destroyer (2) stay original.
///
/// Only .uexp bytes change, in place and with the same length: the Stage reads (and one GameMode read) call GetGameInstance directly
/// (EX_CallMath) and the bytes that saves are filled with EX_Nothing. Applied only to the files that go into a pak: everything before
/// that (hashes, cached baselines) keeps the rules' own bytes.
/// </summary>
public static class LevelGate
{
    /// <summary>One piece of the pattern: literal bytes, or (Ref) a 4-byte reference that must be the same everywhere it appears.</summary>
    readonly record struct Piece(byte[]? Literal, char Ref);

    sealed class Code
    {
        readonly List<Piece> pieces = new();
        public int Length { get; private set; }
        public IReadOnlyList<Piece> Pieces => pieces;
        public Code Lit(params byte[] bytes) { pieces.Add(new(bytes, '\0')); Length += bytes.Length; return this; }
        public Code Ref(char name) { pieces.Add(new(null, name)); Length += 4; return this; }
        public Code Call(char function) => Lit(0x68).Ref(function);

        /// <summary>Read variable <paramref name="x"/> of the game instance; compact = GetGameInstance through EX_CallMath.</summary>
        Code Read(char x, bool compact)
        {
            if (compact) Lit(0x19, 0x2e).Ref('C').Lit(0x68).Ref('F');
            else Lit(0x19, 0x2e).Ref('C').Lit(0x19, 0x20).Ref('G').Lit(0x0b, 0, 0, 0, 0, 0, 0, 0, 0x1c).Ref('F');
            return Lit(0x17, 0x16, 0x09, 0, 0, 0).Ref(x).Lit(0x01).Ref(x);
        }

        Code Equal(char x, bool compact, byte value) { Call('E').Read(x, compact); return Lit(0x24, value, 0x16); }

        Code Stage(bool compact) => Call('O')
            .Call('O').Equal('V', compact, 2).Equal('V', compact, 4).Lit(0x16)
            .Call('O').Equal('V', compact, 6).Equal('V', compact, 8).Lit(0x16, 0x16);

        public Code Gate(bool patched) => patched
            ? Call('A').Call('A').Stage(true).Call('N').Call('N').Call('O').Equal('W', true, 0).Equal('W', false, 2).Lit(0x16, 0x16, 0x16, 0x16, 0x27, 0x16)
            : Call('A').Stage(false).Call('N').Equal('W', false, 1).Lit(0x16, 0x16);
    }

    /// <summary>The whole jump statement. nested: the one form (Sanctuary) that holds the gate twice.</summary>
    static Code Statement(bool nested, bool patched)
    {
        var c = new Code().Lit(0x07).Ref('J');
        if (!nested) c.Gate(patched);
        else c.Call('O').Call('A').Gate(patched).Lit(0x01).Ref('X').Lit(0x16).Call('A').Call('N').Gate(patched).Lit(0x16, 0x01).Ref('Y').Lit(0x16, 0x16);
        if (patched) c.Lit(Enumerable.Repeat((byte)0x0b, nested ? 6 : 3).ToArray());
        return c;
    }

    static readonly (int Gates, Code Old, Code New)[] Forms =
        { (2, Statement(true, false), Statement(true, true)), (1, Statement(false, false), Statement(false, true)) };   // nested first

    static bool Match(ReadOnlySpan<byte> at, Code code, Dictionary<char, byte[]> refs)
    {
        refs.Clear();
        if (at.Length < code.Length) return false;
        int p = 0;
        foreach (var piece in code.Pieces)
        {
            if (piece.Literal != null)
            {
                if (!at.Slice(p, piece.Literal.Length).SequenceEqual(piece.Literal)) return false;
                p += piece.Literal.Length;
                continue;
            }
            var value = at.Slice(p, 4);
            if (!refs.TryGetValue(piece.Ref, out var seen)) refs[piece.Ref] = value.ToArray();
            else if (!value.SequenceEqual(seen)) return false;
            p += 4;
        }
        return true;
    }

    /// <summary>Change every original gate of a .uexp in place. Returns the number of gates changed.</summary>
    public static int Patch(byte[] uexp)
    {
        int total = 0;
        var refs = new Dictionary<char, byte[]>();
        foreach (var (gates, old, patched) in Forms)
        {
            if (old.Length != patched.Length) throw new InvalidOperationException("transcendent gate length");
            for (int i = 0; i + old.Length <= uexp.Length;)
            {
                int next = uexp.AsSpan(i).IndexOf((byte)0x07);
                if (next < 0) break;
                i += next;
                if (!Match(uexp.AsSpan(i), old, refs)) { i++; continue; }
                foreach (var piece in patched.Pieces)
                {
                    var bytes = piece.Literal ?? refs[piece.Ref];
                    bytes.CopyTo(uexp, i);
                    i += bytes.Length;
                }
                total += gates;
            }
        }
        return total;
    }

    public static int PatchFile(string path)
    {
        var bytes = File.ReadAllBytes(path);
        int n = Patch(bytes);
        if (n > 0) File.WriteAllBytes(path, bytes);
        return n;
    }

    /// <summary>Patch every .uexp of a folder that is about to be packed.</summary>
    public static int PatchTree(string folder) => Directory.EnumerateFiles(folder, "*.uexp", SearchOption.AllDirectories).ToList().Sum(PatchFile);

    /// <summary>
    /// Folder of the randomizer data (0.40.1~) with the difficulty names and descriptions of the game menu for the transcendent rules
    /// (Korean, Japanese, English). Game-derived files, so they come with the data package and are not part of this source.
    /// </summary>
    public const string TextDirectory = "app/difficulty-assets/transcendent-text";

    /// <summary>Add the menu texts to a folder that is about to be packed. Returns the number of files (0: the data package is older and has none).</summary>
    public static int WriteText(string randomizerRoot, string folder)
    {
        var source = Path.Combine(randomizerRoot, TextDirectory.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(source)) return 0;
        int n = 0;
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var target = Path.Combine(folder, relative);
            if (File.Exists(target)) throw new BuildException("build_failed", "초월자 규칙 pak에 난이도 글자 파일이 이미 있습니다: " + relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
            n++;
        }
        return n;
    }
}
