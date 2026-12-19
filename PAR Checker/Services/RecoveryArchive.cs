using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ParChecker;

internal sealed record ProtectedFile(string Name, string Path, long Length, byte[] Hash, byte[] PrefixHash, byte[][] SliceHashes, bool Recoverable);
internal sealed record RecoverySlice(string Path, long Offset, int Exponent);
internal sealed record ArchiveProgress(string Stage, double Fraction);

internal sealed class ArchiveProgressRange(IProgress<ArchiveProgress>? progress, double start, double end) : IProgress<ArchiveProgress>
{
    public void Report(ArchiveProgress value) =>
        progress?.Report(value with { Fraction = start + Math.Clamp(value.Fraction, 0, 1) * (end - start) });
}

internal sealed class RecoveryArchive
{
    private static ReadOnlySpan<byte> Magic => "PAR2\0PKT"u8;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly UnicodeEncoding Utf16 = new(false, false, true);
    private const int HeaderLength = 64;
    private const int BufferSize = 256 * 1024;

    internal static readonly string MainType = Type("Main");
    internal static readonly string DescriptionType = Type("FileDesc");
    internal static readonly string ChecksumType = Type("IFSC");
    internal static readonly string RecoveryType = Type("RecvSlic");
    internal static readonly string UnicodeType = Type("UniFileN");
    internal static readonly string CreatorType = Type("Creator");

    internal required string IndexPath { get; init; }
    internal required string DataFolder { get; init; }
    internal required long BlockSize { get; init; }
    internal bool IsPar1 { get; init; }
    internal required ProtectedFile[] Files { get; init; }
    internal required RecoverySlice[] Recovery { get; init; }
    internal required string[] VolumePaths { get; init; }

    private static string Type(string name) => ("PAR 2.0\0" + name).PadRight(16, '\0');
    private sealed record Packet(string Type, string Path, long Offset, int Size, byte[] Data);

