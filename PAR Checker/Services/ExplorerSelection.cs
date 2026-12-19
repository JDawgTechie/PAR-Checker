using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ParChecker;

internal static partial class ExplorerSelection
{
    internal const string Argument = "--explorer-selection";

    internal static string[] Read(string value)
    {
        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long handleValue) || handleValue <= 0)
            throw new InvalidDataException("Explorer did not pass a valid file selection.");

        using var handle = new SafeFileHandle((nint)handleValue, ownsHandle: true);
        if (GetFileType(handle) != 1)
            throw new InvalidDataException("Explorer did not pass a readable file selection.");

        using var stream = new FileStream(handle, FileAccess.Read);
        using var reader = new StreamReader(stream, Encoding.Unicode);
        var paths = new List<string>();
        while (reader.ReadLine() is { } path)
            if (Path.IsPathFullyQualified(path)) paths.Add(path);
        return paths.ToArray();
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint GetFileType(SafeFileHandle file);
}
