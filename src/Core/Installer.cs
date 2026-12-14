using ScoStudio.Core.Compiler;

namespace ScoStudio.Core;

/// <summary>What installing did with the extra scripts.</summary>
public sealed record InstallResult(int Added, IReadOnlyList<string> Skipped, string? Warning = null);

/// <summary>Puts a compiled script into the game and takes it out again.</summary>
/// <remarks>
/// The script takes the place of ambDebug, a leftover developer script that only fills debug menus missing from the released
/// game. The main script is changed to keep it running; see <see cref="Launcher"/>. Extra scripts that the script starts
/// itself are added to the archive under their own names, as many as the game has room for: it holds 600 scripts. The limit
/// cannot be raised in GTAIV.exe, because the game closes itself soon after it starts when that file is changed.
/// Nothing is changed in place: a new archive is written next to the old one, checked, and then swapped in.
/// </remarks>
public sealed class Installer
{
    public const string Slot = "ambdebug.sco", Main = "main.sco";
    /// <summary>Slots left free, so that the game never runs at exactly its limit.</summary>
    public const int Spare = 10;
    private string[] Changed => [SlotName, Main];

    /// <summary>
    /// What each episode needs. The episodes are played from the same GTAIV.exe, and the game loads the scripts of GTA IV together
    /// with those of the episode, all of them counting towards its 600. Each has its own archive, and its own main script.
    /// <c>Slot</c> is the leftover developer script that our script takes the place of: The Lost and Damned has no ambDebug.
    /// <c>Taken</c> are the stack sizes the episode's scripts use, which ours must not take.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, (string Slot, int[] Taken)> Episodes = new Dictionary<string, (string, int[])>
    {
        ["TBoGT"] = ("ambdebug.sco", [2024]),
        ["TLAD"] = ("creator_debug.sco", [2024]),
    };

    /// <summary>The script of the archive that ours takes the place of.</summary>
    public string SlotName { get; } = Slot;

    /// <summary>The folder name of the episode this installs into, or null for GTA IV.</summary>
    public string? Episode { get; }

    private readonly byte[] _key;
    private readonly string? _game;
    /// <summary>The folder with the game's data: the game folder, or the folder of an episode.</summary>
    private readonly string? _root;
    private readonly int[]? _taken;

    /// <summary>The game's folder, or null for an archive outside one.</summary>
    public string? GameFolder => _game;

    public string ArchivePath { get; }
    public string BackupPath => ArchivePath + ".scostudio-backup";
    /// <summary>Lists the extra scripts that were added, one name a line.</summary>
    public string AddedPath => ArchivePath + ".scostudio-added";
    private string? Exe => _game is null ? null : Path.Combine(_game, "GTAIV.exe");

    /// <summary>For the game itself, or for an episode when its folder name is given: "TBoGT". Each has its own script archive.</summary>
    public Installer(string gameFolder, byte[] key, string? episode = null)
        : this(key, Path.Combine(episode is null ? gameFolder : Path.Combine(gameFolder, episode), "common", "data", "cdimages", "script.img"), gameFolder, episode is null ? gameFolder : Path.Combine(gameFolder, episode))
    {
        if (episode is not null)
        {
            if (!Episodes.TryGetValue(episode, out var e)) throw new ArgumentException($"There is no support for the episode {episode}.", nameof(episode));
            (SlotName, _taken, Episode) = (e.Slot, e.Taken, episode);
        }
    }

    private Installer(byte[] key, string archivePath, string? game, string? root = null)
    {
        _key = key;
        _game = game;
        _root = root ?? game;
        ArchivePath = archivePath;
        if (!File.Exists(archivePath)) throw new FileNotFoundException($"The game's script archive is missing: {archivePath}");
    }

    /// <summary>For an archive outside a game folder. The script limit is left alone.</summary>
    public static Installer ForArchive(string archivePath, byte[] key) => new(key, archivePath, null);

