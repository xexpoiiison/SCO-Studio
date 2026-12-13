using System.Globalization;
using System.Text;

namespace ScoStudio.Core;

public static class Disassembler
{
    public static string Run(ScoFile sco)
    {
        var code = Instruction.DecodeAll(sco.Code);
        var labels = new HashSet<int>();
        var functions = new HashSet<int>();
        foreach (var i in code)
        {
            if (i.Op is Op.J or Op.Jz or Op.Jnz) labels.Add(i.A);
            if (i.Op is Op.Call) functions.Add(i.A);
            if (i.Cases is not null) foreach (var c in i.Cases) labels.Add(c.Target);
        }

        var sb = new StringBuilder();
        sb.AppendLine($"; {sco.Name}.sco  flags={sco.Flags} signature=0x{sco.Signature:X8}");
        sb.AppendLine($"; code={sco.Code.Length} bytes, statics={sco.Statics.Length}, globals={sco.Globals.Length}");
        foreach (var i in code)
        {
            if (functions.Contains(i.Offset) || i.Op == Op.Enter) sb.AppendLine().AppendLine($"sub_{i.Offset:X}:");
            if (labels.Contains(i.Offset)) sb.AppendLine($"loc_{i.Offset:X}:");
            sb.Append($"  {i.Offset:X6}  {i.Op,-17}");
            sb.AppendLine(i.Op switch
            {
                Op.J or Op.Jz or Op.Jnz => $"loc_{i.A:X}",
                Op.Call => $"sub_{i.A:X}",
                Op.PushU8 or Op.PushS16 or Op.PushU32 => i.A.ToString(CultureInfo.InvariantCulture),
                Op.PushF => i.Float.ToString("R", CultureInfo.InvariantCulture),
                Op.Native => $"{Natives.Name(i.Hash)} args={i.A} rets={i.B}",
                Op.Enter => $"args={i.A} frame={i.B}",
                Op.Leave => $"args={i.A} rets={i.B}",
                Op.TextAssignString or Op.TextAssignInt or Op.TextAppendString or Op.TextAppendInt => $"size={i.A}",
                Op.String => $"\"{i.Text}\"",
                Op.Switch => string.Join(", ", i.Cases!.Select(c => $"{c.Value}=>loc_{c.Target:X}")),
                _ => "",
            });
        }
        return sb.ToString();
    }
}
