using System.Buffers.Binary;
using System.Text;
using DoushaMediaCenter.Logging;

namespace DoushaMediaCenter.Library;

/// <summary>
/// Per-packet sizes of a file's main video stream, one compact file per hash (cache/packets/&lt;sha256&gt;.bin).
/// Format v1, little-endian: "DMPK", uint16 version, uint16 reserved, int64 StartMs, int32 DurationMs, int32 Count,
/// then Count × (int32 PtsMs, uint32 Size, uint8 flags with bit 0 = key frame).
/// </summary>
public sealed class PacketSizeStore(string directory)
{
    private const int HeaderLength = 24, RecordLength = 9;
    private const ushort Version = 1;

    public static PacketSizeStore Default { get; } = new(System.IO.Path.Combine(AppContext.BaseDirectory, "cache", "packets"));

    public string Directory { get; } = directory;

    public string PathFor(string sha256) => System.IO.Path.Combine(Directory, sha256 + ".bin");

    public bool Exists(string sha256) => File.Exists(PathFor(sha256));

    /// <exception cref="IOException"/>
    /// <exception cref="UnauthorizedAccessException"/>
    public void Save(string sha256, PacketSizes data)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var path = PathFor(sha256);
        var temp = path + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write))
                Write(stream, data);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
            throw;
        }
    }

    /// <summary>Null when the file is missing or invalid.</summary>
    public PacketSizes? Load(string sha256)
    {
        var path = PathFor(sha256);
        if (!File.Exists(path))
            return null;
        try
        {
            var result = Read(File.ReadAllBytes(path));
            if (result == null)
                Log.Warning("Packets", $"Invalid packet file ignored: {path}");
            return result;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warning("Packets", $"Could not read {path}: {e.Message}");
            return null;
        }
    }

    /// <summary>False when the source is missing or copying failed.</summary>
    public bool TryCopy(string fromSha256, string toSha256)
    {
        var source = PathFor(fromSha256);
        if (!File.Exists(source))
            return false;
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            var path = PathFor(toSha256);
            var temp = path + ".tmp";
            File.Copy(source, temp, overwrite: true);
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warning("Packets", $"Could not copy packet sizes {fromSha256[..Math.Min(12, fromSha256.Length)]}… → {toSha256[..Math.Min(12, toSha256.Length)]}…: {e.Message}");
            return false;
        }
    }

    internal static void Write(Stream stream, PacketSizes data)
    {
        var samples = data.Samples;
        var buffer = new byte[HeaderLength + RecordLength * samples.Length];
        Encoding.ASCII.GetBytes("DMPK", buffer);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(6), 0);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(8), data.StartMs);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(16), data.DurationMs);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(20), samples.Length);
        var offset = HeaderLength;
        foreach (var s in samples)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(offset), s.PtsMs);
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset + 4), s.Size);
            buffer[offset + 8] = s.IsKey ? (byte)1 : (byte)0;
            offset += RecordLength;
        }
        stream.Write(buffer);
    }

    /// <summary>Null when the bytes are not a valid v1 file.</summary>
    internal static PacketSizes? Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < HeaderLength || !bytes[..4].SequenceEqual("DMPK"u8) ||
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]) != Version)
            return null;
        var startMs = BinaryPrimitives.ReadInt64LittleEndian(bytes[8..]);
        var durationMs = BinaryPrimitives.ReadInt32LittleEndian(bytes[16..]);
        var count = BinaryPrimitives.ReadInt32LittleEndian(bytes[20..]);
        if (count < 0 || durationMs < 0 || bytes.Length != HeaderLength + (long)RecordLength * count)
            return null;
        var samples = new PacketSample[count];
        var previous = 0;
        var offset = HeaderLength;
        for (var i = 0; i < count; i++)
        {
            var pts = BinaryPrimitives.ReadInt32LittleEndian(bytes[offset..]);
            if (pts < 0 || pts < previous)
                return null;
            previous = pts;
            samples[i] = new PacketSample(pts, BinaryPrimitives.ReadUInt32LittleEndian(bytes[(offset + 4)..]), (bytes[offset + 8] & 1) != 0);
            offset += RecordLength;
        }
        return new PacketSizes(startMs, durationMs, samples);
    }
}
