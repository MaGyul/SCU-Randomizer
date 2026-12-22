using System.Text.Json.Nodes;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Kismet;
using CUE4Parse.UE4.Objects.Core.Math;
using CUE4Parse.UE4.Objects.Engine;
using CUE4Parse.UE4.Objects.UObject;

namespace Scu.Assets;

/// <summary>
/// BP 겉모양 해석기. UserConstructionScript와 BeginPlay(이벤트 그래프)를 액터 변수와 스테이지 번호로 실행해서
/// 컴포넌트별 메시·재질·표시·상대 위치 변경을 모은다. 게임 로직 전체가 아니라 겉모양에 필요한 만큼만 흉내 낸다:
/// - 분기, 실행 흐름 스택, 지역·인스턴스 변수, 비교·논리 연산, IsValid, BP 내부 함수 호출
/// - 컴포넌트 호출: SetStaticMesh, SetMaterial, SetVisibility, SetHiddenInGame, K2_DestroyComponent, K2_SetRelativeLocation/Rotation
/// - 게임 인스턴스의 CurentStage는 stage 인자로 답한다
/// 모르는 값은 Unknown이고, Unknown 조건은 거짓으로 본다. 지연(Delay 등)을 만나면 그 흐름을 멈춘다.
/// </summary>
public sealed class BpEval {
    public sealed class Part {
        public string? Mesh;
        public Dictionary<int, string?> Materials = [];
        public bool? Visible, HiddenInGame;
        public bool Destroyed;
        public double[]? Loc, Rot;
        public bool Changed => Mesh != null || Materials.Count > 0 || Visible != null || HiddenInGame != null || Destroyed || Loc != null || Rot != null;
    }

    sealed class Unknown { public static readonly Unknown V = new(); public override string ToString() => "?"; }
    sealed record CompRef(string Name);
    sealed record GameInstanceRef;
    sealed record SelfRef;

    readonly List<UBlueprintGeneratedClass> chain;          // 자식부터
    readonly HashSet<string> componentNames;
    readonly Dictionary<string, object?> vars = new();
    readonly int stage;
    public readonly Dictionary<string, Part> Parts = [];
    public bool ActorDestroyed;
    public bool? ActorHidden;
    public readonly SortedSet<string> ReadVars = new(StringComparer.Ordinal);
    public bool ReadStage;

    /// <summary>구역 JSON의 source.stage → 게임 인스턴스 CurentStage 값 (library Advanced.cpp의 스테이지 번호)</summary>
    public static readonly Dictionary<string, int> StageNumbers = new() { ["cicada"] = 1, ["abyss"] = 4, ["soul"] = 6, ["sanctuary"] = 8, ["dlc"] = 18 };

    public object? DefaultOf(string name) => defaults.TryGetValue(name, out var v) ? v : null;
    readonly Dictionary<string, object?> defaults = new();
    public readonly List<string> Notes = [];
    int steps;
    public static bool Trace = Environment.GetEnvironmentVariable("SCU_BP_TRACE") == "1";

    public BpEval(List<UBlueprintGeneratedClass> chainChildFirst, IEnumerable<string> components, int stage) {
        chain = chainChildFirst;
        componentNames = [.. components];
        this.stage = stage;
        foreach (var c in chain) EnumValues.Register(c);
        foreach (var c in Enumerable.Reverse(chain)) LoadDefaults(c);
        foreach (var (k, v) in vars) defaults[k] = v;
    }

    void LoadDefaults(UBlueprintGeneratedClass c) {
        if (c.ClassDefaultObject.Load() is not UObject cdo) { Notes.Add($"{c.Name}: no CDO"); return; }
        foreach (var p in cdo.Properties) {
            var v = p.Tag?.GenericValue;
            vars[p.Name.Text] = v switch {
                bool or int or byte or float or double or string => v,
                FName n => EnumNumber(n.Text),
                _ => Unknown.V,
            };
        }
    }

    /// <summary>열거형 이름("E::NewEnumerator2")이면 값으로, 아니면 이름 그대로</summary>
    static object EnumNumber(string s) => EnumValues.TryGet(s, out var n) ? n : s;

