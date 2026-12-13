using System.Buffers.Binary;
using System.Text;

namespace ScoStudio.Core.Compiler;

public sealed record CompileResult(ScoFile? Script, IReadOnlyList<Diagnostic> Diagnostics)
{
    public bool Succeeded => Script is not null;
}

public enum NativeHashes
{
    /// <summary>Game version 1.2 (the Complete Edition).</summary>
    Current,
    /// <summary>Versions 1.0.x and 1.1.x.</summary>
    Legacy,
}

/// <summary>Compiles the C-like language described in the README into a GTA IV script.</summary>
public sealed class ScriptCompiler
{
    private enum Kind { Void, Int, Float, Bool, Text, Vec3, Label, Array, Pointer, Any }

    /// <param name="Item">What an array holds or a pointer points at.</param>
    /// <param name="Size">Array length, or a label's size in bytes.</param>
    private sealed record CType(Kind Kind, CType? Item = null, int Size = 0)
    {
        public static readonly CType Void = new(Kind.Void), Int = new(Kind.Int), Float = new(Kind.Float), Bool = new(Kind.Bool),
            Text = new(Kind.Text), Vec3 = new(Kind.Vec3), Any = new(Kind.Any);

        public int Words => Kind switch { Kind.Void => 0, Kind.Vec3 => 3, Kind.Label => Size / 4, Kind.Array => 1 + Size * Item!.Words, _ => 1 };

        public override string ToString() => Kind switch
        {
            Kind.Text => "char*", Kind.Label => $"char[{Size}]", Kind.Array => $"{Item}[{Size}]", Kind.Pointer => $"{Item}*",
            Kind.Any => "a native's result", _ => Kind.ToString().ToLowerInvariant(),
        };
    }

    private readonly record struct Typed(Expr Value, CType Type);
    private sealed record Symbol(CType Type, Place? Place, Expr? Constant);
    private sealed record Function(SFunction Syntax, CType Returns, List<CType> Parameters, CodeLabel Start)
    {
        public int ParameterWords => Parameters.Sum(p => p.Words);
    }
    private sealed class Error(Position at, string message) : Exception(message) { public Position At { get; } = at; }

    private readonly List<Diagnostic> _diagnostics = [];
    private readonly Assembler _asm = new();
    private readonly Dictionary<string, Symbol> _statics = [];
    private readonly Dictionary<string, Function> _functions = [];
    private readonly List<int> _staticData = [];
    private readonly List<Dictionary<string, Symbol>> _scopes = [];
    private readonly Stack<(CodeLabel Break, CodeLabel? Continue)> _jumps = new();
    private readonly NativeHashes _hashes;
    private Function _current = null!;
    private int _locals;

    private ScriptCompiler(NativeHashes hashes) => _hashes = hashes;

    public static CompileResult Compile(string name, string source, NativeHashes hashes = NativeHashes.Current)
    {
        SProgram program;
        try { program = new Parser(Lexer.Read(source)).Program(); }
        catch (SyntaxException e) { return new CompileResult(null, [new Diagnostic(e.At, e.Message)]); }
        return new ScriptCompiler(hashes).Run(name, program);
    }

    private CompileResult Run(string name, SProgram program)
    {
        var startup = new List<SVariable>();
        foreach (var v in program.Variables) Try(() => DeclareStatic(v, startup));
        foreach (var f in program.Functions) Try(() => DeclareFunction(f));

        if (!_functions.TryGetValue("main", out var main)) Report(new Position(1, 1), "The script needs a function called main: void main() { ... }");
        else
        {
            if (main.Parameters.Count > 0 || main.Returns.Kind != Kind.Void) Report(main.Syntax.At, "main must be written as: void main()");
            // The game starts a script at its first byte.
            CompileFunction(main, startup);
            foreach (var f in _functions.Values.Where(f => f != main)) CompileFunction(f, []);
        }

        var sorted = _diagnostics.OrderBy(d => d.At.Line).ThenBy(d => d.At.Column).ToList();
        if (sorted.Any(d => d.IsError)) return new CompileResult(null, sorted);
        return new CompileResult(new ScoFile
        {
            Name = name, WasEncrypted = false, Code = _asm.Finish(), Statics = [.. _staticData], Globals = [],
            Flags = 0, Signature = 0x7E204400, // what nearly every script in the game has
        }, sorted);
    }

    private void Report(Position at, string message, bool isError = true)
    {
        var d = new Diagnostic(at, message, isError);
        if (!_diagnostics.Contains(d)) _diagnostics.Add(d);
    }

    private void Try(Action work)
    {
        try { work(); }
        catch (Error e) { Report(e.At, e.Message); }
        catch (OverflowException) { Report(_current?.Syntax.At ?? new Position(1, 1), "This is too large for the game's script format (255 cases, arguments or returned words at most)."); }
    }

    // ---- Declarations ---------------------------------------------------------------------------------------------

    private static CType BaseType(STypeName t)
    {
        CType type = t.Name switch
        {
            "int" => CType.Int, "float" => CType.Float, "bool" => CType.Bool, "vec3" => CType.Vec3, "void" => CType.Void,
            _ => t.Stars > 0 ? CType.Text : throw new Error(t.At, "Use char* for text, or char name[16] for a text label."),
        };
        for (int i = t.Name == "char" ? 1 : 0; i < t.Stars; i++)
            type = type.Kind == Kind.Void ? CType.Any : new CType(Kind.Pointer, type);
        return type;
    }

