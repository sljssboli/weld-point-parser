using System.Globalization;

namespace WeldPointChecker.Core.Text;

/// <summary>Natural, case-insensitive ordering: FE020 &lt; FE100, CASE 2 &lt; CASE 16.</summary>
public sealed class NaturalStringComparer : IComparer<string>
{
    public static readonly NaturalStringComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;

        int i = 0, j = 0;
        while (i < x.Length && j < y.Length)
        {
            if (char.IsDigit(x[i]) && char.IsDigit(y[j]))
            {
                int si = i, sj = j;
                while (i < x.Length && char.IsDigit(x[i])) i++;
                while (j < y.Length && char.IsDigit(y[j])) j++;

                ReadOnlySpan<char> a = x.AsSpan(si, i - si);
                ReadOnlySpan<char> b = y.AsSpan(sj, j - sj);
                int az = 0, bz = 0;
                while (az < a.Length - 1 && a[az] == '0') az++;
                while (bz < b.Length - 1 && b[bz] == '0') bz++;
                int al = a.Length - az, bl = b.Length - bz;
                if (al != bl) return al.CompareTo(bl);
                int digitCompare = a.Slice(az).SequenceCompareTo(b.Slice(bz));
                if (digitCompare != 0) return digitCompare;
                continue;
            }

            char cx = char.ToUpper(x[i], CultureInfo.InvariantCulture);
            char cy = char.ToUpper(y[j], CultureInfo.InvariantCulture);
            if (cx != cy) return cx.CompareTo(cy);
            i++;
            j++;
        }

        int rem = (x.Length - i).CompareTo(y.Length - j);
        return rem != 0 ? rem : string.CompareOrdinal(x, y);
    }
}
