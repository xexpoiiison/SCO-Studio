namespace ScoStudio.Core;

/// <summary>
/// The small plugin that lets the game hold more than 600 scripts. GTAIV.exe is never changed, because the game does not start
/// from a changed file. The plugin is a dinput8.dll, which the game loads at its start, and it raises the number in memory.
/// Its source is in the plugin folder of this project.
/// </summary>
public static class LimitPlugin
{
    public const string FileName = "dinput8.dll", LimitFile = "scostudio_limit.txt", Marker = "SCO Studio script limit plugin";
    private static readonly string[] Leftovers = ["scostudio_limit.log"];

    private static byte[] Bytes()
    {
        using var s = typeof(LimitPlugin).Assembly.GetManifestResourceStream("limit-plugin.dll") ?? throw new InvalidDataException("The plugin is missing from this copy of SCO Studio.");
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }

    /// <summary>True when the dinput8.dll in the game folder is ours.</summary>
    public static bool IsInstalled(string gameFolder) =>
        File.Exists(Path.Combine(gameFolder, FileName)) && File.ReadAllBytes(Path.Combine(gameFolder, FileName)).AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(Marker)) >= 0;

    /// <summary>False when another dinput8.dll is in the game folder, which this would replace.</summary>
    public static bool CanInstall(string gameFolder) => !File.Exists(Path.Combine(gameFolder, FileName)) || IsInstalled(gameFolder);

    /// <summary>Puts the plugin in the game folder, and the number of scripts the game may hold next to it.</summary>
    public static void Install(string gameFolder, int limit)
    {
        if (!CanInstall(gameFolder)) throw new InvalidDataException("There is a dinput8.dll in the game folder that is not SCO Studio's, so the script limit cannot be raised. Another mod uses it.");
        string path = Path.Combine(gameFolder, FileName), partial = path + ".part";
        byte[] bytes = Bytes();
        if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
        {
            File.WriteAllBytes(partial, bytes);
            File.Move(partial, path, overwrite: true);
        }
        File.WriteAllText(Path.Combine(gameFolder, LimitFile), limit.ToString());
    }

    /// <summary>Takes the plugin out again. Another dinput8.dll is left alone.</summary>
    public static void Remove(string gameFolder)
    {
        if (IsInstalled(gameFolder)) File.Delete(Path.Combine(gameFolder, FileName));
        File.Delete(Path.Combine(gameFolder, LimitFile));
        foreach (var f in Leftovers) File.Delete(Path.Combine(gameFolder, f));
    }
}
