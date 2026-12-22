namespace Keytile.App.Models;

/// <summary>
/// Snapshot of a physical display monitor's bounds, work area, and DPI.
/// </summary>
public sealed record MonitorSnapshot(
    nint Handle,
    string DeviceName,
    int Index,
    PixelRect MonitorBounds,
    PixelRect WorkArea,
    uint DpiX,
    uint DpiY,
    bool IsPrimary)
{
    public double ScaleX => (DpiX == 0 ? 96.0 : DpiX) / 96.0;
    public double ScaleY => (DpiY == 0 ? 96.0 : DpiY) / 96.0;
    public int ScalePercent => (int)Math.Round(ScaleX * 100.0, MidpointRounding.AwayFromZero);
    public bool IsPortrait => MonitorBounds.Height > MonitorBounds.Width;
    public string OrientationLabel => IsPortrait ? "세로" : "가로";

    public string DisplayLabel =>
        $"모니터 {Index + 1} · {MonitorBounds.Width}×{MonitorBounds.Height} ({ScalePercent}%)";

    public string DisplayLabelWithOrientation =>
        $"모니터 {Index + 1} · {MonitorBounds.Width}×{MonitorBounds.Height} ({OrientationLabel})";

    public string ShortResolutionLabel =>
        $"{MonitorBounds.Width}×{MonitorBounds.Height} ({ScalePercent}%)";
}