    /// <summary>True while our script is in the game.</summary>
    public bool IsInstalled => File.Exists(BackupPath) && !Read(ArchivePath, SlotName).AsSpan().SequenceEqual(Read(BackupPath, SlotName));

    /// <summary>True when the installed script was put there by a version that did not start it after loading a save.</summary>
    public bool IsOutdated => IsInstalled && Read(ArchivePath, Main).AsSpan().SequenceEqual(Read(BackupPath, Main));

    /// <summary>The extra scripts in the game now.</summary>
    public IReadOnlyList<string> Added => File.Exists(AddedPath) ? File.ReadAllLines(AddedPath).Where(l => l.Length > 0).ToList() : [];

    /// <summary>Which native hashes this copy of the game uses, judged by its own scripts.</summary>
    public NativeHashes Hashes =>
        Instruction.DecodeAll(Original(SlotName).Code).Any(i => i.Op == Op.Native && i.Hash == Signatures.HashName("WAIT")) ? NativeHashes.Legacy : NativeHashes.Current;

    /// <summary>
    /// Installs the script, and the extra scripts in place of any added before. An extra script is left out when it uses
    /// natives the game does not have, when it has the name of one of the game's own scripts, or when another one already has
    /// its name; <see cref="InstallResult.Skipped"/> says why.
    /// </summary>
    /// <param name="maxExtras">At most this many extra scripts, so that every game can be given the same ones.</param>
    /// <param name="raiseLimit">Also puts <see cref="LimitPlugin"/> in the game folder, so that the game can hold more than 600 scripts.</param>
    public InstallResult Install(ScoFile script, IReadOnlyList<ScoFile>? extras = null, int? maxExtras = null, bool raiseLimit = false)
    {
        var hashes = Hashes;
        // An episode's scripts all carry the episode's own signature, and the episode does not take scripts that carry another.
        uint? signature = _root != _game ? Original(Main).Signature : null;
        ScoFile Sign(ScoFile s) => signature is { } sig ? s.WithSignature(sig) : s;
        script = Sign(script);
        var main = Launcher.Patch(Original(Main), Path.GetFileNameWithoutExtension(SlotName), hashes, Launcher.StackFor(script, _taken));
        var before = Added.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var games = ImgArchive.Open(File.Exists(BackupPath) ? BackupPath : ArchivePath, _key).Entries
            .Select(e => e.Name).Where(n => !before.Contains(n)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var added = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var skipped = new List<string>();
        // The scripts the game loads at once: the ones in its other archives, those of GTA IV too when this is an episode, and ours.
        // A script of GTA IV that an episode has the name of counts once. Names of the extras of GTA IV, which an episode loads as well, are free.
        var others = Exe is null ? [] : OtherNames();
        var counted = new HashSet<string>(others, StringComparer.OrdinalIgnoreCase);
        counted.UnionWith(games.Where(n => n.EndsWith(".sco", StringComparison.OrdinalIgnoreCase)));
        bool plugin = raiseLimit && _game is not null && LimitPlugin.CanInstall(_game);
        int gameLimit = _game is null ? ScriptLimit.Original : plugin ? ScriptLimit.Tested : ScriptLimit.InGame(_game);
        int limit = Exe is null ? int.MaxValue : gameLimit - Spare;
        string? warning = counted.Count > limit
            ? $"With the scripts that the game already loads there are {counted.Count}, and the game holds {gameLimit}. " + (_root != _game ? "Remove the extra scripts from GTA IV, since an episode loads those as well." : "")
            : null;
        foreach (var extra in extras ?? [])
        {
            string name = extra.Name + ".sco";
            if (maxExtras is { } most && added.Count >= most && !games.Contains(name) && !added.ContainsKey(name)) { skipped.Add($"{extra.Name}: left out so that every game gets the same {most} scripts"); continue; }
            if (!counted.Contains(name) && counted.Count >= limit && !games.Contains(name) && !added.ContainsKey(name)) { skipped.Add($"{extra.Name}: no room, the game holds {gameLimit} scripts and {Spare} are kept free"); continue; }
            if (games.Contains(name)) { skipped.Add($"{extra.Name}: one of the game's own scripts has this name"); continue; }
            if (added.ContainsKey(name)) { skipped.Add($"{extra.Name}: there is another script with this name"); continue; }
            try { added[name] = Sign(extra.For(hashes)).ToEncryptedBytes(_key); counted.Add(name); }
            catch (InvalidDataException e) { skipped.Add($"{extra.Name}: {e.Message}"); }
        }

        if (Exe is { } exe) ScriptLimit.Restore(exe); // puts back a GTAIV.exe that an earlier version of SCO Studio changed

        if (!File.Exists(BackupPath))
        {
            string partial = BackupPath + ".part";
            File.Copy(ArchivePath, partial, overwrite: true);
            File.Move(partial, BackupPath);
        }
        var changes = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase) { [SlotName] = script.ToEncryptedBytes(_key), [Main] = main.ToEncryptedBytes(_key) };
        foreach (var name in before) changes[name] = null;
        foreach (var (name, data) in added) changes[name] = data;
        Swap(changes);
        File.WriteAllLines(AddedPath, added.Keys);
        if (_game is { } game)
        {
            if (plugin && added.Count > 0) LimitPlugin.Install(game, ScriptLimit.Raised);
            else if (!AnyExtras(game)) LimitPlugin.Remove(game);
        }
        return new InstallResult(added.Count, skipped, warning);
    }

