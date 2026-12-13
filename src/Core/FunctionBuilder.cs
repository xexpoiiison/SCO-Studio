namespace ScoStudio.Core;

/// <summary>Turns one function's bytecode into statements by running it on a symbolic stack.</summary>
/// <remarks>
/// Rockstar's compiler leaves the stack empty between statements and never short-circuits AND/OR, so code can be read
/// front to back. Jumps that do not match a known shape become gotos, which keeps the output faithful.
/// </remarks>
internal sealed class FunctionBuilder(ScriptFunction fn, IReadOnlyDictionary<int, ScriptFunction> functions)
{
    private sealed record Scope(bool IsLoop, int Break, int Continue);

    private readonly List<Expr> _stack = [];      // one entry per word
    private readonly Stack<Scope> _scopes = new();
    private readonly HashSet<int> _activeLoops = [];
    private readonly HashSet<int> _targets = [];   // every position something jumps to
    private readonly Dictionary<int, int> _loopEnd = [];  // loop start -> position of its last backward jump
    private int _temps;

    public List<string> Problems { get; } = [];

    public void Build()
    {
        for (int i = 0; i < fn.Code.Count; i++)
        {
            foreach (var c in fn.Code[i].Cases ?? []) _targets.Add(At(c.Target));
            if (fn.Code[i].Op is not (Op.J or Op.Jz or Op.Jnz)) continue;
            int t = At(fn.Code[i].A);
            _targets.Add(t);
            if (t <= i) _loopEnd[t] = i;
        }

        var body = Block(0, fn.Code.Count);
        if (body is [.., Return { Value: null } last] && last.Offset == fn.Code[^1].Offset) body.RemoveAt(body.Count - 1);

        // Keep only the labels that something still jumps to.
        var wanted = Ast.Walk(body).OfType<Goto>().Select(g => g.Offset).ToHashSet();
        var present = Ast.Walk(body).OfType<Label>().Select(l => l.Offset).ToHashSet();
        foreach (int missing in wanted.Except(present)) Problems.Add($"no place for label loc_{missing:X}");
        Strip(body, wanted);
        fn.Body = body;
    }

    private static void Strip(List<Stmt> body, HashSet<int> wanted)
    {
        body.RemoveAll(s => s is Label l && !wanted.Contains(l.Offset));
        for (int i = 0; i < body.Count; i++)
        {
            switch (body[i])
            {
                case If f: Strip(f.Then, wanted); Strip(f.Else, wanted); break;
                case Switch w: foreach (var c in w.Cases) Strip(c.Body, wanted); break;
                case Loop l:
                    Strip(l.Body, wanted);
                    // "if (!c) break;" at the top of an endless loop is a while loop.
                    if (l is { Condition: null, Body: [If { Then: [Break], Else.Count: 0 } exit, ..] })
                    {
                        l.Body.RemoveAt(0);
                        body[i] = new Loop(NotTest(exit.Condition), exit.Branch with { Inverted = !exit.Branch.Inverted }, false, l.Body);
                    }
                    break;
            }
        }
    }

    private int At(int offset) => fn.Position.TryGetValue(offset, out int i)
        ? i : throw new InvalidDataException($"{fn.Name}: jump to 0x{offset:X}, which is not an instruction in this function.");

    /// <summary>
    /// Where control really ends up from a position. The compiler points jumps at the final target instead of at another
    /// jump, so two different positions often mean the same thing.
    /// </summary>
    private int Settle(int position)
    {
        for (int hops = 0; hops < 64 && position < fn.Code.Count && fn.Code[position].Op == Op.J; hops++)
            position = At(fn.Code[position].A);
        return position;
    }

    private bool Same(int a, int b) => a == b || Settle(a) == Settle(b);

    /// <summary>Moves a target outside the block to the block's end when both lead to the same place.</summary>
    private int Clamp(int target, int after, int end) => (target <= after || target > end) && Same(target, end) ? end : target;

    private bool IsDeadJump(int at) => at > 0 && fn.Code[at - 1].Op is Op.J or Op.Leave && !_targets.Contains(at);

