using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Formats.Jpeg;
using System.IO;
using System.Runtime.CompilerServices;

namespace ComChat.Services; 
internal class JpegConverter {

    [SkipLocalsInit]
    public static byte[] Bgr24ToJpegWithImageSharp(in byte[] bgrData,in int width,in int height,in int quality = 90) {
        // Конвертируем BGR в RGB
        ReadOnlySpan<byte> rgbData = bgrData.AsSpan();
        
        // Создаем изображение
        using (Image<Rgb24> image = Image.LoadPixelData<Rgb24>(rgbData, width, height)) {
            using (MemoryStream ms = new MemoryStream()) {
                JpegEncoder encoder = new JpegEncoder {
                    Quality = quality
                };
                image.Save(ms, encoder);
                return ms.ToArray();
            }
        }
    }
}