    private CType VariableType(SVariable v)
    {
        if (v.Length is null)
        {
            if (v.Items is not null) throw new Error(v.At, "Only arrays can be given a list of values.");
            var single = BaseType(v.Type);
            return single.Kind == Kind.Void ? throw new Error(v.At, "A variable cannot be void.") : single;
        }
        int size = ConstantInt(v.Length, "The size in square brackets");
        if (v.Type is { Name: "char", Stars: 0 })
            return size is 16 or 32 or 64 ? new CType(Kind.Label, null, size) : throw new Error(v.Length.At, "A text label must be 16, 32 or 64 characters, like the ones in the game.");
        var item = BaseType(v.Type);
        if (item.Kind == Kind.Void) throw new Error(v.At, "An array cannot hold void.");
        if (size is < 1 or > 10000) throw new Error(v.Length.At, "An array needs between 1 and 10000 items.");
        if (v.Items?.Count > size) throw new Error(v.At, $"{v.Items.Count} values do not fit in an array of {size}.");
        if (v.Initial is not null) throw new Error(v.At, "Give an array its values in { }.");
        return new CType(Kind.Array, item, size);
    }

    private void CheckName(string name, Position at)
    {
        if (Signatures.Find(name) is not null || name is "HASH" or "GLOBAL") throw new Error(at, $"'{name}' is already the name of a built-in function.");
    }

    private Symbol Constant(SVariable v)
    {
        if (v.Initial is null || v.Length is not null) throw new Error(v.At, "A const needs one value.");
        var type = BaseType(v.Type);
        var value = Convert(Lower(v.Initial), type, v.Initial.At);
        return value is IntConst or FloatConst or StringConst ? new Symbol(type, null, value) : throw new Error(v.Initial.At, "The value of a const must be known in advance.");
    }

