using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace TiledViewer;

public partial class MainWindow : Window
{
    private string? _currentPath;
    private int _currentWidth;
    private int _currentHeight;
    private bool _currentIsRaw;
    private RawPixelFormat _currentRawFormat = RawPixelFormat.Mono8;

    public MainWindow()
    {
        InitializeComponent();
        Viewer.ViewChanged += Viewer_OnViewChanged;
        UpdateInfo();
    }

    private void OpenButton_OnClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择图像文件",
            Filter = "支持的文件|*.raw;*.bin;*.bmp;*.png;*.jpg;*.jpeg;*.tif;*.tiff;*.gif;*.wmp|RAW 文件|*.raw;*.bin|图像文件|*.bmp;*.png;*.jpg;*.jpeg;*.tif;*.tiff;*.gif;*.wmp|所有文件|*.*",
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        OpenPath(dialog.FileName);
    }

    private void Window_OnPreviewDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
            e.Effects = DragDropEffects.Copy;
        else
            e.Effects = DragDropEffects.None;

        e.Handled = true;
    }

    private void Window_OnDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0)
            return;

        OpenPath(files[0]);
        e.Handled = true;
    }

    private async void OpenPath(string path)
    {
        try
        {
            if (IsRawPath(path))
            {
                var fileinfo = new FileInfo(path);
                var Height = fileinfo.Length / 4096;
                var resDialog = new ResolutionDialog
                {
                    Owner = this,
                    RawPath = path,
                    ImageWidth = 4096,
                    ImageHeight = Height < int.MaxValue ? (int)Height : 4096,
                };
                resDialog.RawFormat = _currentRawFormat;

                if (resDialog.ShowDialog() != true) return;

                _currentIsRaw = true;
                _currentPath = resDialog.RawPath;
                _currentWidth = resDialog.ImageWidth;
                _currentHeight = resDialog.ImageHeight;
                _currentRawFormat = resDialog.RawFormat;

                Viewer.OpenRaw(_currentPath, _currentWidth, _currentHeight, _currentRawFormat);
            }
            else
            {
                try
                {
                    _currentIsRaw = false;
                    _currentPath = path;

                    LoadingOverlay.Visibility = Visibility.Visible;
                    SetUiEnabled(false);
                    try
                    {
                        await Viewer.OpenImageAsync(_currentPath);
                    }
                    finally
                    {
                        LoadingOverlay.Visibility = Visibility.Collapsed;
                        SetUiEnabled(true);
                    }

                    _currentWidth = Viewer.ImageWidth;
                    _currentHeight = Viewer.ImageHeight;
                }
                catch (Exception ex) when (ex is NotSupportedException or FileFormatException or IOException)
                {
                    var resDialog = new ResolutionDialog
                    {
                        Owner = this,
                        RawPath = path,
                        ImageWidth = _currentWidth > 0 ? _currentWidth : 4096,
                        ImageHeight = _currentHeight > 0 ? _currentHeight : 4096
                    };
                    resDialog.RawFormat = _currentRawFormat;

                    if (resDialog.ShowDialog() != true) return;

                    _currentIsRaw = true;
                    _currentPath = resDialog.RawPath;
                    _currentWidth = resDialog.ImageWidth;
                    _currentHeight = resDialog.ImageHeight;
                    _currentRawFormat = resDialog.RawFormat;

                    Viewer.OpenRaw(_currentPath, _currentWidth, _currentHeight, _currentRawFormat);
                }
            }

            Viewer.ZoomToFit();
            UpdateInfo();
        }
        catch (IOException ex)
        {
            MessageBox.Show(this, ex.Message, "打开失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (InvalidDataException ex)
        {
            MessageBox.Show(this, ex.Message, "数据不合法", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ZoomInButton_OnClick(object sender, RoutedEventArgs e) => Viewer.ZoomBy(1.2);
    private void ZoomOutButton_OnClick(object sender, RoutedEventArgs e) => Viewer.ZoomBy(1 / 1.2);
    private void ZoomResetButton_OnClick(object sender, RoutedEventArgs e) => Viewer.ZoomToFit();

    private async void ExportBmpButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_currentPath is null)
        {
            MessageBox.Show(this, "请先打开文件。", "未打开文件", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var outDialog = new SaveFileDialog
        {
            Title = "导出为 BMP",
            Filter = "BMP 图像|*.bmp|所有文件|*.*",
            FileName = System.IO.Path.GetFileNameWithoutExtension(_currentPath) + ".bmp",
            AddExtension = true,
            DefaultExt = ".bmp",
            OverwritePrompt = true
        };

        if (outDialog.ShowDialog(this) != true) return;

        var oldText = InfoText.Text;
        SetUiEnabled(false);
        try
        {
            InfoText.Text = "正在导出 BMP...";
            var exportResult = await Task.Run(() =>
                _currentIsRaw
                    ? WriteGray8BmpFromRaw(_currentPath, _currentWidth, _currentHeight, _currentRawFormat, outDialog.FileName)
                    : WriteGray8BmpFromImage(_currentPath, outDialog.FileName));
            UpdateInfo();
            MessageBox.Show(this, exportResult, "导出BMP", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (IOException ex)
        {
            InfoText.Text = oldText;
            MessageBox.Show(this, ex.Message, "导出失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (InvalidDataException ex)
        {
            InfoText.Text = oldText;
            MessageBox.Show(this, ex.Message, "数据不合法", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (UnauthorizedAccessException ex)
        {
            InfoText.Text = oldText;
            MessageBox.Show(this, ex.Message, "没有权限", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetUiEnabled(true);
        }
    }

    private void Viewer_OnViewChanged(object? sender, ViewChangedEventArgs e)
    {
        UpdateInfo(e);
    }

    private void UpdateInfo(ViewChangedEventArgs? view = null)
    {
        ExportBmpButton.IsEnabled = _currentPath is not null;
        if (_currentPath is null)
        {
            InfoText.Text = "未打开文件";
            return;
        }

        var fi = new FileInfo(_currentPath);
        var zoomText = view is null ? "" : $" | Zoom {(view.Scale * 100).ToString("F1", CultureInfo.InvariantCulture)}%";
        var offsetText = view is null ? "" : $" | Offset ({view.OffsetX.ToString("F0", CultureInfo.InvariantCulture)}, {view.OffsetY.ToString("F0", CultureInfo.InvariantCulture)})";

        var fmt = Viewer.HasImage ? Viewer.ImagePixelFormat.ToString() : "";
        InfoText.Text = $"{fi.Name} | {fi.Length} bytes | {_currentWidth}x{_currentHeight} {fmt}{zoomText}{offsetText}";
    }

    private void SetUiEnabled(bool enabled)
    {
        OpenButton.IsEnabled = enabled;
        ExportBmpButton.IsEnabled = enabled && _currentPath is not null;
        ZoomInButton.IsEnabled = enabled;
        ZoomOutButton.IsEnabled = enabled;
        ZoomResetButton.IsEnabled = enabled;
    }

    private static bool IsRawPath(string path)
    {
        var ext = System.IO.Path.GetExtension(path);
        return string.Equals(ext, ".raw", StringComparison.OrdinalIgnoreCase) || string.Equals(ext, ".bin", StringComparison.OrdinalIgnoreCase);
    }

    private static string WriteGray8BmpFromRaw(string rawPath, int width, int height, RawPixelFormat format, string bmpPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath) || string.IsNullOrWhiteSpace(bmpPath))
            throw new InvalidDataException("路径为空。");

        if (width <= 0 || height <= 0)
            throw new InvalidDataException("分辨率必须为正整数。");

        using var src = new RawFileAccessor(rawPath, width, height, format);
        return WriteGray8BmpFromAccessor(src, bmpPath);
    }

    private static string WriteGray8BmpFromImage(string imagePath, string bmpPath)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || string.IsNullOrWhiteSpace(bmpPath))
            throw new InvalidDataException("路径为空。");

        using var src = new WicImageAccessor(imagePath);
        return WriteGray8BmpFromAccessor(src, bmpPath);
    }

    private static string WriteGray8BmpFromAccessor(IImageAccessor src, string bmpPath)
    {
        var width = src.Width;
        var height = src.Height;

        if (width <= 0 || height <= 0)
            throw new InvalidDataException("图像尺寸无效。");

        var stride = (width + 3) & ~3;
        var paddingLen = stride - width;

        const int fileHeaderSize = 14;
        const int infoHeaderSize = 40;
        const int paletteSize = 256 * 4;
        var pixelOffset = (uint)(fileHeaderSize + infoHeaderSize + paletteSize);

        var pixelDataSize = (long)stride * height;
        var fileSize = (long)pixelOffset + pixelDataSize;
        if (fileSize <= uint.MaxValue)
        {
            WriteGray8BmpPart(src, bmpPath, width, height, stride, paddingLen, pixelOffset);
            VerifyGray8BmpHeader(bmpPath, width, height, stride, pixelOffset, (uint)fileSize);
            VerifyGray8BmpSamples(src, bmpPath, width, height, stride, pixelOffset, 0);
            return $"导出完成：{bmpPath}";
        }

        var maxPixelBytesPerBmp = (long)uint.MaxValue - pixelOffset;
        if (maxPixelBytesPerBmp <= 0)
            throw new InvalidDataException("BMP 头部过大，无法导出。");

        var maxRowsPerPart = (int)(maxPixelBytesPerBmp / stride);
        if (maxRowsPerPart <= 0)
            throw new InvalidDataException("图像宽度过大，单行数据已超过 BMP 限制，无法导出。");

        var outputDir = GetBmpPartsDirectory(bmpPath);
        Directory.CreateDirectory(outputDir);

        var baseName = System.IO.Path.GetFileNameWithoutExtension(bmpPath);
        var partCount = (height + maxRowsPerPart - 1) / maxRowsPerPart;
        for (var partIndex = 0; partIndex < partCount; partIndex++)
        {
            var startY = partIndex * maxRowsPerPart;
            var partHeight = Math.Min(maxRowsPerPart, height - startY);
            var partPath = System.IO.Path.Combine(outputDir, $"{baseName}_p{partIndex + 1:D3}.bmp");

            WriteGray8BmpPart(src, partPath, width, partHeight, stride, paddingLen, pixelOffset, startY);

            var partPixelDataSize = (long)stride * partHeight;
            var partFileSize = (uint)(pixelOffset + partPixelDataSize);
            VerifyGray8BmpHeader(partPath, width, partHeight, stride, pixelOffset, partFileSize);

            if (partIndex == 0 || partIndex == partCount - 1)
                VerifyGray8BmpSamples(src, partPath, width, partHeight, stride, pixelOffset, startY);
        }

        return $"导出完成（分卷 BMP，共 {partCount} 个）：{outputDir}";
    }

    private static string GetBmpPartsDirectory(string bmpPath)
    {
        var dir = System.IO.Path.GetDirectoryName(bmpPath) ?? Environment.CurrentDirectory;
        var baseName = System.IO.Path.GetFileNameWithoutExtension(bmpPath);
        return System.IO.Path.Combine(dir, baseName + "_bmp_parts");
    }

    private static void WriteGray8BmpPart(IImageAccessor src, string bmpPath, int width, int height, int stride, int paddingLen, uint pixelOffset, int startY = 0)
    {
        const int infoHeaderSize = 40;
        var pixelDataSize = (long)stride * height;
        var fileSize = (long)pixelOffset + pixelDataSize;
        if (fileSize > uint.MaxValue)
            throw new InvalidDataException("BMP 分卷仍超过 4GB，无法导出。");

        using (var fs = new FileStream(bmpPath, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20))
        using (var bw = new BinaryWriter(fs))
        {
            bw.Write((ushort)0x4D42);
            bw.Write((uint)fileSize);
            bw.Write((ushort)0);
            bw.Write((ushort)0);
            bw.Write(pixelOffset);

            bw.Write((uint)infoHeaderSize);
            bw.Write(width);
            bw.Write(height);
            bw.Write((ushort)1);
            bw.Write((ushort)8);
            bw.Write((uint)0);
            bw.Write((uint)pixelDataSize);
            bw.Write(3780);
            bw.Write(3780);
            bw.Write((uint)256);
            bw.Write((uint)0);

            for (var i = 0; i < 256; i++)
            {
                bw.Write((byte)i);
                bw.Write((byte)i);
                bw.Write((byte)i);
                bw.Write((byte)0);
            }

            var row = new byte[width];
            byte[]? padding = paddingLen > 0 ? new byte[paddingLen] : null;

            var endY = startY + height - 1;
            for (var y = endY; y >= startY; y--)
            {
                ReadGray8Row(src, y, row);
                bw.Write(row);
                if (padding is not null)
                {
                    bw.Write(padding);
                }
            }

            bw.Flush();
            fs.Flush(true);
        }
    }

    private static void VerifyGray8BmpHeader(string bmpPath, int width, int height, int stride, uint pixelOffset, uint expectedFileSize)
    {
        using var fs = new FileStream(bmpPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var br = new BinaryReader(fs);

        var signature = br.ReadUInt16();
        if (signature != 0x4D42)
            throw new InvalidDataException("导出的 BMP 头部不正确。");

        var fileSize = br.ReadUInt32();
        br.ReadUInt16();
        br.ReadUInt16();
        var offset = br.ReadUInt32();
        var infoSize = br.ReadUInt32();
        var w = br.ReadInt32();
        var h = br.ReadInt32();
        var planes = br.ReadUInt16();
        var bpp = br.ReadUInt16();
        var compression = br.ReadUInt32();

        if (fileSize != expectedFileSize || offset != pixelOffset || infoSize != 40 || w != width || h != height || planes != 1 || bpp != 8 || compression != 0)
            throw new InvalidDataException("导出的 BMP 头部参数不一致。");

        var expectedPixelSize = (long)stride * height;
        if (fs.Length != pixelOffset + expectedPixelSize)
            throw new InvalidDataException("导出的 BMP 文件长度不一致。");
    }

    private static void VerifyGray8BmpSamples(IImageAccessor src, string bmpPath, int width, int height, int stride, uint pixelOffset, int startY)
    {
        if (width <= 0 || height <= 0) return;

        var sampleLen = Math.Min(width, 64);
        var top = new byte[width];
        ReadGray8Row(src, startY, top);

        byte[]? bottom = null;
        if (height > 1)
        {
            bottom = new byte[width];
            ReadGray8Row(src, startY + height - 1, bottom);
        }

        using var fs = new FileStream(bmpPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var bmpRow = new byte[stride];

        fs.Position = pixelOffset + (long)(height - 1) * stride;
        if (fs.Read(bmpRow, 0, bmpRow.Length) != bmpRow.Length)
            throw new InvalidDataException("导出的 BMP 像素数据不完整。");

        for (var i = 0; i < sampleLen; i++)
        {
            if (bmpRow[i] != top[i])
                throw new InvalidDataException("导出的 BMP 像素数据校验失败。");
        }

        if (bottom is null) return;

        fs.Position = pixelOffset;
        if (fs.Read(bmpRow, 0, bmpRow.Length) != bmpRow.Length)
            throw new InvalidDataException("导出的 BMP 像素数据不完整。");

        for (var i = 0; i < sampleLen; i++)
        {
            if (bmpRow[i] != bottom[i])
                throw new InvalidDataException("导出的 BMP 像素数据校验失败。");
        }
    }

    private static void ReadGray8Row(IImageAccessor src, int y, byte[] destination)
    {
        if (destination.Length < src.Width)
            throw new ArgumentException("目标缓冲区长度不足。", nameof(destination));

        if (src.PixelFormat == PixelFormats.Gray8)
        {
            var rowBytes = src.Width;
            var tmp = destination.Length == rowBytes ? destination : new byte[rowBytes];
            src.ReadRowBytes(y, tmp);
            if (!ReferenceEquals(tmp, destination))
                Buffer.BlockCopy(tmp, 0, destination, 0, rowBytes);
            return;
        }

        var srcBpp = Math.Max(1, (src.PixelFormat.BitsPerPixel + 7) / 8);
        var row = new byte[src.Width * srcBpp];
        src.ReadRowBytes(y, row);

        if (src.PixelFormat == PixelFormats.Gray16)
        {
            for (var x = 0; x < src.Width; x++)
            {
                var v = (ushort)(row[x * 2] | (row[x * 2 + 1] << 8));
                destination[x] = (byte)(v >> 8);
            }
            return;
        }

        if (src.PixelFormat == PixelFormats.Bgr24)
        {
            for (var x = 0; x < src.Width; x++)
            {
                var b = row[x * 3 + 0];
                var g = row[x * 3 + 1];
                var r = row[x * 3 + 2];
                destination[x] = (byte)((77 * r + 150 * g + 29 * b + 128) >> 8);
            }
            return;
        }

        if (src.PixelFormat == PixelFormats.Rgb24)
        {
            for (var x = 0; x < src.Width; x++)
            {
                var r = row[x * 3 + 0];
                var g = row[x * 3 + 1];
                var b = row[x * 3 + 2];
                destination[x] = (byte)((77 * r + 150 * g + 29 * b + 128) >> 8);
            }
            return;
        }

        if (src.PixelFormat == PixelFormats.Bgra32 || src.PixelFormat == PixelFormats.Pbgra32)
        {
            for (var x = 0; x < src.Width; x++)
            {
                var i = x * 4;
                var b = row[i + 0];
                var g = row[i + 1];
                var r = row[i + 2];
                destination[x] = (byte)((77 * r + 150 * g + 29 * b + 128) >> 8);
            }
            return;
        }

        if (src.PixelFormat == PixelFormats.Bgr32)
        {
            for (var x = 0; x < src.Width; x++)
            {
                var i = x * 4;
                var b = row[i + 0];
                var g = row[i + 1];
                var r = row[i + 2];
                destination[x] = (byte)((77 * r + 150 * g + 29 * b + 128) >> 8);
            }
            return;
        }

        if (src.PixelFormat == PixelFormats.Indexed8 && src.Palette is not null && src.Palette.Colors.Count > 0)
        {
            var colors = src.Palette.Colors;
            for (var x = 0; x < src.Width; x++)
            {
                var idx = row[x];
                var c = colors[idx % colors.Count];
                destination[x] = (byte)((77 * c.R + 150 * c.G + 29 * c.B + 128) >> 8);
            }
            return;
        }

        throw new InvalidDataException($"不支持导出该像素格式：{src.PixelFormat}。");
    }
}
