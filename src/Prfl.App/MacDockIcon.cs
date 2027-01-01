using System.Runtime.InteropServices;
using Avalonia.Platform;

namespace Prfl.App;

/// <summary>Sets the icon in the macOS Dock. Avalonia doesn't do this, and a program that isn't an app bundle has none.</summary>
internal static partial class MacDockIcon
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";

    public static void Set()
    {
        if (!OperatingSystem.IsMacOS()) return;
        using var stream = AssetLoader.Open(new Uri("avares://prfl/Assets/icon.png"));
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        var data = Send(Class("NSData"), Selector("dataWithBytes:length:"), bytes, bytes.Length);
        var image = Send(Send(Class("NSImage"), Selector("alloc")), Selector("initWithData:"), data);
        if (image == 0) return;
        Send(Send(Class("NSApplication"), Selector("sharedApplication")), Selector("setApplicationIconImage:"), image);
        Send(image, Selector("release"));
    }

    [LibraryImport(ObjC, EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Class(string name);
    [LibraryImport(ObjC, EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Selector(string name);
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint target, nint selector);
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint target, nint selector, nint argument);
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint target, nint selector, byte[] bytes, nint length);
}
