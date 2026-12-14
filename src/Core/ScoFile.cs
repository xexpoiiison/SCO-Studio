using System.Buffers.Binary;
using System.IO.Compression;
using ScoStudio.Core.Compiler;

namespace ScoStudio.Core;

/// <summary>A loaded, decrypted GTA IV script.</summary>
public sealed class ScoFile
{
    public const uint PlainMagic = 0x0D524353, EncryptedMagic = 0x0E726373, PackedMagic = 0x0E726353;
    private const int HeaderSize = 24;

    public required string Name { get; init; }
    public required bool WasEncrypted { get; init; }
    public required byte[] Code { get; init; }
    public required int[] Statics { get; init; }
    public required int[] Globals { get; init; }
    public required uint Flags { get; init; }
    public required uint Signature { get; init; }

    public static bool HasMagic(ReadOnlySpan<byte> data) =>
        data.Length >= HeaderSize && BinaryPrimitives.ReadUInt32LittleEndian(data) is PlainMagic or EncryptedMagic or PackedMagic;

    public static ScoFile Load(string name, byte[] data, byte[]? key)
    {
        if (!HasMagic(data)) throw new InvalidDataException($"'{name}' is not a GTA IV .SCO script.");
        uint Field(int i) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i * 4));

        bool encrypted = Field(0) == EncryptedMagic;
        bool packed = Field(0) == PackedMagic;
        if ((encrypted || packed) && key is null) throw new InvalidDataException($"'{name}' is encrypted: choose your GTAIV.exe first.");

        long codeSize = Field(1), statics = Field(2), globals = Field(3);
        // The form scripts for consoles come in: everything after the header is compressed and then encrypted as one piece.
        if (packed) data = [.. data[..HeaderSize], .. Unpack(name, data, key!, (codeSize + (statics + globals) * 4))];
        if (HeaderSize + codeSize + (statics + globals) * 4 > data.Length)
            throw new InvalidDataException($"'{name}' is truncated: the header describes more data than the file holds.");

        // Each segment is encrypted on its own.
        byte[] Segment(long offset, long size)
        {
            var bytes = data.AsSpan((int)offset, (int)size).ToArray();
            return encrypted ? RageCrypto.Decrypt(bytes, key!) : bytes;
        }
        static int[] Words(byte[] b)
        {
            var w = new int[b.Length / 4];
            for (int i = 0; i < w.Length; i++) w[i] = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(i * 4));
            return w;
        }

        return new ScoFile
        {
            Name = System.IO.Path.GetFileNameWithoutExtension(name),
            WasEncrypted = encrypted || packed,
            Code = Segment(HeaderSize, codeSize),
            Statics = Words(Segment(HeaderSize + codeSize, statics * 4)),
            Globals = Words(Segment(HeaderSize + codeSize + statics * 4, globals * 4)),
            Flags = Field(4),
            Signature = Field(5),
        };
    }

    private static byte[] Unpack(string name, byte[] data, byte[] key, long size)
    {
        if (size > 64 << 20) throw new InvalidDataException($"'{name}' is damaged: its header describes {size:N0} bytes.");
        try
        {
            using var zlib = new ZLibStream(new MemoryStream(RageCrypto.Decrypt(data[(HeaderSize + 4)..], key)), CompressionMode.Decompress);
            var body = new byte[size];
            zlib.ReadExactly(body);
            return body;
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException or ArgumentException)
        {
            throw new InvalidDataException($"'{name}' is damaged: it could not be unpacked.");
        }
    }

    /// <summary>The same script with its natives numbered the way one version of the game does it.</summary>
    /// <summary>The same script with another signature. Each game has its own, shared by all of its scripts; The Ballad of Gay Tony crashes at the loading screen when a script has GTA IV's.</summary>
    public ScoFile WithSignature(uint signature) =>
        new() { Name = Name, WasEncrypted = WasEncrypted, Code = Code, Statics = Statics, Globals = Globals, Flags = Flags, Signature = signature };

    public ScoFile For(NativeHashes hashes)
    {
        var code = Code.ToArray();
        var missing = new SortedSet<string>();
        foreach (var i in Instruction.DecodeAll(Code).Where(i => i.Op == Op.Native))
        {
            if (Signatures.Find(Natives.Name(i.Hash)) is not { } native) { missing.Add(Natives.Name(i.Hash)); continue; }
            uint hash = hashes == NativeHashes.Current ? native.Hash : Signatures.HashName(native.Name);
            BinaryPrimitives.WriteUInt32LittleEndian(code.AsSpan(i.Offset + 3), hash);
        }
        if (missing.Count > 0) throw new InvalidDataException($"{Name} cannot run in this game. It uses natives the game does not have: {string.Join(", ", missing.Take(8))}{(missing.Count > 8 ? $" and {missing.Count - 8} more" : "")}.");
        return new ScoFile { Name = Name, WasEncrypted = WasEncrypted, Code = code, Statics = Statics, Globals = Globals, Flags = Flags, Signature = Signature };
    }

    /// <summary>Writes the script the way the game stores it. Each segment is encrypted on its own; the header is not.</summary>
    public byte[] ToEncryptedBytes(byte[] key)
    {
        var output = ToPlainBytes();
        BinaryPrimitives.WriteUInt32LittleEndian(output, EncryptedMagic);
        int at = HeaderSize;
        foreach (int size in new[] { Code.Length, Statics.Length * 4, Globals.Length * 4 })
        {
            RageCrypto.Encrypt(output.AsSpan(at, size).ToArray(), key).CopyTo(output, at);
            at += size;
        }
        return output;
    }

    /// <summary>Writes the script back out in plain (decrypted) form.</summary>
    public byte[] ToPlainBytes()
    {
        var output = new byte[HeaderSize + Code.Length + (Statics.Length + Globals.Length) * 4];
        var span = output.AsSpan();
        uint[] header = [PlainMagic, (uint)Code.Length, (uint)Statics.Length, (uint)Globals.Length, Flags, Signature];
        for (int i = 0; i < header.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(span[(i * 4)..], header[i]);
        Code.CopyTo(output, HeaderSize);
        int pos = HeaderSize + Code.Length;
        foreach (int word in Statics.Concat(Globals)) { BinaryPrimitives.WriteInt32LittleEndian(span[pos..], word); pos += 4; }
        return output;
    }
}