    // ---- Control flow --------------------------------------------------------------------------------------------

    private List<Stmt> Block(int start, int end)
    {
        var output = new List<Stmt>();
        int i = start;
        while (i < end)
        {
            var ins = fn.Code[i];
            if (_stack.Count == 0) output.Add(new Label(ins.Offset));

            if (_loopEnd.TryGetValue(i, out int last) && last < end && _activeLoops.Add(i))
            {
                FlushStack(output, "loop start");
                output.Add(ReadLoop(i, last));
                i = last + 1;
                continue;
            }

            switch (ins.Op)
            {
                case Op.J:
                    FlushStack(output, "jump");
                    bool falls = At(ins.A) == i + 1 || (i + 1 == end && Same(At(ins.A), end));
                    if (!falls && !IsDeadJump(i)) output.Add(Jump(ins.A));
                    i++;
                    break;

                case Op.Jz or Op.Jnz:
                {
                    var condition = Pop();
                    bool inverted = ins.Op == Op.Jnz;
                    condition = inverted ? NotTest(condition) : Plain(condition);
                    FlushStack(output, "branch");
                    int target = Clamp(At(ins.A), i, end);
                    if (target <= i || target > end)
                    {
                        output.Add(new If(NotTest(condition), new Branch(ins.Offset, !inverted), [Jump(ins.A)], []));
                        i++;
                        break;
                    }

                    // "if" whose body ends by jumping over an "else".
                    int bodyEnd = target, elseEnd = target;
                    if (target - 1 > i && fn.Code[target - 1] is { Op: Op.J } skip)
                    {
                        int over = Clamp(At(skip.A), target - 1, end);
                        if (over >= target && over <= end) { bodyEnd = target - 1; elseEnd = over; }
                    }
                    var then = Block(i + 1, bodyEnd);
                    if (bodyEnd != target) then.Add(new Label(fn.Code[bodyEnd].Offset));
                    var otherwise = elseEnd > target ? Block(target, elseEnd) : [];
                    output.Add(new If(condition, new Branch(ins.Offset, inverted), then, otherwise));
                    i = elseEnd;
                    break;
                }

                case Op.Dup when ReadShortCircuit(i, output, end) is var after and > 0:
                    i = after;
                    break;

                case Op.Switch:
                    i = ReadSwitch(output, i, end);
                    break;

                case Op.Leave:
                {
                    var value = ins.B == 0 ? null : Gather(PopWords(ins.B));
                    FlushStack(output, "return");
                    output.Add(new Return(value, ins.Offset));
                    i++;
                    break;
                }

                default:
                    Step(ins, output);
                    i++;
                    break;
            }
        }
        FlushStack(output, "end of block");
        return output;
    }

    /// <summary>Reads "a; dup; [not;] jz end; b; and/or; end:". Returns the position after it, or 0 if this is something else.</summary>
    private int ReadShortCircuit(int at, List<Stmt> output, int end)
    {
        int jump = at + 1;
        bool isOr = jump < end && fn.Code[jump].Op == Op.INot;
        if (isOr) jump++;
        if (jump >= end || fn.Code[jump].Op != Op.Jz) return 0;
        int target = At(fn.Code[jump].A);
        if (target <= jump + 1 || target > end || fn.Code[target - 1].Op != (isOr ? Op.IOr : Op.IAnd)) return 0;

        int height = _stack.Count;
        for (int i = jump + 1; i < target - 1;)
        {
            if (fn.Code[i].Op == Op.Dup && ReadShortCircuit(i, output, target - 1) is var after and > 0) { i = after; continue; }
            Step(fn.Code[i++], output);
        }
        if (_stack.Count != height + 1) throw new InvalidDataException($"{fn.Name}: unexpected code in an && or || at 0x{fn.Code[at].Offset:X}.");
        var right = Pop();
        Push(new ShortCircuit(isOr ? Op.IOr : Op.IAnd, Pop(), right, fn.Code[jump].Offset));
        return target;
    }