    internal static RecoveryArchive Open(string archive, int workers, CancellationToken token, string? dataFolder = null)
    {
        archive = Path.GetFullPath(archive);
        string folder = Path.GetDirectoryName(archive)!;
        dataFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataFolder ?? folder));
        if (Par1Archive.IsPath(archive)) return Par1Archive.Open(archive, dataFolder, workers, token);
        Guid set = ReadSetId(archive, token);
        var packets = new ConcurrentBag<Packet>();
        var volumes = Directory.EnumerateFiles(folder, "*.par2")
            .Append(archive).Distinct(StringComparer.OrdinalIgnoreCase);
        Parallel.ForEach(volumes, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = token },
            path => Scan(path, set, packets, token));

        var main = packets.FirstOrDefault(packet => packet.Type == MainType && packet.Data.Length >= 12 &&
            new Guid(MD5.HashData(packet.Data)) == set)
            ?? throw new InvalidDataException("The PAR2 set is missing a valid main packet.");
        long size = BinaryPrimitives.ReadInt64LittleEndian(main.Data);
        int recoverable = BinaryPrimitives.ReadInt32LittleEndian(main.Data.AsSpan(8));
        int count = (main.Data.Length - 12) / 16;
        if (size < 4 || size > int.MaxValue || size % 4 != 0 || recoverable < 0 || recoverable > count ||
            count == 0 || count > 32768 || (main.Data.Length - 12) % 16 != 0)
            throw new InvalidDataException("The PAR2 set has an invalid file list or block size.");

        var descriptions = IndexPackets(packets, DescriptionType, 57);
        var checksums = IndexPackets(packets, ChecksumType, 16);
        var unicode = IndexPackets(packets, UnicodeType, 18);
        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<ProtectedFile>(count);
        long sourceBlocks = 0;
        for (int i = 0; i < count; i++)
        {
            var id = new Guid(main.Data.AsSpan(12 + i * 16, 16));
            if (!descriptions.TryGetValue(id, out byte[]? data))
                throw new InvalidDataException("A protected file description is missing from the PAR2 set.");
            long length = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(48));
            if (length < 0) throw new InvalidDataException("A protected file has an invalid size.");
            string name = unicode.TryGetValue(id, out byte[]? alternate)
                ? Utf16.GetString(alternate, 16, alternate.Length - 16).TrimEnd('\0')
                : ReadName(data.AsSpan(56));
            string path = ResolveDataPath(dataFolder, name);
            if (!usedPaths.Add(path)) throw new InvalidDataException("Two protected files use the same Windows path.");
            bool canRecover = i < recoverable;
            long blocks = BlockCount(length, (int)size);
            if (canRecover && (sourceBlocks += blocks) > 32768)
                throw new InvalidDataException("The set exceeds the PAR2 source block limit.");
            byte[][] hashes = [];
            if (canRecover && checksums.TryGetValue(id, out byte[]? blockData) &&
                blockData.Length == 16 + blocks * 20)
            {
                hashes = new byte[(int)blocks][];
                for (int j = 0; j < hashes.Length; j++)
                    hashes[j] = blockData.AsSpan(16 + j * 20, 16).ToArray();
            }
            files.Add(new ProtectedFile(name, path, length, data.AsSpan(16, 16).ToArray(),
                data.AsSpan(32, 16).ToArray(), hashes, canRecover));
        }

        var recovery = packets.Where(packet => packet.Type == RecoveryType && packet.Size == size + 4)
            .Select(packet => new RecoverySlice(packet.Path, packet.Offset + 4, BinaryPrimitives.ReadInt32LittleEndian(packet.Data)))
            .Where(slice => slice.Exponent is >= 0 and < 65535).OrderBy(slice => slice.Exponent)
            .DistinctBy(slice => slice.Exponent).ToArray();
        return new RecoveryArchive
        {
            IndexPath = archive, DataFolder = dataFolder, BlockSize = (int)size, Files = files.ToArray(), Recovery = recovery,
            VolumePaths = packets.Select(packet => packet.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
        };
    }

    internal static long BlockCount(long length, long blockSize) => length == 0 ? 0 : 1 + (length - 1) / blockSize;

    internal static string ResolveDataPath(string root, string name)
    {
        string[] parts = name.Replace('\\', '/').Split('/');
        foreach (string part in parts)
        {
            if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || IsDeviceName(part))
                throw new InvalidDataException($"'{name}' is not a safe Windows file path.");
        }
        string path = Path.GetFullPath(Path.Combine(root, Path.Combine(parts)));
        string canonicalRoot = Path.GetFullPath(root);
        string prefix = Path.EndsInDirectorySeparator(canonicalRoot) ? canonicalRoot : canonicalRoot + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || Path.GetExtension(path).Equals(".par2", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"'{name}' cannot be used as a protected file in this folder.");
        return path;
    }

    private static bool IsDeviceName(string part)
    {
        string stem = part.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
            (char.IsAsciiDigit(stem[3]) || stem[3] is '¹' or '²' or '³');
    }

    internal static void CheckWritePath(string root, string path)
    {
        for (string? current = path; current != null && !current.Equals(root, StringComparison.OrdinalIgnoreCase); current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException($"Repair cannot write through the linked path '{current}'.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static string ReadName(ReadOnlySpan<byte> data)
    {
        data = data.TrimEnd((byte)0);
        try { return Utf8.GetString(data); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(data); }
    }

    private static Dictionary<Guid, byte[]> IndexPackets(IEnumerable<Packet> packets, string type, int minimum) =>
        packets.Where(packet => packet.Type == type && packet.Data.Length >= minimum)
            .GroupBy(packet => new Guid(packet.Data.AsSpan(0, 16)))
            .ToDictionary(group => group.Key, group => group.First().Data);

    internal static string ReadSet(string path, CancellationToken token) => ReadSetId(path, token).ToString("N");

    private static Guid ReadSetId(string path, CancellationToken token)
    {
        using var stream = OpenVolume(path);
        var header = new byte[HeaderLength];
        if (TryHeader(stream, header, token, out _, out _))
            return new Guid(header.AsSpan(32, 16));
        throw new InvalidDataException("The selected file has no readable PAR2 packets.");
    }

    private static FileStream OpenVolume(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan);

    private static void Scan(string path, Guid wantedSet, ConcurrentBag<Packet> packets, CancellationToken token)
    {
        using var stream = OpenVolume(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        var header = new byte[HeaderLength];
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (TryHeader(stream, header, token, out long offset, out int length))
            {
                if (new Guid(header.AsSpan(32, 16)) != wantedSet)
                {
                    stream.Position = offset + length;
                    continue;
                }

                string type = Encoding.ASCII.GetString(header, 48, 16);
                bool recovery = type == RecoveryType;
                bool metadata = type == MainType || type == DescriptionType || type == ChecksumType || type == UnicodeType;
                if (recovery && length >= 4 || metadata && length <= 1024 * 1024)
                {
                    var data = new byte[recovery ? 4 : length];
                    stream.ReadExactly(data);
                    hash.AppendData(header.AsSpan(32));
                    hash.AppendData(data);
                    int remaining = length - data.Length;
                    while (remaining > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        int loaded = Math.Min(remaining, BufferSize);
                        stream.ReadExactly(buffer.AsSpan(0, loaded));
                        hash.AppendData(buffer.AsSpan(0, loaded));
                        remaining -= loaded;
                    }
                    if (hash.GetHashAndReset().AsSpan().SequenceEqual(header.AsSpan(16, 16)))
                        packets.Add(new Packet(type, path, offset, length, data));
                }
                stream.Position = offset + length;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static bool TryHeader(FileStream stream, byte[] header, CancellationToken token, out long offset, out int length)
    {
        while (stream.Length - stream.Position >= HeaderLength)
        {
            token.ThrowIfCancellationRequested();
            long start = stream.Position;
            stream.ReadExactly(header);
            long fullLength = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(8));
            if (header.AsSpan(0, 8).SequenceEqual(Magic) && fullLength >= HeaderLength && fullLength % 4 == 0 &&
                fullLength <= stream.Length - start && fullLength - HeaderLength <= int.MaxValue)
            {
                offset = stream.Position;
                length = (int)(fullLength - HeaderLength);
                return true;
            }
            stream.Position = start + 1;
            if (!SeekMagic(stream, token)) break;
        }
        offset = 0;
        length = 0;
        return false;
    }

    private static bool SeekMagic(FileStream stream, CancellationToken token)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (stream.Length - stream.Position >= Magic.Length)
            {
                token.ThrowIfCancellationRequested();
                long start = stream.Position;
                int bytes = (int)Math.Min(BufferSize, stream.Length - start);
                stream.ReadExactly(buffer.AsSpan(0, bytes));
                int match = buffer.AsSpan(0, bytes).IndexOf(Magic);
                if (match >= 0)
                {
                    stream.Position = start + match;
                    return true;
                }
                stream.Position = start + bytes - Magic.Length + 1;
            }
            return false;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
