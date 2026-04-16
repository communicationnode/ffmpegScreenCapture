using System.IO;
using SixLabors.ImageSharp;
using System.Runtime.CompilerServices;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;

namespace ComChat.Services;
internal class JpegConverter {

    [SkipLocalsInit]
    public static byte[] Bgr24ToJpegWithImageSharp(in byte[] bgrData, in int width, in int height, in int quality = 90) {
        unchecked {
            byte[] rgbData = new byte[bgrData.Length];
            for (int i = 0; i < bgrData.Length; i += 3) {
                rgbData[i] = bgrData[i + 2];
                rgbData[i + 1] = bgrData[i + 1];
                rgbData[i + 2] = bgrData[i];
            }

            using (Image<Rgb24> image = Image.LoadPixelData<Rgb24>(rgbData, width, height))
            using (MemoryStream ms = new MemoryStream()) {
                // Оптимизация: используем SaveAsJpeg для краткости
                image.SaveAsJpeg(ms, new JpegEncoder() { Quality = quality });
                return ms.ToArray();
            }
        }
    }
}
