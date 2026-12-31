using System.Globalization;

namespace FusePlayer.Services;

/// <summary>
/// Natural text ordering for user-visible names. Diacritics and case do not
/// affect the primary order; the original spelling is used as a stable tie
/// breaker so display values themselves remain unchanged.
/// </summary>
public sealed class NaturalTextComparer : IComparer<string>
{
    private static readonly CompareInfo InvariantCompareInfo =
        CultureInfo.InvariantCulture.CompareInfo;
    private const CompareOptions PrimaryOptions =
        CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;

    public static NaturalTextComparer Instance { get; } = new();

    private NaturalTextComparer()
    {
    }

    public int Compare(string? x, string? y) => CompareText(x, y);

    public static int CompareText(string? left, string? right)
    {
        if (ReferenceEquals(left, right))
            return 0;
        if (left is null)
            return -1;
        if (right is null)
            return 1;

        var primaryResult = CompareNaturalPrimary(left, right);
        return primaryResult != 0
            ? primaryResult
            : StringComparer.Ordinal.Compare(left, right);
    }

    private static int CompareNaturalPrimary(string left, string right)
    {
        var leftIndex = 0;
        var rightIndex = 0;
        while (leftIndex < left.Length && rightIndex < right.Length)
        {
            var leftDigit = char.IsDigit(left[leftIndex]);
            var rightDigit = char.IsDigit(right[rightIndex]);
            if (leftDigit && rightDigit)
            {
                var leftStart = leftIndex;
                var rightStart = rightIndex;
                while (leftIndex < left.Length && char.IsDigit(left[leftIndex]))
                    leftIndex++;
                while (rightIndex < right.Length && char.IsDigit(right[rightIndex]))
                    rightIndex++;

                var leftDigits = left[leftStart..leftIndex].TrimStart('0');
                var rightDigits = right[rightStart..rightIndex].TrimStart('0');
                if (leftDigits.Length != rightDigits.Length)
                    return leftDigits.Length.CompareTo(rightDigits.Length);

                var numericResult = string.Compare(leftDigits, rightDigits,
                    StringComparison.Ordinal);
                if (numericResult != 0)
                    return numericResult;
                continue;
            }

            var leftTextStart = leftIndex;
            var rightTextStart = rightIndex;
            while (leftIndex < left.Length && !char.IsDigit(left[leftIndex]))
                leftIndex++;
            while (rightIndex < right.Length && !char.IsDigit(right[rightIndex]))
                rightIndex++;

            var textResult = InvariantCompareInfo.Compare(
                left[leftTextStart..leftIndex], right[rightTextStart..rightIndex],
                PrimaryOptions);
            if (textResult != 0)
                return textResult;
        }

        return (left.Length - leftIndex).CompareTo(right.Length - rightIndex);
    }
}
