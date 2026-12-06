using System;
using System.Buffers.Binary;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace QuickTranslate.Windows;

internal sealed class TrayIcon : SafeHandleZeroOrMinusOneIsInvalid
{
    private static readonly byte[] Artwork = ReadArtwork();
    public int PixelSize { get; }

    private TrayIcon(nint icon, int size) : base(true)
    {
        SetHandle(icon);
        PixelSize = size;
    }

    private static byte[] ReadArtwork()
    {
        using var resource = typeof(TrayIcon).Assembly.GetManifestResourceStream("QuickTranslate.TrayIcon.ico")
            ?? throw new InvalidDataException("Tray icon resource is missing.");
        var data = new byte[checked((int)resource.Length)];
        resource.ReadExactly(data);
        return data;
    }

    internal static ReadOnlySpan<byte> SelectFrame(ReadOnlySpan<byte> ico, int size)
    {
        const int header = 6, entrySize = 16;
        if (ico.Length < header || BinaryPrimitives.ReadUInt32LittleEndian(ico) != 0x00010000)
            throw new InvalidDataException("Invalid ICO header.");
        int count = BinaryPrimitives.ReadUInt16LittleEndian(ico[4..]);
        if (count == 0 || count > (ico.Length - header) / entrySize)
            throw new InvalidDataException("Invalid ICO directory.");

        int best = 0, bestDistance = int.MaxValue, bestWidth = 0;
        for (int i = 0; i < count; i++)
        {
            int offset = header + i * entrySize;
            int width = ico[offset] == 0 ? 256 : ico[offset];
            int distance = Math.Abs(width - size);
            if (distance < bestDistance || (distance == bestDistance && width > bestWidth))
            {
                best = offset;
                bestDistance = distance;
                bestWidth = width;
            }
        }
        int length = BinaryPrimitives.ReadInt32LittleEndian(ico[(best + 8)..]);
        int start = BinaryPrimitives.ReadInt32LittleEndian(ico[(best + 12)..]);
        if (start < header + count * entrySize || length <= 0 || start > ico.Length - length)
            throw new InvalidDataException("Invalid ICO image bounds.");
        return ico.Slice(start, length);
    }

    public static TrayIcon Create(int size)
    {
        // The native icon resource API expects a DWORD-aligned image, without the ICO directory.
        var image = SelectFrame(Artwork, size).ToArray();
        nint icon = CreateIconFromResourceEx(image, (uint)image.Length, true, 0x00030000, size, size, 0);
        if (icon == 0) throw new Win32Exception();
        return new TrayIcon(icon, size);
    }

    protected override bool ReleaseHandle() => DesktopInterop.DestroyIcon(handle);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint CreateIconFromResourceEx(byte[] image, uint length, bool icon,
        uint version, int width, int height, uint flags);
}
