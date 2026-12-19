using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ParChecker;

internal static class ArchiveCreator
{
    private sealed record Source(string Path, long Length, byte[] Description, byte[] Checksums)
    {
        internal (ulong High, ulong Low) SortKey =>
            (BinaryPrimitives.ReadUInt64LittleEndian(Description.AsSpan(8)), BinaryPrimitives.ReadUInt64LittleEndian(Description));
    }

    private sealed record Volume(string Target, string Temporary, SafeFileHandle Handle, int First, int Count);
    private const int BufferSize = 256 * 1024;
    private static readonly uint[][] CrcTables = CreateCrcTables();

    internal static void Create(string index, string[] paths, int redundancy, int requestedBlockSize, int workers,
        IProgress<ArchiveProgress>? progress, CancellationToken token)
    {
        if (!Path.GetExtension(index).Equals(".par2", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose a .par2 filename for the recovery set.");
        string root = Path.GetDirectoryName(index)!;
        paths = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length is 0 or > 32768) throw new InvalidDataException("Choose between 1 and 32,768 source files.");
        if (File.Exists(index)) throw new IOException("A recovery set already exists with that name.");
        var names = paths.Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')).ToArray();
        for (int i = 0; i < paths.Length; i++)
        {
            if (!RecoveryArchive.ResolveDataPath(root, names[i]).Equals(paths[i], StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Save the recovery set in the same folder as the source files or a parent folder.");
        }

        var handles = new Dictionary<string, SafeFileHandle>(StringComparer.OrdinalIgnoreCase);
        var volumes = new List<Volume>();
        var published = new List<string>();
        try
        {
            foreach (string path in paths) handles.Add(path, File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess));
            long[] lengths = paths.Select(path => RandomAccess.GetLength(handles[path])).ToArray();
            long total = lengths.Sum();
            long automatic = Math.Max(4096, (total / 2000 + 4095) / 4096 * 4096);
            if (automatic > int.MaxValue) throw new InvalidDataException("Choose a smaller collection or set the block size manually.");
            int blockSize = requestedBlockSize > 0 ? requestedBlockSize : (int)automatic;
            if (blockSize < 4 || blockSize % 4 != 0) throw new InvalidDataException("Block size must be a positive multiple of four bytes.");
            long count = lengths.Sum(length => RecoveryArchive.BlockCount(length, blockSize));
            if (count > 32768) throw new InvalidDataException("Increase the block size to stay within the PAR2 block limit.");
            int parityCount = count == 0 ? 0 : (int)Math.Max(1, (count * Math.Clamp(redundancy, 1, 30) + 99) / 100);
            if (parityCount > 2048) throw new InvalidDataException("Increase the block size or lower the recovery percentage to create at most 2,048 recovery blocks.");
            var sources = new Source[paths.Length];
            var meter = new ProgressMeter("Hashing source files", paths.Length, new ArchiveProgressRange(progress, 0, 0.35));
            Parallel.For(0, paths.Length, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = token }, i =>
            {
                sources[i] = Describe(paths[i], names[i], lengths[i], handles[paths[i]], blockSize, token);
                meter.Advance();
            });
            meter.Finish();
            sources = sources.OrderBy(source => source.SortKey).ToArray();
            byte[] main = new byte[12 + sources.Length * 16];
            BinaryPrimitives.WriteInt64LittleEndian(main, blockSize);
            BinaryPrimitives.WriteInt32LittleEndian(main.AsSpan(8), sources.Length);
            for (int i = 0; i < sources.Length; i++) sources[i].Description.AsSpan(0, 16).CopyTo(main.AsSpan(12 + i * 16));
            byte[] set = MD5.HashData(main);
            using var metadata = new MemoryStream();
            WritePacket(metadata, set, RecoveryArchive.MainType, main);
            WritePacket(metadata, set, RecoveryArchive.CreatorType, "PAR Checker"u8.ToArray().PadToMultipleOfFour());
            foreach (var source in sources)
            {
                WritePacket(metadata, set, RecoveryArchive.DescriptionType, source.Description);
                WritePacket(metadata, set, RecoveryArchive.ChecksumType, source.Checksums);
            }
            byte[] repeatedPackets = metadata.ToArray();

            int perVolume = Math.Max(1, Math.Min(32, (128 * 1024 * 1024) / blockSize));
            string stem = Path.Combine(root, Path.GetFileNameWithoutExtension(index));
            for (int first = 0; first < parityCount; first += perVolume)
            {
                int blocks = Math.Min(perVolume, parityCount - first);
                volumes.Add(OpenVolume($"{stem}.vol{first:000}+{blocks:000}.par2", first, blocks, repeatedPackets));
            }
            volumes.Add(OpenVolume(index, 0, 0, repeatedPackets));

            var outputs = new CodingOutput[parityCount];
            foreach (var volume in volumes)
            {
                long packetSize = blockSize + 68L;
                for (int j = 0; j < volume.Count; j++)
                {
                    int exponent = volume.First + j;
                    long packet = repeatedPackets.Length + j * packetSize;
                    outputs[exponent] = new CodingOutput(volume.Handle, packet + 68, blockSize);
                }
            }

            var inputs = new List<CodingInput>((int)count);
            foreach (var source in sources)
            {
                for (long offset = 0; offset < source.Length; offset += blockSize)
                {
                    int block = inputs.Count;
                    var factors = new ushort[parityCount];
                    for (int column = 0; column < factors.Length; column++) factors[column] = GaloisField.Factor(block, column);
                    inputs.Add(new CodingInput(handles[source.Path], offset, (int)Math.Min(blockSize, source.Length - offset), factors));
                }
            }
            ParityCoding.Process(blockSize, inputs.ToArray(), outputs, workers, "Creating recovery blocks",
                new ArchiveProgressRange(progress, 0.35, 0.9), token);

            var finalizing = new ProgressMeter("Writing PAR2 volumes", volumes.Count, new ArchiveProgressRange(progress, 0.9, 0.99));
            Parallel.ForEach(volumes, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = token }, volume =>
            {
                FinishVolume(volume, repeatedPackets.Length, blockSize, set, token);
                volume.Handle.Dispose();
                finalizing.Advance();
            });
            finalizing.Finish();
            token.ThrowIfCancellationRequested();
            foreach (var volume in volumes)
            {
                File.Move(volume.Temporary, volume.Target);
                published.Add(volume.Target);
            }
        }
        catch
        {
            foreach (string path in published) ArchiveRepairer.RemoveTemporary(path);
            throw;
        }
        finally
        {
            foreach (var handle in handles.Values) handle.Dispose();
            foreach (var volume in volumes)
            {
                volume.Handle.Dispose();
                ArchiveRepairer.RemoveTemporary(volume.Temporary);
            }
        }
    }

