namespace Dydus.Core;

/// <summary>Which form of a word goes with a number.</summary>
public enum PluralForm
{
    One,

    /// <summary>Polish only: 2, 3, 4, 22, 23, 24 ... (but not 12, 13, 14).</summary>
    Few,
    Many,
}

public static class Plurals
{
    /// <param name="polish">Polish has three forms, English two.</param>
    public static PluralForm Of(int number, bool polish)
    {
        int n = Math.Abs(number);
        return n == 1 ? PluralForm.One
            : polish && n % 10 is >= 2 and <= 4 && n % 100 is not (>= 12 and <= 14) ? PluralForm.Few
            : PluralForm.Many;
    }
}
