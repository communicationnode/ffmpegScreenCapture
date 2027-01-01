using System.IO;
using System.Runtime.CompilerServices;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;

namespace ComChat.Services;

/// <summary>
/// Кодирование кадра в JPEG почти без аллокаций:
/// выходной поток переиспользуется между кадрами, энкодер кэшируется
/// по значению качества, входной массив оборачивается в Image без копии пикселей.
/// </summary>
internal sealed class JpegConverter {

    // Переиспользуемый выходной буфер (4 МБ хватает на кадр 1600x900 q99)
    private static readonly MemoryStream ms = new MemoryStream(4 * 1024 * 1024);

    // Кэш энкодера: создаётся только при смене качества (кнопки UI)
    private static JpegEncoder? encoder;
    private static int encoderQuality = -1;

    /// <summary>Внутренний буфер последнего кадра JPEG (для обёртки в Stream без копии).</summary>
    public static byte[] JpegBuffer => ms.GetBuffer();

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static Memory<byte> Bgr24ToJpeg(in byte[] rgbData, int width, int height, in int quality) {
        unchecked {
            if (encoder == null || encoderQuality != quality) {
                encoder = new JpegEncoder {
                    Quality = quality,
                    SkipMetadata = true,
                    ColorType = JpegEncodingColor.YCbCrRatio410
                };
                encoderQuality = quality;
            }

            ms.SetLength(0);
            ms.Position = 0;

            // Данные уже в порядке R,G,B (ffmpeg отдаёт rgb24),
            // поэтому LoadPixelData просто оборачивает массив - без свапа каналов.
            using Image<Rgb24> image = Image.LoadPixelData<Rgb24>(rgbData, width, height);
            image.SaveAsJpeg(ms, encoder);

            // Memory поверх внутреннего буфера потока - без копии.
            return new Memory<byte>(ms.GetBuffer(), 0, (int)ms.Length);
        }
    }
}