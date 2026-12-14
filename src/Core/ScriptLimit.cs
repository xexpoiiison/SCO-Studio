using System.Buffers.Binary;

namespace ScoStudio.Core;

/// <summary>How many scripts the game can know of, and raising that number.</summary>
/// <remarks>
/// When it starts, GTA IV sets aside room for 600 scripts: a pool of 600 entries and a streaming module of 600 slots, both
/// pushed as the number 600 by one function. Everything the streaming system keeps per entry is sized from the modules'
/// totals afterwards, so raising both numbers together is enough. The scripts of every archive the game loads count,
/// <c>script_network.img</c> included.
/// </remarks>
public static class ScriptLimit
{
    public const int Original = 600, Raised = 1024;

    // push 600 / call (the pool) / add esp, 8 / push 0 / push 0 / push 1 / push ...
    private static readonly byte?[] Pool = [0x68, 0x58, 0x02, 0x00, 0x00, 0xE8, null, null, null, null, 0x83, 0xC4, 0x08, 0x6A, 0x00, 0x6A, 0x00, 0x6A, 0x01, 0x68];
    // push 600 / push "sco" / push "Scripts" / call (the streaming system) / mov ecx, eax / call (add the module)
    private static readonly byte?[] Module = [0x68, 0x58, 0x02, 0x00, 0x00, 0x68, null, null, null, null, 0x68, null, null, null, null, 0xE8, null, null, null, null, 0x8B, 0xC8, 0xE8];

    public static string BackupPath(string exe) => exe + ".scostudio-backup";

    /// <summary>The number of scripts this copy of GTAIV.exe has room for.</summary>
    public static int Of(string exe)
    {
        var (pool, module) = Places(File.ReadAllBytes(exe));
        return pool.Value == module.Value ? pool.Value : throw new InvalidDataException("GTAIV.exe has been changed in a way SCO Studio does not know.");
    }

    /// <summary>Not used by the installer any more: the game closes itself soon after it starts when GTAIV.exe is changed. Raises the number to <see cref="Raised"/>, keeping a copy of the original exe. Does nothing if it is raised already.</summary>
    public static void Raise(string exe)
    {
        var bytes = File.ReadAllBytes(exe);
        var (pool, module) = Places(bytes);
        if (pool.Value == Raised && module.Value == Raised) return;
        if (pool.Value != Original || module.Value != Original) throw new InvalidDataException("GTAIV.exe has been changed in a way SCO Studio does not know.");
        if (!File.Exists(BackupPath(exe)))
        {
            File.Copy(exe, BackupPath(exe) + ".part", overwrite: true);
            File.Move(BackupPath(exe) + ".part", BackupPath(exe));
        }
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(pool.At + 1), Raised);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(module.At + 1), Raised);
        string partial = exe + ".part";
        File.WriteAllBytes(partial, bytes);
        if (Of(partial) != Raised) { File.Delete(partial); throw new InvalidDataException("Changing GTAIV.exe did not pass its check, so it was left as it was."); }
        File.Move(partial, exe, overwrite: true);
    }

    /// <summary>Puts the original exe back, if SCO Studio changed it.</summary>
    public static void Restore(string exe)
    {
        if (!File.Exists(BackupPath(exe))) return;
        if (Of(BackupPath(exe)) != Original) throw new InvalidDataException("The copy of GTAIV.exe that SCO Studio kept is not the original.");
        File.Copy(BackupPath(exe), exe + ".part", overwrite: true);
        File.Move(exe + ".part", exe, overwrite: true);
        File.Delete(BackupPath(exe));
    }

    private static ((int At, int Value) Pool, (int At, int Value) Module) Places(byte[] exe)
    {
        var pool = Find(exe, Pool);
        var module = Find(exe, Module);
        if (pool.Count != 1 || module.Count != 1 || module[0] - pool[0] is < 0 or > 0x80)
            throw new InvalidDataException("This version of GTAIV.exe is not one SCO Studio knows, so its script limit cannot be raised.");
        return ((pool[0], Value(pool[0])), (module[0], Value(module[0])));
        int Value(int at) => BinaryPrimitives.ReadInt32LittleEndian(exe.AsSpan(at + 1));
    }

    /// <summary>Where the pattern occurs, with the number it pushes being 600 or the raised one.</summary>
    private static List<int> Find(byte[] data, byte?[] pattern)
    {
        var found = new List<int>();
        for (int i = 0; i + pattern.Length <= data.Length; i++)
        {
            if (data[i] != 0x68) continue;
            int value = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(i + 1));
            if (value is not (Original or Raised)) continue;
            bool match = true;
            for (int j = 5; j < pattern.Length && match; j++) match = pattern[j] is not { } b || data[i + j] == b;
            if (match) found.Add(i);
        }
        return found;
    }
}
