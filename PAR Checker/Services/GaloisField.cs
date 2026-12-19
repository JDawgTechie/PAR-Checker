using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace ParChecker;

internal static class GaloisField
{
    private const int Order = 65535;
    private static readonly ushort[] Powers = new ushort[Order * 2];
    private static readonly ushort[] Logarithms = new ushort[Order + 1];
    private static readonly int[] SliceLogs = new int[32768];
    private static readonly Lazy<Lookup[]> Lookups = new(BuildLookups);

    static GaloisField()
    {
        int value = 1;
        int slice = 0;
        for (int log = 0; log < Order; log++)
        {
            Powers[log] = Powers[log + Order] = (ushort)value;
            Logarithms[value] = (ushort)log;
            if (log % 3 != 0 && log % 5 != 0 && log % 17 != 0 && log % 257 != 0)
                SliceLogs[slice++] = log;
            value <<= 1;
            if (value > Order) value ^= 0x1100B;
        }
    }

    internal static ushort Factor(int block, int exponent, bool par1 = false) =>
        par1 ? Par1Field.Factor(block, exponent) : Powers[(int)((long)SliceLogs[block] * exponent % Order)];

    internal static ushort Product(ushort left, ushort right) =>
        left == 0 || right == 0 ? (ushort)0 : Powers[Logarithms[left] + Logarithms[right]];

    internal static ushort Product(ushort left, ushort right, bool par1) =>
        par1 ? Par1Field.Product(left, right) : Product(left, right);

    private static ushort Reciprocal(ushort value, bool par1) => par1 ? Par1Field.Reciprocal(value) : Powers[Order - Logarithms[value]];

    internal static int[] IndependentRows(int[] missing, RecoverySlice[] recovery, CancellationToken token, bool par1)
    {
        int count = missing.Length;
        var basis = new ushort[count][];
        var selected = new List<int>(count);
        for (int i = 0; i < recovery.Length && selected.Count < count; i++)
        {
            token.ThrowIfCancellationRequested();
            int exponent = recovery[i].Exponent;
            var row = missing.Select(block => Factor(block, exponent, par1)).ToArray();
            for (int p = 0; p < count; p++)
            {
                ushort factor = row[p];
                if (factor == 0) continue;
                if (basis[p] == null)
                {
                    ushort inverse = Reciprocal(factor, par1);
                    for (int j = p; j < count; j++) row[j] = Product(row[j], inverse, par1);
                    basis[p] = row;
                    selected.Add(i);
                    break;
                }
                for (int j = p; j < count; j++) row[j] ^= Product(factor, basis[p][j], par1);
            }
        }
        return selected.ToArray();
    }

    internal static ushort[][] Invert(int[] missing, RecoverySlice[] recovery, CancellationToken token, bool par1)
    {
        int count = missing.Length;
        var matrix = new ushort[count][];
        for (int row = 0; row < count; row++)
        {
            matrix[row] = new ushort[count * 2];
            for (int col = 0; col < count; col++) matrix[row][col] = Factor(missing[col], recovery[row].Exponent, par1);
            matrix[row][row + count] = 1;
        }
        for (int col = 0; col < count; col++)
        {
            token.ThrowIfCancellationRequested();
            int pivot = col;
            while (pivot < count && matrix[pivot][col] == 0) pivot++;
            if (pivot == count) throw new InvalidDataException("The available recovery blocks are not independent.");
            (matrix[pivot], matrix[col]) = (matrix[col], matrix[pivot]);
            ushort[] top = matrix[col];
            ushort inverse = Reciprocal(top[col], par1);
            for (int i = col; i < top.Length; i++) top[i] = Product(top[i], inverse, par1);
            for (int row = 0; row < count; row++)
            {
                if (row == col) continue;
                ushort[] bottom = matrix[row];
                ushort factor = bottom[col];
                if (factor == 0) continue;
                for (int i = col; i < top.Length; i++) bottom[i] ^= Product(factor, top[i], par1);
            }
        }
        return matrix.Select(row => row[count..]).ToArray();
    }

