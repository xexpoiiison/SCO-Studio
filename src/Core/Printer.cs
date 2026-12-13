using System.Globalization;
using System.Text;

namespace ScoStudio.Core;

internal sealed class Printer(ScoFile sco, IReadOnlyList<ScriptFunction> functions, TypeTable types, IReadOnlyList<string> problems)
{
    private readonly StringBuilder _out = new();
    private int _indent;

    public string Print()
    {
        Line($"// {sco.Name}.sco - decompiled by SCO Studio");
        Line($"// {functions.Count} functions, {sco.Code.Length} bytes of code, {sco.Statics.Length} statics, {sco.Globals.Length} globals, flags {sco.Flags}");
        Line("// Names starting with p_, l_, s_ and g_ are parameters, locals, statics and globals. The originals are not in the file.");
        bool shortCircuits = functions.SelectMany(f => Ast.Walk(f.Body)).SelectMany(Ast.Expressions).SelectMany(Ast.Walk).Any(e => e is ShortCircuit);
        Line(shortCircuits ? "// Types are inferred." : "// The game always evaluates both sides of && and ||. Types are inferred.");
        foreach (var p in problems) Line($"// WARNING {p}");
        Line();
        PrintStatics();
        foreach (var f in functions) PrintFunction(f);
        return _out.ToString();
    }

    // ---- Declarations ---------------------------------------------------------------------------------------------

    private void PrintStatics()
    {
        var used = types.Words.Keys.Where(v => v.Kind == VarKind.Static).OrderBy(v => v.Index).ToList();
        foreach (var v in used)
        {
            string note = "";
            if (v.Index >= 0 && v.Index < sco.Statics.Length)
            {
                int initial = sco.Statics[v.Index];
                if (types.Arrays.Contains(v)) { if (initial > 0) types.ArrayLength[v] = initial; }
                else if (types.Of(v) < ValueType.Vector && initial != 0)
                    note = " = " + (types.Of(v) == ValueType.Float ? Float(BitConverter.Int32BitsToSingle(initial)) : Int(initial));
            }
            Line(Declare(v) + note + ";");
        }
        if (used.Count > 0) Line();
    }

    private string Declare(Variable v)
    {
        if (types.Arrays.Contains(v))
        {
            int size = types.ElementSize.GetValueOrDefault(v, 1);
            string length = types.ArrayLength.TryGetValue(v, out int n) ? n.ToString(CultureInfo.InvariantCulture) : "";
            return $"{(size == 1 ? "int" : Block(size))} {Name(v)}[{length}]";
        }
        if (types.Of(v) == ValueType.Text) return $"char {Name(v)}[{types.Words[v] * 4}]";
        return $"{TypeName(types.Of(v), types.Words.GetValueOrDefault(v, 1))} {Name(v)}";
    }

    private static string TypeName(ValueType t, int words) => t switch
    {
        ValueType.Vector or ValueType.Struct => Block(words),
        ValueType.Float => "float",
        ValueType.Bool => "bool",
        ValueType.String => "char*",
        ValueType.Pointer => "void*",
        _ => "int",
    };

    private static string Block(int words) => words == 3 ? "vec3" : $"struct{words}";

    private void PrintFunction(ScriptFunction f)
    {
        var parameters = new List<string>();
        for (int slot = 0; slot < f.Args;)
        {
            var p = new Variable(VarKind.Param, slot, f.Offset);
            parameters.Add(Declare(p));
            slot += types.Arrays.Contains(p) ? 1 : types.Words.GetValueOrDefault(p, 1);
        }
        string returns = f.Returns switch { 0 => "void", 1 => TypeName(types.Returns.GetValueOrDefault(f.Offset), 1), _ => Block(f.Returns) };
        Line($"{returns} {f.Name}({string.Join(", ", parameters)})");
        Line("{");
        _indent++;
        var locals = types.Words.Keys.Where(v => v.Kind == VarKind.Local && v.Function == f.Offset).OrderBy(v => v.Index).ToList();
        foreach (var v in locals) Line(Declare(v) + ";");
        if (locals.Count > 0 && f.Body.Count > 0) Line();
        Statements(f.Body);
        _indent--;
        Line("}");
        Line();
    }

