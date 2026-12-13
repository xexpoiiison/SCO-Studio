namespace ScoStudio.Core;

public static class ScriptSource
{
    /// <summary>Yields the script files in an .img archive, or the single .sco itself.</summary>
    public static IEnumerable<(string Name, byte[] Data)> Scripts(string path, byte[]? key)
    {
        if (Path.GetExtension(path).Equals(".img", StringComparison.OrdinalIgnoreCase))
        {
            var archive = ImgArchive.Open(path, key);
            foreach (var entry in archive.Entries.Where(IsScript)) yield return (entry.Name, archive.Read(entry));
        }
        else yield return (Path.GetFileName(path), File.ReadAllBytes(path));
    }

    public static bool IsScript(ImgEntry e) => e.Name.EndsWith(".sco", StringComparison.OrdinalIgnoreCase);

    /// <summary>The script archives of the base game and both episodes.</summary>
    public static IEnumerable<string> FindArchives(string gameFolder) =>
        new[] { "", "TLAD", "TBoGT" }
            .SelectMany(e => new[] { "script.img", "script_network.img" }.Select(n => Path.Combine(gameFolder, e, "common", "data", "cdimages", n)))
            .Where(File.Exists);
}
