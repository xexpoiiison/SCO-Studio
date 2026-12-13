using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace ScoStudio.Core;

/// <summary>Runs a script outside the game, with made-up natives. Used for testing compiled scripts.</summary>
public sealed class Simulator
{
    /// <summary>Does the work of a native. Write results to <c>results</c>, one per returned word.</summary>
    public delegate void NativeHandler(Simulator vm, string name, int[] args, int[] results);

    private const int GlobalWords = 70000;
    private const int TextRoom = 16384;
    private const int CodeBase = 0x1000;

    private readonly byte[] _memory;
    private readonly int _codeLength, _statics, _globals, _stackBase, _null, _floor;
    private readonly NativeHandler _native;
    private int _pc, _sp, _fp, _textEnd;

    public bool Finished { get; private set; }
    public long Steps { get; private set; }
    /// <summary>The most words of the stack in use at once, statics included.</summary>
    public int DeepestStack { get; private set; }
    /// <summary>The size of the stack in words. As in the game, the statics take up its start.</summary>
    public int StackWords { get; }
    /// <summary>Where static 0 is in the simulator's memory.</summary>
    public int StaticsAddress => _statics;
    /// <summary>The game clears a function's variables when it starts. Off by default, so that a script relying on it is caught.</summary>
    public bool ClearsLocals { get; init; }
    /// <summary>Where in the code the functions start that are running now, the innermost last.</summary>
    public IReadOnlyList<int> CallStack => _calls;
    private readonly List<int> _calls = [];

    /// <param name="stackWords">The stack the script is started with; <see cref="Launcher.StackFor"/> gives the one the installer uses.</param>
    public Simulator(ScoFile sco, NativeHandler native, int? stackWords = null)
    {
        _native = native;
        StackWords = stackWords ?? Launcher.StackFor(sco);
        if (sco.Statics.Length >= StackWords) throw new InvalidOperationException($"The script has {sco.Statics.Length} statics, which do not fit in a stack of {StackWords}.");
        _codeLength = sco.Code.Length;
        _globals = (CodeBase + _codeLength + 15) & ~15;
        _stackBase = _globals + GlobalWords * 4;
        // The game copies the statics to the bottom of the script's stack and starts the stack after them.
        _statics = _stackBase;
        _null = _stackBase + StackWords * 4;
        _textEnd = _null + 64;
        _memory = new byte[_textEnd + TextRoom];
        sco.Code.CopyTo(_memory, CodeBase);
        // Junk, so a script that relies on fresh memory being zero is caught.
        for (int i = 0; i < StackWords; i++) Write(_stackBase + i * 4, unchecked((int)0xCDCDCDCD));
        for (int i = 0; i < sco.Statics.Length; i++) Write(_statics + i * 4, sco.Statics[i]);
        _sp = _floor = sco.Statics.Length;
        Push(-1); // where main returns to
    }

    public int Read(int address) => BinaryPrimitives.ReadInt32LittleEndian(Checked(address));
    public void Write(int address, int value) => BinaryPrimitives.WriteInt32LittleEndian(Checked(address), value);
    public static float AsFloat(int bits) => BitConverter.Int32BitsToSingle(bits);
    public static int Bits(float value) => BitConverter.SingleToInt32Bits(value);

    private Span<byte> Checked(int address) =>
        address >= CodeBase && address + 4 <= _memory.Length ? _memory.AsSpan(address, 4) : throw new InvalidOperationException($"The script used a bad address, 0x{address:X}, at 0x{_pc:X}.");

    public string Text(int address)
    {
        Checked(address);
        int end = Array.IndexOf(_memory, (byte)0, address);
        return Encoding.Latin1.GetString(_memory, address, end - address);
    }

    /// <summary>The address of a piece of text in the script's code, for natives that return text.</summary>
    public int Find(string text)
    {
        // A text is stored after its length.
        int at = _memory.AsSpan(CodeBase, _codeLength).IndexOf(Encoding.Latin1.GetBytes((char)(text.Length + 1) + text + "\0"));
        return at >= 0 ? CodeBase + at + 1 : throw new ArgumentException($"The script does not contain \"{text}\".");
    }

    /// <summary>Stores a text outside the script, for natives that return one the script does not contain, and returns its address.</summary>
    public int AddText(string text)
    {
        int at = _textEnd;
        _textEnd += text.Length + 1;
        if (_textEnd > _memory.Length - 4) throw new InvalidOperationException("No room for more texts.");
        SetText(at, text, text.Length + 1);
        return at;
    }