    private Stmt Jump(int offset)
    {
        int target = At(offset);
        if (_scopes.TryPeek(out var inner) && inner.Break >= 0 && Same(inner.Break, target)) return new Break();
        if (_scopes.FirstOrDefault(s => s.IsLoop) is { Continue: >= 0 } loop && Same(loop.Continue, target)) return new Continue();
        if (target == fn.Code.Count) throw new InvalidDataException($"{fn.Name}: the code runs past the end of the function.");
        return new Goto(fn.Code[target].Offset);
    }

    private Stmt ReadLoop(int start, int last)
    {
        bool testAtEnd = fn.Code[last].Op != Op.J;
        // In a test-at-end loop "continue" would run the test, which is not what a jump to the start does.
        _scopes.Push(new Scope(true, last + 1, testAtEnd ? -1 : start));
        List<Stmt> body;
        Expr? condition = null;
        if (testAtEnd)
        {
            // The condition is evaluated by the code just before the jump, so read it together with the body.
            _pendingTest = last;
            body = BlockWithTest(start, last, out condition);
            if (fn.Code[last].Op == Op.Jz) condition = NotTest(condition);
        }
        else
        {
            body = Block(start, last);
            body.Add(new Label(fn.Code[last].Offset));
        }
        _scopes.Pop();
        _activeLoops.Remove(start);
        return new Loop(condition, new Branch(fn.Code[last].Offset, fn.Code[last].Op == Op.Jz), testAtEnd, body);
    }

    private int _pendingTest = -1;

    private List<Stmt> BlockWithTest(int start, int last, out Expr condition)
    {
        var body = Block(start, last);
        _pendingTest = -1;
        if (_testValue is null) { Problems.Add("loop test not found"); condition = new IntConst(1); }
        else condition = _testValue;
        _testValue = null;
        return body;
    }

    private Expr? _testValue;

    private int ReadSwitch(List<Stmt> output, int at, int end)
    {
        var ins = fn.Code[at];
        var value = Pop();
        FlushStack(output, "switch");

        int first = at + 1, fallback = first, fallbackOffset = -1;
        if (first < end && fn.Code[first].Op == Op.J) { fallbackOffset = fn.Code[first].A; fallback = At(fallbackOffset); first++; }

        var targets = ins.Cases!.GroupBy(c => Clamp(At(c.Target), at, end)).ToDictionary(g => g.Key, g => g.Select(c => c.Value).ToList());
        if (targets.Count == 0) targets[fallback] = [];
        int lowest = targets.Keys.Min(), highest = targets.Keys.Max();
        if (lowest < first || highest > end)
        {
            // Case bodies live elsewhere: spell the dispatch out with gotos.
            _scopes.Push(new Scope(false, -1, -1));
            var cases = ins.Cases!.GroupBy(c => c.Target).Select(g => new SwitchCase(g.Select(c => c.Value).ToList(), false, [Jump(g.Key)])).ToList();
            if (fallbackOffset >= 0) cases.Add(new SwitchCase([], true, [Jump(fallbackOffset)]));
            _scopes.Pop();
            output.Add(new Switch(value, ins.Offset, cases));
            return first;
        }

        // Every finished case jumps to the end of the switch. That jump sits right before the next case.
        fallback = Clamp(fallback, at, end);
        bool fallbackInside = fallback >= first && fallback <= end;
        if (!fallbackInside)
        {
            // The end of the switch is itself a jump, and the default was pointed straight at where that leads.
            for (int p = highest + 1; p < end && !fallbackInside; p++)
                if (fn.Code[p].Op == Op.J && fn.Code[p - 1].Op is Op.J or Op.Leave && Same(p, fallback)) { fallback = p; fallbackInside = true; }
        }
        var starts = (fallbackInside ? targets.Keys.Append(fallback) : targets.Keys).Distinct().Order().ToList();
        int finish = starts[^1];
        foreach (int s in starts.Skip(1))
            if (fn.Code[s - 1] is { Op: Op.J } j && Clamp(At(j.A), s - 1, end) is var t && t > finish && t <= end) finish = t;
        if (!fallbackInside && finish == highest) finish = end;
        bool hasDefault = fallbackInside && fallback != finish;

        _scopes.Push(new Scope(false, finish, -1));
        var result = new List<SwitchCase>();
        // Rockstar left a few statements between "switch" and the first "case", which can never run.
        if (starts[0] > first) starts.Insert(0, first);
        for (int k = 0; k < starts.Count; k++)
        {
            int from = starts[k], to = k + 1 < starts.Count ? starts[k + 1] : finish;
            if (from == finish) continue;
            var body = Block(from, to);
            if (!targets.ContainsKey(from) && from != fallback) body.Insert(0, new Note("Unreachable in the original script: it comes before the first case."));
            if (to == finish && body is not [.., Break or Goto or Return or Continue]) body.Add(new Break());
            result.Add(new SwitchCase(targets.GetValueOrDefault(from) ?? [], hasDefault && from == fallback, body));
        }
        if (!fallbackInside) result.Add(new SwitchCase([], true, [Jump(fallbackOffset)]));
        _scopes.Pop();
        if (targets.TryGetValue(finish, out var empty)) result.Add(new SwitchCase(empty, false, [new Break()]));
        output.Add(new Switch(value, ins.Offset, result));
        return finish;
    }

