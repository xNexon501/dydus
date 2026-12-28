using System.Buffers.Binary;

namespace Dydus.Windows.Trust;

/// <summary>
/// Undoes 7-Zip's BCJ filter for x86 programs: before packing, the relative targets of calls and jumps (E8 and E9) were made
/// absolute, because equal bytes pack better. Same steps as <c>x86_Convert</c> in 7-Zip's public domain <c>Bra86.c</c>.
/// </summary>
internal static class X86Calls
{
    /// <summary>What a call or jump takes: its own byte and the four of its target.</summary>
    public const int Longest = 5;

    private static ReadOnlySpan<byte> MayFollow => [1, 1, 1, 0, 1, 0, 0, 0];

    private static ReadOnlySpan<byte> LastOf => [0, 1, 2, 2, 3, 3, 3, 3];

    /// <summary>
    /// Changes <paramref name="data"/> in place and returns how many bytes are final. The rest, at most four, belongs in front of
    /// the bytes that follow; at the end of the packed stream it stays as it is.
    /// </summary>
    /// <param name="position">The position of the first byte in the packed stream.</param>
    /// <param name="state">What the bytes before mean for the next ones; 0 at the start of the stream.</param>
    public static int Undo(Span<byte> data, long position, ref uint state)
    {
        if (data.Length < Longest)
        {
            return 0;
        }

        uint mask = state & 7;
        int at = 0;
        long previous = -1;
        int limit = data.Length - 4;
        while (true)
        {
            while (at < limit && (data[at] & 0xFE) != 0xE8)
            {
                at++;
            }

            if (at >= limit)
            {
                break;
            }

            long distance = at - previous;
            if (distance > 3)
            {
                mask = 0;
            }
            else
            {
                mask = (mask << ((int)distance - 1)) & 7;
                if (mask != 0 && (MayFollow[(int)mask] == 0 || IsSignByte(data[at + 4 - LastOf[(int)mask]])))
                {
                    previous = at++;
                    mask = ((mask << 1) & 7) | 1;
                    continue;
                }
            }

            previous = at;
            if (!IsSignByte(data[at + 4]))
            {
                mask = ((mask << 1) & 7) | 1;
                at++;
                continue;
            }

            var target = data.Slice(at + 1, 4);
            uint source = BinaryPrimitives.ReadUInt32LittleEndian(target);
            uint result;
            while (true)
            {
                result = source - (uint)(position + at + Longest);
                if (mask == 0)
                {
                    break;
                }

                int bits = LastOf[(int)mask] * 8;
                if (!IsSignByte((byte)(result >> (24 - bits))))
                {
                    break;
                }

                source = result ^ ((1u << (32 - bits)) - 1);
            }

            BinaryPrimitives.WriteUInt32LittleEndian(target, (result & 0x00FFFFFF) | ((0u - ((result >> 24) & 1)) << 24));
            at += Longest;
        }

        long last = at - previous;
        state = last > 3 ? 0 : (mask << ((int)last - 1)) & 7;
        return at;
    }

    /// <summary>
    /// The first place in <paramref name="data"/> where <see cref="Undo"/> can start without knowing what was before, or -1. That is
    /// after five bytes without a call or jump: one that began earlier has ended by then, and its state is 0 again.
    /// </summary>
    public static int FreshStart(ReadOnlySpan<byte> data)
    {
        int free = 0;
        for (int i = 0; i < data.Length; i++)
        {
            free = (data[i] & 0xFE) == 0xE8 ? 0 : free + 1;
            if (free == Longest)
            {
                return i + 1;
            }
        }

        return -1;
    }

    private static bool IsSignByte(byte value) => value is 0 or 0xFF;
}