    // ---- Statements -----------------------------------------------------------------------------------------------

    private void Statements(List<Stmt> body) { foreach (var s in body) Statement(s); }

    private void Braced(List<Stmt> body)
    {
        Line("{");
        _indent++;
        Statements(body);
        _indent--;
        Line("}");
    }

    private void Statement(Stmt s)
    {
        switch (s)
        {
            case Assign a: Line(Assignment(a)); break;
            case TempAssign t: Line($"{(t.Target.Count == 1 ? "auto" : Block(t.Target.Count))} {Text(t.Target)} = {Text(t.Value)};"); break;
            case Evaluate e: Line(Text(e.Value) + ";"); break;
            case Return r: Line(r.Value is null ? "return;" : $"return {Text(r.Value)};"); break;
            case Break: Line("break;"); break;
            case Continue: Line("continue;"); break;
            case Goto g: Line($"goto loc_{g.Offset:X};"); break;
            case Label l: _out.Append(' ', Math.Max(0, _indent - 1) * 4).AppendLine($"loc_{l.Offset:X}:;"); break;
            case Raw r: Line(r.Text); break;
            case Note n: Line("// " + n.Text); break;
            case If i: PrintIf(i); break;
            case Loop { TestAtEnd: true } l: Line("do"); Braced(l.Body); Line($"while ({Text(l.Condition!)});"); break;
            case Loop l: Line($"while ({(l.Condition is null ? "true" : Text(l.Condition))})"); Braced(l.Body); break;
            case Switch w: PrintSwitch(w); break;
        }
    }

    private void PrintIf(If i)
    {
        string keyword = "if";
        while (true)
        {
            if (i.Then.Count == 0 && i.Else.Count > 0) i = new If(FunctionBuilder.NotTest(i.Condition), i.Branch, i.Else, []);
            Line($"{keyword} ({Text(i.Condition)})");
            Braced(i.Then);
            if (i.Else is not [If next]) break;
            i = next;
            keyword = "else if";
        }
        if (i.Else.Count == 0) return;
        Line("else");
        Braced(i.Else);
    }

    private void PrintSwitch(Switch w)
    {
        Line($"switch ({Text(w.Value)})");
        Line("{");
        _indent++;
        foreach (var c in w.Cases)
        {
            foreach (int v in c.Values) Line($"case {Int(v)}:");
            if (c.IsDefault) Line("default:");
            _indent++;
            Statements(c.Body);
            _indent--;
        }
        _indent--;
        Line("}");
    }

    private string Assignment(Assign a)
    {
        string target = Text(a.Target);
        if (a is { Target: Variable { } whole, Value.Words: 1 } && types.Of(whole) == ValueType.Vector) target += ".x";
        // The first word of an array holds its length.
        if (a.Target is Variable v && types.Arrays.Contains(v) && a.Value.Words == 1) return $"{target}.length = {Text(a.Value)};";
        if (a.Value is Binary { Left: Read { Count: 1 } old, Right: var by, Op: var op }
            && op is (>= Op.IAdd and <= Op.IDiv) or (>= Op.FAdd and <= Op.FDiv)
            && Text(old) == target
            && !Ast.Children(a.Target).SelectMany(Ast.Walk).Any(e => e is NativeCall or ScriptCall))
        {
            if (by is IntConst { Value: 1 } && op == Op.IAdd) return $"{Operand(a.Target)}++;";
            if (by is IntConst { Value: 1 } && op == Op.ISub) return $"{Operand(a.Target)}--;";
            return $"{target} {Symbol(op)}= {Text(by)};";
        }
        return $"{target} = {Text(a.Value)};";
    }

    private string Operand(Place p) => p is Deref ? $"({Text(p)})" : Text(p);