    // ---- Symbolic stack --------------------------------------------------------------------------------------------

    private Expr Pop()
    {
        if (_stack.Count == 0) throw new InvalidDataException($"{fn.Name}: the script takes a value from an empty stack.");
        var e = _stack[^1];
        _stack.RemoveAt(_stack.Count - 1);
        return e;
    }

    private List<Expr> PopWords(int count)
    {
        if (count < 0 || _stack.Count < count) throw new InvalidDataException($"{fn.Name}: the script takes {count} values from a stack holding {_stack.Count}.");
        var words = _stack.GetRange(_stack.Count - count, count);
        _stack.RemoveRange(_stack.Count - count, count);
        return words;
    }

    private void Push(Expr e)
    {
        if (e.Words == 1) { _stack.Add(e); return; }
        for (int i = 0; i < e.Words; i++) _stack.Add(new Part(e, i));
    }

    /// <summary>Joins runs of words that came from the same multi-word value back together.</summary>
    private static List<Expr> Join(List<Expr> words)
    {
        var result = new List<Expr>();
        for (int i = 0; i < words.Count;)
        {
            if (words[i] is Part { Index: 0 } p && i + p.Whole.Words <= words.Count
                && Enumerable.Range(0, p.Whole.Words).All(k => words[i + k] is Part q && q.Index == k && ReferenceEquals(q.Whole, p.Whole)))
            {
                result.Add(p.Whole);
                i += p.Whole.Words;
            }
            else result.Add(words[i++]);
        }
        return result;
    }

    private static Expr Gather(List<Expr> words) => Join(words) is [var only] ? only : new Pack(Join(words));

    private static bool IsFixed(Expr e) => !Ast.Walk(e).Any(x => x is Read or NativeCall or ScriptCall);

    /// <summary>Before a statement runs, saves waiting values that it could change.</summary>
    private void Emit(List<Stmt> output, Stmt statement)
    {
        SaveWaiting(output);
        output.Add(statement);
    }

    private void SaveWaiting(List<Stmt> output)
    {
        for (int i = 0; i < _stack.Count; i++)
        {
            var e = _stack[i] is Part p ? p.Whole : _stack[i];
            if (e is Temp || IsFixed(e)) continue;
            var temp = new Temp(_temps++, e.Words);
            output.Add(new TempAssign(temp, e));
            for (int k = i; k < _stack.Count; k++)
            {
                if (_stack[k] is Part q && ReferenceEquals(q.Whole, e)) _stack[k] = new Part(temp, q.Index);
                else if (ReferenceEquals(_stack[k], e)) _stack[k] = temp;
            }
        }
    }

    private void FlushStack(List<Stmt> output, string where)
    {
        if (_stack.Count == 0) return;
        if (where == "end of block" && _pendingTest >= 0 && _stack.Count == 1) { _testValue = Pop(); return; }
        Problems.Add($"{_stack.Count} value(s) left on the stack at {where}");
        foreach (var e in Join(_stack)) output.Add(new Evaluate(e));
        _stack.Clear();
    }