    public void SetVar(string name, JsonNode? v) => vars[name] = v switch {
        null => null,
        JsonValue jv when jv.TryGetValue<bool>(out var b) => b,
        JsonValue jv when jv.TryGetValue<int>(out var i) => i,
        JsonValue jv when jv.TryGetValue<double>(out var d) => d,
        JsonValue jv when jv.TryGetValue<string>(out var s) => s,
        _ => Unknown.V,
    };

    UFunction? FindFunction(string name) {
        foreach (var c in chain) {
            var f = c.Owner?.GetExports().OfType<UFunction>().FirstOrDefault(x => x.Name == name && x.Outer?.Name == c.Name);
            if (f != null) return f;
        }
        return null;
    }

    public string DefaultsText => string.Join(", ", vars.Select(kv => $"{kv.Key}={kv.Value}"));

    public void Run() {
        if (FindFunction("UserConstructionScript") is { } ucs) Exec(ucs, 0, 0);
        if (FindFunction("ReceiveBeginPlay") is { } bp) Exec(bp, 0, 0);
    }

    Part P(string name) => Parts.TryGetValue(name, out var p) ? p : Parts[name] = new Part();

    // ---- 실행 ----

    sealed class Frame {
        public required UFunction Fn;
        public required KismetExpression[] Code;
        public required Dictionary<int, int> IndexOf;   // 바이트 오프셋 -> 문장 번호
        public Dictionary<string, object?> Locals = new();
    }

    readonly Dictionary<UFunction, Frame> persistent = [];   // 이벤트 그래프 지역 변수는 호출 사이에 남는다

    Frame FrameFor(UFunction fn, bool persist) {
        if (persist && persistent.TryGetValue(fn, out var f)) return f;
        var code = fn.ScriptBytecode ?? [];
        var idx = new Dictionary<int, int>();
        for (int i = 0; i < code.Length; i++) idx.TryAdd(code[i].StatementIndex, i);
        f = new Frame { Fn = fn, Code = code, IndexOf = idx };
        if (persist) persistent[fn] = f;
        return f;
    }

    void Exec(UFunction fn, int entryOffset, int depth) {
        if (depth > 16) { Notes.Add($"depth limit at {fn.Name}"); return; }
        var frame = FrameFor(fn, fn.Name.StartsWith("ExecuteUbergraph"));
        if (!frame.IndexOf.TryGetValue(entryOffset, out var pc)) { Notes.Add($"{fn.Name}: no statement at {entryOffset}"); return; }
        var flow = new Stack<int>();
        bool Goto(uint offset) {
            if (frame.IndexOf.TryGetValue((int)offset, out var t)) { pc = t; return true; }
            Notes.Add($"{fn.Name}: bad jump {offset}");
            return false;
        }
        bool Pop() {
            if (flow.Count == 0) return false;
            return Goto((uint)flow.Pop());
        }
        while (pc < frame.Code.Length) {
            if (++steps > 20000) { Notes.Add("step limit"); return; }
            var e = frame.Code[pc++];
            if (Trace) Console.WriteLine($"  {fn.Name}[{pc - 1}] @{e.StatementIndex} {e.Token}");
            switch (e) {
                case EX_JumpIfNot j:
                    if (!Truthy(Eval(j.BooleanExpression, frame, depth)) && !Goto(j.CodeOffset)) return;
                    break;
                case EX_Jump j:
                    if (!Goto(j.CodeOffset)) return;
                    break;
                case EX_ComputedJump cj:
                    if (Eval(cj.CodeOffsetExpression, frame, depth) is int off) { if (!Goto((uint)off)) return; }
                    else return;
                    break;
                case EX_PushExecutionFlow push:
                    flow.Push((int)push.PushingAddress);
                    break;
                case EX_PopExecutionFlow:
                    if (!Pop()) return;
                    break;
                case EX_PopExecutionFlowIfNot pin:
                    if (!Truthy(Eval(pin.BooleanExpression, frame, depth)) && !Pop()) return;
                    break;
                case EX_Return or EX_EndOfScript:
                    return;
                default:
                    if (Eval(e, frame, depth) is LatentStop) return;
                    break;
            }
        }
    }

