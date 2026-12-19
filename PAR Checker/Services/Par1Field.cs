using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace ParChecker;

internal static class Par1Field
{
    private static readonly byte[] Powers = new byte[510];
    private static readonly byte[] Logs = new byte[256];
    private static readonly byte[][] Products = new byte[256][];
    private static readonly Vector256<byte>[] Low = new Vector256<byte>[256];
    private static readonly Vector256<byte>[] High = new Vector256<byte>[256];

    static Par1Field()
    {
        int value = 1;
        for (int i = 0; i < 255; i++)
        {
            Powers[i] = Powers[i + 255] = (byte)value;
            Logs[value] = (byte)i;
            value <<= 1;
            if (value > 255) value ^= 0x11D;
        }
        Span<byte> high = stackalloc byte[16];
        for (int i = 0; i < Products.Length; i++)
        {
            var products = new byte[256];
            if (i != 0)
                for (int j = 1; j < products.Length; j++) products[j] = Powers[Logs[i] + Logs[j]];
            Products[i] = products;
            for (int j = 0; j < high.Length; j++) high[j] = products[j << 4];
            Low[i] = Vector256.Create(Vector128.LoadUnsafe(ref MemoryMarshal.GetArrayDataReference(products)));
            High[i] = Vector256.Create(Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(high)));
        }
    }

    internal static ushort Factor(int block, int exponent) => Powers[Logs[block + 1] * exponent % 255];
    internal static ushort Product(ushort left, ushort right) => Products[left][right];
    internal static ushort Reciprocal(ushort value) => Powers[255 - Logs[value]];

    internal static void Add(ReadOnlySpan<byte> source, Span<byte> target, ushort factor)
    {
        if (factor == 0) return;
        int i = 0;
        if (Avx2.IsSupported)
        {
            var mask = Vector256.Create((byte)15);
            var low = Low[factor];
            var high = High[factor];
            ref byte input = ref MemoryMarshal.GetReference(source);
            ref byte output = ref MemoryMarshal.GetReference(target);
            for (; i <= source.Length - 32; i += 32)
            {
                var data = Vector256.LoadUnsafe(ref input, (nuint)i);
                var product = Avx2.Xor(Avx2.Shuffle(low, Avx2.And(data, mask)),
                    Avx2.Shuffle(high, Avx2.And(Avx2.ShiftRightLogical(data.AsUInt16(), 4).AsByte(), mask)));
                Avx2.Xor(Vector256.LoadUnsafe(ref output, (nuint)i), product).StoreUnsafe(ref output, (nuint)i);
            }
        }
        byte[] products = Products[factor];
        for (; i < source.Length; i++) target[i] ^= products[source[i]];
    }
}
