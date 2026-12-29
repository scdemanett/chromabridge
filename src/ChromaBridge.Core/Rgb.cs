// Licensed under the MIT license. See LICENSE.txt in the project root.

namespace ChromaBridge;

/// <summary>
/// A color with 8 bits per channel.
/// </summary>
public readonly record struct Rgb(byte R, byte G, byte B)
{

    /// <summary>
    /// Reads a Windows COLORREF value (0x00BBGGRR), the format Razer and ASUS both use.
    /// </summary>
    public static Rgb FromColorRef(uint value) => new((byte)(value & 0xFF), (byte)((value >> 8) & 0xFF), (byte)((value >> 16) & 0xFF));

    /// <summary>
    /// The color as a Windows COLORREF value (0x00BBGGRR).
    /// </summary>
    public uint ToColorRef() => (uint)(R | (G << 8) | (B << 16));

    public override string ToString() => $"#{R:X2}{G:X2}{B:X2}";
}

/// <summary>
/// One frame from Razer Chroma Broadcast: the five Chroma Link colors.
/// </summary>
public readonly record struct ChromaFrame(Rgb Color1, Rgb Color2, Rgb Color3, Rgb Color4, Rgb Color5)
{
    public const int ColorCount = 5;

    public Rgb this[int index] => index switch
    {
        0 => Color1,
        1 => Color2,
        2 => Color3,
        3 => Color4,
        4 => Color5,
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };

    /// <summary>Reads what <see cref="ToColorRefs"/> wrote; null when it is not a frame.</summary>
    public static ChromaFrame? FromColorRefs(uint[]? values) => values is { Length: ColorCount }
        ? new ChromaFrame(Rgb.FromColorRef(values[0]), Rgb.FromColorRef(values[1]), Rgb.FromColorRef(values[2]), Rgb.FromColorRef(values[3]), Rgb.FromColorRef(values[4]))
        : null;

    /// <summary>The five colors as COLORREF values, for a message.</summary>
    public uint[] ToColorRefs() => [Color1.ToColorRef(), Color2.ToColorRef(), Color3.ToColorRef(), Color4.ToColorRef(), Color5.ToColorRef()];

    public override string ToString() => $"{Color1} {Color2} {Color3} {Color4} {Color5}";
}
