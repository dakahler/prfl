using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Prfl.Core;

/// <summary>Turns encoded Swift names, such as $s11MiddleClick12TouchHandlerC…, into readable ones.</summary>
public static unsafe partial class SwiftNames
{
    private static readonly string[] DecoderPaths =
    [
        "/var/db/xcode_select_link/Toolchains/XcodeDefault.xctoolchain/usr/lib/libswiftDemangle.dylib",
        "/var/db/xcode_select_link/usr/lib/libswiftDemangle.dylib",
        "/Applications/Xcode.app/Contents/Developer/Toolchains/XcodeDefault.xctoolchain/usr/lib/libswiftDemangle.dylib",
        "/Library/Developer/CommandLineTools/usr/lib/libswiftDemangle.dylib",
    ];

    // Takes the encoded name, a buffer and its size. Returns the length of the whole result, or 0 if it can't decode the name.
    private static readonly delegate* unmanaged<byte*, byte*, nuint, nuint> Decoder = FindDecoder();

    public static bool CanDecode => Decoder != null;

    /// <summary>Returns the name unchanged if it isn't Swift, or if Apple's developer tools aren't installed.</summary>
    public static string Decode(string name)
    {
        if (Decoder == null || !(name.StartsWith("$s") || name.StartsWith("_$s") || name.StartsWith("$S"))) return name;
        var encoded = Encoding.UTF8.GetBytes(name + '\0');
        var buffer = new byte[1024];
        fixed (byte* input = encoded)
        {
            var length = Decode(input, buffer);
            if (length >= buffer.Length)
            {
                buffer = new byte[length + 1];
                length = Decode(input, buffer);
            }
            return length == 0 ? name : PutNameFirst(Encoding.UTF8.GetString(buffer, 0, length));
        }

        static int Decode(byte* input, byte[] buffer)
        {
            fixed (byte* output = buffer) return (int)Decoder(input, output, (nuint)buffer.Length);
        }
    }

    /// <summary>
    /// Moves descriptions behind the name they describe, so that lists show the useful part first. For example,
    /// "specialized closure #1 in variable initialization expression of A.b" becomes "A.b (closure 1, specialized)".
    /// </summary>
    internal static string PutNameFirst(string name)
    {
        List<string> places = [], kinds = [];
        while (Description().Match(name) is { Success: true } match)
        {
            var text = match.Groups["text"].Value;
            name = name[match.Length..];
            if (match.Groups["number"] is { Success: true } number) places.Add($"{text} {number.Value}");
            else if (text == "variable initialization expression")
            {
                // A closure here is simply the variable's value, so its number says enough.
                if (places.Count == 0) places.Add("initial value");
            }
            else kinds.Add(text);
        }
        if (places.Count > 0) kinds.Insert(0, string.Join(" in ", places));
        return kinds.Count == 0 ? name : $"{name} ({string.Join(", ", kinds)})";
    }

    [GeneratedRegex(@"^(?:(?<text>specialized|@objc|@nonobjc|merged) |(?<text>partial apply) for |(?<text>(?:implicit )?closure) #(?<number>\d+) in |(?<text>default argument) (?<number>\d+) of |(?<text>variable initialization expression) of )(?=.)")]
    private static partial Regex Description();

    private static delegate* unmanaged<byte*, byte*, nuint, nuint> FindDecoder()
    {
        if (!OperatingSystem.IsMacOS()) return null;
        foreach (var path in DecoderPaths)
            if (File.Exists(path) && NativeLibrary.TryLoad(path, out var library)
                && NativeLibrary.TryGetExport(library, "swift_demangle_getSimplifiedDemangledName", out var function))
                return (delegate* unmanaged<byte*, byte*, nuint, nuint>)function;
        return null;
    }
}
