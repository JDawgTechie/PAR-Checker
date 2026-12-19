using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Text;

namespace ParChecker;

internal static class Par1Archive
{
    internal static bool IsPath(string path)
    {
        string extension = Path.GetExtension(path);
        return extension.Equals(".par", StringComparison.OrdinalIgnoreCase) ||
            extension.Length == 4 && (extension[1] is 'p' or 'P') &&
            char.IsAsciiDigit(extension[2]) && char.IsAsciiDigit(extension[3]);
    }

    private sealed record Volume(string Path, byte[] Set, byte[] List, int Count, int Number, long Offset, long Length, bool UsePrefix);

    internal static string ReadSet(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var handle = ArchiveVerifier.OpenExisting(path);
        if (handle == null || RandomAccess.GetLength(handle) < 96)
            throw new InvalidDataException("The selected PAR1 file is damaged or unsupported.");
        Span<byte> header = stackalloc byte[48];
        ArchiveVerifier.ReadExactly(handle, header, 0);
        if (!IsHeader(header)) throw new InvalidDataException("The selected PAR1 file is damaged or unsupported.");
        return Convert.ToHexString(header[32..48]);
    }

    internal static RecoveryArchive Open(string index, string dataFolder, int workers, CancellationToken token)
    {
        Volume selected = Read(index, null, token) ?? throw new InvalidDataException("The selected PAR1 file is damaged or unsupported.");
        var files = new List<ProtectedFile>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int position = 0;
        for (int i = 0; i < selected.Count; i++)
        {
            if (selected.List.Length - position < 58) throw new InvalidDataException("The PAR1 file list is incomplete.");
            ReadOnlySpan<byte> entry = selected.List.AsSpan(position);
            long bytes = Number(entry, 0);
            long length = Number(entry, 16);
            if (bytes < 58 || bytes > entry.Length || bytes % 2 != 0 || length < 0)
                throw new InvalidDataException("The PAR1 file list contains an invalid entry.");
            string name = Encoding.Unicode.GetString(entry.Slice(56, (int)bytes - 56)).TrimEnd('\0');
            string path = RecoveryArchive.ResolveDataPath(dataFolder, name);
            if (IsPath(path) || !names.Add(path))
                throw new InvalidDataException($"'{name}' conflicts with another file in this recovery set.");
            files.Add(new ProtectedFile(name, path, length, entry.Slice(24, 16).ToArray(),
                selected.UsePrefix ? entry.Slice(40, 16).ToArray() : [], [], (Number(entry, 8) & 1) != 0));
            position += (int)bytes;
        }
        if (files.Count(file => file.Recoverable) > 255)
            throw new InvalidDataException("The set exceeds the PAR1 source file limit.");

        long blockSize = Math.Max(1, files.Max(file => file.Length));
        var volumes = new ConcurrentBag<Volume> { selected };
        var candidates = Directory.EnumerateFiles(Path.GetDirectoryName(index)!).Where(path =>
            IsPath(path) && !path.Equals(index, StringComparison.OrdinalIgnoreCase));
        Parallel.ForEach(candidates, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = token }, path =>
        {
            try
            {
                if (Read(path, selected, token) is { } volume) volumes.Add(volume);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        });
        var usable = volumes.Where(volume => volume.Number == 0 || volume.Length == blockSize).ToArray();
        return new RecoveryArchive
        {
            IndexPath = index,
            DataFolder = dataFolder,
            IsPar1 = true,
            BlockSize = blockSize,
            Files = files.ToArray(),
            VolumePaths = usable.Select(volume => volume.Path).ToArray(),
            Recovery = usable.Where(volume => volume.Number > 0).OrderBy(volume => volume.Number)
                .DistinctBy(volume => volume.Number).Select(volume => new RecoverySlice(volume.Path, volume.Offset, volume.Number - 1)).ToArray()
        };
    }

    private static Volume? Read(string path, Volume? wanted, CancellationToken token)
    {
        using var handle = ArchiveVerifier.OpenExisting(path);
        if (handle == null) return null;
        long length = RandomAccess.GetLength(handle);
        if (length < 96) return null;
        Span<byte> header = stackalloc byte[96];
        ArchiveVerifier.ReadExactly(handle, header, 0);
        if (!IsHeader(header) ||
            wanted != null && !header.Slice(32, 16).SequenceEqual(wanted.Set)) return null;
        long number = Number(header, 48);
        long count = Number(header, 56);
        long start = Number(header, 64);
        long size = Number(header, 72);
        long offset = Number(header, 80);
        long data = Number(header, 88);
        if (number is < 0 or > 255 || count is < 1 or > 32768 || start < 96 || size < 58 ||
            size > 2 * 1024 * 1024 || start > length - size ||
            number > 0 && (offset < start + size || data < 1 || offset > length - data) ||
            wanted != null && (count != wanted.Count || size != wanted.List.Length)) return null;
        var list = new byte[(int)size];
        ArchiveVerifier.ReadExactly(handle, list, start);
        if (wanted != null && !list.AsSpan().SequenceEqual(wanted.List)) return null;
        using var digest = new ArchiveVerifier.DigestBuffer();
        if (!digest.Matches(handle, 32, length - 32, length - 32, header.Slice(16, 16).ToArray(), token)) return null;
        bool usePrefix = BinaryPrimitives.ReadUInt32LittleEndian(header[12..]) != 0x03000101;
        return new Volume(path, header.Slice(32, 16).ToArray(), list, (int)count, (int)number, offset, data, usePrefix);
    }

    private static bool IsHeader(ReadOnlySpan<byte> header) =>
        header[..8].SequenceEqual("PAR\0\0\0\0\0"u8) && BinaryPrimitives.ReadInt32LittleEndian(header[8..]) == 0x00010000;

    private static long Number(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadInt64LittleEndian(bytes[offset..]);
}
