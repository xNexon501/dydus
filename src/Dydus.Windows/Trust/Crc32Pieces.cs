namespace Dydus.Windows.Trust;

/// <summary>Puts the CRC-32 of a file together from those of its pieces, so several threads can write one file.</summary>
internal static class Crc32Pieces
{
    /// <summary>CRC-32's polynomial, lowest power first.</summary>
    private const uint Polynomial = 0xEDB88320;

    private const uint One = 1u << 31;

    /// <summary>
    /// The checksum of two pieces, the second one <paramref name="secondLength"/> bytes long. A CRC is the remainder of a division,
    /// so the first piece only has to be moved on by the length of the second: multiplied by x to the power of its bits.
    /// </summary>
    public static uint Join(uint first, uint second, long secondLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(secondLength);
        uint shift = One;

        // x^8 for one byte, squared for every binary digit of the length.
        uint power = One >> 8;
        for (long rest = secondLength; rest > 0; rest >>= 1)
        {
            if ((rest & 1) != 0)
            {
                shift = Multiply(shift, power);
            }

            power = Multiply(power, power);
        }

        return Multiply(first, shift) ^ second;
    }

    /// <summary>The product of two polynomials, modulo CRC-32's.</summary>
    private static uint Multiply(uint a, uint b)
    {
        uint product = 0;
        for (uint bit = One; bit != 0; bit >>= 1)
        {
            if ((a & bit) != 0)
            {
                product ^= b;
            }

            b = (b & 1) != 0 ? (b >> 1) ^ Polynomial : b >> 1;
        }

        return product;
    }
}
