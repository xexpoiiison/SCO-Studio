namespace ScoStudio.Core;

/// <summary>
/// Tests a decompiled function against its bytecode. Both are walked with the same made-up answer at every branch, and
/// the order of calls and writes must match. This catches wrong nesting, swapped branches and misplaced breaks.
/// </summary>
public static class FlowCheck
{
    private const int MaxEvents = 400, MaxSteps = 20000;

    public enum Outcome { Match, Mismatch, Skipped }

    public static Outcome Run(ScriptFunction f, int seeds = 12)
    {
        // Gotos would need a different walker. There are only a handful in the whole game.
        if (Ast.Walk(f.Body).Any(s => s is Goto or Raw)) return Outcome.Skipped;
        for (int seed = 0; seed < seeds; seed++)
        {
            var expected = new Bytecode(f, seed).Trace();
            var actual = new Tree(f, seed).Trace();
            // A walk cut short by a limit is only comparable as far as it got.
            int n = Math.Min(expected.Events.Count, actual.Events.Count);
            if (!expected.Events.Take(n).SequenceEqual(actual.Events.Take(n))) return Outcome.Mismatch;
            if (expected.Finished && actual.Finished && expected.Events.Count != actual.Events.Count) return Outcome.Mismatch;
            if (expected.Finished != actual.Finished && n < MaxEvents) return Outcome.Mismatch;
        }
        return Outcome.Match;
    }

    /// <summary>The same question asked for the same time at the same place always gets the same answer.</summary>
    private sealed class Oracle(int seed)
    {
        private readonly Dictionary<int, int> _visits = [];

        public uint Ask(int offset)
        {
            int visit = _visits[offset] = _visits.GetValueOrDefault(offset) + 1;
            uint h = (uint)(offset * 73856093 ^ visit * 19349663 ^ seed * 83492791);
            h ^= h >> 13; h *= 0x5BD1E995; h ^= h >> 15;
            return h;
        }
    }

    private sealed class Limit : Exception;

    private sealed class Bytecode(ScriptFunction f, int seed)
    {
        public (List<int> Events, bool Finished) Trace()
        {
            var oracle = new Oracle(seed);
            var events = new List<int>();
            int pc = 0;
            for (int step = 0; step < MaxSteps && events.Count < MaxEvents; step++)
            {
                var i = f.Code[pc++];
                switch (i.Op)
                {
                    case Op.J: pc = f.Position[i.A]; break;
                    case Op.Jz: if ((oracle.Ask(i.Offset) & 1) == 0) pc = f.Position[i.A]; break;
                    case Op.Jnz: if ((oracle.Ask(i.Offset) & 1) != 0) pc = f.Position[i.A]; break;
                    case Op.Switch:
                        uint pick = oracle.Ask(i.Offset) % (uint)(i.Cases!.Length + 1);
                        if (pick < i.Cases.Length) pc = f.Position[i.Cases[pick].Target];
                        break;
                    case Op.Leave: events.Add(i.Offset); return (events, true);
                    default: if (IsEvent(i.Op)) events.Add(i.Offset); break;
                }
            }
            return (events, false);
        }
    }

    private static bool IsEvent(Op op) => op is Op.Native or Op.Call or Op.Store or Op.StoreRev or Op.ArrayStore or Op.SetXProtect;

    private sealed class Tree(ScriptFunction f, int seed)
    {
        private enum Exit { None, Break, Continue, Return }

        private readonly Oracle _oracle = new(seed);
        private readonly List<int> _events = [];
        private int _steps;

        public (List<int> Events, bool Finished) Trace()
        {
            try
            {
                if (Run(f.Body) != Exit.Return) _events.Add(f.Code[^1].Offset); // the final, unwritten return
                return (_events, true);
            }
            catch (Limit) { return (_events, false); }
        }

        private void Add(int offset)
        {
            _events.Add(offset);
            if (_events.Count >= MaxEvents) throw new Limit();
        }

        private bool Test(Branch b) => (_oracle.Ask(b.Offset) & 1) != 0 != b.Inverted;

        private Exit Run(List<Stmt> body)
        {
            foreach (var s in body)
            {
                var exit = Run(s);
                if (exit != Exit.None) return exit;
            }
            return Exit.None;
        }

        private Exit Run(Stmt s)
        {
            if (++_steps >= MaxSteps) throw new Limit();
            switch (s)
            {
                case Assign a: Visit(a.Value); Visit(a.Target); Add(a.Offset); return Exit.None;
                case TempAssign t: Visit(t.Value); return Exit.None;
                case Evaluate e: Visit(e.Value); return Exit.None;
                case Return r: if (r.Value is not null) Visit(r.Value); Add(r.Offset); return Exit.Return;
                case Break: return Exit.Break;
                case Continue: return Exit.Continue;
                case If i: Visit(i.Condition); return Run(Test(i.Branch) ? i.Then : i.Else);
                case Loop l:
                    while (true)
                    {
                        if (++_steps >= MaxSteps) throw new Limit();
                        if (!l.TestAtEnd && l.Condition is not null) { Visit(l.Condition); if (!Test(l.Branch)) return Exit.None; }
                        var exit = Run(l.Body);
                        if (exit == Exit.Break) return Exit.None;
                        if (exit == Exit.Return) return exit;
                        if (l.TestAtEnd) { Visit(l.Condition!); if (!Test(l.Branch)) return Exit.None; }
                    }
                case Switch w:
                    Visit(w.Value);
                    var cases = f.Code[f.Position[w.Offset]].Cases!;
                    uint pick = _oracle.Ask(w.Offset) % (uint)(cases.Length + 1);
                    int start = pick < cases.Length
                        ? w.Cases.FindIndex(c => c.Values.Contains(cases[pick].Value))
                        : w.Cases.FindIndex(c => c.IsDefault);
                    for (int k = start; k >= 0 && k < w.Cases.Count; k++)
                    {
                        var exit = Run(w.Cases[k].Body);
                        if (exit == Exit.Break) break;
                        if (exit != Exit.None) return exit;
                    }
                    return Exit.None;
                default: return Exit.None;
            }
        }

        // Operands in the order the bytecode pushes them.
        private void Visit(Expr e)
        {
            if (e is ShortCircuit s)
            {
                Visit(s.Left);
                if ((_oracle.Ask(s.Offset) & 1) != 0) Visit(s.Right);
                return;
            }
            foreach (var child in Ast.Children(e)) Visit(child);
            if (e is NativeCall n) Add(n.Offset);
            else if (e is ScriptCall c) Add(c.Offset);
        }

        private void Visit(Place p) { foreach (var child in Ast.Children(p)) Visit(child); }
    }
}
