using ScoStudio.Core.Compiler;

namespace ScoStudio.Core;

/// <summary>Changes the game's main script so that it keeps our script running.</summary>
/// <remarks>
/// The game only starts its small scripts, ambDebug among them, when a new game begins. Loading a save brings back the
/// scripts that were saved, main included, exactly where they were. So main has to start ours from its endless loop.
/// A save refers to places in main's code, so nothing in it may move: the new code replaces a few developer messages at the
/// very start, which print nothing in the released game. It never waits, so no save can be made inside it, and saves
/// keep working after the script has been removed.
/// </remarks>
public static class Launcher
{
    /// <summary>
    /// The game makes all script stacks when it starts, in pools of fixed sizes, and gives a script only a free stack of exactly
    /// the size it asks for. These pools are not asked for by any script or code of GTA IV itself (1024 has 68 stacks, 2024
    /// two, 4080 one). Sizes are in words.
    /// </summary>
    public static readonly int[] StackSizes = [1024, 2024, 4080];

    /// <summary>Words a script needs beyond its statics for its calls and their variables.</summary>
    public const int StackRoom = 768;

    /// <summary>
    /// The stack to start a script with. The game copies a script's statics to the bottom of its stack, so they and
    /// <see cref="StackRoom"/> have to fit in it together.
    /// </summary>
    public static int StackFor(ScoFile script, IReadOnlyCollection<int>? taken = null) =>
        StackSizes.FirstOrDefault(s => script.Statics.Length + StackRoom <= s && taken?.Contains(s) != true) is int s and > 0 ? s
            : throw new InvalidDataException($"The script has {script.Statics.Length} statics. With room for its calls, they do not fit in the largest stack the game can give it ({StackSizes[^1]} words).");

    public static ScoFile Patch(ScoFile main, string script, NativeHashes hashes, int stackSize = 1024)
    {
        if (!StackSizes.Contains(stackSize)) throw new ArgumentOutOfRangeException(nameof(stackSize), "The game has no free stacks of that size.");
        uint Hash(string name) => hashes == NativeHashes.Current ? Signatures.Find(name)!.Hash : Signatures.HashName(name);
        var code = (byte[])main.Code.Clone();
        var (start, end) = Messages(code, Hash("PRINTSTRING"), Hash("PRINTNL"));
        var call = LoopCall(code, Hash("FORCE_LOADING_SCREEN"), Hash("WAIT"));

        var a = new Assembler(start);
        CodeLabel skip = new(), begin = new(), load = new(), done = new();
        a.Jump(Op.J, skip);

        // The function that the loop calls from now on: first what it called before, then ours.
        a.Mark(begin);
        int frame = a.Enter(0);
        a.SetFrame(frame, 2);
        a.Call(call.A);
        a.Text(script);
        a.Native(Hash("GET_NUMBER_OF_INSTANCES_OF_STREAMED_SCRIPT"), 1, 1);
        a.Jump(Op.Jnz, done);
        a.Text(script);
        a.Native(Hash("HAS_SCRIPT_LOADED"), 1, 1);
        a.Jump(Op.Jz, load);
        a.Text(script);
        a.Int(stackSize);
        a.Native(Hash("START_NEW_SCRIPT"), 2, 1);
        a.Emit(Op.Drop);
        a.Text(script);
        a.Native(Hash("MARK_SCRIPT_AS_NO_LONGER_NEEDED"), 1, 0);
        a.Jump(Op.J, done);
        a.Mark(load);
        a.Text(script);
        a.Native(Hash("REQUEST_SCRIPT"), 1, 0);
        a.Mark(done);
        a.Leave(0, 0);

        int room = end - start - a.Length;
        if (room < 0) throw NotSupported();
        for (int i = 0; i < room; i++) a.Emit(Op.Nop);
        a.Mark(skip);
        a.Finish().CopyTo(code, start);
        BitConverter.GetBytes(begin.Offset).CopyTo(code, call.Offset + 1);

        return new ScoFile { Name = main.Name, WasEncrypted = main.WasEncrypted, Code = code, Statics = main.Statics, Globals = main.Globals, Flags = main.Flags, Signature = main.Signature };
    }

    private static InvalidDataException NotSupported() => new("This version of the game has a different main script, so the script cannot be installed.");

    /// <summary>Finds the row of PRINTSTRING("...") and PRINTNL() at the start of the script.</summary>
    private static (int Start, int End) Messages(byte[] code, uint print, uint newLine)
    {
        var (first, last) = (-1, -1);
        for (int at = 0; at < code.Length;)
        {
            var i = Instruction.Decode(code, at);
            if (i.Op is Op.J or Op.Jz or Op.Jnz or Op.Call or Op.Switch or Op.Leave) break;
            int end = i.Op == Op.Native && i.Hash == newLine ? i.End
                : i.Op == Op.String && Instruction.Decode(code, i.End) is { Op: Op.Native } n && n.Hash == print ? n.End : -1;
            if (end < 0 && first >= 0) break;
            if (end >= 0) { if (first < 0) first = at; last = end; }
            at = end >= 0 ? end : i.End;
        }
        return first >= 0 ? (first, last) : throw NotSupported();
    }

    /// <summary>Finds the first call to a function without parameters or a result in the loop that main runs for ever.</summary>
    private static Instruction LoopCall(byte[] code, uint loadingScreen, uint wait)
    {
        bool ready = false, inLoop = false;
        foreach (var i in Follow(code, 0))
        {
            if (i.Op == Op.Native && i.Hash == loadingScreen) ready = true;
            else if (ready && i.Op == Op.Native && i.Hash == wait) inLoop = true;
            else if (inLoop && i.Op == Op.Call && Instruction.Decode(code, i.A) is { Op: Op.Enter, A: 0 }
                && Follow(code, i.A).FirstOrDefault(x => x.Op == Op.Leave) is { A: 0, B: 0 }) return i;
        }
        throw NotSupported();
    }

    /// <summary>Reads a function's instructions in the order they are written: into each branch and loop first, then on from its end.</summary>
    private static IEnumerable<Instruction> Follow(byte[] code, int at)
    {
        var seen = new HashSet<int>();
        var later = new Stack<int>([at]);
        while (later.TryPop(out at))
            while (at < code.Length && seen.Add(at))
            {
                var i = Instruction.Decode(code, at);
                yield return i;
                if (i.Op == Op.Leave) break;
                if (i.Op is Op.Jz or Op.Jnz) later.Push(i.A);
                at = i.Op == Op.J ? i.A : i.End;
            }
    }
}
