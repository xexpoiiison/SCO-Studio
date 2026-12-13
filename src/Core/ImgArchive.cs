using System.Buffers.Binary;
using System.Text;

namespace ScoStudio.Core;

public sealed record ImgEntry(string Name, long Offset, int Size);

/// <summary>Read-only access to a GTA IV version 3 IMG archive.</summary>
public sealed class ImgArchive
{
    private const uint Magic = 0xA94E2A52;
    private const int HeaderSize = 20, EntrySize = 16, BlockSize = 0x800;

    public string Path { get; }
    public IReadOnlyList<ImgEntry> Entries { get; }

    private ImgArchive(string path, List<ImgEntry> entries) { Path = path; Entries = entries; }

    public static ImgArchive Open(string path, byte[]? key)
    {
        using var file = OpenShared(path);
        var header = ReadExactly(file, HeaderSize);
        bool encrypted = BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic;
        if (encrypted)
        {
            if (key is null) throw new InvalidDataException("This archive is encrypted: choose your GTAIV.exe first.");
            // Only the first 16 bytes form a whole AES block.
            header = RageCrypto.Decrypt(header, key);
        }
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic || BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4)) != 3)
            throw new InvalidDataException("Not a GTA IV (version 3) IMG archive.");

        int count = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8));
        int tableSize = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(12));
        if (count < 0 || tableSize < (long)count * EntrySize || tableSize > file.Length)
            throw new InvalidDataException("The archive's table of contents is damaged.");

        var table = ReadExactly(file, tableSize);
        if (encrypted) table = RageCrypto.Decrypt(table, key!);

        var entries = new List<ImgEntry>(count);
        int namePos = count * EntrySize;
        for (int i = 0; i < count; i++)
        {
            var e = table.AsSpan(i * EntrySize, EntrySize);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(e);
            long offset = (long)BinaryPrimitives.ReadUInt32LittleEndian(e[8..]) * BlockSize;
            int blocks = BinaryPrimitives.ReadUInt16LittleEndian(e[12..]);
            int flags = BinaryPrimitives.ReadUInt16LittleEndian(e[14..]);
            // Resource entries keep RSC flags where the size would be.
            if ((size & 0xC0000000) != 0) size = (uint)(blocks * BlockSize - (flags & 0x7FF));

            int end = Array.IndexOf(table, (byte)0, namePos);
            if (end < 0) end = table.Length;
            entries.Add(new ImgEntry(Encoding.ASCII.GetString(table, namePos, end - namePos), offset, (int)size));
            namePos = Math.Min(end + 1, table.Length);
        }
        return new ImgArchive(path, entries);
    }

    public byte[] Read(ImgEntry entry)
    {
        using var file = OpenShared(Path);
        if (entry.Offset + entry.Size > file.Length) throw new InvalidDataException($"'{entry.Name}' runs past the end of the archive.");
        file.Position = entry.Offset;
        return ReadExactly(file, entry.Size);
    }

    /// <summary>Changes the contents of one entry. The table keeps its layout and encryption.</summary>
    public static void Replace(string path, string name, byte[] data, byte[] key)
    {
        int index = Open(path, key).Entries.ToList().FindIndex(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (index < 0) throw new InvalidDataException($"'{name}' is not in the archive.");
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);

        var header = ReadExactly(file, HeaderSize);
        bool encrypted = BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic;
        if (encrypted) header = RageCrypto.Decrypt(header, key);
        var table = ReadExactly(file, BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(12)));
        if (encrypted) table = RageCrypto.Decrypt(table, key);

        var e = table.AsSpan(index * EntrySize, EntrySize);
        long offset = (long)BinaryPrimitives.ReadUInt32LittleEndian(e[8..]) * BlockSize;
        int oldBlocks = BinaryPrimitives.ReadUInt16LittleEndian(e[12..]);
        int blocks = (data.Length + BlockSize - 1) / BlockSize;
        // Too big for its place: move it to the end, unless it is already there.
        if (blocks > oldBlocks && offset + (long)oldBlocks * BlockSize < file.Length) offset = (file.Length + BlockSize - 1) / BlockSize * BlockSize;

        int flags = BinaryPrimitives.ReadUInt16LittleEndian(e[14..]);
        BinaryPrimitives.WriteUInt32LittleEndian(e, (uint)data.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(e[8..], (uint)(offset / BlockSize));
        BinaryPrimitives.WriteUInt16LittleEndian(e[12..], checked((ushort)blocks));
        BinaryPrimitives.WriteUInt16LittleEndian(e[14..], (ushort)((flags & ~0x7FF) | (blocks * BlockSize - data.Length)));

        var padded = new byte[blocks * BlockSize];
        data.CopyTo(padded, 0);
        file.Position = offset;
        file.Write(padded);
        file.Position = HeaderSize;
        file.Write(encrypted ? RageCrypto.Encrypt(table, key) : table);
    }

    /// <summary>
    /// Writes a new archive to <paramref name="target"/>: <paramref name="source"/> with entries changed, removed (null) or
    /// added (a name it does not have, put at the end). The other entries keep their order and contents, and the table its
    /// encryption. A new entry is described like the archive's other entries of the same kind.
    /// </summary>
    public static void Rebuild(string source, string target, IReadOnlyDictionary<string, byte[]?> changes, byte[] key)
    {
        using var src = OpenShared(source);
        var header = ReadExactly(src, HeaderSize);
        bool encrypted = BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic;
        if (encrypted) header = RageCrypto.Decrypt(header, key);
        int count = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8));
        int tableSize = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(12));
        var table = ReadExactly(src, tableSize);
        if (encrypted) table = RageCrypto.Decrypt(table, key);

        var rows = new List<(string Name, byte[] Entry, byte[] Data)>();
        int namePos = count * EntrySize;
        for (int i = 0; i < count; i++)
        {
            int end = Array.IndexOf(table, (byte)0, namePos);
            if (end < 0) end = table.Length;
            string name = Encoding.ASCII.GetString(table, namePos, end - namePos);
            namePos = Math.Min(end + 1, table.Length);
            var entry = table.AsSpan(i * EntrySize, EntrySize).ToArray();
            long offset = (long)BinaryPrimitives.ReadUInt32LittleEndian(entry.AsSpan(8)) * BlockSize;
            int blocks = BinaryPrimitives.ReadUInt16LittleEndian(entry.AsSpan(12));
            src.Position = offset;
            rows.Add((name, entry, ReadExactly(src, blocks * BlockSize)));
        }

        static byte[] Describe(byte[] like, byte[] data)
        {
            var entry = (byte[])like.Clone();
            int blocks = (data.Length + BlockSize - 1) / BlockSize;
            int flags = BinaryPrimitives.ReadUInt16LittleEndian(entry.AsSpan(14));
            BinaryPrimitives.WriteUInt32LittleEndian(entry, (uint)data.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(12), checked((ushort)blocks));
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(14), (ushort)((flags & ~0x7FF) | (blocks * BlockSize - data.Length)));
            return entry;
        }
        static byte[] Padded(byte[] data) { var p = new byte[(data.Length + BlockSize - 1) / BlockSize * BlockSize]; data.CopyTo(p, 0); return p; }

        var known = rows.Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var output = new List<(string Name, byte[] Entry, byte[] Data)>();
        foreach (var row in rows)
        {
            if (!changes.TryGetValue(row.Name, out var data)) output.Add(row);
            else if (data is not null) output.Add((row.Name, Describe(row.Entry, data), Padded(data)));
        }
        foreach (var (name, data) in changes.Where(c => !known.Contains(c.Key)))
        {
            if (data is null) continue;
            string kind = System.IO.Path.GetExtension(name);
            var like = rows.FirstOrDefault(r => System.IO.Path.GetExtension(r.Name).Equals(kind, StringComparison.OrdinalIgnoreCase)).Entry
                ?? throw new InvalidDataException($"The archive has no entry like '{name}' to describe it by.");
            output.Add((name, Describe(like, data), Padded(data)));
        }

        var names = new MemoryStream();
        foreach (var row in output) { names.Write(Encoding.ASCII.GetBytes(row.Name)); names.WriteByte(0); }
        int newTableSize = output.Count * EntrySize + (int)names.Length;
        if (tableSize % 16 == 0) newTableSize = (newTableSize + 15) / 16 * 16;
        var newTable = new byte[newTableSize];
        names.ToArray().CopyTo(newTable, output.Count * EntrySize);

        long at = (HeaderSize + newTableSize + BlockSize - 1) / BlockSize * BlockSize;
        for (int i = 0; i < output.Count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(output[i].Entry.AsSpan(8), checked((uint)(at / BlockSize)));
            output[i].Entry.CopyTo(newTable, i * EntrySize);
            at += output[i].Data.Length;
        }

        var newHeader = (byte[])header.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(newHeader.AsSpan(8), output.Count);
        BinaryPrimitives.WriteInt32LittleEndian(newHeader.AsSpan(12), newTableSize);
        using var file = new FileStream(target, FileMode.Create, FileAccess.Write);
        file.Write(encrypted ? RageCrypto.Encrypt(newHeader, key) : newHeader);
        file.Write(encrypted ? RageCrypto.Encrypt(newTable, key) : newTable);
        file.Position = (HeaderSize + newTableSize + BlockSize - 1) / BlockSize * BlockSize;
        foreach (var row in output) file.Write(row.Data);
    }

    private static FileStream OpenShared(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

    private static byte[] ReadExactly(Stream s, int count)
    {
        var buffer = new byte[count];
        s.ReadExactly(buffer);
        return buffer;
    }
}
