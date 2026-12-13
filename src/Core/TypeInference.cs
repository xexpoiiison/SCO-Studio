namespace ScoStudio.Core;

/// <summary>Ordered so that a later value is stronger evidence than an earlier one.</summary>
public enum ValueType { Unknown, Int, Bool, Float, String, Pointer, Vector, Struct, Text }

public sealed class TypeTable
{
    public Dictionary<Variable, ValueType> Variables { get; } = [];
    public Dictionary<int, ValueType> Returns { get; } = [];
    /// <summary>How many words of each variable the code is seen to use.</summary>
    public Dictionary<Variable, int> Words { get; } = [];
    public HashSet<Variable> Arrays { get; } = [];
    public Dictionary<Variable, int> ElementSize { get; } = [];
    public Dictionary<Variable, int> ArrayLength { get; } = [];

    public ValueType Of(Variable v) => Variables.GetValueOrDefault(v);
}

/// <summary>
/// Compiled scripts carry no types, so they are guessed from use: float maths, string literals, dereferences, and values
/// copied between variables. A variable with no evidence prints as int.
/// </summary>
internal sealed class TypeInference
{
    private readonly TypeTable _table = new();
    private bool _changed;

    public static TypeTable Run(IReadOnlyList<ScriptFunction> functions, IReadOnlyDictionary<int, ScriptFunction> byOffset)
    {
        var inference = new TypeInference();
        inference.Infer(functions, byOffset);
        return inference._table;
    }

    private void Infer(IReadOnlyList<ScriptFunction> functions, IReadOnlyDictionary<int, ScriptFunction> byOffset)
    {
        var bodies = functions.Select(f => (Function: f, Body: Ast.Walk(f.Body).ToList())).ToList();
        var assigns = bodies.SelectMany(b => b.Body).OfType<Assign>().ToList();
        var expressions = bodies.SelectMany(b => b.Body).SelectMany(Ast.Expressions).SelectMany(Ast.Walk).ToList();

        var labels = new HashSet<Variable>();
        foreach (var e in expressions)
        {
            if (e is Read r) Shape(r.Source, r.Count);
            else if (e is AddressOf a) Shape(a.Target, 1);
            else if (e is TextOp { Destination: AddressOf { Target: var label } } t)
            {
                Shape(label, t.Size / 4);
                if (label is Variable text) labels.Add(text);
            }
        }
        foreach (var a in assigns) Shape(a.Target, a.Value.Words);
        foreach (var a in assigns)
            if (a is { Target: Variable v, Value: IntConst length } && _table.Arrays.Contains(v)) _table.ArrayLength.TryAdd(v, length.Value);

        _changed = true;
        for (int pass = 0; pass < 12 && _changed; pass++)
        {
            _changed = false;
            foreach (var e in expressions) FromUse(e, byOffset);
            foreach (var (function, body) in bodies)
                foreach (var s in body) FromStatement(s, function);
        }

        foreach (var (v, words) in _table.Words)
        {
            if (labels.Contains(v)) _table.Variables[v] = ValueType.Text;
            else if (words == 3) _table.Variables[v] = ValueType.Vector;
            else if (words > 1) _table.Variables[v] = ValueType.Struct;
        }
    }

    private void FromUse(Expr e, IReadOnlyDictionary<int, ScriptFunction> byOffset)
    {
        switch (e)
        {
            case Read r: RaisePointer(r.Source); break;
            case AddressOf a: RaisePointer(a.Target); break;
            case Binary { Op: (>= Op.FAdd and <= Op.FMod) or (>= Op.FEq and <= Op.FLe) } b:
                Raise(b.Left, ValueType.Float);
                Raise(b.Right, ValueType.Float);
                break;
            case Unary { Op: Op.FNeg or Op.F2I or Op.F2V } u: Raise(u.Value, ValueType.Float); break;
            case ScriptCall c when byOffset.ContainsKey(c.Target):
                int slot = 0;
                foreach (var arg in c.Args)
                {
                    if (arg.Words == 1)
                    {
                        var p = new Variable(VarKind.Param, slot, c.Target);
                        Raise(p, Of(arg));
                        Raise(arg, _table.Of(p));
                    }
                    slot += arg.Words;
                }
                break;
        }
    }

    private void FromStatement(Stmt s, ScriptFunction function)
    {
        if (s is Assign a)
        {
            RaisePointer(a.Target);
            if (a.Target is Variable v && a.Value.Words == 1)
            {
                Raise(v, Of(a.Value));
                Raise(a.Value, _table.Of(v));
            }
        }
        else if (s is Return { Value: { Words: 1 } result } && Of(result) is var t && t > _table.Returns.GetValueOrDefault(function.Offset))
        {
            _table.Returns[function.Offset] = t;
            _changed = true;
        }
    }

    private void Raise(Expr e, ValueType t) { if (e is Read { Count: 1, Source: Variable v }) Raise(v, t); }

    private void Raise(Variable v, ValueType t)
    {
        if (t <= _table.Of(v)) return;
        _table.Variables[v] = t;
        _changed = true;
    }

    private void RaisePointer(Place p)
    {
        switch (p)
        {
            case Field f: RaisePointer(f.Base); break;
            case Element e: RaisePointer(e.Base); break;
            case Deref d: Raise(d.Pointer, ValueType.Pointer); break;
        }
    }

    private ValueType Of(Expr e) => e switch
    {
        // 0 and 1 are used for every type, so they say little.
        IntConst { Value: 0 or 1 } => ValueType.Unknown,
        IntConst => ValueType.Int,
        FloatConst => ValueType.Float,
        StringConst => ValueType.String,
        AddressOf => ValueType.Pointer,
        Read { Count: 1, Source: Variable v } => _table.Of(v),
        ShortCircuit => ValueType.Bool,
        Unary { Op: Op.INot } => ValueType.Bool,
        Unary { Op: Op.I2F or Op.FNeg } => ValueType.Float,
        Unary { Op: Op.F2I or Op.INeg } => ValueType.Int,
        Binary { Op: >= Op.FAdd and <= Op.FMod } => ValueType.Float,
        Binary { Op: (>= Op.IEq and <= Op.ILe) or (>= Op.FEq and <= Op.FLe) } => ValueType.Bool,
        Binary { Op: Op.IAnd or Op.IOr } b when Of(b.Left) == ValueType.Bool || Of(b.Right) == ValueType.Bool => ValueType.Bool,
        Binary { Op: >= Op.IAdd and <= Op.IMod } => ValueType.Int,
        ScriptCall { Returns: 1 } c => _table.Returns.GetValueOrDefault(c.Target),
        _ => ValueType.Unknown,
    };

    /// <summary>Records how many words of a variable one access proves it has.</summary>
    private void Shape(Place place, int words)
    {
        switch (place)
        {
            case Variable v: _table.Words[v] = Math.Max(_table.Words.GetValueOrDefault(v, 1), words); break;
            case Field f: Shape(f.Base, f.Word + words); break;
            case Element { Base: Variable array } e:
                _table.Arrays.Add(array);
                _table.ElementSize.TryAdd(array, e.Size);
                _table.Words.TryAdd(array, 1);
                break;
            case Element e: Shape(e.Base, 1); break;
        }
    }
}
