using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Windows.Media.Imaging;

namespace RevitFilterLibrary
{
    internal sealed class PluginIcon
    {
        internal static readonly PluginIcon Library = new PluginIcon("Library.ico");
        internal static readonly PluginIcon Generate = new PluginIcon("Generate.ico");

        internal BitmapSource SmallImage { get; private set; }
        internal BitmapSource LargeImage { get; private set; }
        internal Icon WindowIcon { get; private set; }

        private PluginIcon(string file)
        {
            Assembly assembly = typeof(PluginIcon).Assembly;
            string resource = "RevitFilterLibrary.Icons." + file;
            using (var stream = assembly.GetManifestResourceStream(resource))
            {
                var decoder = new IconBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                SmallImage = decoder.Frames.Single(frame => frame.PixelWidth == 16);
                LargeImage = decoder.Frames.Single(frame => frame.PixelWidth == 32);
                SmallImage.Freeze();
                LargeImage.Freeze();
            }
            using (var stream = assembly.GetManifestResourceStream(resource))
            {
                WindowIcon = new Icon(stream, 32, 32);
            }
        }
    }
}