    private void DeclareStatic(SVariable v, List<SVariable> startup)
    {
        CheckName(v.Name, v.At);
        if (_statics.ContainsKey(v.Name)) throw new Error(v.At, $"'{v.Name}' already exists.");
        if (v.IsConst) { _statics[v.Name] = Constant(v); return; }

        var type = VariableType(v);
        int at = _staticData.Count;
        _statics[v.Name] = new Symbol(type, new Variable(VarKind.Static, at, -1), null);
        _staticData.AddRange(new int[type.Words]);
        if (type.Kind == Kind.Array) _staticData[at] = type.Size;

        if (v.Initial is SText text && type.Kind == Kind.Label)
        {
            FitsLabel(text, type);
            var bytes = new byte[type.Size];
            Encoding.Latin1.GetBytes(text.Value, bytes);
            for (int i = 0; i < type.Words; i++) _staticData[at + i] = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(i * 4));
        }
        else if (v.Initial is not null && type.Words == 1 && Fold(v.Initial) is { } typed && Convert(typed, type, v.Initial.At) is var c and (IntConst or FloatConst))
            _staticData[at] = Bits(c);
        // Everything else, such as text pointers, is filled in when the script starts.
        else if (v.Initial is not null || v.Items is not null) startup.Add(v);
    }

    private static int Bits(Expr constant) => constant is IntConst i ? i.Value : BitConverter.SingleToInt32Bits(((FloatConst)constant).Value);

    private void DeclareFunction(SFunction f)
    {
        CheckName(f.Name, f.At);
        if (f.Name == "vec3" || _functions.ContainsKey(f.Name) || _statics.ContainsKey(f.Name)) throw new Error(f.At, $"'{f.Name}' already exists.");
        var parameters = f.Parameters.Select(p => BaseType(p.Type)).ToList();
        for (int i = 0; i < parameters.Count; i++) if (parameters[i].Kind == Kind.Void) throw new Error(f.Parameters[i].At, "A parameter cannot be void.");
        _functions[f.Name] = new Function(f, BaseType(f.Returns), parameters, new CodeLabel());
    }

    private void CompileFunction(Function f, List<SVariable> startup)
    {
        _current = f;
        _locals = 0;
        _scopes.Clear();
        var scope = new Dictionary<string, Symbol>();
        _scopes.Add(scope);
        int slot = 0;
        for (int i = 0; i < f.Parameters.Count; i++)
        {
            var p = f.Syntax.Parameters[i];
            if (!scope.TryAdd(p.Name, new Symbol(f.Parameters[i], new Variable(VarKind.Param, slot, 0), null))) Report(p.At, $"Two parameters are called '{p.Name}'.");
            slot += f.Parameters[i].Words;
        }

        _asm.Mark(f.Start);
        int frame = 0;
        Try(() => frame = _asm.Enter(f.ParameterWords));
        foreach (var v in startup) Try(() => Initialise(v, _statics[v.Name]));
        Block(f.Syntax.Body);
        bool returns = Ends(f.Syntax.Body);
        if (f.Returns.Kind != Kind.Void && !returns) Report(f.Syntax.End, $"'{f.Syntax.Name}' can reach its end without returning a value.");
        if (!returns) _asm.Leave(f.ParameterWords, 0);
        // Two hidden words sit between the parameters and the locals.
        int size = f.ParameterWords + 2 + _locals;
        if (size > 400) Report(f.Syntax.At, "This function has too many local variables. Move arrays outside of it.");
        else _asm.SetFrame(frame, size);
    }

    /// <summary>True when the code after these statements can never run.</summary>
    private bool Ends(List<SStmt> body) => body.Any(s => s switch
    {
        SReturn => true,
        SBlock b => Ends(b.Body),
        SIf { Else: { } other } i => Ends([i.Then]) && Ends([other]),
        SWhile { TestAtEnd: false } w => IsAlways(w.Condition) && !Has(w.Body, x => x is SBreak),
        SFor { Condition: var c } r => (c is null || IsAlways(c)) && !Has(r.Body, x => x is SBreak),
        SSwitch w => w.Cases.Any(c => c.IsDefault) && Ends(w.Cases[^1].Body) && !w.Cases.Any(c => c.Body.Any(x => Has(x, y => y is SBreak))),
        _ => false,
    });

    private bool IsAlways(SExpr condition) { try { return Fold(condition) is { Value: IntConst { Value: not 0 } }; } catch (Error) { return false; } }

    private static IEnumerable<SStmt> Inner(SStmt s) => s switch
    {
        SBlock b => b.Body,
        SIf i => i.Else is null ? [i.Then] : [i.Then, i.Else],
        SWhile w => [w.Body],
        SFor f => new[] { f.Start, f.Step, f.Body }.OfType<SStmt>(),
        SSwitch w => w.Cases.SelectMany(c => c.Body),
        _ => [],
    };

    private static bool Has(SStmt s, Func<SStmt, bool> test) => test(s) || Inner(s).Any(i => Has(i, test));

    private static IEnumerable<SExpr> Expressions(SStmt s) => s switch
    {
        SEvaluate e => [e.Value], SAssign a => [a.Target, a.Value], SIf i => [i.Condition], SWhile w => [w.Condition],
        SFor { Condition: { } c } => [c], SSwitch w => [w.Value], SReturn { Value: { } v } => [v], SVariable { Initial: { } v } => [v], _ => [],
    };

    private static IEnumerable<string> Calls(SExpr e) => e switch
    {
        SCall c => c.Args.SelectMany(Calls).Prepend(c.Name), SUnary u => Calls(u.Value), SBinary b => Calls(b.Left).Concat(Calls(b.Right)),
        SMember m => Calls(m.Base), SIndex i => Calls(i.Base).Concat(Calls(i.Index)), _ => [],
    };

    private bool Waits(SStmt s, HashSet<string>? seen = null)
    {
        seen ??= [];
        return Has(s, x => Expressions(x).SelectMany(Calls).Any(n => n is "WAIT" or "TERMINATE_THIS_SCRIPT"
            || (_functions.TryGetValue(n, out var f) && seen.Add(n) && f.Syntax.Body.Any(b => Waits(b, seen)))));
    }

    private void WarnIfFrozen(SStmt loop, SExpr? condition, SStmt body)
    {
        if (Waits(loop)) return;
        bool endless = (condition is null || IsAlways(condition)) && !Has(body, x => x is SBreak or SReturn);
        bool polling = loop is SWhile && !Has(body, x => x is SAssign or SBreak or SReturn);
        if (endless || polling) Report(loop.At, "This loop never gives time back to the game, so the game will freeze. Put WAIT(0); inside it.", isError: false);
    }

    // ---- Statements -----------------------------------------------------------------------------------------------

    private void Block(List<SStmt> body)
    {
        _scopes.Add([]);
        foreach (var s in body) Try(() => Statement(s));
        _scopes.RemoveAt(_scopes.Count - 1);
    }

    private void Statement(SStmt s)
    {
        switch (s)
        {
            case SBlock b: Block(b.Body); break;
            case SVariable v: DeclareLocal(v); break;
            case SAssign a: Assignment(a); break;
            case SEvaluate { Value: SCall call }:
                var result = Call(call, wanted: false);
                Emit(result.Value);
                for (int i = 0; i < result.Value.Words; i++) _asm.Emit(Op.Drop);
                break;

            case SIf i:
            {
                CodeLabel otherwise = new(), end = new();
                Try(() => Emit(Condition(i.Condition)));
                _asm.Jump(Op.Jz, otherwise);
                Block([i.Then]);
                if (i.Else is not null) _asm.Jump(Op.J, end);
                _asm.Mark(otherwise);
                if (i.Else is not null) Block([i.Else]);
                _asm.Mark(end);
                break;
            }
            case SWhile w:
            {
                CodeLabel top = new(), test = new(), end = new();
                WarnIfFrozen(w, w.Condition, w.Body);
                _asm.Mark(top);
                if (!w.TestAtEnd) { _asm.Mark(test); Test(w.Condition, end); }
                _jumps.Push((end, test));
                Block([w.Body]);
                _jumps.Pop();
                if (w.TestAtEnd) { _asm.Mark(test); Test(w.Condition, end); }
                _asm.Jump(Op.J, top);
                _asm.Mark(end);
                break;
            }
            case SFor f:
            {
                CodeLabel top = new(), step = new(), end = new();
                WarnIfFrozen(f, f.Condition, f.Body);
                _scopes.Add([]);
                if (f.Start is not null) Try(() => Statement(f.Start));
                _asm.Mark(top);
                if (f.Condition is not null) Test(f.Condition, end);
                _jumps.Push((end, step));
                Block([f.Body]);
                _jumps.Pop();
                _asm.Mark(step);
                if (f.Step is not null) Try(() => Statement(f.Step));
                _asm.Jump(Op.J, top);
                _asm.Mark(end);
                _scopes.RemoveAt(_scopes.Count - 1);
                break;
            }
            case SSwitch w: SwitchStatement(w); break;
            case SBreak: _asm.Jump(Op.J, _jumps.TryPeek(out var b1) ? b1.Break : throw new Error(s.At, "break only works inside a loop or switch.")); break;
            case SContinue:
                _asm.Jump(Op.J, _jumps.Select(j => j.Continue).FirstOrDefault(c => c is not null) ?? throw new Error(s.At, "continue only works inside a loop."));
                break;

            case SReturn r:
                if (_current.Returns.Kind == Kind.Void)
                {
                    if (r.Value is not null) throw new Error(r.Value.At, $"'{_current.Syntax.Name}' is void, so it cannot return a value.");
                }
                else
                {
                    if (r.Value is null) throw new Error(r.At, $"This must return {_current.Returns}.");
                    Emit(LowerAs(r.Value, _current.Returns));
                }
                _asm.Leave(_current.ParameterWords, _current.Returns.Words);
                break;
        }
    }

    private void Test(SExpr condition, CodeLabel whenFalse)
    {
        if (IsAlways(condition)) return;
        Try(() => Emit(Condition(condition)));
        _asm.Jump(Op.Jz, whenFalse);
    }

    private void SwitchStatement(SSwitch s)
    {
        Emit(Scalar(Lower(s.Value), s.Value.At));
        var end = new CodeLabel();
        var seen = new HashSet<int>();
        var table = new List<(int, CodeLabel)>();
        var starts = s.Cases.Select(_ => new CodeLabel()).ToList();
        CodeLabel? fallback = null;
        for (int i = 0; i < s.Cases.Count; i++)
        {
            foreach (var v in s.Cases[i].Values)
            {
                int value = ConstantInt(v, "A case value");
                if (!seen.Add(value)) throw new Error(v.At, $"There are two cases for {value}.");
                table.Add((value, starts[i]));
            }
            if (!s.Cases[i].IsDefault) continue;
            fallback = fallback is null ? starts[i] : throw new Error(s.Cases[i].At, "A switch can only have one default.");
        }
        _asm.Switch(table);
        _asm.Jump(Op.J, fallback ?? end);
        _jumps.Push((end, null));
        for (int i = 0; i < s.Cases.Count; i++) { _asm.Mark(starts[i]); Block(s.Cases[i].Body); }
        _jumps.Pop();
        _asm.Mark(end);
    }

    private void DeclareLocal(SVariable v)
    {
        CheckName(v.Name, v.At);
        var scope = _scopes[^1];
        if (scope.ContainsKey(v.Name) || (_scopes.Count == 2 && _scopes[0].ContainsKey(v.Name))) throw new Error(v.At, $"'{v.Name}' already exists.");
        if (v.IsConst) { scope[v.Name] = Constant(v); return; }
        var type = VariableType(v);
        if (type is { Kind: Kind.Array, Words: > 65 }) throw new Error(v.At, "This array is too large for a function. Declare it at the top of the script.");
        // Work the value out before the name exists, so "int x = x;" is caught.
        var symbol = new Symbol(type, new Variable(VarKind.Local, _locals, 0), null);
        _locals += type.Words;
        try { Initialise(v, symbol); }
        finally { scope[v.Name] = symbol; }
    }

    /// <summary>Writes a variable's first value. Locals without one start at zero instead of whatever was in memory.</summary>
    private void Initialise(SVariable v, Symbol symbol)
    {
        var type = symbol.Type;
        var place = symbol.Place!;
        if (type.Kind == Kind.Array)
        {
            bool isLocal = place is Variable { Kind: VarKind.Local };
            if (isLocal) Store(place, new IntConst(type.Size));
            for (int i = 0; i < type.Size; i++)
            {
                if (i >= (v.Items?.Count ?? 0) && !isLocal) break;
                var item = new Element(place, new IntConst(i), type.Item!.Words);
                Store(item, i < v.Items?.Count ? LowerAs(v.Items[i], type.Item) : Zero(type.Item));
            }
        }
        else if (type.Kind == Kind.Label) SetLabel(place, type, v.Initial ?? new SText(v.At, ""));
        else Store(place, v.Initial is null ? Zero(type) : LowerAs(v.Initial, type));
    }

    private static Expr Zero(CType type) => type.Kind switch
    {
        Kind.Vec3 => new Pack([new FloatConst(0), new FloatConst(0), new FloatConst(0)]), Kind.Float => new FloatConst(0), _ => new IntConst(0),
    };

    private void Store(Place place, Expr value)
    {
        Emit(value);
        if (value.Words != 1) _asm.Int(value.Words);
        Address(place);
        _asm.Emit(value.Words == 1 ? Op.Store : Op.ArrayStore);
    }

    private static void FitsLabel(SText text, CType label)
    {
        if (text.Value.Length >= label.Size) throw new Error(text.At, $"This text has {text.Value.Length} characters, but the label holds {label.Size - 1}.");
    }

    private void SetLabel(Place place, CType type, SExpr value, bool append = false)
    {
        if (value is SText t) FitsLabel(t, type);
        var v = Lower(value);
        Op op = v.Type.Kind switch
        {
            Kind.Text or Kind.Label or Kind.Any => append ? Op.TextAppendString : Op.TextAssignString,
            Kind.Int or Kind.Bool => append ? Op.TextAppendInt : Op.TextAssignInt,
            _ => throw new Error(value.At, $"{v.Type} cannot be put into text. Convert it with (int) first."),
        };
        Emit(new TextOp(op, v.Value, new AddressOf(place), type.Size));
    }

    private void Assignment(SAssign a)
    {
        var (place, type) = LowerPlace(a.Target);
        if (type.Kind == Kind.Array) throw new Error(a.At, "Set the items of an array one at a time.");
        if (type.Kind == Kind.Label)
        {
            if (a.Op is not (null or "+")) throw new Error(a.At, $"Text does not support {a.Op}=.");
            SetLabel(place, type, a.Value, append: a.Op == "+");
            return;
        }
        if (a.Op is null) { Store(place, LowerAs(a.Value, type)); return; }
        if (Calls(a.Target).Any()) throw new Error(a.At, $"Store the call's result in a variable first: {a.Op}= would run it twice.");
        Store(place, Convert(Arithmetic(a.At, a.Op, new Typed(new Read(place, type.Words), type), Lower(a.Value)), type, a.Value.At));
    }

    // ---- Expressions ----------------------------------------------------------------------------------------------

    private int ConstantInt(SExpr e, string what) => Fold(e) is { Value: IntConst c } ? c.Value : throw new Error(e.At, $"{what} must be a whole number known in advance.");

    /// <summary>The value if it is known while compiling, otherwise null.</summary>
    private Typed? Fold(SExpr e)
    {
        if (Calls(e).Any(c => c != "HASH")) return null;
        if (e is SIndex or SMember or SUnary { Op: "&" or "*" }) return null;
        var t = Lower(e);
        return t.Value is IntConst or FloatConst ? t : null;
    }

    private Symbol? FindSymbol(string name)
    {
        for (int i = _scopes.Count - 1; i >= 0; i--) if (_scopes[i].TryGetValue(name, out var s)) return s;
        return _statics.GetValueOrDefault(name);
    }

    private Typed Lower(SExpr e)
    {
        switch (e)
        {
            case SInt i: return new Typed(new IntConst(i.Value), CType.Int);
            case SFloat f: return new Typed(new FloatConst(f.Value), CType.Float);
            case SBool b: return new Typed(new IntConst(b.Value ? 1 : 0), CType.Bool);
            case SText t: return new Typed(new StringConst(t.Value), CType.Text);
            case SCall c: return Call(c, wanted: true);
            case SName n when FindSymbol(n.Name) is { Constant: { } constant } s: return new Typed(constant, s.Type);
            case SMember { Name: "length", Base: var array }:
            {
                var (_, type) = LowerPlace(array);
                return type.Kind == Kind.Array ? new Typed(new IntConst(type.Size), CType.Int) : throw new Error(e.At, $"{type} has no length.");
            }
            case SName or SMember or SIndex or SUnary { Op: "*" }:
            {
                var (place, type) = LowerPlace(e);
                return type.Kind switch
                {
                    // A label used as a value is its address, as in C.
                    Kind.Label => new Typed(new AddressOf(place), type),
                    Kind.Array => throw new Error(e.At, "Choose one item of the array with [ ]."),
                    _ => new Typed(new Read(place, type.Words), type),
                };
            }
            case SUnary { Op: "&" } u:
            {
                var (place, type) = LowerPlace(u.Value);
                return new Typed(new AddressOf(place), new CType(Kind.Pointer, type));
            }
            case SUnary u: return LowerUnary(u);
            case SBinary { Op: "&&" or "||" } b:
            {
                Expr left = Truth(Lower(b.Left), b.Left.At), right = Truth(Lower(b.Right), b.Right.At);
                return new Typed(new ShortCircuit(b.Op == "&&" ? Op.IAnd : Op.IOr, left, right, 0), CType.Bool);
            }
            case SBinary b: return Arithmetic(b.At, b.Op, Lower(b.Left), Lower(b.Right));
            default: throw new NotSupportedException(e.GetType().Name);
        }
    }

    private Typed LowerUnary(SUnary u)
    {
        var v = Lower(u.Value);
        switch (u.Op)
        {
            case "!":
                return new Typed(v.Value is IntConst c ? new IntConst(c.Value == 0 ? 1 : 0) : new Unary(Op.INot, Scalar(v, u.At)), CType.Bool);
            case "-":
                return v switch
                {
                    { Value: IntConst i } => new Typed(new IntConst(unchecked(-i.Value)), CType.Int),
                    { Value: FloatConst f } => new Typed(new FloatConst(-f.Value), CType.Float),
                    { Type.Kind: Kind.Float } => new Typed(new Unary(Op.FNeg, v.Value), CType.Float),
                    { Type.Kind: Kind.Vec3 } => new Typed(new Unary(Op.VNeg, v.Value), CType.Vec3),
                    _ => new Typed(new Unary(Op.INeg, Scalar(v, u.At)), CType.Int),
                };
            case "(float)": return new Typed(Convert(v, CType.Float, u.At), CType.Float);
            default:
                if (v.Value is FloatConst k) return new Typed(new IntConst((int)k.Value), CType.Int);
                return new Typed(v.Type.Kind == Kind.Float ? new Unary(Op.F2I, v.Value) : Scalar(v, u.At), CType.Int);
        }
    }

    private Typed Arithmetic(Position at, string op, Typed a, Typed b)
    {
        foreach (var t in new[] { a, b })
            if (t.Type.Kind is Kind.Text or Kind.Label) throw new Error(at, op is "==" or "!=" ? "Compare text with COMPARE_STRING(a, b)." : $"Text does not support {op}. To join text, use a label: name += \"...\";");
        foreach (var t in new[] { a, b })
            if (t.Type.Kind is Kind.Void or Kind.Array or Kind.Pointer) throw new Error(at, $"{t.Type} does not support {op}.");

        if (a.Type.Kind == Kind.Vec3 || b.Type.Kind == Kind.Vec3)
        {
            Op vector = op switch { "+" => Op.VAdd, "-" => Op.VSub, "*" => Op.VMul, "/" => Op.VDiv, _ => throw new Error(at, $"vec3 does not support {op}.") };
            Expr Spread(Typed t) => t.Type.Kind == Kind.Vec3 ? t.Value : new Unary(Op.F2V, Convert(t, CType.Float, at));
            return new Typed(new Binary(vector, Spread(a), Spread(b)), CType.Vec3);
        }

        bool isFloat = a.Type.Kind == Kind.Float || b.Type.Kind == Kind.Float;
        Op code = (op, isFloat) switch
        {
            ("+", false) => Op.IAdd, ("-", false) => Op.ISub, ("*", false) => Op.IMul, ("/", false) => Op.IDiv, ("%", false) => Op.IMod,
            ("==", false) => Op.IEq, ("!=", false) => Op.INe, (">", false) => Op.IGt, (">=", false) => Op.IGe, ("<", false) => Op.ILt, ("<=", false) => Op.ILe,
            ("+", true) => Op.FAdd, ("-", true) => Op.FSub, ("*", true) => Op.FMul, ("/", true) => Op.FDiv, ("%", true) => Op.FMod,
            ("==", true) => Op.FEq, ("!=", true) => Op.FNe, (">", true) => Op.FGt, (">=", true) => Op.FGe, ("<", true) => Op.FLt, ("<=", true) => Op.FLe,
            ("&", false) => Op.IAnd, ("|", false) => Op.IOr, ("^", false) => Op.IXor,
            _ => throw new Error(at, $"float does not support {op}."),
        };
        bool compares = op is "==" or "!=" or "<" or "<=" or ">" or ">=";
        var type = compares ? CType.Bool : isFloat ? CType.Float : CType.Int;
        Expr left = isFloat ? Convert(a, CType.Float, at) : a.Value, right = isFloat ? Convert(b, CType.Float, at) : b.Value;
        return new Typed(FoldBinary(at, code, left, right) ?? new Binary(code, left, right), type);
    }

    private static Expr? FoldBinary(Position at, Op op, Expr a, Expr b)
    {
        if (op is Op.IDiv or Op.IMod && b is IntConst { Value: 0 }) throw new Error(at, "This divides by zero.");
        if (a is IntConst x && b is IntConst y)
            return op switch
            {
                Op.IAdd => new IntConst(unchecked(x.Value + y.Value)), Op.ISub => new IntConst(unchecked(x.Value - y.Value)), Op.IMul => new IntConst(unchecked(x.Value * y.Value)),
                Op.IDiv when y.Value != -1 => new IntConst(x.Value / y.Value), Op.IOr => new IntConst(x.Value | y.Value), _ => null,
            };
        if (a is FloatConst f && b is FloatConst g)
            return op switch
            {
                Op.FAdd => new FloatConst(f.Value + g.Value), Op.FSub => new FloatConst(f.Value - g.Value),
                Op.FMul => new FloatConst(f.Value * g.Value), Op.FDiv when g.Value != 0 => new FloatConst(f.Value / g.Value), _ => null,
            };
        return null;
    }

    private static Expr Scalar(Typed t, Position at) => t.Type.Kind is Kind.Int or Kind.Bool or Kind.Any
        ? t.Value : throw new Error(at, t.Type.Kind == Kind.Float ? "Expected a whole number or true/false, but this is a float. Compare it with something, or convert it with (int)." : $"Expected a whole number or true/false, but this is {t.Type}.");

    private Expr Condition(SExpr e) => Scalar(Lower(e), e.At);

    /// <summary>Exactly 0 or 1, which the game's bitwise AND and OR need.</summary>
    private static Expr Truth(Typed t, Position at) => t.Type.Kind == Kind.Bool ? t.Value : new Binary(Op.INe, Scalar(t, at), new IntConst(0));

    private Expr LowerAs(SExpr e, CType type) => Convert(Lower(e), type, e.At);

    private static Expr Convert(Typed from, CType to, Position at)
    {
        Kind a = from.Type.Kind, b = to.Kind;
        if (a == Kind.Void) throw new Error(at, "This returns nothing, so it has no value to use.");
        if (from.Value.Words == to.Words)
        {
            if (a == b && (a != Kind.Pointer || from.Type.Item == to.Item)) return from.Value;
            if (a == Kind.Any || b == Kind.Any) return from.Value;
            if (a is Kind.Int or Kind.Bool && b is Kind.Int or Kind.Bool) return from.Value;
            if (a is Kind.Int or Kind.Bool && b == Kind.Float) return from.Value is IntConst c ? new FloatConst(c.Value) : new Unary(Op.I2F, from.Value);
            if (a == Kind.Float && b is Kind.Int or Kind.Bool) throw new Error(at, "This is a float, but a whole number is needed. Convert it with (int).");
            if (b == Kind.Pointer && from.Value is IntConst { Value: 0 }) return from.Value; // NULL
            if (b == Kind.Text && from.Value is IntConst { Value: 0 }) return from.Value;
            if (a == Kind.Pointer && from.Type.Item!.Kind == Kind.Label && b == Kind.Text) return from.Value;
        }
        if (a == Kind.Label && b == Kind.Text) return from.Value;
        throw new Error(at, $"Expected {to}, but this is {from.Type}.");
    }

    private (Place Place, CType Type) LowerPlace(SExpr e)
    {
        switch (e)
        {
            case SName n:
                var symbol = FindSymbol(n.Name) ?? throw new Error(n.At, Unknown("variable", n.Name, _scopes.SelectMany(s => s.Keys).Concat(_statics.Keys)));
                return symbol.Place is null ? throw new Error(n.At, $"'{n.Name}' is a const and cannot be changed.") : (symbol.Place, symbol.Type);

            case SIndex { Base: SName { Name: "GLOBAL" } } g:
                var slot = Scalar(Lower(g.Index), g.Index.At);
                return (slot is IntConst k ? new Variable(VarKind.Global, k.Value, -1) : new IndexedSlot(VarKind.Global, slot), CType.Any);

            case SIndex i:
            {
                var (array, type) = LowerPlace(i.Base);
                if (type.Kind != Kind.Array) throw new Error(i.At, $"{type} is not an array.");
                var index = Scalar(Lower(i.Index), i.Index.At);
                if (index is IntConst c && (c.Value < 0 || c.Value >= type.Size)) throw new Error(i.Index.At, $"The array has items 0 to {type.Size - 1}.");
                return (new Element(array, index, type.Item!.Words), type.Item);
            }
            case SMember m:
            {
                var (whole, type) = LowerPlace(m.Base);
                int word = type.Kind == Kind.Vec3 ? "xyz".IndexOf(m.Name, StringComparison.Ordinal) : throw new Error(m.At, $"{type} has no .{m.Name}.");
                if (word < 0 || m.Name.Length != 1) throw new Error(m.At, $"vec3 has .x, .y and .z, but not .{m.Name}.");
                return (word == 0 ? whole : new Field(whole, word), CType.Float);
            }
            case SUnary { Op: "*" } u:
            {
                var pointer = Lower(u.Value);
                return pointer.Type.Kind == Kind.Pointer ? (new Deref(pointer.Value), pointer.Type.Item!) : throw new Error(u.At, $"{pointer.Type} is not a pointer.");
            }
            default: throw new Error(e.At, "This is a value, not a variable. Store it in a variable first.");
        }
    }

    private Typed Call(SCall call, bool wanted)
    {
        if (call.Name == "vec3")
        {
            if (call.Args.Count != 3) throw new Error(call.At, "vec3 needs three values: vec3(x, y, z).");
            return new Typed(new Pack(call.Args.Select(a => LowerAs(a, CType.Float)).ToList()), CType.Vec3);
        }
        if (call.Name == "HASH")
            return call.Args is [SText text] ? new Typed(new IntConst((int)Signatures.HashName(text.Value)), CType.Int) : throw new Error(call.At, "HASH needs one text in quotes, such as HASH(\"infernus\").");

        if (_functions.TryGetValue(call.Name, out var f))
        {
            if (call.Args.Count != f.Parameters.Count) throw new Error(call.At, $"'{call.Name}' takes {Count(f.Parameters.Count, "value")}, but got {call.Args.Count}.");
            var args = call.Args.Select((a, i) => LowerAs(a, f.Parameters[i])).ToList();
            return new Typed(new NamedCall(f.Start, args, f.Returns.Words), f.Returns);
        }
        if (Signatures.Find(call.Name) is { } native) return Native(call, native, wanted);
        throw new Error(call.At, Unknown("function", call.Name, _functions.Keys.Concat(Signatures.All.Select(s => s.Name))));
    }

    private Typed Native(SCall call, NativeSignature native, bool wanted)
    {
        var args = call.Args.Select(a => (Syntax: a, Value: a is SName n && FindSymbol(n.Name) is { Type.Kind: Kind.Array } ? throw new Error(a.At, "Choose one item of the array with [ ], or use & for its address.") : Lower(a))).ToList();
        uint hash = _hashes == NativeHashes.Current ? native.Hash : Signatures.HashName(native.Name);
        if (native.Parameters is null)
        {
            Report(call.At, $"No game script uses {native.Name}, so its values cannot be checked. The game will crash if they are wrong.", isError: false);
            int returned = wanted ? 1 : 0;
            return new Typed(new NativeCall(hash, args.Select(a => a.Value.Value).ToList(), returned, 0), wanted ? CType.Any : CType.Void);
        }

        int words = args.Sum(a => a.Value.Value.Words);
        if (words != native.Parameters.Length) throw new Error(call.At, $"{native.Name} takes {Count(native.Parameters.Length, "value")}, but got {words}. Use: {native}");
        var values = new List<Expr>();
        int slot = 0;
        foreach (var (syntax, v) in args)
        {
            if (v.Type.Kind == Kind.Void) throw new Error(syntax.At, "This returns nothing, so it has no value to use.");
            char expected = native.Parameters[slot];
            slot += v.Value.Words;
            if (v.Type.Kind == Kind.Vec3) { values.Add(v.Value); continue; }
            bool isAddress = v.Type.Kind is Kind.Pointer or Kind.Label or Kind.Text;
            values.Add(expected switch
            {
                'f' => Convert(v, CType.Float, syntax.At),
                'i' when v.Type.Kind == Kind.Float => throw new Error(syntax.At, $"{native.Name} needs a whole number here. Convert it with (int). Use: {native}"),
                'i' when isAddress => throw new Error(syntax.At, $"{native.Name} needs a number here, but this is {v.Type}. Use: {native}"),
                's' or 'p' when !isAddress && v.Type.Kind != Kind.Any && v.Value is not IntConst { Value: 0 } =>
                    throw new Error(syntax.At, $"{native.Name} needs {(expected == 's' ? "text" : "the address of a variable, written with &,")} here. Use: {native}"),
                _ => v.Value,
            });
        }
        var type = native.Returns switch { 0 => CType.Void, 1 => native.ReturnsFloat ? CType.Float : CType.Any, 3 => CType.Vec3, _ => throw new Error(call.At, $"{native.Name} returns {native.Returns} words, which is not supported.") };
        return new Typed(new NativeCall(hash, values, native.Returns, 0), type);
    }

    private static string Count(int n, string what) => n == 1 ? $"1 {what}" : $"{n} {what}s";

    private static string Unknown(string what, string name, IEnumerable<string> known)
    {
        var best = known.Select(k => (Name: k, Distance: Distance(name.ToLowerInvariant(), k.ToLowerInvariant()))).OrderBy(k => k.Distance).FirstOrDefault();
        return $"There is no {what} called '{name}'." + (best.Name is not null && best.Distance <= Math.Max(name.Length > 3 ? 2 : 1, name.Length / 4) ? $" Did you mean {best.Name}?" : "");
    }

    private static int Distance(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > 8) return 99;
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (int i = 1; i <= a.Length; i++)
        {
            int diagonal = row[0];
            row[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int above = row[j];
                row[j] = Math.Min(Math.Min(row[j], row[j - 1]) + 1, diagonal + (a[i - 1] == b[j - 1] ? 0 : 1));
                diagonal = above;
            }
        }
        return row[^1];
    }

    // ---- Writing code ---------------------------------------------------------------------------------------------

    /// <summary>A call to a function whose position is not known yet.</summary>
    private sealed record NamedCall(CodeLabel Target, List<Expr> Args, int Returns) : Expr { public override int Words => Returns; }

    private void Emit(Expr e)
    {
        switch (e)
        {
            case IntConst c: _asm.Int(c.Value); break;
            case FloatConst f: _asm.Float(f.Value); break;
            case StringConst s: _asm.Text(s.Value); break;
            case AddressOf a: Address(a.Target); break;
            case Read r:
                if (r.Count != 1) _asm.Int(r.Count);
                Address(r.Source);
                _asm.Emit(r.Count == 1 ? Op.Load : Op.ArrayLoad);
                break;
            case Unary u: Emit(u.Value); _asm.Emit(u.Op); break;
            case Binary b: Emit(b.Left); Emit(b.Right); _asm.Emit(b.Op); break;
            case ShortCircuit s:
                var end = new CodeLabel();
                Emit(s.Left);
                _asm.Emit(Op.Dup);
                if (s.Op == Op.IOr) _asm.Emit(Op.INot);
                _asm.Jump(Op.Jz, end);
                Emit(s.Right);
                _asm.Emit(s.Op);
                _asm.Mark(end);
                break;
            case Pack p: foreach (var i in p.Items) Emit(i); break;
            case NativeCall n: foreach (var a in n.Args) Emit(a); _asm.Native(n.Hash, n.Args.Sum(a => a.Words), n.Returns); break;
            case NamedCall c: foreach (var a in c.Args) Emit(a); _asm.Jump(Op.Call, c.Target); break;
            case TextOp t: Emit(t.Source); Emit(t.Destination); _asm.Text(t.Op, t.Size); break;
            default: throw new NotSupportedException(e.GetType().Name);
        }
    }

    private void Address(Place p)
    {
        switch (p)
        {
            case Variable { Kind: VarKind.Param } v: _asm.Frame(v.Index); break;
            case Variable { Kind: VarKind.Local } v: _asm.Frame(_current.ParameterWords + 2 + v.Index); break;
            case Variable v: _asm.Int(v.Index); _asm.Emit(v.Kind == VarKind.Static ? Op.Static : Op.Global); break;
            case IndexedSlot s: Emit(s.Index); _asm.Emit(s.Kind == VarKind.Static ? Op.Static : Op.Global); break;
            case Field f: Address(f.Base); _asm.Int(f.Word * 4); _asm.Emit(Op.IAdd); break;
            case Element el: Emit(el.Index); _asm.Int(el.Size); Address(el.Base); _asm.Emit(Op.Array); break;
            case Deref d: Emit(d.Pointer); break;
        }
    }
}