    sealed class LatentStop { public static readonly LatentStop V = new(); }

    static bool Truthy(object? v) => v is true || v is int i && i != 0;

    static string VarName(FKismetPropertyPointer p) =>
        p.bNew ? p.New?.Path?.FirstOrDefault().Text ?? "" : p.Old?.ResolvedObject?.Name.Text ?? "";

    void Assign(KismetExpression target, object? value, Frame frame) {
        switch (target) {
            case EX_LocalVariable or EX_LocalOutVariable:
                frame.Locals[VarName(((EX_VariableBase)target).Variable)] = value;
                break;
            case EX_InstanceVariable iv:
                vars[VarName(iv.Variable)] = value;
                break;
        }
    }

    object? Eval(KismetExpression? e, Frame frame, int depth, object? context = null) {
        switch (e) {
            case null: return Unknown.V;
            case EX_True: return true;
            case EX_False: return false;
            case EX_IntConst c: return c.Value;
            case EX_ByteConst c: return (int)c.Value;
            case EX_IntConstByte c: return (int)c.Value;
            case EX_IntZero: return 0;
            case EX_IntOne: return 1;
            case EX_FloatConst c: return (double)c.Value;
            case EX_NameConst c: return c.Value.Text;
            case EX_StringConst c: return c.Value;
            case EX_NoObject: return null;
            case EX_Self: return new SelfRef();
            case EX_ObjectConst c: return ObjPath(c.Value);
            case EX_VectorConst c: return new[] { (double)c.Value.X, c.Value.Y, c.Value.Z };
            case EX_RotationConst c: return new[] { (double)c.Value.Pitch, c.Value.Yaw, c.Value.Roll };
            case EX_LocalVariable or EX_LocalOutVariable: {
                var n = VarName(((EX_VariableBase)e).Variable);
                return frame.Locals.TryGetValue(n, out var v) ? v : Unknown.V;
            }
            case EX_InstanceVariable iv: {
                var n = VarName(iv.Variable);
                if (context is GameInstanceRef) { if (n != "CurentStage") return Unknown.V; ReadStage = true; return stage; }
                if (context != null && context is not SelfRef) return Unknown.V;
                if (componentNames.Contains(n)) return new CompRef(n);
                // 정의되지 않은 변수(CDO에 없는 기본값)는 null: bool false, 숫자 0과 같게 본다. 객체·구조체처럼 모르는 값은 입력으로 치지 않는다
                if (!vars.TryGetValue(n, out var v)) { ReadVars.Add(n); return null; }
                if (v is not Unknown) ReadVars.Add(n);
                return v;
            }
            case EX_LetBase let: Assign(let.Variable, Eval(let.Assignment, frame, depth), frame); return null;
            case EX_Let let: Assign(let.Variable, Eval(let.Assignment, frame, depth), frame); return null;
            case EX_LetValueOnPersistentFrame lp: {
                var v = Eval(lp.AssignmentExpression, frame, depth);
                if (FindUbergraph() is { } ug) FrameFor(ug, true).Locals[VarName(lp.DestinationProperty)] = v;
                return null;
            }
            case EX_Context ctx: {
                var obj = Eval(ctx.ObjectExpression, frame, depth);
                return obj switch {
                    CompRef comp => CallOnComponent(comp.Name, ctx.ContextExpression, frame, depth),
                    GameInstanceRef or SelfRef => Eval(ctx.ContextExpression, frame, depth, obj),
                    string path when path.Contains("Default__") => Eval(ctx.ContextExpression, frame, depth),   // 라이브러리 CDO 호출 (GameplayStatics 등)
                    _ => Unknown.V,
                };
            }
            case EX_DynamicCast dc: return Eval(dc.Target, frame, depth);
            case EX_Cast cast: return Eval(cast.Target, frame, depth);
            case EX_InterfaceContext ic: return Eval(ic.InterfaceValue, frame, depth);
            case EX_SwitchValue sw: {
                var idx = Eval(sw.IndexTerm, frame, depth);
                foreach (var c in sw.Cases) if (Equals(Eval(c.CaseIndexValueTerm, frame, depth), idx)) return Eval(c.CaseTerm, frame, depth);
                return Eval(sw.DefaultTerm, frame, depth);
            }
            case EX_VirtualFunction vf: return CallSelf(vf.VirtualFunctionName.Text, vf.Parameters, frame, depth, context);
            case EX_FinalFunction ff: {
                var name = ff.StackNode?.ResolvedObject?.Name.Text ?? "";
                var owner = ff.StackNode?.ResolvedObject?.Outer?.Name.Text ?? "";
                if (e is EX_CallMath || owner is "KismetMathLibrary" or "KismetSystemLibrary" or "KismetStringLibrary" or "GameplayStatics" or "KismetArrayLibrary")
                    return CallLibrary(name, ff.Parameters, frame, depth);
                return CallSelf(name, ff.Parameters, frame, depth, context);
            }
            default: return Unknown.V;
        }
    }

