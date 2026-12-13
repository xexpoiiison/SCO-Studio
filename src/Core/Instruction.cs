using System.Buffers.Binary;
using System.Text;

namespace ScoStudio.Core;

/// <summary>Opcode names follow the GTAMods wiki's SCO page.</summary>
public enum Op : byte
{
    Nop, IAdd, ISub, IMul, IDiv, IMod, INot, INeg, IEq, INe, IGt, IGe, ILt, ILe,
    FAdd, FSub, FMul, FDiv, FMod, FNeg, FEq, FNe, FGt, FGe, FLt, FLe,
    VAdd, VSub, VMul, VDiv, VNeg, IAnd, IOr, IXor,
    J, Jz, Jnz, I2F, F2I, F2V, PushS16, PushU32, PushF, Dup, Drop,
    Native, Call, Enter, Leave, Load, Store, StoreRev, ArrayLoad, ArrayStore,
    Local0, Local1, Local2, Local3, Local4, Local5, Local6, Local7,
    Local, Static, Global, Array, Switch, String, Null,
    TextAssignString, TextAssignInt, TextAppendString, TextAppendInt,
    Catch, Throw, TextCopy, GetXProtect, SetXProtect, RefXProtect, Exit,
    PushU8 = 80,
}

public sealed class Instruction
{
    public int Offset { get; init; }
    public int Length { get; init; }
    public Op Op { get; init; }
    /// <summary>Integer constant, jump/call target, argument count (Native/Enter/Leave), text label size, or raw float bits.</summary>
    public int A { get; init; }
    /// <summary>Return count (Native/Leave) or frame size (Enter).</summary>
    public int B { get; init; }
    public uint Hash { get; init; }
    public string? Text { get; init; }
    public (int Value, int Target)[]? Cases { get; init; }

    public int End => Offset + Length;
    public float Float => BitConverter.Int32BitsToSingle(A);

    public static List<Instruction> DecodeAll(byte[] code)
    {
        var list = new List<Instruction>();
        for (int pos = 0; pos < code.Length;)
        {
            var ins = Decode(code, pos);
            list.Add(ins);
            pos = ins.End;
        }
        return list;
    }

    public static Instruction Decode(byte[] code, int at)
    {
        byte raw = code[at];
        if (raw >= 80) return new Instruction { Offset = at, Length = 1, Op = Op.PushU8, A = raw - 96 };

        var op = (Op)raw;
        var rest = code.AsSpan(at + 1);
        try
        {
            switch (op)
            {
                case Op.PushS16:
                    return new Instruction { Offset = at, Length = 3, Op = op, A = BinaryPrimitives.ReadInt16LittleEndian(rest) };
                case Op.PushU32 or Op.PushF or Op.J or Op.Jz or Op.Jnz or Op.Call:
                    return new Instruction { Offset = at, Length = 5, Op = op, A = BinaryPrimitives.ReadInt32LittleEndian(rest) };
                case Op.Native:
                    return new Instruction { Offset = at, Length = 7, Op = op, A = rest[0], B = rest[1], Hash = BinaryPrimitives.ReadUInt32LittleEndian(rest[2..]) };
                case Op.Enter:
                    return new Instruction { Offset = at, Length = 4, Op = op, A = rest[0], B = BinaryPrimitives.ReadUInt16LittleEndian(rest[1..]) };
                // The size of the destination text label, in bytes. The wiki lists these as 1 byte long, but every
                // script in the game carries this operand (see `scostudio-cli verify`).
                case Op.TextAssignString or Op.TextAssignInt or Op.TextAppendString or Op.TextAppendInt:
                    return new Instruction { Offset = at, Length = 2, Op = op, A = rest[0] };
                case Op.Leave:
                    return new Instruction { Offset = at, Length = 3, Op = op, A = rest[0], B = rest[1] };
                case Op.Switch:
                    var cases = new (int, int)[rest[0]];
                    for (int i = 0; i < cases.Length; i++)
                        cases[i] = (BinaryPrimitives.ReadInt32LittleEndian(rest[(1 + i * 8)..]), BinaryPrimitives.ReadInt32LittleEndian(rest[(5 + i * 8)..]));
                    return new Instruction { Offset = at, Length = 2 + cases.Length * 8, Op = op, Cases = cases };
                case Op.String:
                    int size = rest[0];
                    return new Instruction { Offset = at, Length = 2 + size, Op = op, Text = Encoding.Latin1.GetString(rest.Slice(1, size)).TrimEnd('\0') };
                default:
                    return new Instruction { Offset = at, Length = 1, Op = op };
            }
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            throw new InvalidDataException($"The instruction at 0x{at:X} runs past the end of the code.");
        }
    }
}
