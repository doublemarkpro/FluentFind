using System;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FluentFind;

internal static class ShortcutIconFile
{
    const int HeaderSize = 40; // BITMAPINFOHEADER
    static int MaskStride(int edge) => (edge + 31) / 32 * 4;
    static int FrameSize(int edge) => HeaderSize + (edge * 4 + MaskStride(edge)) * edge;

    public static byte[] Encode(uint seed)
    {
        ReadOnlySpan<int> sizes = [16, 20, 24, 28, 32, 40, 48, 64, 96, 128, 256];
        int offset = 6 + 16 * sizes.Length;
        int length = offset;
        foreach (int edge in sizes) length += FrameSize(edge);

        var file = new byte[length];
        WriteUInt16LittleEndian(file.AsSpan(2), 1); // ICONDIR, type icon
        WriteUInt16LittleEndian(file.AsSpan(4), (ushort)sizes.Length);
        for (int i = 0; i < sizes.Length; i++)
        {
            int edge = sizes[i], size = FrameSize(edge);
            Span<byte> entry = file.AsSpan(6 + 16 * i, 16);
            entry[0] = entry[1] = (byte)(edge % 256); // Zero denotes 256 px.
            WriteUInt16LittleEndian(entry[4..], 1);
            WriteUInt16LittleEndian(entry[6..], 32);
            WriteInt32LittleEndian(entry[8..], size);
            WriteInt32LittleEndian(entry[12..], offset);
            WriteFrame(file.AsSpan(offset, size), edge, seed);
            offset += size;
        }
        return file;
    }

    static void WriteFrame(Span<byte> frame, int edge, uint seed)
    {
        WriteInt32LittleEndian(frame, HeaderSize);
        WriteInt32LittleEndian(frame[4..], edge);
        WriteInt32LittleEndian(frame[8..], 2 * edge); // Color bitmap plus AND mask.
        WriteUInt16LittleEndian(frame[12..], 1);
        WriteUInt16LittleEndian(frame[14..], 32);
        // BI_RGB permits zero image size. Both bitmaps are bottom up.
        int stride = 4 * edge, maskStride = MaskStride(edge);
        Span<byte> color = frame.Slice(HeaderSize, stride * edge);
        Span<byte> mask = frame[(HeaderSize + color.Length)..];
        byte[] pixels = AppIconArtwork.Render(edge, seed);
        for (int y = 0; y < edge; y++)
        {
            Span<byte> row = color.Slice(y * stride, stride);
            pixels.AsSpan((edge - 1 - y) * stride, stride).CopyTo(row);
            for (int x = 0; x < edge; x++)
            {
                int pos = 4 * x, alpha = row[pos + 3];
                if (alpha == 255) continue;
                if (alpha == 0)
                {
                    mask[y * maskStride + x / 8] |= (byte)(0x80 >> (x % 8));
                    continue;
                }
                // ICO stores straight BGRA. Only antialiased edges need conversion.
                for (int c = pos; c < pos + 3; c++)
                    row[c] = (byte)((row[c] * 255 + alpha / 2) / alpha);
            }
        }
    }
}