    public void Uninstall()
    {
        if (!File.Exists(BackupPath)) throw new InvalidDataException("Nothing is installed.");
        var added = Added;
        if (SameOtherwise(ArchivePath, BackupPath, [.. Changed, .. added]))
        {
            string partial = ArchivePath + ".part";
            File.Copy(BackupPath, partial, overwrite: true);
            File.Move(partial, ArchivePath, overwrite: true);
        }
        // Another tool has changed the archive since. Keep its changes and only take ours out.
        else
        {
            var changes = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in Changed) changes[n] = Read(BackupPath, n);
            foreach (var n in added) changes[n] = null;
            Swap(changes);
        }
        File.Delete(BackupPath);
        File.Delete(AddedPath);
        if (Exe is { } exe) ScriptLimit.Restore(exe);
        if (_game is { } game && !AnyExtras(game)) LimitPlugin.Remove(game);
    }

    /// <summary>True while extra scripts of ours are in GTA IV or in an episode, which need the plugin.</summary>
    public static bool AnyExtras(string game) =>
        new[] { game }.Concat(Episodes.Keys.Select(e => Path.Combine(game, e)))
            .Select(root => Path.Combine(root, "common", "data", "cdimages", "script.img.scostudio-added"))
            .Any(f => File.Exists(f) && File.ReadAllLines(f).Any(l => l.Length > 0));

    /// <summary>
    /// How many extra scripts this game has room for, with nothing of ours counted: the limit, less the scripts the game loads
    /// by itself and the ones kept free. Giving every game the smallest of these makes the same scripts work in all of them.
    /// </summary>
    public int Room(bool raiseLimit)
    {
        if (Exe is null) return int.MaxValue;
        var counted = new HashSet<string>(OtherNames(), StringComparer.OrdinalIgnoreCase);
        var before = Added.ToHashSet(StringComparer.OrdinalIgnoreCase);
        counted.UnionWith(ImgArchive.Open(File.Exists(BackupPath) ? BackupPath : ArchivePath, _key).Entries
            .Select(e => e.Name).Where(n => !before.Contains(n) && n.EndsWith(".sco", StringComparison.OrdinalIgnoreCase)));
        bool plugin = raiseLimit && LimitPlugin.CanInstall(_game!);
        return Math.Max(0, (plugin ? ScriptLimit.Tested : ScriptLimit.InGame(_game!)) - Spare - counted.Count);
    }

    private ScoFile Original(string name) => ScoFile.Load(name, Read(File.Exists(BackupPath) ? BackupPath : ArchivePath, name), _key);

    /// <summary>The names of the scripts in the game's other archives, which are loaded with ours and count towards its limit too. For an episode, those of GTA IV are among them.</summary>
    private HashSet<string> OtherNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in new[] { _game, _root }.Where(r => r is not null).Distinct()) NamesIn(root!, names);
        return names;
    }

    private void NamesIn(string root, HashSet<string> names)
    {
        string list = Path.Combine(root, "common", "data", "images.txt");
        if (!File.Exists(list)) return;
        foreach (var line in File.ReadLines(list))
        {
            string path = line.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            // The game lists "commonimg:/data/cdimages/script"; an episode lists "common/data/cdimages/script".
            string? img = path.StartsWith("commonimg:/") ? Path.Combine(root, "common", path[11..].Replace('/', Path.DirectorySeparatorChar) + ".img")
                : path.StartsWith("platformimg:/") ? Path.Combine(root, "pc", path[13..].Replace('/', Path.DirectorySeparatorChar) + ".img")
                : path.StartsWith("common/") || path.StartsWith("pc/") ? Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar) + ".img") : null;
            if (img is null || !File.Exists(img) || Path.GetFullPath(img).Equals(Path.GetFullPath(ArchivePath), StringComparison.OrdinalIgnoreCase)) continue;
            // The extra scripts of ours that are in that archive are not counted: how many there are is what is being decided.
            var ours = File.Exists(img + ".scostudio-added") ? File.ReadAllLines(img + ".scostudio-added").ToHashSet(StringComparer.OrdinalIgnoreCase) : [];
            try { foreach (var e in ImgArchive.Open(img, _key).Entries.Where(e => e.Name.EndsWith(".sco", StringComparison.OrdinalIgnoreCase) && !ours.Contains(e.Name))) names.Add(e.Name); }
            catch (InvalidDataException) { }
        }
    }

    private void Swap(Dictionary<string, byte[]?> changes)
    {
        string partial = ArchivePath + ".part";
        try
        {
            ImgArchive.Rebuild(ArchivePath, partial, changes, _key);
            var after = ImgArchive.Open(partial, _key);
            bool right = changes.All(c => after.Entries.FirstOrDefault(e => e.Name.Equals(c.Key, StringComparison.OrdinalIgnoreCase)) is var e
                && (c.Value is null ? e is null : e is not null && after.Read(e).AsSpan().SequenceEqual(c.Value)));
            if (!right || !SameOtherwise(ArchivePath, partial, changes.Keys))
                throw new InvalidDataException("The new archive did not pass its check, so the game was left as it was.");
            File.Move(partial, ArchivePath, overwrite: true);
        }
        finally { File.Delete(partial); }
    }

    private byte[] Read(string path, string name)
    {
        var archive = ImgArchive.Open(path, _key);
        var entry = archive.Entries.FirstOrDefault(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException($"This version of the game has no {name}, which is needed to install a script.");
        return archive.Read(entry);
    }

    /// <summary>Compares two archives, leaving out the entries named.</summary>
    private bool SameOtherwise(string a, string b, IEnumerable<string> leaveOut)
    {
        var skip = leaveOut.ToHashSet(StringComparer.OrdinalIgnoreCase);
        ImgArchive first = ImgArchive.Open(a, _key), second = ImgArchive.Open(b, _key);
        var x = first.Entries.Where(e => !skip.Contains(e.Name)).ToList();
        var y = second.Entries.Where(e => !skip.Contains(e.Name)).ToList();
        return x.Count == y.Count && x.Zip(y).All(p => p.First.Name == p.Second.Name
            && p.First.Size == p.Second.Size && first.Read(p.First).AsSpan().SequenceEqual(second.Read(p.Second)));
    }
}
