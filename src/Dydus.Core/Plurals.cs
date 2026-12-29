namespace Dydus.Core;

/// <summary>Which form of a word goes with a number.</summary>
public enum PluralForm
{
    /// <summary>1. In Russian also 21, 31, 101 ... (but not 11), so a text for it has to show the number.</summary>
    One,

    /// <summary>Polish and Russian only: 2, 3, 4, 22, 23, 24 ... (but not 12, 13, 14).</summary>
    Few,
    Many,
}

public static class Plurals
{
    /// <param name="number">The number the word goes with.</param>
    /// <param name="language">Two-letter code: "pl" and "ru" have three forms, each by its own rule. Every other language has two.</param>
    public static PluralForm Of(int number, string language)
    {
        int n = Math.Abs(number);
        bool one = language == "ru" ? n % 10 == 1 && n % 100 != 11 : n == 1;
        bool few = language is "pl" or "ru" && n % 10 is >= 2 and <= 4 && n % 100 is not (>= 12 and <= 14);
        return one ? PluralForm.One : few ? PluralForm.Few : PluralForm.Many;
    }
}
