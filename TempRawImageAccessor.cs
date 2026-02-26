using System.Buffers;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TiledViewer;

internal sealed class TempRawImageAccessor : IImageAccessor
{
    private readonly string _tempFilePath;
    private readonly MemoryMappedFile _mmf;
    private readonly MemoryMappedViewAccessor _view;
    private readonly long _length;
    private readonly int _bytesPerPixel;
    private bool _disposed;

    public string Path { get; }
    public int Width { get; }
    public int Height { get; }
    public PixelFormat PixelFormat { get; }
    public BitmapPalette? Palette => null;

    private TempRawImageAccessor(string originalPath, string tempPath, int width, int height, PixelFormat format)
    {
        Path = originalPath;
        _tempFilePath = tempPath;
        Width = width;
        Height = height;
        PixelFormat = format;
        _bytesPerPixel = (format.BitsPerPixel + 7) / 8;

        var fi = new FileInfo(tempPath);
        _length = fi.Length;

        _mmf = MemoryMappedFile.CreateFromFile(tempPath, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
        _view = _mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
    }

    public static async Task<TempRawImageAccessor> CreateAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidDataException("路径为空。");

        return await Task.Run(() =>
        {
            // 1. Open source to get dimensions and format
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);
            var frame = decoder.Frames[0];

            var width = frame.PixelWidth;
            var height = frame.PixelHeight;
            var srcFormat = frame.Format;

            // Convert to a standard format that is fast to render
            var dstFormat = srcFormat;
            if (dstFormat.BitsPerPixel == 24) dstFormat = PixelFormats.Bgr24;
            else if (dstFormat.BitsPerPixel == 32) dstFormat = PixelFormats.Bgra32;
            else if (dstFormat.BitsPerPixel == 8) dstFormat = PixelFormats.Gray8;
            else if (dstFormat.BitsPerPixel == 16) dstFormat = PixelFormats.Gray16;
            else dstFormat = PixelFormats.Bgra32;

            var bytesPerPixel = (dstFormat.BitsPerPixel + 7) / 8;
            var stride = width * bytesPerPixel;

            // 2. Create temp file
            var tempPath = System.IO.Path.GetTempFileName();

            try
            {
                using (var tempStream = new FileStream(tempPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    // Pre-allocate file size
                    tempStream.SetLength((long)stride * height);

                    // 3. Decode and write in chunks
                    const int chunkHeight = 512;
                    var rect = new Int32Rect(0, 0, width, 0);

                    // Pre-create converter if needed
                    BitmapSource sourceToCopy = frame;
                    if (srcFormat != dstFormat)
                    {
                        var converted = new FormatConvertedBitmap(frame, dstFormat, null, 0);
                        converted.Freeze();
                        sourceToCopy = converted;
                    }

                    // Use ArrayPool for large conversion buffers
                    var bufferSize = stride * chunkHeight;
                    var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);

                    try
                    {
                        for (var y = 0; y < height; y += chunkHeight)
                        {
                            var h = Math.Min(chunkHeight, height - y);
                            rect.Y = y;
                            rect.Height = h;

                            sourceToCopy.CopyPixels(rect, buffer, stride, 0);
                            tempStream.Write(buffer, 0, stride * h);
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                    }
                }

                return new TempRawImageAccessor(path, tempPath, width, height, dstFormat);
            }
            catch
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
                throw;
            }
        });
    }

    public unsafe BitmapSource ReadTile(int x, int y, int tileWidth, int tileHeight)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(TempRawImageAccessor));

        if (x >= Width || y >= Height || x < 0 || y < 0)
        {
            var empty = BitmapSource.Create(1, 1, 96, 96, PixelFormat, null, new byte[_bytesPerPixel], _bytesPerPixel);
            empty.Freeze();
            return empty;
        }

        var w = Math.Min(tileWidth, Width - x);
        var h = Math.Min(tileHeight, Height - y);

        var stride = w * _bytesPerPixel;
        var bufferSize = stride * h;
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        var fileStride = (long)Width * _bytesPerPixel;

        try
        {
            byte* pBase = null;
            try
            {
                _view.SafeMemoryMappedViewHandle.AcquirePointer(ref pBase);
                fixed (byte* pBuffer = buffer)
                {
                    for (var row = 0; row < h; row++)
                    {
                        var srcOffset = (y + row) * fileStride + (long)x * _bytesPerPixel;
                        if (srcOffset < 0 || srcOffset + stride > _length)
                            break;

                        Buffer.MemoryCopy(pBase + srcOffset, pBuffer + (long)row * stride, stride, stride);
                    }
                }
            }
            finally
            {
                if (pBase != null)
                    _view.SafeMemoryMappedViewHandle.ReleasePointer();
            }

            var tile = BitmapSource.Create(w, h, 96, 96, PixelFormat, null, buffer, stride);
            tile.Freeze();
            return tile;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public unsafe void ReadRowBytes(int y, byte[] destination)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(TempRawImageAccessor));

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

        byte* pBase = null;
        try
        {
            _view.SafeMemoryMappedViewHandle.AcquirePointer(ref pBase);
            fixed (byte* pDest = destination)
            {
                Buffer.MemoryCopy(pBase + srcOffset, pDest, rowBytes, rowBytes);
            }
        }
        finally
        {
            if (pBase != null)
                _view.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _view.Dispose();
        _mmf.Dispose();

        try
        {
            if (File.Exists(_tempFilePath))
                File.Delete(_tempFilePath);
        }
        catch
        {
            // Ignore deletion errors (e.g. file in use) - OS will clean up temp files eventually
        }
    }
}
