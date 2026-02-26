using System.IO;
using System.IO.MemoryMappedFiles;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TiledViewer;

internal interface IImageAccessor : IDisposable
{
    string Path { get; }
    int Width { get; }
    int Height { get; }
    PixelFormat PixelFormat { get; }
    BitmapPalette? Palette { get; }
    BitmapSource ReadTile(int x, int y, int tileWidth, int tileHeight);
    void ReadRowBytes(int y, byte[] destination);
}

internal sealed class RawFileAccessor : IImageAccessor
{
    private readonly MemoryMappedFile _mmf;
    private readonly MemoryMappedViewAccessor _view;
    private readonly long _length;
    private readonly int _bytesPerPixel;

    public string Path { get; }
    public int Width { get; }
    public int Height { get; }
    public PixelFormat PixelFormat { get; }
    public BitmapPalette? Palette => null;

    public RawFileAccessor(string path, int width, int height, RawPixelFormat format)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidDataException("路径为空。");

        Path = path;
        Width = width;
        Height = height;

        if (width <= 0 || height <= 0)
            throw new InvalidDataException("分辨率无效。");

        PixelFormat = format switch
        {
            RawPixelFormat.Mono8 => PixelFormats.Gray8,
            RawPixelFormat.Mono16 => PixelFormats.Gray16,
            RawPixelFormat.Bgr24 => PixelFormats.Bgr24,
            RawPixelFormat.Rgb24 => PixelFormats.Rgb24,
            RawPixelFormat.Bgra32 => PixelFormats.Bgra32,
            _ => PixelFormats.Gray8
        };

        _bytesPerPixel = Math.Max(1, (PixelFormat.BitsPerPixel + 7) / 8);

        var fi = new FileInfo(path);
        _length = fi.Length;

        var expected = (long)width * height * _bytesPerPixel;
        if (expected > _length)
            throw new InvalidDataException("分辨率对应的数据量大于文件大小。");

        _mmf = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
        _view = _mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
    }

    public BitmapSource ReadTile(int x, int y, int tileWidth, int tileHeight)
    {
        if (x >= Width || y >= Height || x < 0 || y < 0)
        {
            var empty = BitmapSource.Create(1, 1, 96, 96, PixelFormat, null, new byte[_bytesPerPixel], _bytesPerPixel);
            empty.Freeze();
            return empty;
        }

        var w = Math.Min(tileWidth, Width - x);
        var h = Math.Min(tileHeight, Height - y);

        var stride = w * _bytesPerPixel;
        var buffer = new byte[stride * h];

        for (var row = 0; row < h; row++)
        {
            var srcOffset = ((long)(y + row) * Width + x) * _bytesPerPixel;
            if (srcOffset < 0 || srcOffset + stride > _length)
                break;

            _view.ReadArray(srcOffset, buffer, row * stride, stride);
        }

        var tile = BitmapSource.Create(w, h, 96, 96, PixelFormat, null, buffer, stride);
        tile.Freeze();
        return tile;
    }

    public void ReadRowBytes(int y, byte[] destination)
    {
        if (y < 0 || y >= Height)
            throw new ArgumentOutOfRangeException(nameof(y));

        if (destination is null)
            throw new ArgumentNullException(nameof(destination));

        var rowBytes = Width * _bytesPerPixel;
        if (destination.Length < rowBytes)
            throw new ArgumentException("目标缓冲区长度不足。", nameof(destination));

        var srcOffset = (long)y * rowBytes;
        if (srcOffset < 0 || srcOffset + rowBytes > _length)
            throw new InvalidDataException("读取超出文件范围。");

        _view.ReadArray(srcOffset, destination, 0, rowBytes);
    }

    public void Dispose()
    {
        _view.Dispose();
        _mmf.Dispose();
    }
}

internal sealed class WicImageAccessor : IImageAccessor
{
    private readonly FileStream _stream;
    private readonly BitmapDecoder _decoder;
    private readonly BitmapSource _source;
    private readonly int _bytesPerPixel;
    private readonly object _syncLock = new object();

    public string Path { get; }
    public int Width { get; }
    public int Height { get; }
    public PixelFormat PixelFormat { get; }
    public BitmapPalette? Palette { get; }

    public WicImageAccessor(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidDataException("路径为空。");

        Path = path;

        _stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            _decoder = BitmapDecoder.Create(_stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand);
            var frame = _decoder.Frames[0];
            var fmt = frame.Format;

            var desired = fmt;
            if (fmt.BitsPerPixel == 24) desired = PixelFormats.Bgr24;
            else if (fmt.BitsPerPixel == 32) desired = PixelFormats.Bgra32;
            else if (fmt.BitsPerPixel == 8) desired = PixelFormats.Gray8;
            else if (fmt.BitsPerPixel == 16) desired = PixelFormats.Gray16;
            else desired = PixelFormats.Bgra32;

            if (desired == fmt)
            {
                _source = frame;
            }
            else
            {
                var converted = new FormatConvertedBitmap(frame, desired, null, 0);
                converted.Freeze();
                _source = converted;
            }

            _source.Freeze();
        }
        catch
        {
            _stream.Dispose();
            throw;
        }

        Width = _source.PixelWidth;
        Height = _source.PixelHeight;
        PixelFormat = _source.Format;
        Palette = _source.Palette;
        _bytesPerPixel = Math.Max(1, (PixelFormat.BitsPerPixel + 7) / 8);
    }

    public BitmapSource ReadTile(int x, int y, int tileWidth, int tileHeight)
    {
        if (x >= Width || y >= Height || x < 0 || y < 0)
        {
            var empty = BitmapSource.Create(1, 1, 96, 96, PixelFormat, Palette, new byte[_bytesPerPixel], _bytesPerPixel);
            empty.Freeze();
            return empty;
        }

        var w = Math.Min(tileWidth, Width - x);
        var h = Math.Min(tileHeight, Height - y);
        var stride = w * _bytesPerPixel;
        var buffer = new byte[stride * h];
        
        lock (_syncLock)
        {
            _source.CopyPixels(new Int32Rect(x, y, w, h), buffer, stride, 0);
        }

        var tile = BitmapSource.Create(w, h, 96, 96, PixelFormat, Palette, buffer, stride);
        tile.Freeze();
        return tile;
    }

    public void ReadRowBytes(int y, byte[] destination)
    {
        if (y < 0 || y >= Height)
            throw new ArgumentOutOfRangeException(nameof(y));

        if (destination is null)
            throw new ArgumentNullException(nameof(destination));

        var rowBytes = Width * _bytesPerPixel;
        if (destination.Length < rowBytes)
            throw new ArgumentException("目标缓冲区长度不足。", nameof(destination));

        lock (_syncLock)
        {
            _source.CopyPixels(new Int32Rect(0, y, Width, 1), destination, rowBytes, 0);
        }
    }

    public void Dispose()
    {
        _stream.Dispose();
    }
}