    // ---- Expressions ----------------------------------------------------------------------------------------------

    private string Text(Expr e) => e switch
    {
        IntConst c => Int(c.Value),
        FloatConst f => Float(f.Value),
        StringConst s => Quote(s.Value),
        NullPointer => "&NULL",
        AddressOf { Target: Deref d } => Text(d.Pointer),
        AddressOf a => "&" + Text(a.Target),
        Read { Source: Deref { Pointer: NullPointer }, Count: 1 } => "NULL",
        // The first word of a vector, not the whole of it.
        Read { Count: 1, Source: Variable v } when types.Of(v) == ValueType.Vector => Name(v) + ".x",
        Read { Count: 1 } r => Text(r.Source),
        // The declared type already says how big it is when the whole variable is copied.
        Read { Source: Variable v } r when types.Words.GetValueOrDefault(v) == r.Count && !types.Arrays.Contains(v) => Name(v),
        Read r => $"({Block(r.Count)}){Text(r.Source)}",
        Unary { Op: Op.INot } u => "!" + Tight(u.Value),
        Unary { Op: Op.I2F } u => "(float)" + Tight(u.Value),
        Unary { Op: Op.F2I } u => "(int)" + Tight(u.Value),
        Unary { Op: Op.F2V } u => $"vec3({Text(u.Value)})",
        Unary u => "-" + Tight(u.Value),
        Binary b => $"{Side(b.Left, Rank(b))} {Symbol(b)} {Side(b.Right, Rank(b) + 1)}",
        ShortCircuit s => $"{Side(s.Left, LogicRank(s))} {LogicSymbol(s)} {Side(s.Right, LogicRank(s) + 1)}",
        NativeCall n => $"{Natives.Name(n.Hash)}({Arguments(n.Args)})",
        ScriptCall c => $"{(c.Target == 0 ? "main" : $"sub_{c.Target:X}")}({Arguments(c.Args)})",
        TextOp t => $"{TextOpName(t.Op)}({Text(t.Destination)}, {Text(t.Source)}, {t.Size})",
        ProtectOp p => $"REF_XPROTECT({Text(p.Pointer)}, {Text(p.Count)}, {Text(p.Flags)})",
        Pack p => $"{Block(p.Words)}({Arguments(p.Items)})",
        Part p => $"{Tight(p.Whole)}.{Word(p.Index, p.Whole.Words)}",
        Temp t => $"t_{t.Id}",
        _ => throw new NotSupportedException(e.GetType().Name),
    };

    private static string TextOpName(Op op) => op switch
    {
        Op.TextAssignString => "STR_COPY",
        Op.TextAssignInt => "STR_FROM_INT",
        Op.TextAppendString => "STR_APPEND",
        Op.TextAppendInt => "STR_APPEND_INT",
        _ => "STR_COPY_LABEL",
    };

    private string Arguments(IEnumerable<Expr> args) => string.Join(", ", args.Select(Text));

    private string Text(Place p) => p switch
    {
        Variable v => Name(v),
        Field { Base: Deref d } f => $"{Tight(d.Pointer)}->f_{f.Word}",
        Field f => $"{Text(f.Base)}.{(f.Base is Variable v && types.Of(v) == ValueType.Vector ? Word(f.Word, 3) : $"f_{f.Word}")}",
        Element e => $"{(e.Base is Deref ? $"({Text(e.Base)})" : Text(e.Base))}[{Text(e.Index)}{(e.Size == 1 ? "" : $" /*{e.Size}*/")}]",
        Deref d => "*" + Tight(d.Pointer),
        IndexedSlot s => $"{(s.Kind == VarKind.Static ? "STATIC" : "GLOBAL")}[{Text(s.Index)}]",
        _ => throw new NotSupportedException(p.GetType().Name),
    };

    private static string Word(int index, int words) => words == 3 && index < 3 ? "xyz"[index].ToString() : $"f_{index}";

