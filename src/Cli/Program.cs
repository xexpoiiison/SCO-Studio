using System.Diagnostics;
using ScoStudio.Core;
using ScoStudio.Core.Compiler;

try
{
    switch (args)
    {
        case ["verify", var game]:
            return Verify(game);
        case ["signatures", var game, var output]:
            return MineSignatures(game, output);
        case ["decompile" or "disassemble" or "decrypt", var input, var output, .. var rest] when rest.Length < 2:
            return Convert(args[0], input, output, rest is [var exe] ? exe : null);
        case ["compile", var source, var output, .. var rest] when rest.Length < 2:
            return Compile(source, output, rest is [var gameExe] ? gameExe : null);
        default:
            Console.WriteLine("""
                scostudio-cli compile     <script.ivs> <output.sco> [GTAIV.exe]
                scostudio-cli decompile   <script.sco | archive.img> <output folder> [GTAIV.exe]
                scostudio-cli disassemble <script.sco | archive.img> <output folder> [GTAIV.exe]
                scostudio-cli decrypt     <script.sco | archive.img> <output folder> [GTAIV.exe]
                scostudio-cli verify      <GTAIV folder>    check the decompiler against every script in the game

                GTAIV.exe is needed to read encrypted files. With it, compile writes an encrypted script, as the
                game's own are. Only the app installs scripts; this tool never writes to the game.
                """);
            return args.Length == 0 ? 0 : 2;
    }
}
catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
{
    Console.Error.WriteLine("Error: " + e.Message);
    return 1;
}

static int Compile(string source, string output, string? exe)
{
    if (Path.GetFullPath(source).Equals(Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase)) throw new IOException("The output would replace the source.");
    var result = ScriptCompiler.Compile(Path.GetFileNameWithoutExtension(source), File.ReadAllText(source));
    foreach (var d in result.Diagnostics) Console.Error.WriteLine(d);
    if (result.Script is not { } script) return 1;
    File.WriteAllBytes(output, exe is null ? script.ToPlainBytes() : script.ToEncryptedBytes(GameKey.FromExe(exe)));
    Console.WriteLine($"{script.Code.Length} bytes of code written to {output}");
    return 0;
}

static int Convert(string mode, string input, string output, string? exe)
{
    var key = exe is null ? null : GameKey.FromExe(exe);
    Directory.CreateDirectory(output);
    int done = 0, failed = 0;
    foreach (var (name, data) in ScriptSource.Scripts(input, key))
    {
        try
        {
            var sco = ScoFile.Load(name, data, key);
            string path = Path.Combine(output, sco.Name);
            if (mode == "decompile") File.WriteAllText(path + ".c", Decompiler.Run(sco).Text);
            else if (mode == "disassemble") File.WriteAllText(path + ".asm", Disassembler.Run(sco));
            // Never overwrite: the input itself may be in the output folder.
            else using (var file = new FileStream(path + ".sco", FileMode.CreateNew)) file.Write(sco.ToPlainBytes());
            done++;
        }
        catch (InvalidDataException e) { Console.Error.WriteLine($"{name}: {e.Message}"); failed++; }
    }
    Console.WriteLine($"{done} written to {output}" + (failed > 0 ? $", {failed} failed" : ""));
    return failed > 0 ? 1 : 0;
}

// Rebuilds data/signatures.txt. Only needed when the decompiler or the game changes.
static int MineSignatures(string game, string output)
{
    string exe = Path.Combine(game, "GTAIV.exe");
    var key = GameKey.FromExe(exe);
    var miner = new Signatures.Miner();
    foreach (string img in ScriptSource.FindArchives(game))
        foreach (var (name, data) in ScriptSource.Scripts(img, key)) miner.Add(Decompiler.Run(ScoFile.Load(name, data, key)));
    // The game registers each native with "push hash".
    var image = File.ReadAllBytes(exe);
    var registered = new HashSet<uint>();
    for (int i = 0; i + 5 <= image.Length; i++)
        if (image[i] == 0x68 && BitConverter.ToUInt32(image, i + 1) is var h && Natives.IsKnown(h)) registered.Add(h);
    File.WriteAllText(output, miner.Write(registered));
    Console.WriteLine($"{registered.Count} natives written to {output}");
    return 0;
}

static int Verify(string game)
{
    var key = GameKey.FromExe(Path.Combine(game, "GTAIV.exe"));
    int scripts = 0, functions = 0, gotos = 0, bad = 0, walked = 0, skipped = 0;
    var problems = new List<string>();
    var flow = new List<string>();
    var unknown = new HashSet<uint>();
    var clock = Stopwatch.StartNew();
    foreach (string img in ScriptSource.FindArchives(game))
        foreach (var (name, data) in ScriptSource.Scripts(img, key))
        {
            string where = $"{Path.GetRelativePath(game, img)}/{name}";
            scripts++;
            try
            {
                var result = Decompiler.Run(ScoFile.Load(name, data, key));
                functions += result.Functions.Count;
                gotos += result.Functions.Sum(f => Ast.Walk(f.Body).Count(s => s is Goto));
                foreach (var f in result.Functions)
                    switch (FlowCheck.Run(f))
                    {
                        case FlowCheck.Outcome.Match: walked++; break;
                        case FlowCheck.Outcome.Skipped: skipped++; break;
                        default: flow.Add($"{where}: {f.Name}: the output runs in a different order from the bytecode"); break;
                    }
                unknown.UnionWith(result.Functions.SelectMany(f => f.Code).Where(i => i.Op == Op.Native && !Natives.IsKnown(i.Hash)).Select(i => i.Hash));
                if (result.Problems.Count > 0) { bad++; problems.AddRange(result.Problems.Select(p => $"{where}: {p}")); }
            }
            catch (InvalidDataException e) { bad++; problems.Add($"{where}: {e.Message}"); }
        }
    foreach (string p in problems.Concat(flow).Take(40)) Console.WriteLine(p);
    Console.WriteLine($"{scripts} scripts, {functions} functions in {clock.Elapsed.TotalSeconds:F1}s");
    Console.WriteLine($"{scripts - bad} clean, {bad} with problems ({problems.Count} in total), {gotos} gotos, {unknown.Count} natives without a name");
    Console.WriteLine($"Run order: {walked} functions match the bytecode, {flow.Count} differ, {skipped} not checked (they contain gotos)");
    return bad == 0 && flow.Count == 0 ? 0 : 1;
}
