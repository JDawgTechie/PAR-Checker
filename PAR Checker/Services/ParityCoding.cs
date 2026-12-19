using System.Buffers;
using System.IO;
using System.IO.MemoryMappedFiles;
using Microsoft.Win32.SafeHandles;

namespace ParChecker;

internal sealed record CodingInput(SafeFileHandle Handle, long Offset, long Length, ushort[] Factors);
internal sealed record CodingOutput(SafeFileHandle Handle, long Offset, long Length);

internal static class ParityCoding
{
    internal static void Process(long blockSize, CodingInput[] inputs, CodingOutput[] outputs, int workers,
        string stage, IProgress<ArchiveProgress>? progress, CancellationToken token, bool par1 = false)
    {
        if (outputs.Length == 0) return;
        const int memory = 192 * 1024 * 1024;
        const int alignment = 4096;
        int target = Math.Max(alignment, Math.Min(128 * 1024, (384 * 1024) / (outputs.Length + 1)));
        int width = Math.Max(alignment, Math.Min(target, memory / workers / (outputs.Length + 1)) / alignment * alignment);
        int stripes = checked((int)(1 + (blockSize - 1) / width));
        int concurrency = Math.Min(workers, Math.Max(1, memory / (width * (outputs.Length + 1))));
        var meter = new ProgressMeter(stage, stripes, progress);
        var mapped = new Dictionary<SafeFileHandle, MappedInput?>();
        try
        {
            foreach (var input in inputs)
            {
                if (!mapped.ContainsKey(input.Handle)) mapped[input.Handle] = MappedInput.TryOpen(input.Handle);
            }
            var readers = inputs.Select(input => (Input: input, Map: mapped[input.Handle])).ToArray();
            Parallel.For(0, stripes, new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = token },
                () => ArrayPool<byte>.Shared.Rent(checked(width * (outputs.Length + 1))),
                (stripe, _, workspace) =>
                {
                    long position = (long)stripe * width;
                    int bytes = (int)Math.Min(width, blockSize - position);
                    workspace.AsSpan(width, width * outputs.Length).Clear();
                    foreach (var (source, map) in readers)
                    {
                        token.ThrowIfCancellationRequested();
                        if (source.Length <= position) continue;
                        int available = (int)Math.Min(bytes, source.Length - position);
                        int padded = par1 ? available : (available + 3) & ~3;
                        long offset = source.Offset + position;
                        ReadOnlySpan<byte> data;
                        if (map != null && available == padded)
                            data = map.Read(offset, available);
                        else
                        {
                            Span<byte> buffer = workspace.AsSpan(0, padded);
                            ArchiveVerifier.ReadExactly(source.Handle, buffer[..available], offset);
                            buffer[available..].Clear();
                            data = buffer;
                        }
                        for (int output = 0; output < outputs.Length; output++)
                        {
                            var destination = workspace.AsSpan(width * (output + 1), padded);
                            if (par1) Par1Field.Add(data, destination, source.Factors[output]);
                            else GaloisField.Add(data, destination, source.Factors[output]);
                        }
                    }
                    for (int output = 0; output < outputs.Length; output++)
                    {
                        CodingOutput destination = outputs[output];
                        if (destination.Length <= position) continue;
                        int written = (int)Math.Min(bytes, destination.Length - position);
                        RandomAccess.Write(destination.Handle, workspace.AsSpan(width * (output + 1), written), destination.Offset + position);
                    }
                    meter.Advance();
                    return workspace;
                }, workspace => ArrayPool<byte>.Shared.Return(workspace));
        }
        finally
        {
            foreach (var map in mapped.Values) map?.Dispose();
        }
        meter.Finish();
    }

    private sealed unsafe class MappedInput : IDisposable
    {
        private readonly MemoryMappedFile file;
        private readonly MemoryMappedViewAccessor view;
        private readonly byte* bytes;

        private MappedInput(MemoryMappedFile file, MemoryMappedViewAccessor view)
        {
            this.file = file;
            this.view = view;
            byte* pointer = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
            bytes = pointer + view.PointerOffset;
        }

        internal static MappedInput? TryOpen(SafeFileHandle handle)
        {
            MemoryMappedFile? file = null;
            MemoryMappedViewAccessor? view = null;
            try
            {
                file = MemoryMappedFile.CreateFromFile(handle, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, true);
                view = file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
                return new MappedInput(file, view);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                view?.Dispose();
                file?.Dispose();
                return null;
            }
        }

        internal ReadOnlySpan<byte> Read(long offset, int count) => new(bytes + offset, count);

        public void Dispose()
        {
            view.SafeMemoryMappedViewHandle.ReleasePointer();
            view.Dispose();
            file.Dispose();
        }
    }
}