    UFunction? FindUbergraph() => chain.Select(c => FindFunction("ExecuteUbergraph_" + c.Name.TrimEnd('C').TrimEnd('_'))).FirstOrDefault(f => f != null);

    static string ObjPath(FPackageIndex idx) {
        var names = new List<string>();
        for (var x = idx.ResolvedObject; x != null; x = x.Outer) names.Add(x.Name.Text);
        names.Reverse();
        return RoomExport.ToGame(names.Count == 1 ? names[0] : names[0] + "." + string.Join(":", names.Skip(1)));
    }

    object? CallSelf(string name, KismetExpression[] args, Frame frame, int depth, object? context) {
        if (context is GameInstanceRef) return Unknown.V;
        if (name.StartsWith("ExecuteUbergraph")) {
            if (args.Length > 0 && Eval(args[0], frame, depth) is int entry && FindFunction(name) is { } ug) Exec(ug, entry, depth + 1);
            return null;
        }
        if (name is "Delay" or "RetriggerableDelay" or "MoveComponentTo") return LatentStop.V;
        if (name == "K2_DestroyActor") { ActorDestroyed = true; return LatentStop.V; }
        if (name == "SetActorHiddenInGame") { if (args.Length > 0 && Eval(args[0], frame, depth) is bool h) ActorHidden = h; return null; }
        if (FindFunction(name) is { } fn) {
            foreach (var a in args) Eval(a, frame, depth);
            Exec(fn, 0, depth + 1);
            return Unknown.V;
        }
        foreach (var a in args) Eval(a, frame, depth);
        return Unknown.V;
    }

    object? CallLibrary(string name, KismetExpression[] args, Frame frame, int depth) {
        object? A(int i) => i < args.Length ? Eval(args[i], frame, depth) : Unknown.V;
        if (name == "GetGameInstance") return new GameInstanceRef();
        if (name is "Delay" or "RetriggerableDelay" or "MoveComponentTo") return LatentStop.V;
        if (name == "IsValid" || name == "IsValidClass") {
            var v = A(0);
            return v switch { null => false, CompRef c => !(Parts.TryGetValue(c.Name, out var p) && p.Destroyed), GameInstanceRef or SelfRef or string => true, _ => Unknown.V };
        }
        if (name == "Not_PreBool") return A(0) is bool b ? !b : Unknown.V;
        if (name is "BooleanAND" or "BooleanOR") {
            var a = A(0); var b2 = A(1);
            if (a is bool x && b2 is bool y) return name == "BooleanAND" ? x && y : x || y;
            if (name == "BooleanAND" && (a is false || b2 is false)) return false;
            if (name == "BooleanOR" && (a is true || b2 is true)) return true;
            return Unknown.V;
        }
        if (name.StartsWith("EqualEqual_") || name.StartsWith("NotEqual_")) {
            var a = Num(A(0)); var b2 = Num(A(1));
            if (a is Unknown || b2 is Unknown) return Unknown.V;
            var eq = Equals(a, b2);
            return name.StartsWith("EqualEqual_") ? eq : !eq;
        }
        if (name is "Less_IntInt" or "Greater_IntInt" or "LessEqual_IntInt" or "GreaterEqual_IntInt" or "Less_ByteByte" or "Greater_ByteByte") {
            if (Num(A(0)) is double a && Num(A(1)) is double b2)
                return name.StartsWith("Less_") ? a < b2 : name.StartsWith("Greater_") ? a > b2 : name.StartsWith("LessEqual") ? a <= b2 : a >= b2;
            return Unknown.V;
        }
        if (name.StartsWith("Conv_")) return A(0);
        foreach (var a in args) Eval(a, frame, depth);
        return Unknown.V;
    }

