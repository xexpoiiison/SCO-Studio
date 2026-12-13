namespace ScoStudio.Core;

public sealed record DecompileResult(string Text, IReadOnlyList<ScriptFunction> Functions, IReadOnlyList<string> Problems, TypeTable Types);

public static class Decompiler
{
    public static DecompileResult Run(ScoFile sco)
    {
        var functions = SplitFunctions(Instruction.DecodeAll(sco.Code));
        var problems = new List<string>();
        foreach (var f in functions.Values)
        {
            var builder = new FunctionBuilder(f, functions);
            try { builder.Build(); }
            catch (InvalidDataException e)
            {
                // One odd function should not cost the user the rest of the script.
                f.Body = [new Raw($"// Could not decompile this function: {e.Message}"), new Raw("// See the disassembly view for its code.")];
                problems.Add(e.Message);
            }
            problems.AddRange(builder.Problems.Select(p => $"{f.Name}: {p}"));
        }
        Check(functions.Values, problems);

        var ordered = functions.Values.OrderBy(f => f.Offset).ToList();
        var types = TypeInference.Run(ordered, functions);
        return new DecompileResult(new Printer(sco, ordered, types, problems).Print(), ordered, problems, types);
    }

    /// <summary>
    /// The compiler writes each function inline at its first call, behind a jump that skips it. This lifts those out so
    /// every function ends up with only its own code.
    /// </summary>
    private static Dictionary<int, ScriptFunction> SplitFunctions(List<Instruction> code)
    {
        var index = new Dictionary<int, int>(code.Count);
        for (int i = 0; i < code.Count; i++) index[code[i].Offset] = i;
        int codeEnd = code.Count == 0 ? 0 : code[^1].End;
        int Find(int offset) => index.TryGetValue(offset, out int i) ? i
            : offset == codeEnd ? code.Count
            : throw new InvalidDataException($"A jump goes to 0x{offset:X}, which is the middle of an instruction.");

        var functions = new Dictionary<int, ScriptFunction>();
        // A work list instead of recursion: functions nest very deeply in the larger missions.
        var regions = new Stack<(int Start, int End)>();
        regions.Push((0, code.Count));
        while (regions.TryPop(out var region))
        {
            ScriptFunction? current = null;
            for (int i = region.Start; i < region.End;)
            {
                var ins = code[i];
                if (ins.Op == Op.Enter)
                {
                    current?.Position.TryAdd(ins.Offset, current.Code.Count);
                    current = new ScriptFunction { Offset = ins.Offset, Args = ins.A, Frame = ins.B };
                    functions.Add(ins.Offset, current);
                    i++;
                    continue;
                }
                if (current is null) throw new InvalidDataException($"Code at 0x{ins.Offset:X} does not belong to a function.");

                current.Position[ins.Offset] = current.Code.Count;
                if (ins.Op == Op.J && i + 1 < region.End && code[i + 1].Op == Op.Enter)
                {
                    int target = Find(ins.A);
                    if (target > i && target <= region.End)
                    {
                        regions.Push((i + 1, target));
                        i = target;
                        continue;
                    }
                }
                if (ins.Op == Op.Leave) current.Returns = ins.B;
                current.Code.Add(ins);
                i++;
            }
            // Dead jumps after a return can point just past the function.
            int regionEnd = region.End < code.Count ? code[region.End].Offset : codeEnd;
            current?.Position.TryAdd(regionEnd, current.Code.Count);
        }
        return functions;
    }

    /// <summary>Confirms that every call and every write in the bytecode appears in the output exactly once.</summary>
    private static void Check(IEnumerable<ScriptFunction> functions, List<string> problems)
    {
        foreach (var f in functions)
        {
            if (f.Body.Any(s => s is Raw)) continue;
            var statements = Ast.Walk(f.Body).ToList();
            var calls = statements.SelectMany(Ast.Expressions).SelectMany(Ast.Walk)
                .Select(e => e switch { NativeCall n => n.Offset, ScriptCall c => c.Offset, _ => -1 })
                .Where(o => o >= 0).Order().ToList();
            var expected = f.Code.Where(i => i.Op is Op.Native or Op.Call).Select(i => i.Offset).ToList();
            if (!calls.SequenceEqual(expected))
                problems.Add($"{f.Name}: calls differ from the bytecode ({calls.Count} written, {expected.Count} expected)");

            int writes = statements.Count(s => s is Assign);
            int expectedWrites = f.Code.Count(i => i.Op is Op.Store or Op.StoreRev or Op.ArrayStore or Op.SetXProtect);
            if (writes != expectedWrites) problems.Add($"{f.Name}: {writes} writes in the output, {expectedWrites} in the bytecode");
        }
    }
}
