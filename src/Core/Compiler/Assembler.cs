using System.Buffers.Binary;
using System.Text;

namespace ScoStudio.Core.Compiler;

/// <summary>A place in the code that can be jumped to before its position is known.</summary>
internal sealed class CodeLabel { public int Offset = -1; }

/// <summary>Writes SCO bytecode.</summary>
/// <param name="origin">Where in the script the code will be placed.</param>
internal sealed class Assembler(int origin = 0)
{
    private readonly List<byte> _code = [];
    private readonly List<(int At, CodeLabel Target)> _fixups = [];

    public void Emit(Op op) => _code.Add((byte)op);

    public void Int(int value)
    {
        // The game's own compiler always picks the shortest form.
        if (value is >= -16 and <= 159) _code.Add((byte)(value + 96));
        else if (value is >= short.MinValue and <= short.MaxValue) { Emit(Op.PushS16); Short(value); }
        else { Emit(Op.PushU32); Word(value); }
    }

    public void Float(float value) { Emit(Op.PushF); Word(BitConverter.SingleToInt32Bits(value)); }

    public void Text(string value)
    {
        Emit(Op.String);
        _code.Add((byte)(value.Length + 1));
        _code.AddRange(Encoding.Latin1.GetBytes(value));
        _code.Add(0);
    }

    public void Jump(Op op, CodeLabel target) { Emit(op); Address(target); }
    public void Mark(CodeLabel label) => label.Offset = origin + _code.Count;
    public int Length => _code.Count;
    public void Call(int target) { Emit(Op.Call); Word(target); }

    public void Native(uint hash, int args, int returns)
    {
        Emit(Op.Native);
        _code.Add(checked((byte)args));
        _code.Add(checked((byte)returns));
        Word((int)hash);
    }

    /// <summary>Returns the position of the frame size, which is only known once the function has been written.</summary>
    public int Enter(int args) { Emit(Op.Enter); _code.Add(checked((byte)args)); Short(0); return _code.Count - 2; }

    public void SetFrame(int at, int size)
    {
        _code[at] = (byte)size;
        _code[at + 1] = (byte)(size >> 8);
    }

    public void Leave(int args, int returns) { Emit(Op.Leave); _code.Add(checked((byte)args)); _code.Add(checked((byte)returns)); }

    public void Text(Op op, int size) { Emit(op); _code.Add(checked((byte)size)); }

    public void Frame(int slot)
    {
        if (slot < 8) Emit((Op)((int)Op.Local0 + slot));
        else { Int(slot); Emit(Op.Local); }
    }

    public void Switch(List<(int Value, CodeLabel Target)> cases)
    {
        Emit(Op.Switch);
        _code.Add(checked((byte)cases.Count));
        foreach (var (value, target) in cases) { Word(value); Address(target); }
    }

    public byte[] Finish()
    {
        var code = _code.ToArray();
        foreach (var (at, target) in _fixups) BinaryPrimitives.WriteInt32LittleEndian(code.AsSpan(at), target.Offset);
        return code;
    }

    private void Address(CodeLabel target) { _fixups.Add((_code.Count, target)); Word(0); }
    private void Short(int v) { _code.Add((byte)v); _code.Add((byte)(v >> 8)); }
    private void Word(int v) { for (int i = 0; i < 4; i++) _code.Add((byte)(v >> (i * 8))); }
}
