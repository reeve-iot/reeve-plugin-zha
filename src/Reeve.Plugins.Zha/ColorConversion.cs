namespace Reeve.Plugins.Zha;

internal static class ColorConversion
{
    public static (byte Red, byte Green, byte Blue) ToRgb(double x, double y)
    {
        if (y <= 0) return (255, 255, 255);
        var bigX = x / y;
        var bigZ = (1 - x - y) / y;
        double[] linear =
        [
            3.2404542 * bigX - 1.5371385 - 0.4985314 * bigZ,
            -0.9692660 * bigX + 1.8760108 + 0.0415560 * bigZ,
            0.0556434 * bigX - 0.2040259 + 1.0572252 * bigZ,
        ];
        var brightest = linear.Max();
        if (brightest <= 0) return (255, 255, 255);
        var channels = linear.Select(value => Encode(Math.Max(0, value / brightest))).ToArray();
        return (channels[0], channels[1], channels[2]);
    }

    public static (double X, double Y) ToXy(byte red, byte green, byte blue)
    {
        var (r, g, b) = (Decode(red), Decode(green), Decode(blue));
        var bigX = 0.4124564 * r + 0.3575761 * g + 0.1804375 * b;
        var bigY = 0.2126729 * r + 0.7151522 * g + 0.0721750 * b;
        var bigZ = 0.0193339 * r + 0.1191920 * g + 0.9503041 * b;
        var sum = bigX + bigY + bigZ;
        return sum <= 0 ? (0.3127, 0.3290) : (bigX / sum, bigY / sum);
    }

    public static (byte Red, byte Green, byte Blue) FromHue(double hue, double saturation)
    {
        var strength = saturation / 100;
        byte Channel(double offset)
        {
            var position = (offset + hue / 60) % 6;
            return (byte)Math.Round(255 * (1 - strength * Math.Clamp(Math.Min(position, 4 - position), 0, 1)));
        }
        return (Channel(5), Channel(3), Channel(1));
    }

    public static (double Hue, double Saturation) ToHue(byte red, byte green, byte blue)
    {
        var highest = Math.Max(red, Math.Max(green, blue));
        var spread = highest - Math.Min(red, Math.Min(green, blue));
        if (spread == 0) return (0, 0);
        double width = spread;
        var sector = highest == red ? (green - blue) / width : highest == green ? 2 + (blue - red) / width : 4 + (red - green) / width;
        return ((sector * 60 + 360) % 360, width / highest * 100);
    }

    private static byte Encode(double linear) =>
        (byte)Math.Round(255 * (linear <= 0.0031308 ? 12.92 * linear : 1.055 * Math.Pow(linear, 1 / 2.4) - 0.055));

    private static double Decode(byte channel)
    {
        var value = channel / 255.0;
        return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
    }
}
