namespace ScoStudio.Core;

public enum VarKind { Param, Local, Static, Global }

// ---- Expressions -------------------------------------------------------------------------------------------------
// The script VM works in 32-bit words. "Words" below is how many stack slots an expression fills.

public abstract record Expr { public virtual int Words => 1; }

public sealed record IntConst(int Value) : Expr;
public sealed record FloatConst(float Value) : Expr;
public sealed record StringConst(string Value) : Expr;
public sealed record NullPointer : Expr;
public sealed record AddressOf(Place Target) : Expr;
public sealed record Read(Place Source, int Count) : Expr { public override int Words => Count; }
public sealed record Unary(Op Op, Expr Value) : Expr { public override int Words => Op is Op.VNeg or Op.F2V ? 3 : 1; }
public sealed record Binary(Op Op, Expr Left, Expr Right) : Expr { public override int Words => Op is >= Op.VAdd and <= Op.VDiv ? 3 : 1; }
/// <summary>An AND/OR that skips its right side when the left decides. Our compiler writes these; the game's scripts never do.</summary>
public sealed record ShortCircuit(Op Op, Expr Left, Expr Right, int Offset) : Expr;
public sealed record NativeCall(uint Hash, IReadOnlyList<Expr> Args, int Returns, int Offset) : Expr { public override int Words => Returns; }
public sealed record ScriptCall(int Target, IReadOnlyList<Expr> Args, int Returns, int Offset) : Expr { public override int Words => Returns; }
public sealed record TextOp(Op Op, Expr Source, Expr Destination, int Size) : Expr { public override int Words => 0; }
public sealed record ProtectOp(Expr Pointer, Expr Count, Expr Flags) : Expr { public override int Words => 0; }
/// <summary>Several separate words gathered into one value, such as three floats making a vector.</summary>
public sealed record Pack(IReadOnlyList<Expr> Items) : Expr { public override int Words => Items.Sum(i => i.Words); }
/// <summary>One word of a multi-word value.</summary>
public sealed record Part(Expr Whole, int Index) : Expr;
public sealed record Temp(int Id, int Count) : Expr { public override int Words => Count; }

// ---- Places (things that have an address) ---------------------------------------------------------------------------

public abstract record Place;
/// <param name="Function">Code offset of the owning function, or -1 for statics and globals.</param>
public sealed record Variable(VarKind Kind, int Index, int Function) : Place;
public sealed record Field(Place Base, int Word) : Place;
public sealed record Element(Place Base, Expr Index, int Size) : Place;
public sealed record Deref(Expr Pointer) : Place;
/// <summary>A static or global whose slot number is computed at run time.</summary>
public sealed record IndexedSlot(VarKind Kind, Expr Index) : Place;

// ---- Statements --------------------------------------------------------------------------------------------------

public abstract record Stmt;
public sealed record Assign(Place Target, Expr Value, int Offset) : Stmt;
public sealed record TempAssign(Temp Target, Expr Value) : Stmt;
public sealed record Evaluate(Expr Value) : Stmt;
public sealed record Return(Expr? Value, int Offset) : Stmt;
/// <summary>The jump a condition came from, and whether the condition was turned around when written out.</summary>
public readonly record struct Branch(int Offset, bool Inverted);
public sealed record If(Expr Condition, Branch Branch, List<Stmt> Then, List<Stmt> Else) : Stmt;
/// <param name="Condition">Null for an endless loop.</param>
public sealed record Loop(Expr? Condition, Branch Branch, bool TestAtEnd, List<Stmt> Body) : Stmt;
public sealed record SwitchCase(List<int> Values, bool IsDefault, List<Stmt> Body);
public sealed record Switch(Expr Value, int Offset, List<SwitchCase> Cases) : Stmt;
public sealed record Break : Stmt;
public sealed record Continue : Stmt;
public sealed record Goto(int Offset) : Stmt;
public sealed record Label(int Offset) : Stmt;
public sealed record Raw(string Text) : Stmt;
public sealed record Note(string Text) : Stmt;

public sealed class ScriptFunction
{
    public required int Offset { get; init; }
    public required int Args { get; init; }
    public required int Frame { get; init; }
    public int Returns { get; set; }
    /// <summary>This function's own code, with functions that were compiled inside it taken out.</summary>
    public List<Instruction> Code { get; } = [];
    /// <summary>Code offset to position in <see cref="Code"/>.</summary>
    public Dictionary<int, int> Position { get; } = [];
    public List<Stmt> Body { get; set; } = [];
    public string Name => Offset == 0 ? "main" : $"sub_{Offset:X}";
}

public static class Ast
{
    public static IEnumerable<Expr> Children(Expr e) => e switch
    {
        AddressOf a => Children(a.Target),
        Read r => Children(r.Source),
        Unary u => [u.Value],
        Binary b => [b.Left, b.Right],
        ShortCircuit s => [s.Left, s.Right],
        NativeCall n => n.Args,
        ScriptCall c => c.Args,
        TextOp t => [t.Source, t.Destination],
        ProtectOp p => [p.Pointer, p.Count, p.Flags],
        Pack p => p.Items,
        Part p => [p.Whole],
        _ => [],
    };

    public static IEnumerable<Expr> Children(Place p) => p switch
    {
        Field f => Children(f.Base),
        Element el => Children(el.Base).Prepend(el.Index),
        Deref d => [d.Pointer],
        IndexedSlot s => [s.Index],
        _ => [],
    };

    public static IEnumerable<Expr> Walk(Expr e) => Children(e).SelectMany(Walk).Prepend(e);

    /// <summary>The expressions held directly by one statement, not by the statements nested in it.</summary>
    public static IEnumerable<Expr> Expressions(Stmt s) => s switch
    {
        Assign a => Children(a.Target).Append(a.Value),
        TempAssign t => [t.Value],
        Evaluate e => [e.Value],
        Return { Value: { } v } => [v],
        If i => [i.Condition],
        Loop { Condition: { } c } => [c],
        Switch w => [w.Value],
        _ => [],
    };

    public static IEnumerable<Stmt> Walk(IEnumerable<Stmt> body)
    {
        foreach (var s in body)
        {
            yield return s;
            IEnumerable<Stmt> inner = s switch
            {
                If i => i.Then.Concat(i.Else),
                Loop l => l.Body,
                Switch w => w.Cases.SelectMany(c => c.Body),
                _ => [],
            };
            foreach (var n in Walk(inner)) yield return n;
        }
    }
}
