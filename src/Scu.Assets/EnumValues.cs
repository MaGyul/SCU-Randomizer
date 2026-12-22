using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Objects.Engine;
using CUE4Parse.UE4.Objects.UObject;

namespace Scu.Assets;

/// <summary>
/// BP 열거형 이름("E::NewEnumerator4") → 실제 값.
/// 이름 끝의 번호는 만든 순서일 뿐이라, 항목을 지우거나 순서를 바꾼 열거형에서는 값과 다르다. 그래서 클래스의 속성이 가리키는 UEnum을 읽어 바꾼다.
/// </summary>
static class EnumValues {
    static readonly Dictionary<string, int> values = new(StringComparer.Ordinal);
    static readonly HashSet<string> done = new(StringComparer.Ordinal);

    /// <summary>클래스(부모 BP 포함)가 쓰는 열거형들을 등록한다</summary>
    public static void Register(UStruct? cls) {
        for (var c = cls; c != null; c = c.SuperStruct?.Load() as UStruct) {
            if (c is not UBlueprintGeneratedClass || c.Owner == null || !done.Add(c.GetPathName())) continue;
            foreach (var e in c.Owner.GetExports()) {
                var idx = e switch { UByteProperty b => b.Enum, UEnumProperty ep => ep.Enum, _ => null };
                if (idx is { IsNull: false } && idx.TryLoad<UEnum>(out var en)) Add(en);
            }
        }
    }

    static void Add(UEnum en) {
        foreach (var (n, v) in en.Names) values[Key(n.Text, en.Name)] = (int)v;
    }

    static string Key(string text, string enumName) => text.Contains("::") ? text : enumName + "::" + text;

    public static bool TryGet(string text, out int value) => values.TryGetValue(text, out value);

    /// <summary>열거형 이름이면 값, 모르는 이름이면 null</summary>
    public static int? Find(string text) => values.TryGetValue(text, out var v) ? v : null;
}
