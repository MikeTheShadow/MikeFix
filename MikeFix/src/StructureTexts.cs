using System;
using System.Buffers.Binary;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.MathTools;

namespace MikeFix;

/// <summary>
/// Structures keep the contents of chests, signs and chiselled blocks as text, five characters for every four bytes. The game
/// makes a new array for each five characters and writes each byte to a stream. This gives the same text and the same bytes.
/// </summary>
internal static class StructureTextsPatch
{
    static readonly MethodInfo encode = AccessTools.Method(typeof(Ascii85), nameof(Ascii85.Encode)), decode = AccessTools.Method(typeof(Ascii85), nameof(Ascii85.Decode));
    static readonly GameMethod encoding = new(nameof(MikeFixConfig.FasterStructureTexts), encode), decoding = new(nameof(MikeFixConfig.FasterStructureTexts), decode);

    public static void Apply(Harmony harmony)
    {
        harmony.Patch(encode, prefix: new HarmonyMethod(typeof(StructureTextsPatch), nameof(BeforeEncode)));
        harmony.Patch(decode, prefix: new HarmonyMethod(typeof(StructureTextsPatch), nameof(BeforeDecode)));
    }

    static bool BeforeEncode(byte[]? bytes, ref string __result)
    {
        if (bytes == null || !MF.Config.FasterStructureTexts || !encoding.IsUnchanged) return true;
        __result = Encode(bytes);
        return false;
    }

    static bool BeforeDecode(string? encoded, ref byte[] __result)
    {
        if (encoded == null || !MF.Config.FasterStructureTexts || !decoding.IsUnchanged || Decode(encoded) is not { } bytes) return true;
        __result = bytes;
        return false;
    }

    internal static string Encode(byte[] bytes)
    {
        int whole = bytes.Length / 4, rest = bytes.Length % 4, length = rest > 0 ? rest + 1 : 0;
        for (int i = 0; i < whole; i++) length += BitConverter.ToUInt32(bytes, i * 4) == 0 ? 1 : 5;
        return string.Create(length, bytes, static (text, bytes) =>
        {
            ReadOnlySpan<byte> from = bytes;
            while (from.Length >= 4)
            {
                uint value = BinaryPrimitives.ReadUInt32BigEndian(from);
                from = from[4..];
                if (value == 0)
                {
                    text[0] = 'z';
                    text = text[1..];
                    continue;
                }
                Write(text[..5], value);
                text = text[5..];
            }
            if (from.Length == 0) return;
            uint last = 0;
            for (int i = 0; i < from.Length; i++) last |= (uint)from[i] << 24 - i * 8;
            Span<char> five = stackalloc char[5];
            Write(five, last);
            five[..text.Length].CopyTo(text);
        });
    }

    static void Write(Span<char> five, uint value)
    {
        for (int i = 4; i >= 0; i--)
        {
            uint next = value / 85;
            five[i] = (char)(value - next * 85 + '!');
            value = next;
        }
    }

    /// <summary>Null if there is anything wrong with the text. The game then says what.</summary>
    internal static byte[]? Decode(string encoded)
    {
        var text = encoded.AsSpan();
        int zeros = text.Count('z'), rest = (text.Length - zeros) % 5;
        if (rest == 1) return null;
        var bytes = new byte[(text.Length - zeros) / 5 * 4 + zeros * 4 + (rest > 0 ? rest - 1 : 0)];
        var to = bytes.AsSpan();
        while (text.Length > 0)
        {
            if (text[0] == 'z')
            {
                text = text[1..];
                to = to[4..]; // already 0
                continue;
            }
            int count = Math.Min(5, text.Length);
            ulong value = 0;
            for (int i = 0; i < 5; i++)
            {
                uint digit = i < count ? (uint)(text[i] - '!') : 84;
                if (digit > 84) return null;
                value = value * 85 + digit;
            }
            if (value > uint.MaxValue) return null;
            text = text[count..];
            if (count == 5)
            {
                BinaryPrimitives.WriteUInt32BigEndian(to, (uint)value);
                to = to[4..];
            }
            else for (int i = 0; i < count - 1; i++) to[i] = (byte)(value >> 24 - i * 8);
        }
        return bytes;
    }
}
