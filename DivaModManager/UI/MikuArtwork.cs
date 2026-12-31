using System;
using System.Buffers.Binary;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;

namespace DivaModManager.UI
{
    // Optional personal art stays beside the executable. There is no network
    // fallback and no dependency on the game directory, a writable config or a mod.
    public static class MikuArtwork
    {
        private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Assets", "Themes", "Miku");
        public static BitmapSource Portrait { get; } = Load(Path.Combine(Folder, "HatsuneMiku.png"));
        public static BitmapSource Banner { get; } = Load(Path.Combine(Folder, "Banner.png"));
        public static Visibility PortraitVisibility => Portrait == null ? Visibility.Collapsed : Visibility.Visible;
        public static double HeaderHeight => Banner == null && Portrait == null ? 62 : 88;

        internal static BitmapSource Load(string path)
        {
            try
            {
                if (!File.Exists(path))
                    return null;
                using var input = File.OpenRead(path);
                if (input.Length is < 24 or > 12 * 1024 * 1024)
                    return null;

                // Check the PNG signature and IHDR before the decoder allocates
                // a pixel buffer. The two images are shared by every window.
                Span<byte> header = stackalloc byte[24];
                input.ReadExactly(header);
                if (BinaryPrimitives.ReadUInt64BigEndian(header) != 0x89504E470D0A1A0A ||
                    !header[8..16].SequenceEqual("\0\0\0\rIHDR"u8) ||
                    BinaryPrimitives.ReadUInt32BigEndian(header[16..]) is 0 or > 4096 ||
                    BinaryPrimitives.ReadUInt32BigEndian(header[20..]) is 0 or > 4096)
                    return null;

                input.Position = 0;
                var image = new PngBitmapDecoder(input, BitmapCreateOptions.PreservePixelFormat,
                    BitmapCacheOption.OnLoad).Frames[0];
                image.Freeze();
                return image;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                NotSupportedException or FormatException or ArgumentException or InvalidOperationException or
                System.Runtime.InteropServices.COMException)
            {
                return null;
            }
        }
    }
}
