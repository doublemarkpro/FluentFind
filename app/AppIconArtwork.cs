using System;
using System.Numerics;

namespace FluentFind;

// Shared by the compiled application and scripts/icon.ps1. Render at the
// destination size so Explorer never has to shrink a padded 256 px bitmap.
internal static class AppIconArtwork
{
    static (Vector3 Tab, Vector3 Top, Vector3 Bottom) Colors(uint? seed)
    {
        if (seed is not uint rgb) return (new(53, 204, 255), new(16, 146, 255), new(28, 55, 202));
        var color = new Vector3((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        // Keep the white lens legible on very pale seeds and the folder
        // visible on a dark taskbar even for a near-black custom color.
        float level = Vector3.Dot(color, new Vector3(.213f, .715f, .072f));
        if (level > 135) color *= 135 / level;
        if (level < 48) color = Vector3.Lerp(color, new Vector3(255), (48 - level) / (255 - level));
        var top = Vector3.Min(new Vector3(255), color * 1.28f + new Vector3(10));
        return (Vector3.Lerp(top, new Vector3(255), .38f), top, color * .71f);
    }

    static bool Inside(float x, float y, float top, float radius)
    {
        float dx = Math.Max(0, Math.Abs(x - 32) - (32 - radius));
        float dy = Math.Max(0, Math.Max(top + radius - y, y - (64 - radius)));
        return dx * dx + dy * dy <= radius * radius;
    }

    static bool Lens(float x, float y, float stroke)
    {
        x -= 28;
        y -= 34;
        const float radius = 12.6f;
        float d2 = x * x + y * y;
        if (d2 >= (radius - stroke) * (radius - stroke) &&
            d2 <= (radius + stroke) * (radius + stroke)) return true;
        // Round-ended diagonal handle, joined to the ring.
        float t = Math.Clamp((x + y) * .5f, 9f, 19.5f);
        x -= t;
        y -= t;
        return x * x + y * y <= stroke * stroke;
    }

    // Premultiplied BGRA, top down, suitable for WinUI and Win32 DIBs.
    public static byte[] Render(int edge, uint? seed)
    {
        if (edge is < 1 or > 512) throw new ArgumentOutOfRangeException(nameof(edge));
        var (tab, top, bottom) = Colors(seed);
        int samples = edge <= 24 ? 8 : 4;
        float scale = 64f / (samples * edge);
        float stroke = edge <= 20 ? 3.35f : 2.95f;
        var pixels = new byte[edge * edge * 4];
        int offset = 0;
        for (int row = 0; row < edge; row++)
        for (int col = 0; col < edge; col++)
        {
            int folder = 0, face = 0, lens = 0;
            for (int sy = 0; sy < samples; sy++)
            for (int sx = 0; sx < samples; sx++)
            {
                float x = (col * samples + sx + .5f) * scale;
                float y = (row * samples + sy + .5f) * scale;
                if (Inside(x, y, 15, 10))
                {
                    if (Lens(x, y, stroke)) lens++;
                    else face++;
                }
                else if (Inside(x, y, 8, 9) ||
                         (x < 34 && y >= x - 26 && Inside(x, y, 0, 9))) folder++;
            }
            float gradient = Math.Clamp(((col + .5f) * .35f + (row + .5f) * .95f) / edge - .22f, 0, 1);
            var front = Vector3.Lerp(top, bottom, gradient);
            var back = Vector3.Lerp(tab, top, (col + .5f) / edge * .48f);
            int count = samples * samples;
            var c = (back * folder + front * face + new Vector3(255 * lens)) / count;
            pixels[offset++] = (byte)MathF.Round(c.Z);
            pixels[offset++] = (byte)MathF.Round(c.Y);
            pixels[offset++] = (byte)MathF.Round(c.X);
            pixels[offset++] = (byte)MathF.Round(255f * (folder + face + lens) / count);
        }
        return pixels;
    }
}