    private void SetText(int address, string text, int size)
    {
        var bytes = Encoding.Latin1.GetBytes(text.Length >= size ? text[..(size - 1)] : text);
        Array.Clear(_memory, address, size);
        bytes.CopyTo(_memory, address);
    }

    private void Push(int v)
    {
        if (_sp >= StackWords) throw new InvalidOperationException("The script ran out of stack.");
        Write(_stackBase + _sp++ * 4, v);
        DeepestStack = Math.Max(DeepestStack, _sp);
    }
    private void Push(float v) => Push(Bits(v));
    private void Push(bool v) => Push(v ? 1 : 0);
    private int Pop() => _sp > _floor ? Read(_stackBase + --_sp * 4) : throw new InvalidOperationException($"Empty stack at 0x{_pc:X}.");
    private float PopFloat() => AsFloat(Pop());
    private int[] Pop(int count) { var v = new int[count]; for (int i = count - 1; i >= 0; i--) v[i] = Pop(); return v; }

    /// <summary>Runs until the script waits or ends. Returns false once it has ended.</summary>
    public bool RunFrame(int maxSteps = 200_000)
    {
        for (int step = 0; !Finished; step++)
        {
            if (step >= maxSteps) throw new InvalidOperationException("The script ran for too long without WAIT: the game would freeze.");
            Steps++;
            if (Step()) return true;
        }
        return false;
    }