    private Variable Frame(int slot)
    {
        if (slot < fn.Args) return new Variable(VarKind.Param, slot, fn.Offset);
        // Two hidden words (return address and caller's frame) sit between the parameters and the locals.
        return new Variable(VarKind.Local, slot - fn.Args - 2, fn.Offset);
    }

    private static Place PlaceAt(Expr address) => address switch
    {
        AddressOf a => a.Target,
        Binary { Op: Op.IAdd, Right: IntConst c } b when c.Value % 4 == 0 => c.Value == 0 ? PlaceAt(b.Left) : new Field(PlaceAt(b.Left), c.Value / 4),
        _ => new Deref(address),
    };

    private static int Constant(Expr e, string what) =>
        e is IntConst c ? c.Value : throw new InvalidDataException($"Expected a constant {what}.");

    private Expr Slot(VarKind kind)
    {
        var index = Pop();
        return new AddressOf(index is IntConst c ? new Variable(kind, c.Value, -1) : new IndexedSlot(kind, index));
    }

    private void Step(Instruction ins, List<Stmt> output)
    {
        switch (ins.Op)
        {
            case Op.Nop: break;

            case Op.PushU8 or Op.PushS16 or Op.PushU32: Push(new IntConst(ins.A)); break;
            case Op.PushF: Push(new FloatConst(ins.Float)); break;
            case Op.String: Push(new StringConst(ins.Text!)); break;
            case Op.Null: Push(new NullPointer()); break;

            case Op.INeg when _stack[^1] is IntConst c: Pop(); Push(new IntConst(unchecked(-c.Value))); break;
            case Op.FNeg when _stack[^1] is FloatConst f: Pop(); Push(new FloatConst(-f.Value)); break;
            case Op.INot: Push(Not(Pop())); break;
            case Op.INeg or Op.FNeg or Op.I2F or Op.F2I or Op.F2V: Push(new Unary(ins.Op, Pop())); break;
            case Op.VNeg: Push(new Unary(ins.Op, Gather(PopWords(3)))); break;

            case >= Op.VAdd and <= Op.VDiv:
            {
                var right = Gather(PopWords(3));
                Push(new Binary(ins.Op, Gather(PopWords(3)), right));
                break;
            }
            case Op.IAdd when _stack.Count >= 2 && _stack[^1] is IntConst c && _stack[^2] is AddressOf && c.Value % 4 == 0:
            {
                Pop();
                var address = Pop();
                Push(new AddressOf(PlaceAt(new Binary(Op.IAdd, address, c))));
                break;
            }
            case (>= Op.IAdd and <= Op.IMod) or (>= Op.IEq and <= Op.FMod) or (>= Op.FEq and <= Op.FLe) or (>= Op.IAnd and <= Op.IXor):
            {
                var right = Pop();
                Push(new Binary(ins.Op, Pop(), right));
                break;
            }

            case Op.Dup:
            {
                if (!IsFixed(_stack[^1])) SaveWaiting(output);
                _stack.Add(_stack[^1]);
                break;
            }
            case Op.Drop:
            {
                var e = Pop();
                if (e is Part p)
                {
                    // A multi-word result is discarded one word at a time: report it with its first word.
                    if (p.Index == 0 && !IsFixed(p.Whole)) Emit(output, new Evaluate(p.Whole));
                }
                else if (Ast.Walk(e).Any(x => x is NativeCall or ScriptCall)) Emit(output, new Evaluate(e));
                break;
            }

            case >= Op.Local0 and <= Op.Local7: Push(new AddressOf(Frame(ins.Op - Op.Local0))); break;
            case Op.Local: Push(new AddressOf(Frame(Constant(Pop(), "local variable number")))); break;
            case Op.Static: Push(Slot(VarKind.Static)); break;
            case Op.Global: Push(Slot(VarKind.Global)); break;
            case Op.Array:
            {
                var array = PlaceAt(Pop());
                int size = Constant(Pop(), "array element size");
                Push(new AddressOf(new Element(array, Pop(), size)));
                break;
            }

            case Op.Load or Op.GetXProtect: Push(new Read(PlaceAt(Pop()), 1)); break;
            case Op.Store or Op.SetXProtect:
            {
                var target = PlaceAt(Pop());
                Emit(output, new Assign(target, Pop(), ins.Offset));
                break;
            }
            case Op.StoreRev:
            {
                var value = Pop();
                Emit(output, new Assign(PlaceAt(_stack[^1]), value, ins.Offset));
                break;
            }
            case Op.ArrayLoad:
            {
                var source = PlaceAt(Pop());
                Push(new Read(source, Constant(Pop(), "block size")));
                break;
            }
            case Op.ArrayStore:
            {
                var target = PlaceAt(Pop());
                int count = Constant(Pop(), "block size");
                Emit(output, new Assign(target, Gather(PopWords(count)), ins.Offset));
                break;
            }

            case Op.Native:
            {
                var call = new NativeCall(ins.Hash, Join(PopWords(ins.A)), ins.B, ins.Offset);
                if (ins.B == 0) Emit(output, new Evaluate(call)); else Push(call);
                break;
            }
            case Op.Call:
            {
                if (!functions.TryGetValue(ins.A, out var callee)) throw new InvalidDataException($"{fn.Name}: call to 0x{ins.A:X}, which is not a function.");
                var call = new ScriptCall(ins.A, Join(PopWords(callee.Args)), callee.Returns, ins.Offset);
                if (callee.Returns == 0) Emit(output, new Evaluate(call)); else Push(call);
                break;
            }

            case Op.TextAssignString or Op.TextAssignInt or Op.TextAppendString or Op.TextAppendInt:
            {
                var destination = Pop();
                Emit(output, new Evaluate(new TextOp(ins.Op, Pop(), destination, ins.A)));
                break;
            }
            case Op.TextCopy:
            {
                var destination = Pop();
                int size = Constant(Pop(), "text size");
                var source = Gather(PopWords(Constant(Pop(), "text size")));
                Emit(output, new Evaluate(new TextOp(ins.Op, source, destination, size * 4)));
                break;
            }
            case Op.RefXProtect:
            {
                var flags = Pop();
                var count = Pop();
                var pointer = Pop();
                if (Ast.Walk(pointer).Any(e => e is NativeCall or ScriptCall))
                {
                    // It is used twice but worked out once.
                    SaveWaiting(output);
                    var temp = new Temp(_temps++, 1);
                    output.Add(new TempAssign(temp, pointer));
                    pointer = temp;
                }
                Emit(output, new Evaluate(new ProtectOp(pointer, count, flags)));
                // Flag 1 unprotects for a call that follows, and leaves the pointer behind as that call's argument.
                if ((Constant(flags, "protection flags") & 1) != 0) Push(pointer);
                break;
            }

            default: throw new InvalidDataException($"{fn.Name}: {ins.Op} at 0x{ins.Offset:X} is not supported.");
        }
    }

    /// <summary>Turns a condition around. Only its truth matters, so "!!x" becomes "x".</summary>
    internal static Expr NotTest(Expr e) => Plain(e is Unary { Op: Op.INot } u ? u.Value : Not(e));

    private static Expr Plain(Expr condition)
    {
        while (condition is Unary { Op: Op.INot, Value: Unary { Op: Op.INot } inner }) condition = inner.Value;
        return condition;
    }

    internal static Expr Not(Expr e) => e switch
    {
        Unary { Op: Op.INot, Value: Unary { Op: Op.INot } or Binary { Op: (>= Op.IEq and <= Op.ILe) or (>= Op.FEq and <= Op.FLe) } } u => u.Value,
        Binary { Op: Op.IEq } b => b with { Op = Op.INe },
        Binary { Op: Op.INe } b => b with { Op = Op.IEq },
        Binary { Op: Op.IGt } b => b with { Op = Op.ILe },
        Binary { Op: Op.ILe } b => b with { Op = Op.IGt },
        Binary { Op: Op.IGe } b => b with { Op = Op.ILt },
        Binary { Op: Op.ILt } b => b with { Op = Op.IGe },
        _ => new Unary(Op.INot, e),
    };
}