    internal static void Add(ReadOnlySpan<byte> source, Span<byte> target, ushort factor)
    {
        if (factor == 0) return;
        ref byte input = ref MemoryMarshal.GetReference(source);
        ref byte output = ref MemoryMarshal.GetReference(target);
        int position = 0;
        if (Avx2.IsSupported && source.Length >= 32)
        {
            if (factor == 1)
            {
                for (; position <= source.Length - 32; position += 32)
                {
                    var sum = Vector256.LoadUnsafe(ref output, (nuint)position);
                    var value = Vector256.LoadUnsafe(ref input, (nuint)position);
                    Avx2.Xor(sum, value).StoreUnsafe(ref output, (nuint)position);
                }
            }
            else
            {
                ref readonly Lookup lookup = ref Lookups.Value[factor];
                var nibble = Vector256.Create((byte)15);
                var mask = Vector256.Create((ushort)255);
                for (; position <= source.Length - 64; position += 64)
                {
                    var first = Vector256.LoadUnsafe(ref input, (nuint)position).AsUInt16();
                    var second = Vector256.LoadUnsafe(ref input, (nuint)(position + 32)).AsUInt16();
                    var lowBytes = Avx2.PackUnsignedSaturate(Avx2.And(first, mask).AsInt16(), Avx2.And(second, mask).AsInt16());
                    var highBytes = Avx2.PackUnsignedSaturate(Avx2.ShiftRightLogical(first, 8).AsInt16(), Avx2.ShiftRightLogical(second, 8).AsInt16());
                    var a = Avx2.And(lowBytes, nibble);
                    var b = Avx2.And(Avx2.ShiftRightLogical(lowBytes.AsUInt16(), 4).AsByte(), nibble);
                    var c = Avx2.And(highBytes, nibble);
                    var d = Avx2.And(Avx2.ShiftRightLogical(highBytes.AsUInt16(), 4).AsByte(), nibble);
                    var lowProduct = Avx2.Xor(Avx2.Xor(Avx2.Shuffle(lookup.ALow, a), Avx2.Shuffle(lookup.BLow, b)),
                        Avx2.Xor(Avx2.Shuffle(lookup.CLow, c), Avx2.Shuffle(lookup.DLow, d)));
                    var highProduct = Avx2.Xor(Avx2.Xor(Avx2.Shuffle(lookup.AHigh, a), Avx2.Shuffle(lookup.BHigh, b)),
                        Avx2.Xor(Avx2.Shuffle(lookup.CHigh, c), Avx2.Shuffle(lookup.DHigh, d)));
                    var lowSum = Avx2.Xor(Avx2.UnpackLow(lowProduct, highProduct), Vector256.LoadUnsafe(ref output, (nuint)position));
                    var highSum = Avx2.Xor(Avx2.UnpackHigh(lowProduct, highProduct), Vector256.LoadUnsafe(ref output, (nuint)(position + 32)));
                    lowSum.StoreUnsafe(ref output, (nuint)position);
                    highSum.StoreUnsafe(ref output, (nuint)(position + 32));
                }
            }
        }

        var sourceWords = MemoryMarshal.Cast<byte, ushort>(source[position..]);
        var targetWords = MemoryMarshal.Cast<byte, ushort>(target[position..source.Length]);
        for (int i = 0; i < sourceWords.Length; i++)
            targetWords[i] ^= factor == 1 ? sourceWords[i] : Product(sourceWords[i], factor);
    }

    private static Lookup[] BuildLookups()
    {
        var result = new Lookup[Order + 1];
        Span<byte> low = stackalloc byte[16];
        Span<byte> high = stackalloc byte[16];
        Span<Vector256<byte>> tables = stackalloc Vector256<byte>[8];
        for (int factor = 2; factor < result.Length; factor++)
        {
            for (int nibble = 0; nibble < 4; nibble++)
            {
                for (int i = 0; i < 16; i++)
                {
                    ushort value = Product((ushort)factor, (ushort)(i << (nibble * 4)));
                    low[i] = (byte)value;
                    high[i] = (byte)(value >> 8);
                }
                tables[nibble * 2] = Vector256.Create(Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(low)));
                tables[nibble * 2 + 1] = Vector256.Create(Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(high)));
            }
            result[factor] = new Lookup(tables[0], tables[1], tables[2], tables[3],
                tables[4], tables[5], tables[6], tables[7]);
        }
        return result;
    }

    private readonly record struct Lookup(Vector256<byte> ALow, Vector256<byte> AHigh,
        Vector256<byte> BLow, Vector256<byte> BHigh, Vector256<byte> CLow, Vector256<byte> CHigh,
        Vector256<byte> DLow, Vector256<byte> DHigh);
}