    private static Volume OpenVolume(string target, int first, int count, byte[] metadata)
    {
        if (File.Exists(target)) throw new IOException($"'{Path.GetFileName(target)}' already exists.");
        string temporary = target + "." + Guid.NewGuid().ToString("N") + ".parchecker-tmp";
        var handle = File.OpenHandle(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, FileOptions.RandomAccess);
        try
        {
            RandomAccess.Write(handle, metadata, 0);
            return new Volume(target, temporary, handle, first, count);
        }
        catch
        {
            handle.Dispose();
            ArchiveRepairer.RemoveTemporary(temporary);
            throw;
        }
    }

    private static Source Describe(string path, string name, long length, SafeFileHandle handle, int blockSize, CancellationToken token)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        var description = new byte[56 + (nameBytes.Length + 3 & ~3)];
        nameBytes.CopyTo(description, 56);
        BinaryPrimitives.WriteInt64LittleEndian(description.AsSpan(48), length);
        using var buffer = new ArchiveVerifier.DigestBuffer();
        long prefix = Math.Min(length, 16384);
        buffer.Compute(handle, 0, prefix, prefix, description.AsSpan(32, 16), token);
        MD5.HashData(description.AsSpan(32, 24 + nameBytes.Length), description.AsSpan(0, 16));

