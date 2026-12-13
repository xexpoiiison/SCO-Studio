using System.Globalization;
using System.Text;

namespace ScoStudio.Core;

public static class Natives
{
    private static readonly Dictionary<uint, string> Names = LoadTable();

    public static bool IsKnown(uint hash) => Names.ContainsKey(hash);
    public static string Name(uint hash) => Names.TryGetValue(hash, out var n) ? n : $"unk_0x{hash:X8}";

    private static Dictionary<uint, string> LoadTable()
    {
        using var stream = typeof(Natives).Assembly.GetManifestResourceStream("natives.txt")!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var table = new Dictionary<uint, string>();
        while (reader.ReadLine() is { } line)
        {
            if (line.Length < 10 || line[0] == '#') continue;
            table[uint.Parse(line.AsSpan(0, 8), NumberStyles.HexNumber)] = line[9..].Trim();
        }
        return table;
    }
}
