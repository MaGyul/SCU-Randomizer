using System.Reflection;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Objects.Properties;
using CUE4Parse.UE4.Kismet;
using CUE4Parse.UE4.Objects.Engine;
using CUE4Parse.UE4.Objects.UObject;

namespace Scu.Assets;

/// <summary>
/// 레버와 문의 연결을 레벨 스크립트에서 읽는다. 맵의 레버는 PullRever 디스패처에 레벨 스크립트 함수(PullRever_イベント_N)가 묶여 있고
/// (split-rooms가 구역 umap에 적어 둔다), 그 함수가 이벤트 그래프로 들어가 문의 UnlockHard() 등을 부른다.
/// 커스텀 구역에는 레벨 스크립트가 없으므로 "레버 -> 대상 함수" 목록(onPull)으로 바꾼다.
/// 매개변수 없는 문 함수만 옮긴다. 적 생성, 수위 같은 맵 전용 연출은 옮기지 않는다.
/// </summary>
public sealed class LevelLinks {
    static readonly HashSet<string> DoorCalls = ["UnlockHard", "Unlock", "DoorAction", "DoorOpenClose", "DoorOpenClose1", "DoorOpenClose2"];

    readonly Dictionary<string, UFunction> functions = new();
    readonly Dictionary<string, string> actorOf = new();   // 스크립트의 액터 참조 변수 -> 액터 이름

    public LevelLinks(IEnumerable<UObject> exports, UObject? levelScript) {
        foreach (var f in exports.OfType<UFunction>()) functions.TryAdd(f.Name, f);
        if (levelScript == null) return;
        var cdo = (levelScript.Class?.Load() as UClass)?.ClassDefaultObject.Load();
        foreach (var owner in new[] { cdo, levelScript })
            foreach (var p in owner?.Properties ?? [])
                if (p.Tag is ObjectProperty { Value: { IsNull: false } idx } && idx.ResolvedObject is { } target) actorOf[p.Name.Text] = target.Name.Text;
    }

    /// <summary>레버를 당기면 불리는 (대상 액터, 함수)</summary>
    public List<(string Target, string Call)> PullTargets(UObject lever) {
        var result = new List<(string, string)>();
        foreach (var tag in lever.Properties.Where(p => p.Name.Text == "PullRever")) {
            var list = tag.Tag switch {
                MulticastDelegateProperty m => m.Value?.InvocationList,
                _ => null,
            };
            foreach (var d in list ?? []) Collect(d.FunctionName.Text, result);
        }
        return result;
    }

    void Collect(string handler, List<(string, string)> result) {
        if (!functions.TryGetValue(handler, out var fn)) return;
        foreach (var call in Walk(fn.ScriptBytecode ?? []).OfType<EX_FinalFunction>()) {
            var name = call.StackNode?.ResolvedObject?.Name.Text ?? "";
            if (name.StartsWith("ExecuteUbergraph") && call.Parameters.FirstOrDefault() is EX_IntConst entry && functions.TryGetValue(name, out var graph))
                Follow(graph, entry.Value, result);
        }
    }

    /// <summary>이벤트 그래프를 entry부터 따라가며 닿을 수 있는 문장의 호출을 모은다(분기는 양쪽 모두, Delay 뒤도 포함)</summary>
    void Follow(UFunction graph, int entry, List<(string, string)> result) {
        var code = graph.ScriptBytecode ?? [];
        var indexOf = new Dictionary<int, int>();
        for (int i = 0; i < code.Length; i++) indexOf.TryAdd(code[i].StatementIndex, i);
        var queue = new Queue<int>([entry]);
        var seen = new HashSet<int>();
        while (queue.TryDequeue(out var offset)) {
            if (!indexOf.TryGetValue(offset, out var pc)) continue;
            for (; pc < code.Length && seen.Add(pc); pc++) {
                var e = code[pc];
                foreach (var x in Walk([e])) {
                    if (x is EX_SkipOffsetConst skip) queue.Enqueue((int)skip.Value);   // Delay가 끝난 뒤 이어지는 곳
                    if (x is EX_Context { ObjectExpression: EX_InstanceVariable holder } ctx && actorOf.TryGetValue(VarName(holder), out var target)) {
                        var (call, args) = ctx.ContextExpression switch {
                            EX_VirtualFunction v => (v.VirtualFunctionName.Text, v.Parameters),
                            EX_FinalFunction f => (f.StackNode?.ResolvedObject?.Name.Text ?? "", f.Parameters),
                            _ => ("", []),
                        };
                        if (args.Length == 0 && DoorCalls.Contains(call) && !result.Contains((target, call))) result.Add((target, call));
                    }
                }
                if (e is EX_PushExecutionFlow push) queue.Enqueue((int)push.PushingAddress);
                if (e is EX_JumpIfNot branch) queue.Enqueue((int)branch.CodeOffset);
                else if (e is EX_Jump jump) { queue.Enqueue((int)jump.CodeOffset); break; }
                if (e is EX_Return or EX_PopExecutionFlow or EX_EndOfScript or EX_ComputedJump) break;
            }
        }
    }

    static string VarName(EX_VariableBase v) =>
        v.Variable.bNew ? v.Variable.New?.Path?.FirstOrDefault().Text ?? "" : v.Variable.Old?.ResolvedObject?.Name.Text ?? "";

    static IEnumerable<KismetExpression> Walk(IEnumerable<KismetExpression> list) {
        foreach (var e in list) {
            if (e == null) continue;
            yield return e;
            foreach (var x in Walk(Children(e))) yield return x;
        }
    }

    static IEnumerable<KismetExpression> Children(KismetExpression e) {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
        var values = e.GetType().GetFields(flags).Select(f => f.GetValue(e))
            .Concat(e.GetType().GetProperties(flags).Where(p => p.GetIndexParameters().Length == 0).Select(p => p.GetValue(e)));
        foreach (var v in values) {
            if (v is KismetExpression one) yield return one;
            else if (v is KismetExpression[] many) foreach (var x in many) yield return x;
        }
    }
}
