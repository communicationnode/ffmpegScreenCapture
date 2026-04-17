using System.IO;
using SixLabors.ImageSharp;
using System.Runtime.CompilerServices;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;

namespace ComChat.Services;
internal sealed class JpegConverter {

    private readonly static MemoryStream ms = new MemoryStream();

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static byte[] Bgr24ToJpegWithImageSharp(out long bufferLength, in byte[] bgrData, in int width, in int height, in int quality = 90) {
        unchecked {
            ms.SetLength(0);
            ms.Position = 0;

            // bgr24 to rgb24
            unsafe {
                byte swapper = 0;
                fixed (byte* ptr = bgrData) {
                    for (int i = 0; i < bgrData.Length; i += 3) {
                        swapper = ptr[i + 2];

                        bgrData[i + 2] = ptr[i];
                        bgrData[i + 1] = ptr[i + 1];
                        bgrData[i] = swapper;
                    }
                }
            }


            using Image<Rgb24> image = Image.LoadPixelData<Rgb24>(bgrData, width, height);
            image.SaveAsJpeg(ms, new JpegEncoder() { Quality = quality, SkipMetadata = true, ColorType = JpegEncodingColor.YCbCrRatio410 });
            bufferLength = ms.Length;
            return ms.GetBuffer();

        }

    }
}