    static object Num(object? v) => v switch {
        int i => (double)i, double d => d, float f => (double)f, bool b => b ? 1.0 : 0.0, string s => s, null => 0.0, _ => Unknown.V,
    };

    object? CallOnComponent(string comp, KismetExpression call, Frame frame, int depth) {
        string? fn = call switch { EX_VirtualFunction v => v.VirtualFunctionName.Text, EX_FinalFunction f => f.StackNode?.ResolvedObject?.Name.Text, _ => null };
        var args = call switch { EX_VirtualFunction v => v.Parameters, EX_FinalFunction f => f.Parameters, _ => [] };
        object? A(int i) => i < args.Length ? Eval(args[i], frame, depth) : Unknown.V;
        switch (fn) {
            case "SetStaticMesh": if (A(0) is string m) P(comp).Mesh = m; return true;
            case "SetMaterial": if (A(0) is int slot) P(comp).Materials[slot] = A(1) as string; return null;
            case "SetVisibility": if (A(0) is bool vis) P(comp).Visible = vis; return null;
            case "SetHiddenInGame": if (A(0) is bool hid) P(comp).HiddenInGame = hid; return null;
            case "K2_DestroyComponent": P(comp).Destroyed = true; return null;
            case "K2_SetRelativeLocation": if (A(0) is double[] l) P(comp).Loc = l; return null;
            case "K2_SetRelativeRotation": if (A(0) is double[] r) P(comp).Rot = r; return null;
            case null: return Unknown.V;
            default:
                foreach (var a in args) Eval(a, frame, depth);
                return Unknown.V;
        }
    }

    /// <summary>컴포넌트별 변경. 액터 자체의 삭제·숨김은 "@actor" 키로</summary>
    public JsonObject PartsJson() {
        var o = new JsonObject();
        if (ActorDestroyed || ActorHidden != null) {
            var act = new JsonObject();
            if (ActorDestroyed) act["destroyed"] = true;
            if (ActorHidden != null) act["hidden"] = ActorHidden;
            o["@actor"] = act;
        }
        foreach (var (name, p) in Parts.OrderBy(kv => kv.Key, StringComparer.Ordinal)) {
            if (!p.Changed) continue;
            var j = new JsonObject();
            if (p.Destroyed) j["destroyed"] = true;
            if (p.Mesh != null) j["mesh"] = p.Mesh;
            if (p.Materials.Count > 0) {
                var arr = new JsonArray();
                for (int i = 0; i <= p.Materials.Keys.Max(); i++) arr.Add(p.Materials.TryGetValue(i, out var m) ? m : null);
                j["materials"] = arr;
            }
            if (p.Visible != null) j["visible"] = p.Visible;
            if (p.HiddenInGame != null) j["hiddenInGame"] = p.HiddenInGame;
            if (p.Loc != null) j["loc"] = new JsonArray(p.Loc.Select(x => (JsonNode)UeMath.Round2(x)).ToArray());
            if (p.Rot != null) j["rot"] = new JsonArray(p.Rot.Select(x => (JsonNode)UeMath.Round2(x)).ToArray());
            o[name] = j;
        }
        return o;
    }
}
