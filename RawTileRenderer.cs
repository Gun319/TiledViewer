using System.Collections.Concurrent;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TiledViewer;

internal sealed class RawTileRenderer
{
    private const int BaseTileSize = 256;
    private const int MaxTileSize = 4096;
    private const int MaxCachedTiles = 4096; // Increased budget for high-res RGB images
    private const double TileLevelHysteresis = 0.10;

    private readonly ConcurrentDictionary<long, BitmapSource> _tileCache = new();
    private readonly ConcurrentDictionary<long, byte> _inFlight = new();
    private readonly SemaphoreSlim _ioGate = new(Math.Max(8, Environment.ProcessorCount), Math.Max(8, Environment.ProcessorCount));
    private readonly ConcurrentDictionary<long, long> _lastAccess = new();

    private IImageAccessor? _image;
    private Action? _invalidate;

    private int _activeTileSize = BaseTileSize;

    public bool HasImage => _image is not null;
    public int ImageWidth => _image?.Width ?? 0;
    public int ImageHeight => _image?.Height ?? 0;
    public PixelFormat ImagePixelFormat => _image?.PixelFormat ?? PixelFormats.Gray8;

    public double Scale { get; private set; } = 1.0;
    public double OffsetX { get; private set; }
    public double OffsetY { get; private set; }

    public void OpenRaw(string path, int width, int height, RawPixelFormat format)
    {
        _image?.Dispose();
        _image = new RawFileAccessor(path, width, height, format);
        ResetState();
    }

    public async Task OpenImageAsync(string path)
    {
        _image?.Dispose();

        // Check if we should use the temp raw accessor (e.g. for large images)
        // Threshold: 100MB uncompressed size or if the file itself is large
        bool useTempRaw = ShouldUseTempRaw(path);

        if (useTempRaw)
        {
            try
            {
                _image = await TempRawImageAccessor.CreateAsync(path);
            }
            catch
            {
                // Fallback to Wic if conversion fails
                _image = new WicImageAccessor(path);
            }
        }
        else
        {
            _image = new WicImageAccessor(path);
        }

        ResetState();
    }

    private static bool ShouldUseTempRaw(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (fi.Length > 50 * 1024 * 1024) return true; // > 50MB file size

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.None, BitmapCacheOption.None);
            var frame = decoder.Frames[0];
            long uncompressedSize = (long)frame.PixelWidth * frame.PixelHeight * ((frame.Format.BitsPerPixel + 7) / 8);

