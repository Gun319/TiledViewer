namespace TiledViewer;

public sealed class ViewChangedEventArgs : EventArgs
{
    public double Scale { get; }
    public double OffsetX { get; }
    public double OffsetY { get; }

    public ViewChangedEventArgs(double scale, double offsetX, double offsetY)
    {
        Scale = scale;
        OffsetX = offsetX;
        OffsetY = offsetY;
    }
}