    /// <summary>Returns true when the script has asked to wait.</summary>
    private bool Step()
    {
        if (_pc < 0 || _pc >= _codeLength) throw new InvalidOperationException($"The script ran outside its code, at 0x{_pc:X}.");
        int at = CodeBase + _pc;
        byte raw = _memory[at];
        if (raw >= 80) { Push(raw - 96); _pc++; return false; }
        var op = (Op)raw;
        int next = _pc + 1;
        switch (op)
        {
            case Op.Nop: break;
            case >= Op.IAdd and <= Op.IMod or >= Op.IEq and <= Op.ILe or >= Op.IAnd and <= Op.IXor:
            {
                int b = Pop(), a = Pop();
                Push(op switch
                {
                    Op.IAdd => a + b, Op.ISub => a - b, Op.IMul => a * b, Op.IDiv => a / b, Op.IMod => a % b, Op.IAnd => a & b, Op.IOr => a | b, Op.IXor => a ^ b,
                    Op.IEq => a == b ? 1 : 0, Op.INe => a != b ? 1 : 0, Op.IGt => a > b ? 1 : 0, Op.IGe => a >= b ? 1 : 0, Op.ILt => a < b ? 1 : 0, _ => a <= b ? 1 : 0,
                });
                break;
            }
            case Op.INot: Push(Pop() == 0); break;
            case Op.INeg: Push(-Pop()); break;
            case >= Op.FAdd and <= Op.FMod:
            {
                float b = PopFloat(), a = PopFloat();
                Push(op switch { Op.FAdd => a + b, Op.FSub => a - b, Op.FMul => a * b, Op.FDiv => a / b, _ => a % b });
                break;
            }
            case >= Op.FEq and <= Op.FLe:
            {
                float b = PopFloat(), a = PopFloat();
                Push(op switch { Op.FEq => a == b, Op.FNe => a != b, Op.FGt => a > b, Op.FGe => a >= b, Op.FLt => a < b, _ => a <= b });
                break;
            }
            case Op.FNeg: Push(-PopFloat()); break;
            case >= Op.VAdd and <= Op.VDiv:
            {
                int[] b = Pop(3), a = Pop(3);
                for (int i = 0; i < 3; i++)
                {
                    float x = AsFloat(a[i]), y = AsFloat(b[i]);
                    Push(op switch { Op.VAdd => x + y, Op.VSub => x - y, Op.VMul => x * y, _ => x / y });
                }
                break;
            }
            case Op.VNeg: foreach (int v in Pop(3)) Push(-AsFloat(v)); break;
            case Op.J: next = Read(at + 1); break;
            case Op.Jz: next = Pop() == 0 ? Read(at + 1) : _pc + 5; break;
            case Op.Jnz: next = Pop() != 0 ? Read(at + 1) : _pc + 5; break;
            case Op.I2F: Push((float)Pop()); break;
            case Op.F2I: Push((int)PopFloat()); break;
            case Op.F2V: { int v = Pop(); Push(v); Push(v); Push(v); break; }
            case Op.PushS16: Push(BinaryPrimitives.ReadInt16LittleEndian(_memory.AsSpan(at + 1))); next = _pc + 3; break;
            case Op.PushU32 or Op.PushF: Push(Read(at + 1)); next = _pc + 5; break;
            case Op.Dup: { int v = Pop(); Push(v); Push(v); break; }
            case Op.Drop: Pop(); break;

            case Op.Native:
            {
                var args = Pop(_memory[at + 1]);
                var results = new int[_memory[at + 2]];
                string name = Natives.Name((uint)Read(at + 3));
                _pc += 7;
                if (name == "TERMINATE_THIS_SCRIPT") { Finished = true; return false; }
                if (name != "WAIT") _native(this, name, args, results);
                foreach (int r in results) Push(r);
                return name == "WAIT";
            }
            case Op.Call: Push(_pc + 5); next = Read(at + 1); _calls.Add(next); break;
            case Op.Enter:
            {
                // Frame: arguments, return address, caller's frame, locals.
                int args = _memory[at + 1], size = BinaryPrimitives.ReadUInt16LittleEndian(_memory.AsSpan(at + 2));
                Push(_fp);
                _fp = _sp - 2 - args;
                int top = _sp;
                _sp = _fp + size;
                if (_sp > StackWords) throw new InvalidOperationException("The script ran out of stack.");
                if (ClearsLocals) for (int i = top; i < _sp; i++) Write(_stackBase + i * 4, 0);
                DeepestStack = Math.Max(DeepestStack, _sp);
                next = _pc + 4;
                break;
            }
            case Op.Leave:
            {
                int args = _memory[at + 1];
                var results = Pop(_memory[at + 2]);
                int frame = _fp;
                next = Read(_stackBase + (frame + args) * 4);
                _fp = Read(_stackBase + (frame + args + 1) * 4);
                _sp = frame;
                foreach (int r in results) Push(r);
                if (_calls.Count > 0) _calls.RemoveAt(_calls.Count - 1);
                if (next == -1) Finished = true;
                break;
            }
            case Op.Load or Op.GetXProtect: Push(Read(Pop())); break;
            case Op.Store or Op.SetXProtect: { int p = Pop(); Write(p, Pop()); break; }
            case Op.StoreRev: { int v = Pop(), p = Pop(); Write(p, v); Push(p); break; }
            case Op.ArrayLoad: { int p = Pop(), n = Pop(); for (int i = 0; i < n; i++) Push(Read(p + i * 4)); break; }
            case Op.ArrayStore: { int p = Pop(); var v = Pop(Pop()); for (int i = 0; i < v.Length; i++) Write(p + i * 4, v[i]); break; }
            case >= Op.Local0 and <= Op.Local7: Push(_stackBase + (_fp + (op - Op.Local0)) * 4); break;
            case Op.Local: Push(_stackBase + (_fp + Pop()) * 4); break;
            case Op.Static: Push(_statics + Pop() * 4); break;
            case Op.Global: Push(_globals + Pop() * 4); break;
            case Op.Array:
            {
                int array = Pop(), size = Pop(), index = Pop();
                // The game checks nothing here; a bad index corrupts memory.
                if (index < 0 || index >= Read(array)) throw new InvalidOperationException($"Array index {index} is outside 0 to {Read(array) - 1}, at 0x{_pc:X}.");
                Push(array + 4 + index * size * 4);
                break;
            }
            case Op.Switch:
            {
                int value = Pop(), count = _memory[at + 1];
                next = _pc + 2 + count * 8;
                for (int i = 0; i < count; i++) if (Read(at + 2 + i * 8) == value) { next = Read(at + 6 + i * 8); break; }
                break;
            }
            case Op.String: Push(at + 2); next = _pc + 2 + _memory[at + 1]; break;
            case Op.Null: Push(_null); break;
            case Op.TextAssignString or Op.TextAssignInt or Op.TextAppendString or Op.TextAppendInt:
            {
                int to = Pop(), source = Pop();
                string text = op is Op.TextAssignString or Op.TextAppendString ? Text(source) : source.ToString(CultureInfo.InvariantCulture);
                SetText(to, op is Op.TextAppendString or Op.TextAppendInt ? Text(to) + text : text, _memory[at + 1]);
                next = _pc + 2;
                break;
            }
            default: throw new InvalidOperationException($"{op} is not simulated.");
        }
        _pc = next;
        return false;
    }
}
