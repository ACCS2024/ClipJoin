namespace ClipJoin.Services;

/// <summary>
/// Natural string comparer that sorts numeric portions of strings numerically.
/// For example: "1.mp4", "2.mp4", "10.mp4" instead of "1.mp4", "10.mp4", "2.mp4".
/// Handles: leading zeros, very long numbers, mixed alpha-numeric segments,
/// and Unicode file names (Chinese, etc.).
/// </summary>
public class NaturalStringComparer : IComparer<string>
{
    public static readonly NaturalStringComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x == null) return -1;
        if (y == null) return 1;

        int ix = 0, iy = 0;
        while (ix < x.Length && iy < y.Length)
        {
            var cx = x[ix];
            var cy = y[iy];

            if (char.IsAsciiDigit(cx) && char.IsAsciiDigit(cy))
            {
                // Skip leading zeros, but count them for tie-breaking
                int zx = 0, zy = 0;
                while (ix < x.Length && x[ix] == '0') { zx++; ix++; }
                while (iy < y.Length && y[iy] == '0') { zy++; iy++; }

                // Extract numeric digits (without leading zeros)
                int startX = ix, startY = iy;
                while (ix < x.Length && char.IsAsciiDigit(x[ix])) ix++;
                while (iy < y.Length && char.IsAsciiDigit(y[iy])) iy++;

                int lenX = ix - startX;
                int lenY = iy - startY;

                // More digits (ignoring leading zeros) = larger number
                if (lenX != lenY) return lenX.CompareTo(lenY);

                // Same digit count: compare digit by digit
                for (int i = 0; i < lenX; i++)
                {
                    if (x[startX + i] != y[startY + i])
                        return x[startX + i].CompareTo(y[startY + i]);
                }

                // Identical numeric value: fewer leading zeros sorts first
                // e.g., "2" before "02" before "002"
                if (zx != zy) return zx.CompareTo(zy);
            }
            else
            {
                // Case-insensitive character comparison
                var ux = char.ToUpperInvariant(cx);
                var uy = char.ToUpperInvariant(cy);
                if (ux != uy) return ux.CompareTo(uy);
                ix++;
                iy++;
            }
        }

        // Shorter string comes first
        return (x.Length - ix).CompareTo(y.Length - iy);
    }
}
