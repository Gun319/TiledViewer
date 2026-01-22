using System.Globalization;
using System.IO;
using System.Windows;

namespace TiledViewer;

public partial class ResolutionDialog : Window
{
    public string RawPath
    {
        get => PathBox.Text;
        set => PathBox.Text = value;
    }

    public int ImageWidth
    {
        get => ParseInt(WidthBox.Text);
        set => WidthBox.Text = value.ToString(CultureInfo.InvariantCulture);
    }

    public int ImageHeight
    {
        get => ParseInt(HeightBox.Text);
        set => HeightBox.Text = value.ToString(CultureInfo.InvariantCulture);
    }

    public RawPixelFormat RawFormat
    {
        get => FormatBox.SelectedIndex switch
        {
            0 => RawPixelFormat.Mono8,
            1 => RawPixelFormat.Mono16,
            2 => RawPixelFormat.Bgr24,
            3 => RawPixelFormat.Rgb24,
            4 => RawPixelFormat.Bgra32,
            _ => RawPixelFormat.Mono8
        };
        set => FormatBox.SelectedIndex = value switch
        {
            RawPixelFormat.Mono8 => 0,
            RawPixelFormat.Mono16 => 1,
            RawPixelFormat.Bgr24 => 2,
            RawPixelFormat.Rgb24 => 3,
            RawPixelFormat.Bgra32 => 4,
            _ => 0
        };
    }

    public ResolutionDialog()
    {
        InitializeComponent();
    }

    private void OkButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(RawPath))
        {
            MessageBox.Show(this, "文件不存在。", "输入错误", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!int.TryParse(WidthBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var w) || w <= 0)
        {
            MessageBox.Show(this, "宽必须是正整数。", "输入错误", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!int.TryParse(HeightBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) || h <= 0)
        {
            MessageBox.Show(this, "高必须是正整数。", "输入错误", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var bytesPerPixel = RawFormat switch
        {
            RawPixelFormat.Mono8 => 1,
            RawPixelFormat.Mono16 => 2,
            RawPixelFormat.Bgr24 => 3,
            RawPixelFormat.Rgb24 => 3,
            RawPixelFormat.Bgra32 => 4,
            _ => 1
        };

        var expected = (long)w * h * bytesPerPixel;
        var len = new FileInfo(RawPath).Length;
        if (expected > len)
        {
            MessageBox.Show(this, "分辨率对应的数据量大于文件大小。", "数据不匹配", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        DialogResult = true;
    }

    private static int ParseInt(string text)
    {
        _ = int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v);
        return v;
    }
}