            return uncompressedSize > 100 * 1024 * 1024; // > 100MB uncompressed
        }
        catch
        {
            return false;
        }
    }

    private void ResetState()
    {
        _tileCache.Clear();
        _inFlight.Clear();
        _lastAccess.Clear();
        _activeTileSize = BaseTileSize;

        Scale = 1.0;
        OffsetX = 0.0;
        OffsetY = 0.0;
    }

    public void SetScale(double scale) => Scale = scale;
    public void SetOffset(double x, double y)
    {
        OffsetX = x;
        OffsetY = y;
    }

    public void ClampOffset(double viewportWidth, double viewportHeight)
    {
        if (_image is null || viewportWidth <= 0 || viewportHeight <= 0) return;

        var viewW = _image.Width * Scale;
        var viewH = _image.Height * Scale;

        if (viewW <= viewportWidth)
            OffsetX = (viewportWidth - viewW) / 2.0;
        else
        {
            var minX = viewportWidth - viewW;
            OffsetX = Math.Clamp(OffsetX, minX, 0.0);
        }

        if (viewH <= viewportHeight)
            OffsetY = (viewportHeight - viewH) / 2.0;
        else
        {
            var minY = viewportHeight - viewH;
            OffsetY = Math.Clamp(OffsetY, minY, 0.0);
        }
    }

    public void Render(DrawingContext dc, double viewportWidth, double viewportHeight, DpiScale dpi, Action invalidateVisual)
    {
        _invalidate = invalidateVisual;
        dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, viewportWidth, viewportHeight));

        if (_image is null || viewportWidth <= 0 || viewportHeight <= 0) return;

        var imgMinX = (-OffsetX) / Scale;
        var imgMinY = (-OffsetY) / Scale;
        var imgMaxX = (viewportWidth - OffsetX) / Scale;
        var imgMaxY = (viewportHeight - OffsetY) / Scale;

        imgMinX = Math.Clamp(imgMinX, 0.0, _image.Width);
        imgMinY = Math.Clamp(imgMinY, 0.0, _image.Height);
        imgMaxX = Math.Clamp(imgMaxX, 0.0, _image.Width);
        imgMaxY = Math.Clamp(imgMaxY, 0.0, _image.Height);

        var tileSize = UpdateActiveTileSize(Scale);

        var minTileX = (int)Math.Floor(imgMinX / tileSize);
        var minTileY = (int)Math.Floor(imgMinY / tileSize);
        var maxTileX = (int)Math.Floor((Math.Max(imgMaxX - 1, 0)) / tileSize);
        var maxTileY = (int)Math.Floor((Math.Max(imgMaxY - 1, 0)) / tileSize);

        var now = DateTime.UtcNow.Ticks;

        for (var ty = minTileY; ty <= maxTileY; ty++)
        {
            for (var tx = minTileX; tx <= maxTileX; tx++)
            {
                var key = MakeKey(tileSize, tx, ty);
                if (_tileCache.TryGetValue(key, out var tile))
                {
                    _lastAccess[key] = now;
                    var dst = TileToViewRect(tileSize, tx, ty, tile.PixelWidth, tile.PixelHeight, dpi);
                    dc.DrawImage(tile, dst);
                    continue;
                }

                if (!TryDrawFromParent(dc, dpi, tileSize, tx, ty))
                {
                    var dstPlaceholder = TileToViewRect(tileSize, tx, ty, tileSize, tileSize, dpi);
                    dc.DrawRectangle(Brushes.Black, null, dstPlaceholder);
                }

                if (_inFlight.TryAdd(key, 0))
                    _ = LoadTileAsync(tileSize, tx, ty, key);
            }
        }

        PreloadAdjacentTiles(tileSize, minTileX, minTileY, maxTileX, maxTileY);

        var requiredTilesCount = (maxTileY - minTileY + 1) * (maxTileX - minTileX + 1);
        TrimCache(now, requiredTilesCount);
    }

    private bool TryDrawFromParent(DrawingContext dc, DpiScale dpi, int tileSize, int tileX, int tileY)
    {
        for (var parentSize = tileSize << 1; parentSize <= MaxTileSize; parentSize <<= 1)
        {
            var parentTileX = (tileX * tileSize) / parentSize;
            var parentTileY = (tileY * tileSize) / parentSize;
            var parentKey = MakeKey(parentSize, parentTileX, parentTileY);

            if (!_tileCache.TryGetValue(parentKey, out var parentTile)) continue;

            var imgX0 = tileX * tileSize;
            var imgY0 = tileY * tileSize;
            var parentImgX0 = parentTileX * parentSize;
            var parentImgY0 = parentTileY * parentSize;

            var cropX = imgX0 - parentImgX0;
            var cropY = imgY0 - parentImgY0;
            if (cropX < 0 || cropY < 0) continue;

            var cropW = Math.Min(tileSize, parentTile.PixelWidth - cropX);
            var cropH = Math.Min(tileSize, parentTile.PixelHeight - cropY);
            if (cropW <= 0 || cropH <= 0) continue;

            var cropped = new CroppedBitmap(parentTile, new Int32Rect(cropX, cropY, cropW, cropH));
            cropped.Freeze();

            var dst = TileToViewRect(tileSize, tileX, tileY, cropW, cropH, dpi);
            dc.DrawImage(cropped, dst);
            return true;
        }

        return false;
    }

    private Rect TileToViewRect(int tileSize, int tileX, int tileY, int pixelWidth, int pixelHeight, DpiScale dpi)
    {
        var imgLeft = tileX * tileSize;
        var imgTop = tileY * tileSize;
        var imgRight = imgLeft + pixelWidth;
        var imgBottom = imgTop + pixelHeight;

        var left = imgLeft * Scale + OffsetX;
        var top = imgTop * Scale + OffsetY;
        var right = imgRight * Scale + OffsetX;
        var bottom = imgBottom * Scale + OffsetY;

        left = Align(left, dpi.DpiScaleX);
        right = Align(right, dpi.DpiScaleX);
        top = Align(top, dpi.DpiScaleY);
        bottom = Align(bottom, dpi.DpiScaleY);

        return new Rect(left, top, Math.Max(0.0, right - left), Math.Max(0.0, bottom - top));
    }

    private int UpdateActiveTileSize(double scale)
    {
        if (double.IsNaN(scale) || double.IsInfinity(scale) || scale <= 0)
        {
            _activeTileSize = BaseTileSize;
            return _activeTileSize;
        }

        var maxLevel = GetLevelFromTileSize(MaxTileSize);
        var currentLevel = GetLevelFromTileSize(_activeTileSize);
        var desiredLevel = GetDesiredLevel(scale, maxLevel);

        while (desiredLevel < currentLevel)
        {
            var boundary = 1.0 / (1 << currentLevel);
            if (scale >= boundary * (1.0 + TileLevelHysteresis))
                currentLevel--;
            else
                break;
        }

        while (desiredLevel > currentLevel)
        {
            var boundary = 1.0 / (1 << (currentLevel + 1));
            if (scale <= boundary * (1.0 - TileLevelHysteresis))
            {
                currentLevel++;
                if (currentLevel >= maxLevel)
                {
                    currentLevel = maxLevel;
                    break;
                }
            }
            else
                break;
        }

        _activeTileSize = BaseTileSize << Math.Clamp(currentLevel, 0, maxLevel);
        return _activeTileSize;
    }

    private static int GetLevelFromTileSize(int tileSize)
    {
        var level = 0;
        var size = BaseTileSize;
        while (size < tileSize && size < MaxTileSize)
        {
            size <<= 1;
            level++;
        }

        return level;
    }

    private static int GetDesiredLevel(double scale, int maxLevel)
    {
        var level = 0;
        // Aim for tile size on screen to be around 300-600 pixels.
        // If scale is 0.1, 4096 * 0.1 = 409 pixels (Level 4).
        while (level < maxLevel && (BaseTileSize << level) * scale < 300)
        {
            level++;
        }

        return level;
    }

    private static double Align(double value, double dpiScale)
    {
        if (dpiScale <= 0 || double.IsNaN(dpiScale) || double.IsInfinity(dpiScale))
            return value;

        return Math.Round(value * dpiScale) / dpiScale;
    }

    private async Task LoadTileAsync(int tileSize, int tileX, int tileY, long key)
    {
        try
        {
            var image = _image;
            if (image is null) return;

            await _ioGate.WaitAsync().ConfigureAwait(false);
            try
            {
                var tile = image.ReadTile(tileX * tileSize, tileY * tileSize, tileSize, tileSize);
                tile.Freeze();
                _tileCache[key] = tile;
                _lastAccess[key] = DateTime.UtcNow.Ticks;
            }
            finally
            {
                _ioGate.Release();
            }

            _invalidate?.Invoke();
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _inFlight.TryRemove(key, out _);
        }
    }

    private void TrimCache(long currentFrameTime, int requiredTilesCount)
    {
        long activePixels = (long)_activeTileSize * _activeTileSize;
        long basePixels = (long)BaseTileSize * BaseTileSize;
        long limit = (MaxCachedTiles * basePixels) / activePixels;
        
        // CRITICAL: Never set a limit lower than what's needed for the current viewport 
        // plus some buffer (for preloading/panning).
        limit = Math.Max(limit, requiredTilesCount + 32); 

        if (_tileCache.Count <= limit) return;

        var items = _lastAccess.ToArray();
        Array.Sort(items, (a, b) => a.Value.CompareTo(b.Value));

        foreach (var item in items)
        {
            if (_tileCache.Count <= limit) break;
            
            // Never remove tiles used in the current frame
            if (item.Value >= currentFrameTime) continue;

            if (_tileCache.TryRemove(item.Key, out _))
            {
                _lastAccess.TryRemove(item.Key, out _);
            }
            else
            {
                _lastAccess.TryRemove(item.Key, out _);
            }
        }
    }

    private void PreloadAdjacentTiles(int tileSize, int minTileX, int minTileY, int maxTileX, int maxTileY)
    {
        var image = _image;
        if (image is null) return;

        var maxX = Math.Max(0, (image.Width + tileSize - 1) / tileSize - 1);
        var maxY = Math.Max(0, (image.Height + tileSize - 1) / tileSize - 1);

        var preMinX = Math.Max(0, minTileX - 1);
        var preMinY = Math.Max(0, minTileY - 1);
        var preMaxX = Math.Min(maxX, maxTileX + 1);
        var preMaxY = Math.Min(maxY, maxTileY + 1);

        for (var ty = preMinY; ty <= preMaxY; ty++)
        {
            for (var tx = preMinX; tx <= preMaxX; tx++)
            {
                if (tx >= minTileX && tx <= maxTileX && ty >= minTileY && ty <= maxTileY)
                    continue;

                var key = MakeKey(tileSize, tx, ty);
                if (_tileCache.ContainsKey(key)) continue;
                if (_inFlight.ContainsKey(key)) continue;

                if (_inFlight.TryAdd(key, 0))
                    _ = LoadTileAsync(tileSize, tx, ty, key);
            }
        }
    }

    private static long MakeKey(int tileSize, int x, int y)
    {
        var level = tileSize switch
        {
            256 => 0,
            512 => 1,
            1024 => 2,
            2048 => 3,
            4096 => 4,
            _ => 15
        };

        return ((long)level << 60) | ((long)y << 30) | (uint)x;
    }
}

