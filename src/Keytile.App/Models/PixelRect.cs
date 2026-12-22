namespace Keytile.App.Models;

/// <summary>
/// Immutable physical-pixel rectangle using Win32 half-open bounds [Left, Right) x [Top, Bottom).
/// </summary>
public readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    public static PixelRect Empty => new(0, 0, 0, 0);

    public int Width => Math.Max(0, Right - Left);
    public int Height => Math.Max(0, Bottom - Top);
    public long Area => (long)Width * Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public double CenterX => Left + Width / 2.0;
    public double CenterY => Top + Height / 2.0;

    public static PixelRect FromXYWH(int x, int y, int width, int height) =>
        new(x, y, x + Math.Max(0, width), y + Math.Max(0, height));

    /// <summary>
    /// Half-open hit-test: [Left, Right) x [Top, Bottom) so adjacent zones never double-match shared boundaries.
    /// </summary>
    public bool Contains(int x, int y) =>
        x >= Left && x < Right && y >= Top && y < Bottom;

    /// <summary>
    /// Returns true if this rectangle completely contains <paramref name="inner"/> (including shared edges)
    /// while not being identical to it.
    /// </summary>
    public bool StrictlyContains(PixelRect inner) =>
        Left <= inner.Left &&
        Top <= inner.Top &&
        Right >= inner.Right &&
        Bottom >= inner.Bottom &&
        this != inner;

    public bool EqualsWithinTolerance(PixelRect other, int tolerancePx) =>
        Math.Abs(Left - other.Left) <= tolerancePx &&
        Math.Abs(Top - other.Top) <= tolerancePx &&
        Math.Abs(Right - other.Right) <= tolerancePx &&
        Math.Abs(Bottom - other.Bottom) <= tolerancePx;

    public int MaxEdgeDelta(PixelRect other) =>
        Math.Max(
            Math.Max(Math.Abs(Left - other.Left), Math.Abs(Right - other.Right)),
            Math.Max(Math.Abs(Top - other.Top), Math.Abs(Bottom - other.Bottom)));

    public PixelRect Offset(int dx, int dy) =>
        new(Left + dx, Top + dy, Right + dx, Bottom + dy);

    public static PixelRect Union(PixelRect a, PixelRect b)
    {
        if (a.IsEmpty) return b;
        if (b.IsEmpty) return a;
        return new PixelRect(
            Math.Min(a.Left, b.Left),
            Math.Min(a.Top, b.Top),
            Math.Max(a.Right, b.Right),
            Math.Max(a.Bottom, b.Bottom));
    }

    public double DistanceSquaredToPoint(int x, int y)
    {
        int clampedX = Math.Clamp(x, Left, Math.Max(Left, Right - 1));
        int clampedY = Math.Clamp(y, Top, Math.Max(Top, Bottom - 1));
        double dx = x - clampedX;
        double dy = y - clampedY;
        return dx * dx + dy * dy;
    }

    public override string ToString() =>
        $"[{Left},{Top} - {Right},{Bottom}] ({Width}x{Height})";
}

/// <summary>
/// Edge insets (in physical pixels) representing invisible DWM frame shadows around a window.
/// </summary>
public readonly record struct FrameInsets(int Left, int Top, int Right, int Bottom)
{
    public static FrameInsets Zero => new(0, 0, 0, 0);

    public bool IsZero => Left == 0 && Top == 0 && Right == 0 && Bottom == 0;
}