    private static string Name(Variable v) => v.Kind switch
    {
        VarKind.Param => $"p_{v.Index}", VarKind.Local => $"l_{v.Index}", VarKind.Static => $"s_{v.Index}", _ => $"g_{v.Index}",
    };

    /// <summary>An operand of an operator that binds tighter than any two-sided one.</summary>
    private string Tight(Expr e)
    {
        string text = Text(e);
        return e is Binary or ShortCircuit || text[0] is '*' or '&' or '-' or '(' ? $"({text})" : text;
    }

    private string Side(Expr e, int rank) => (e is Binary b && Rank(b) < rank) || (e is ShortCircuit s && LogicRank(s) < rank) ? $"({Text(e)})" : Text(e);

    /// <summary>The game has one AND and one OR. They read as logical when a side is plainly true/false.</summary>
    private bool IsTruth(Expr e) => e switch
    {
        Unary { Op: Op.INot } => true,
        Binary { Op: (>= Op.IEq and <= Op.ILe) or (>= Op.FEq and <= Op.FLe) } => true,
        Binary { Op: Op.IAnd or Op.IOr } b => IsTruth(b.Left) || IsTruth(b.Right),
        NativeCall n => Natives.Name(n.Hash).Split('_')[0] is "IS" or "HAS" or "DOES" or "CAN" or "LOCATE" or "ARE" or "HAVE",
        Read { Count: 1, Source: Variable v } => types.Of(v) == ValueType.Bool,
        ScriptCall c => types.Returns.GetValueOrDefault(c.Target) == ValueType.Bool,
        _ => false,
    };

    private string Symbol(Binary b) => b.Op is Op.IAnd or Op.IOr && IsTruth(b) ? (b.Op == Op.IAnd ? "&&" : "||") : Symbol(b.Op);

    private static string Symbol(Op op) => op switch
    {
        Op.IAdd or Op.FAdd or Op.VAdd => "+",
        Op.ISub or Op.FSub or Op.VSub => "-",
        Op.IMul or Op.FMul or Op.VMul => "*",
        Op.IDiv or Op.FDiv or Op.VDiv => "/",
        Op.IMod or Op.FMod => "%",
        Op.IEq or Op.FEq => "==",
        Op.INe or Op.FNe => "!=",
        Op.IGt or Op.FGt => ">",
        Op.IGe or Op.FGe => ">=",
        Op.ILt or Op.FLt => "<",
        Op.ILe or Op.FLe => "<=",
        Op.IAnd => "&",
        Op.IOr => "|",
        Op.IXor => "^",
        _ => throw new NotSupportedException(op.ToString()),
    };

    private static string LogicSymbol(ShortCircuit s) => s.Op == Op.IAnd ? "&&" : "||";
    private static int LogicRank(ShortCircuit s) => s.Op == Op.IAnd ? 3 : 2;

    private int Rank(Binary b) => Symbol(b) switch
    {
        "*" or "/" or "%" => 10, "+" or "-" => 9, "<" or "<=" or ">" or ">=" => 8, "==" or "!=" => 7,
        "&" => 6, "^" => 5, "|" => 4, "&&" => 3, _ => 2,
    };

    private static string Int(int v) => v is > 0xFFFFFF or < -0xFFFFFF ? $"0x{v:X8}" : v.ToString(CultureInfo.InvariantCulture);

    private static string Float(float v)
    {
        string s = v.ToString("R", CultureInfo.InvariantCulture);
        return (s.Contains('.') || s.Contains('E') || !float.IsFinite(v) ? s : s + ".0") + "f";
    }

    private static string Quote(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (char c in s)
            sb.Append(c switch { '"' => "\\\"", '\\' => "\\\\", '\n' => "\\n", '\r' => "\\r", '\t' => "\\t", < ' ' => $"\\x{(int)c:x2}", _ => c.ToString() });
        return sb.Append('"').ToString();
    }

    private void Line(string text = "")
    {
        if (text.Length > 0) _out.Append(' ', _indent * 4).Append(text);
        _out.AppendLine();
    }
}
