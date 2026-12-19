using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace ParChecker;

internal sealed record FileCheck(ProtectedFile File, string? InputPath, bool[] Valid, bool Complete);
internal sealed record ArchiveCheck(RecoveryArchive Archive, FileCheck[] Files)
{
    internal string? Status { get; init; }
    internal int MissingBlocks { get; } = Files.Where(file => file.File.Recoverable).Sum(file => file.Valid.Count(valid => !valid));
    internal bool Complete { get; } = Files.All(file => file.Complete);
    internal bool CanRepair => Files.Any(file => !file.Complete && file.File.Recoverable) && MissingBlocks <= Archive.Recovery.Length;
}

internal static class ArchiveVerifier
{
    private const int ReadBufferSize = 256 * 1024;

    internal static ArchiveCheck Verify(RecoveryArchive archive, int workers, IProgress<ArchiveProgress>? progress, CancellationToken token)
    {
        var inputs = new SafeFileHandle?[archive.Files.Length];
        var valid = archive.Files.Select(file => new bool[file.Recoverable
            ? archive.IsPar1 ? 1 : (int)RecoveryArchive.BlockCount(file.Length, archive.BlockSize) : 0]).ToArray();
        var path = new string?[archive.Files.Length];
        var diskLengths = new long[archive.Files.Length];
        var matches = new bool[archive.Files.Length];
        var jobs = new List<(int File, int Start, int End)>();
        int blocksPerJob = (int)Math.Max(1, (8 * 1024 * 1024) / archive.BlockSize);
        try
        {
            for (int i = 0; i < archive.Files.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                ProtectedFile file = archive.Files[i];
                if (archive.IsPar1 && file.Recoverable && file.Length == 0) valid[i][0] = true;
                inputs[i] = OpenExisting(file.Path);
                if (inputs[i] == null) continue;
                path[i] = file.Path;
                diskLengths[i] = RandomAccess.GetLength(inputs[i]!);
                if (file.SliceHashes.Length == 0)
                    jobs.Add((i, -1, -1));
                else
                {
                    for (int first = 0; first < file.SliceHashes.Length; first += blocksPerJob)
                        jobs.Add((i, first, Math.Min(file.SliceHashes.Length, first + blocksPerJob)));
                }
            }

            var tracker = new ProgressMeter("Verifying files", jobs.Count, progress);
            Parallel.ForEach(Partitioner.Create(jobs, true),
                new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = token },
                () => new DigestBuffer(),
                (job, _, buffer) =>
                {
                    ProtectedFile file = archive.Files[job.File];
                    SafeFileHandle handle = inputs[job.File]!;
                    if (job.Start < 0)
                    {
                        matches[job.File] = diskLengths[job.File] == file.Length &&
                            buffer.Matches(handle, 0, file.Length, file.Length, file.Hash, token);
                        if (matches[job.File]) Array.Fill(valid[job.File], true);
                    }
                    else
                    {
                        for (int block = job.Start; block < job.End; block++)
                        {
                            long offset = (long)block * archive.BlockSize;
                            long length = Math.Min(file.Length - offset, archive.BlockSize);
                            if (diskLengths[job.File] - offset >= length)
                                valid[job.File][block] = buffer.Matches(handle, offset, length, archive.BlockSize,
                                    file.SliceHashes[block], token);
                        }
                    }
                    tracker.Advance();
                    return buffer;
                }, buffer => buffer.Dispose());

            var results = archive.Files.Select((file, i) => new FileCheck(file, path[i], valid[i],
                path[i] != null && diskLengths[i] == file.Length && (file.SliceHashes.Length == 0
                    ? matches[i] : valid[i].All(block => block)))).ToArray();
            FindRenamedFiles(results, token);
            tracker.Finish();
            return new ArchiveCheck(archive, results);
        }
        finally
        {
            foreach (var handle in inputs) handle?.Dispose();
        }
    }

    private static void FindRenamedFiles(FileCheck[] results, CancellationToken token)
    {
        var missing = results.Select((result, index) => (result, index))
            .Where(item => item.result.File.Recoverable && item.result.InputPath == null && item.result.File.Length > 0)
            .GroupBy(item => Path.GetDirectoryName(item.result.File.Path)!, StringComparer.OrdinalIgnoreCase).ToArray();
        if (missing.Length == 0) return;
        var protectedPaths = results.Select(result => result.File.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var buffer = new DigestBuffer();
        foreach (var folder in missing)
        {
            if (!Directory.Exists(folder.Key)) continue;
            var byLength = folder.ToLookup(item => item.result.File.Length);
            foreach (string path in Directory.EnumerateFiles(folder.Key))
            {
                token.ThrowIfCancellationRequested();
                if (protectedPaths.Contains(path) || Path.GetExtension(path).Equals(".par2", StringComparison.OrdinalIgnoreCase)) continue;
                using var handle = OpenExisting(path);
                if (handle == null) continue;
                long length = RandomAccess.GetLength(handle);
                foreach (var (result, index) in byLength[length])
                {
                    long prefix = Math.Min(length, 16384);
                    if (results[index].InputPath != null ||
                        result.File.PrefixHash.Length != 0 && !buffer.Matches(handle, 0, prefix, prefix, result.File.PrefixHash, token) ||
                        !buffer.Matches(handle, 0, length, length, result.File.Hash, token)) continue;
                    Array.Fill(result.Valid, true);
                    results[index] = result with { InputPath = path };
                }
            }
        }
    }

    internal static SafeFileHandle? OpenExisting(string path)
    {
        try { return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static void ReadExactly(SafeFileHandle handle, Span<byte> bytes, long offset)
    {
        while (!bytes.IsEmpty)
        {
            int count = RandomAccess.Read(handle, bytes, offset);
            if (count == 0) throw new EndOfStreamException("A file changed during processing.");
            offset += count;
            bytes = bytes[count..];
        }
    }

    internal sealed class DigestBuffer : IDisposable
    {
        private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        private readonly byte[] buffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize);

        internal bool Matches(SafeFileHandle input, long offset, long bytes, long paddedLength, byte[] expected, CancellationToken token)
        {
            Span<byte> digest = stackalloc byte[16];
            Compute(input, offset, bytes, paddedLength, digest, token);
            return digest.SequenceEqual(expected);
        }

        internal void Compute(SafeFileHandle input, long offset, long bytes, long paddedLength, Span<byte> digest, CancellationToken token)
        {
            for (long done = 0; done < bytes;)
            {
                token.ThrowIfCancellationRequested();
                int count = (int)Math.Min(ReadBufferSize, bytes - done);
                ReadExactly(input, buffer.AsSpan(0, count), offset + done);
                hash.AppendData(buffer.AsSpan(0, count));
                done += count;
            }
            long padding = paddedLength - bytes;
            if (padding > 0) buffer.AsSpan(0, (int)Math.Min(padding, ReadBufferSize)).Clear();
            while (padding > 0)
            {
                token.ThrowIfCancellationRequested();
                int count = (int)Math.Min(padding, ReadBufferSize);
                hash.AppendData(buffer.AsSpan(0, count));
                padding -= count;
            }
            hash.GetHashAndReset(digest);
        }

        public void Dispose()
        {
            hash.Dispose();
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}

internal sealed class ProgressMeter(string stage, int total, IProgress<ArchiveProgress>? progress)
{
    private int completed;
    private long lastReported = Environment.TickCount64;

    internal void Advance()
    {
        if (progress == null) return;
        int done = Interlocked.Increment(ref completed);
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref lastReported);
        if (now - last >= 75 && Interlocked.CompareExchange(ref lastReported, now, last) == last)
            progress.Report(new ArchiveProgress(stage, (double)done / total));
    }

    internal void Finish() => progress?.Report(new ArchiveProgress(stage, 1));
}
