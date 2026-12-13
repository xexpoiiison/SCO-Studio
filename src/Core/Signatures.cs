using System.Globalization;
using System.Text;

namespace ScoStudio.Core;

/// <param name="Parameters">One letter per word: i int, f float, s text, p pointer, ? unknown. Null when the count is unknown too.</param>
/// <param name="Returns">Words returned, or -1 when no script uses the native.</param>
public sealed record NativeSignature(string Name, uint Hash, string? Parameters, int Returns, bool ReturnsFloat)
{
    public override string ToString()
    {
        string result = Returns switch { < 0 => "?", 0 => "void", 1 => ReturnsFloat ? "float" : "int", 3 => "vec3", _ => $"struct{Returns}" };
        string args = Parameters is null ? "not used by any game script, so its parameters are unknown"
            : string.Join(", ", Parameters.Select(c => c switch { 'i' => "int", 'f' => "float", 's' => "char*", 'p' => "pointer", _ => "any" }));
        return $"{result} {Name}({args})";
    }
}

/// <summary>What each native takes and returns, learned from how the game's own scripts call it.</summary>
public static class Signatures
{
    private static readonly Dictionary<string, NativeSignature> Table = Load();

    public static IEnumerable<NativeSignature> All => Table.Values;
    public static NativeSignature? Find(string name) => Table.GetValueOrDefault(name);

    /// <summary>The hash of a name. Game versions before 1.2 use this for natives, and every version uses it for models.</summary>
    public static uint HashName(string name)
    {
        uint h = 0;
        foreach (char c in name.ToLowerInvariant()) { h += (byte)c; h += h << 10; h ^= h >> 6; }
        h += h << 3; h ^= h >> 11; h += h << 15;
        return h;
    }

    private static Dictionary<string, NativeSignature> Load()
    {
        using var reader = new StreamReader(typeof(Signatures).Assembly.GetManifestResourceStream("signatures.txt")!, Encoding.UTF8);
        var table = new Dictionary<string, NativeSignature>();
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line[0] == '#') continue;
            var p = line.Split(' ');
            table[p[0]] = new NativeSignature(p[0], uint.Parse(p[1], NumberStyles.HexNumber),
                p[3] == "-" ? null : p[3] == "." ? "" : p[3], p[2] == "-" ? -1 : int.Parse(p[2].TrimEnd('f'), CultureInfo.InvariantCulture), p[2].EndsWith('f'));
        }
        return table;
    }

    /// <summary>Rebuilds the table from a set of decompiled scripts.</summary>
    public sealed class Miner
    {
        private sealed class Votes
        {
            public readonly Dictionary<(int Args, int Returns), int> Shapes = [];
            public readonly Dictionary<(int Slot, char Type), int> Types = [];
            public int FloatUses;
        }

        private readonly Dictionary<uint, Votes> _votes = [];

        public void Add(DecompileResult script)
        {
            char TypeOf(Expr e) => e switch
            {
                FloatConst => 'f', StringConst => 's', AddressOf => 'p',
                IntConst { Value: not 0 } => 'i',
                Unary { Op: Op.I2F or Op.FNeg } => 'f',
                Binary { Op: >= Op.FAdd and <= Op.FMod } => 'f',
                Read { Count: 1, Source: Variable v } => script.Types.Of(v) switch { ValueType.Float => 'f', ValueType.String => 's', ValueType.Pointer => 'p', ValueType.Int => 'i', _ => '?' },
                _ => '?',
            };
            void FloatUse(Expr e) { if (e is NativeCall n) For(n.Hash).FloatUses++; }

            foreach (var s in script.Functions.SelectMany(f => Ast.Walk(f.Body)))
            {
                if (s is Assign { Target: Variable v } a && script.Types.Of(v) == ValueType.Float) FloatUse(a.Value);
                foreach (var e in Ast.Expressions(s).SelectMany(Ast.Walk))
                {
                    if (e is Binary { Op: (>= Op.FAdd and <= Op.FMod) or (>= Op.FEq and <= Op.FLe) } b) { FloatUse(b.Left); FloatUse(b.Right); }
                    if (e is not NativeCall call) continue;
                    var votes = For(call.Hash);
                    int slot = 0;
                    foreach (var arg in call.Args)
                    {
                        // Multi-word arguments are positions and directions.
                        for (int w = 0; w < arg.Words; w++, slot++)
                        {
                            char t = arg is Pack pack && pack.Items.Count == arg.Words ? TypeOf(pack.Items[w]) : arg.Words == 3 ? 'f' : TypeOf(arg);
                            if (t != '?') votes.Types[(slot, t)] = votes.Types.GetValueOrDefault((slot, t)) + 1;
                        }
                    }
                    votes.Shapes[(slot, call.Returns)] = votes.Shapes.GetValueOrDefault((slot, call.Returns)) + 1;
                }
            }
        }

        private Votes For(uint hash) => _votes.TryGetValue(hash, out var v) ? v : _votes[hash] = new Votes();

        /// <param name="registered">Hashes the game's executable really defines.</param>
        public string Write(ISet<uint> registered)
        {
            var text = new StringBuilder("# name, hash (game version 1.2), words returned (f = float), parameter types. See Signatures.cs. Made by `scostudio-cli signatures`.\n");
            foreach (var group in registered.Where(Natives.IsKnown).GroupBy(Natives.Name).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                uint hash = group.OrderByDescending(_votes.ContainsKey).First();
                text.Append(group.Key).Append(' ').Append(hash.ToString("X8")).Append(' ');
                if (!_votes.TryGetValue(hash, out var v)) { text.Append("- -\n"); continue; }
                var (args, returns) = v.Shapes.MaxBy(s => s.Value).Key;
                var types = Enumerable.Range(0, args).Select(slot => v.Types.Where(t => t.Key.Slot == slot).OrderByDescending(t => t.Value).Select(t => t.Key.Type).FirstOrDefault('?'));
                text.Append(returns).Append(returns == 1 && v.FloatUses > 0 ? "f " : " ").Append(args == 0 ? "." : string.Concat(types)).Append('\n');
            }
            return text.ToString();
        }
    }
}
