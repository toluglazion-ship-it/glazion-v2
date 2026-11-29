namespace Glazion.Api.Experiments;

/// <summary>
/// The cups of a triaxial or quadriaxial blend (the client's prototype, 2026-11-27): a fixed total of colorant split
/// between three or four materials in every proportion along a grid. Each cup is mixed fresh from the base, so unlike the
/// line blend nothing carries over from one cup to the next.
/// <para>
/// Triaxial: a triangle of <c>rows</c> rows, so rows × (rows + 1) / 2 cups. Material A is the top corner, B the bottom
/// left and C the bottom right. Row r (from 0 at the top) and column j (from 0 on the left) hold the shares
/// (m − r, r − j, j) / m with m = rows − 1, which always add up to 1.
/// </para>
/// <para>
/// Quadriaxial: a square of side × side cups. A is the top left, B the top right, C the bottom left and D the bottom
/// right. A cup a fraction x across and y down holds (1 − x)(1 − y), x(1 − y), (1 − x)y and xy: each edge mixes its two
/// corners and the centre holds a quarter of each.
/// </para>
/// </summary>
public static class BlendMath
{
    public const string Line = "line";
    public const string Triaxial = "triaxial";
    public const string Quadriaxial = "quadriaxial";
    public const int MinRows = 3, MaxRows = 15;
    public const int MinSide = 3, MaxSide = 10;

    /// <summary>A cup in the grid: its number (row by row, from 1), row and column (from 1), and each material's share of the total.</summary>
    public sealed record Point(int Number, int Row, int Column, IReadOnlyList<double> Shares);

    public static int MaterialCount(string kind) => kind == Quadriaxial ? 4 : 3;

    public static int CupCount(string kind, int size) => kind == Quadriaxial ? size * size : size * (size + 1) / 2;

    public static IReadOnlyList<Point> Points(string kind, int size) => kind == Quadriaxial ? Square(size) : Triangle(size);

    public static IReadOnlyList<Point> Triangle(int rows)
    {
        var m = rows - 1;
        var points = new List<Point>();
        for (var r = 0; r <= m; r++)
            for (var j = 0; j <= r; j++)
                points.Add(new Point(points.Count + 1, r + 1, j + 1, [(double)(m - r) / m, (double)(r - j) / m, (double)j / m]));
        return points;
    }

    public static IReadOnlyList<Point> Square(int side)
    {
        var points = new List<Point>();
        for (var i = 0; i < side; i++)
            for (var j = 0; j < side; j++)
            {
                double x = (double)j / (side - 1), y = (double)i / (side - 1);
                points.Add(new Point(points.Count + 1, i + 1, j + 1, [(1 - x) * (1 - y), x * (1 - y), (1 - x) * y, x * y]));
            }
        return points;
    }

    /// <summary>Each material's % of the dry base in a cup: its share of the total, kept to 4 decimals like a recipe.</summary>
    public static IReadOnlyList<double> Percents(Point point, double totalPercent) => point.Shares.Select(s => ExperimentMath.Round(totalPercent * s)).ToList();
}