        int blockCount = (int)RecoveryArchive.BlockCount(length, blockSize);
        byte[] checksums = new byte[16 + blockCount * 20];
        description.AsSpan(0, 16).CopyTo(checksums);
        using var fullHash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var blockHash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        byte[] data = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            for (int block = 0; block < blockCount; block++)
            {
                long offset = (long)block * blockSize;
                int present = (int)Math.Min(blockSize, length - offset);
                uint crc = uint.MaxValue;
                for (int position = 0; position < blockSize;)
                {
                    token.ThrowIfCancellationRequested();
                    int chunk = Math.Min(BufferSize, blockSize - position);
                    int available = Math.Clamp(present - position, 0, chunk);
                    var span = data.AsSpan(0, chunk);
                    if (available > 0)
                    {
                        ArchiveVerifier.ReadExactly(handle, span[..available], offset + position);
                        fullHash.AppendData(span[..available]);
                    }
                    span[available..].Clear();
                    blockHash.AppendData(span);
                    crc = UpdateCrc(crc, span);
                    position += chunk;
                }
                blockHash.GetHashAndReset(checksums.AsSpan(16 + block * 20, 16));
                BinaryPrimitives.WriteUInt32LittleEndian(checksums.AsSpan(32 + block * 20), ~crc);
            }
            fullHash.GetHashAndReset(description.AsSpan(16, 16));
        }
        finally { ArrayPool<byte>.Shared.Return(data); }
        return new Source(path, length, description, checksums);
    }

    private static void WritePacket(Stream output, byte[] set, string type, byte[] body)
    {
        byte[] header = MakeHeader(set, type, body.Length);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        md5.AppendData(header.AsSpan(32));
        md5.AppendData(body);
        md5.GetHashAndReset(header.AsSpan(16, 16));
        output.Write(header);
        output.Write(body);
    }

    private static byte[] MakeHeader(byte[] set, string type, long bytes)
    {
        var header = new byte[64];
        "PAR2\0PKT"u8.CopyTo(header);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(8), 64 + bytes);
        set.CopyTo(header, 32);
        Encoding.ASCII.GetBytes(type, header.AsSpan(48, 16));
        return header;
    }

    private static void FinishVolume(Volume volume, int headerLength, int blockSize, byte[] set, CancellationToken token)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        Span<byte> exponent = stackalloc byte[4];
        try
        {
            for (int i = 0; i < volume.Count; i++)
            {
                long packet = headerLength + (blockSize + 68L) * i;
                byte[] header = MakeHeader(set, RecoveryArchive.RecoveryType, blockSize + 4L);
                BinaryPrimitives.WriteInt32LittleEndian(exponent, volume.First + i);
                hash.AppendData(header.AsSpan(32));
                hash.AppendData(exponent);
                for (int done = 0; done < blockSize;)
                {
                    token.ThrowIfCancellationRequested();
                    int count = Math.Min(BufferSize, blockSize - done);
                    var data = buffer.AsSpan(0, count);
                    ArchiveVerifier.ReadExactly(volume.Handle, data, packet + 68 + done);
                    hash.AppendData(data);
                    done += count;
                }
                hash.GetHashAndReset(header.AsSpan(16, 16));
                RandomAccess.Write(volume.Handle, header, packet);
                RandomAccess.Write(volume.Handle, exponent, packet + 64);
            }
            RandomAccess.FlushToDisk(volume.Handle);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    internal static uint UpdateCrc(uint state, ReadOnlySpan<byte> data)
    {
        var tables = CrcTables;
        while (data.Length >= 8)
        {
            uint first = BinaryPrimitives.ReadUInt32LittleEndian(data) ^ state;
            state = tables[7][(byte)first] ^ tables[6][(byte)(first >> 8)] ^
                tables[5][(byte)(first >> 16)] ^ tables[4][first >> 24] ^
                tables[3][data[4]] ^ tables[2][data[5]] ^ tables[1][data[6]] ^ tables[0][data[7]];
            data = data[8..];
        }
        foreach (byte value in data) state = tables[0][(byte)(state ^ value)] ^ (state >> 8);
        return state;
    }

    private static uint[][] CreateCrcTables()
    {
        var tables = Enumerable.Range(0, 8).Select(_ => new uint[256]).ToArray();
        for (uint i = 0; i < 256; i++)
        {
            uint crc = i;
            for (int bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
            tables[0][i] = crc;
        }
        for (int row = 1; row < tables.Length; row++)
        for (int i = 0; i < tables[row].Length; i++)
        {
            uint crc = tables[row - 1][i];
            tables[row][i] = tables[0][(byte)crc] ^ (crc >> 8);
        }
        return tables;
    }

    private static byte[] PadToMultipleOfFour(this byte[] bytes)
    {
        Array.Resize(ref bytes, (bytes.Length + 3) & ~3);
        return bytes;
    }
}
