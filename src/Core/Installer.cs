using ScoStudio.Core.Compiler;

namespace ScoStudio.Core;

/// <summary>What installing did with the extra scripts.</summary>
public sealed record InstallResult(int Added, IReadOnlyList<string> Skipped);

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
    private static readonly string[] Changed = [Slot, Main];

    private readonly byte[] _key;
    private readonly string? _game;

    public string ArchivePath { get; }
    public string BackupPath => ArchivePath + ".scostudio-backup";
    /// <summary>Lists the extra scripts that were added, one name a line.</summary>
    public string AddedPath => ArchivePath + ".scostudio-added";
    private string? Exe => _game is null ? null : Path.Combine(_game, "GTAIV.exe");

    public Installer(string gameFolder, byte[] key) : this(key, Path.Combine(gameFolder, "common", "data", "cdimages", "script.img"), gameFolder) { }

    private Installer(byte[] key, string archivePath, string? game)
    {
        _key = key;
        _game = game;
        ArchivePath = archivePath;
        if (!File.Exists(archivePath)) throw new FileNotFoundException($"The game's script archive is missing: {archivePath}");
    }

    /// <summary>For an archive outside a game folder. The script limit is left alone.</summary>
    public static Installer ForArchive(string archivePath, byte[] key) => new(key, archivePath, null);

    /// <summary>True while our script is in the game.</summary>
    public bool IsInstalled => File.Exists(BackupPath) && !Read(ArchivePath, Slot).AsSpan().SequenceEqual(Read(BackupPath, Slot));

    /// <summary>True when the installed script was put there by a version that did not start it after loading a save.</summary>
    public bool IsOutdated => IsInstalled && Read(ArchivePath, Main).AsSpan().SequenceEqual(Read(BackupPath, Main));

    /// <summary>The extra scripts in the game now.</summary>
    public IReadOnlyList<string> Added => File.Exists(AddedPath) ? File.ReadAllLines(AddedPath).Where(l => l.Length > 0).ToList() : [];

    /// <summary>Which native hashes this copy of the game uses, judged by its own scripts.</summary>
    public NativeHashes Hashes =>
        Instruction.DecodeAll(Original(Slot).Code).Any(i => i.Op == Op.Native && i.Hash == Signatures.HashName("WAIT")) ? NativeHashes.Legacy : NativeHashes.Current;

    /// <summary>
    /// Installs the script, and the extra scripts in place of any added before. An extra script is left out when it uses
    /// natives the game does not have, when it has the name of one of the game's own scripts, or when another one already has
    /// its name; <see cref="InstallResult.Skipped"/> says why.
    /// </summary>
    public InstallResult Install(ScoFile script, IReadOnlyList<ScoFile>? extras = null)
    {
        var hashes = Hashes;
        var main = Launcher.Patch(Original(Main), Path.GetFileNameWithoutExtension(Slot), hashes, Launcher.StackFor(script));
        var before = Added.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var games = ImgArchive.Open(File.Exists(BackupPath) ? BackupPath : ArchivePath, _key).Entries
            .Select(e => e.Name).Where(n => !before.Contains(n)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var added = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var skipped = new List<string>();
        int room = Exe is null ? int.MaxValue : ScriptLimit.Original - Spare - OtherScripts() - games.Count(n => n.EndsWith(".sco", StringComparison.OrdinalIgnoreCase));
        foreach (var extra in extras ?? [])
        {
            string name = extra.Name + ".sco";
            if (added.Count >= room && !games.Contains(name) && !added.ContainsKey(name)) { skipped.Add($"{extra.Name}: no room, the game holds {ScriptLimit.Original} scripts and {Spare} are kept free"); continue; }
            if (games.Contains(name)) { skipped.Add($"{extra.Name}: one of the game's own scripts has this name"); continue; }
            if (added.ContainsKey(name)) { skipped.Add($"{extra.Name}: there is another script with this name"); continue; }
            try { added[name] = extra.For(hashes).ToEncryptedBytes(_key); }
            catch (InvalidDataException e) { skipped.Add($"{extra.Name}: {e.Message}"); }
        }

        if (Exe is { } exe) ScriptLimit.Restore(exe); // puts back a GTAIV.exe that an earlier version of SCO Studio changed

        if (!File.Exists(BackupPath))
        {
            string partial = BackupPath + ".part";
            File.Copy(ArchivePath, partial, overwrite: true);
            File.Move(partial, BackupPath);
        }
        var changes = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase) { [Slot] = script.ToEncryptedBytes(_key), [Main] = main.ToEncryptedBytes(_key) };
        foreach (var name in before) changes[name] = null;
        foreach (var (name, data) in added) changes[name] = data;
        Swap(changes);
        File.WriteAllLines(AddedPath, added.Keys);
        return new InstallResult(added.Count, skipped);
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
    }

    private ScoFile Original(string name) => ScoFile.Load(name, Read(File.Exists(BackupPath) ? BackupPath : ArchivePath, name), _key);

    /// <summary>The scripts in the game's other archives, which count towards its limit too.</summary>
    private int OtherScripts()
    {
        int count = 0;
        string list = Path.Combine(_game!, "common", "data", "images.txt");
        if (!File.Exists(list)) return 0;
        foreach (var line in File.ReadLines(list))
        {
            string path = line.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            string? folder = path.StartsWith("commonimg:/") ? "common" : path.StartsWith("platformimg:/") ? "pc" : null;
            if (folder is null) continue;
            string img = Path.Combine(_game!, folder, path[(path.IndexOf(":/") + 2)..].Replace('/', Path.DirectorySeparatorChar) + ".img");
            if (!File.Exists(img) || Path.GetFullPath(img).Equals(Path.GetFullPath(ArchivePath), StringComparison.OrdinalIgnoreCase)) continue;
            try { count += ImgArchive.Open(img, _key).Entries.Count(e => e.Name.EndsWith(".sco", StringComparison.OrdinalIgnoreCase)); }
            catch (InvalidDataException) { }
        }
        return count;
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
