using System.Buffers;
using System.IO;
using Microsoft.Win32.SafeHandles;

namespace ParChecker;

internal static class ArchiveRepairer
{
    private sealed record Block(int File, long Offset, long Length, bool Valid);
    private sealed record StagedFile(string Temporary, string Final, string Backup);

    internal static string[] Repair(ArchiveCheck check, int workers, IProgress<ArchiveProgress>? progress, CancellationToken token)
    {
        if (!check.CanRepair) throw new InvalidOperationException("There are not enough recovery blocks to repair this set.");
        if (check.MissingBlocks > 2048) throw new InvalidOperationException("This repair exceeds the current 2,048 missing-block limit.");
        var archive = check.Archive;
        string root = archive.DataFolder;
        Block[] blocks = GetBlocks(check);
        int[] missing = Enumerable.Range(0, blocks.Length).Where(i => !blocks[i].Valid).ToArray();
        int[] selectedRows = GaloisField.IndependentRows(missing, archive.Recovery, token, archive.IsPar1);
        if (selectedRows.Length != missing.Length) throw new InvalidDataException("The available recovery blocks cannot reconstruct all missing blocks.");
        RecoverySlice[] recovery = selectedRows.Select(index => archive.Recovery[index]).ToArray();
        ushort[][] inverse = GaloisField.Invert(missing, recovery, token, archive.IsPar1);

        var inputs = new SafeFileHandle?[check.Files.Length];
        var outputs = new SafeFileHandle?[check.Files.Length];
        var parityHandles = new Dictionary<string, SafeFileHandle>(StringComparer.OrdinalIgnoreCase);
        var staged = new List<StagedFile>();
        try
        {
            for (int i = 0; i < check.Files.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var result = check.Files[i];
                if (result.InputPath != null && result.File.Recoverable)
                    inputs[i] = ArchiveVerifier.OpenExisting(result.InputPath) ?? throw new IOException("A verified file disappeared. Verify the set again.");
                if (result.Complete || !result.File.Recoverable) continue;
                RecoveryArchive.CheckWritePath(root, result.File.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(result.File.Path)!);
                string temporary = result.File.Path + "." + Guid.NewGuid().ToString("N") + ".parchecker-tmp";
                string backup = AvailableBackup(result.File.Path);
                var output = File.OpenHandle(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, FileOptions.RandomAccess);
                staged.Add(new StagedFile(temporary, result.File.Path, backup));
                outputs[i] = output;
                RandomAccess.SetLength(output, result.File.Length);
            }

            CopyExistingBlocks(blocks, inputs, outputs, new ArchiveProgressRange(progress, 0, 0.35), token);
            if (missing.Length > 0)
            {
                var destinations = missing.Select(index =>
                {
                    Block block = blocks[index];
                    return new CodingOutput(outputs[block.File]!, block.Offset, block.Length);
                }).ToArray();
                var sources = new List<CodingInput>();
                for (int row = 0; row < recovery.Length; row++)
                {
                    var slice = recovery[row];
                    if (!parityHandles.TryGetValue(slice.Path, out var handle))
                        parityHandles[slice.Path] = handle = ArchiveVerifier.OpenExisting(slice.Path) ??
                            throw new IOException("A recovery volume disappeared. Verify the set again.");
                    int rowIndex = row;
                    ushort[] factors = inverse.Select(coefficients => coefficients[rowIndex]).ToArray();
                    sources.Add(new CodingInput(handle, slice.Offset, archive.BlockSize, factors));
                }

                var coefficients = new ushort[blocks.Length][];
                Parallel.For(0, blocks.Length, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = token }, index =>
                {
                    if (!blocks[index].Valid || blocks[index].Length == 0) return;
                    ushort[] column = recovery.Select(slice => GaloisField.Factor(index, slice.Exponent, archive.IsPar1)).ToArray();
                    var factors = new ushort[missing.Length];
                    for (int row = 0; row < missing.Length; row++)
                    {
                        ushort result = 0;
                        for (int col = 0; col < column.Length; col++) result ^= GaloisField.Product(column[col], inverse[row][col], archive.IsPar1);
                        factors[row] = result;
                    }
                    coefficients[index] = factors;
                });
                for (int i = 0; i < blocks.Length; i++)
                {
                    Block block = blocks[i];
                    if (block.Valid && block.Length != 0)
                        sources.Add(new CodingInput(inputs[block.File]!, block.Offset, block.Length, coefficients[i]));
                }
                ParityCoding.Process(archive.BlockSize, sources.ToArray(), destinations, workers, "Reconstructing blocks",
                    new ArchiveProgressRange(progress, 0.35, 0.8), token, archive.IsPar1);
            }

            var meter = new ProgressMeter("Checking repaired files", staged.Count, new ArchiveProgressRange(progress, 0.8, 0.99));
            Parallel.For(0, check.Files.Length, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = token }, i =>
            {
                if (outputs[i] is not { } output) return;
                var file = check.Files[i].File;
                using var buffer = new ArchiveVerifier.DigestBuffer();
                if (!buffer.Matches(output, 0, file.Length, file.Length, file.Hash, token))
                    throw new InvalidDataException($"Reconstructed data failed the integrity check for '{file.Name}'. The original files were preserved.");
                RandomAccess.FlushToDisk(output);
                meter.Advance();
            });
            meter.Finish();
            foreach (var output in outputs) output?.Dispose();
            foreach (var input in inputs) input?.Dispose();
            token.ThrowIfCancellationRequested();
            return Publish(staged, root);
        }
        finally
        {
            foreach (var output in outputs) output?.Dispose();
            foreach (var input in inputs) input?.Dispose();
            foreach (var handle in parityHandles.Values) handle.Dispose();
            foreach (var file in staged) RemoveTemporary(file.Temporary);
        }
    }

    private static Block[] GetBlocks(ArchiveCheck check)
    {
        var blocks = new List<Block>();
        for (int file = 0; file < check.Files.Length; file++)
        {
            FileCheck result = check.Files[file];
            for (int i = 0; i < result.Valid.Length; i++)
            {
                long offset = (long)i * check.Archive.BlockSize;
                long length = Math.Min(check.Archive.BlockSize, result.File.Length - offset);
                blocks.Add(new Block(file, offset, length, result.Valid[i]));
            }
        }
        return blocks.ToArray();
    }

    private static void CopyExistingBlocks(Block[] blocks, SafeFileHandle?[] inputs, SafeFileHandle?[] outputs,
        IProgress<ArchiveProgress> progress, CancellationToken token)
    {
        int count = blocks.Count(block => block.Valid && outputs[block.File] != null);
        var meter = new ProgressMeter("Copying intact blocks", count, progress);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        try
        {
            foreach (var block in blocks)
            {
                if (!block.Valid || outputs[block.File] is not { } output) continue;
                for (long offset = 0; offset < block.Length;)
                {
                    token.ThrowIfCancellationRequested();
                    int length = (int)Math.Min(buffer.Length, block.Length - offset);
                    var span = buffer.AsSpan(0, length);
                    ArchiveVerifier.ReadExactly(inputs[block.File]!, span, block.Offset + offset);
                    RandomAccess.Write(output, span, block.Offset + offset);
                    offset += length;
                }
                meter.Advance();
            }
            if (count > 0) meter.Finish();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static string AvailableBackup(string path)
    {
        string backup = path + ".damaged";
        for (int number = 2; File.Exists(backup) || Directory.Exists(backup); number++)
            backup = path + $".damaged.{number}";
        return backup;
    }

    private static string[] Publish(List<StagedFile> files, string root)
    {
        var installed = new List<(StagedFile File, bool Replaced)>();
        try
        {
            foreach (var file in files)
            {
                RecoveryArchive.CheckWritePath(root, file.Final);
                bool replace = File.Exists(file.Final);
                if (replace)
                {
                    if (File.Exists(file.Backup) || Directory.Exists(file.Backup))
                        throw new IOException($"The backup path '{file.Backup}' is already in use.");
                    File.Replace(file.Temporary, file.Final, file.Backup);
                }
                else File.Move(file.Temporary, file.Final);
                installed.Add((file, replace));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            var failures = new List<string>();
            foreach (var (file, replaced) in installed.AsEnumerable().Reverse())
            {
                try
                {
                    if (replaced) File.Replace(file.Backup, file.Final, null);
                    else File.Move(file.Final, file.Temporary);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failures.Add(file.Final); }
            }
            if (failures.Count > 0) throw new IOException($"Repair could not restore the previous state for {string.Join(", ", failures)}. Check for .damaged backups.", error);
            throw;
        }
        return installed.Where(item => item.Replaced).Select(item => item.File.Backup).ToArray();
    }

    internal static void RemoveTemporary(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
