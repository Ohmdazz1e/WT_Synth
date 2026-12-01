using System.Windows;
using System.Windows.Media.Imaging;

namespace WtSynth.Gui;

public partial class App : Application
{
    private static readonly Lazy<BitmapFrame> EmbeddedIcon = new(() =>
    {
        var uri = new Uri("pack://application:,,,/WtSynth;component/Assets/WtSynth.ico");
        var decoder = new IconBitmapDecoder(uri, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        return decoder.Frames.MaxBy(frame => frame.PixelWidth)!;
    });

    public static BitmapFrame WindowIcon => EmbeddedIcon.Value;
}
