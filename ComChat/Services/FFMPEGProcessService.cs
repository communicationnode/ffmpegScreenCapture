using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ComChat.Services {
    internal static class FFMPEGProcessService {

        private static Process process;

        public static int captureWidth { get; private set; } = 1920;
        public static int captureHeight { get; private set; } = 1080;
        public static int outputWidth { get; private set; } = 1360;
        public static int outputHeight { get; private set; } = 768;

        private static readonly string ffmpegPath = Path.Combine("Resources", "ffmpeg", "ffmpeg.exe");
        private static readonly string ffmpegArgs = $"-filter_complex ddagrab=framerate=30:draw_mouse=1,hwdownload,format=bgra,scale={outputWidth}:{outputHeight} " +
                            $"-f rawvideo -pix_fmt bgr24 " +
                            $"pipe:1";

        public static byte[] frameBuffer { get; private set; }
        public static byte[] tempBuffer { get; private set; } = new byte[1024 * 1024];
        public static byte[] lastFrameBuffer { get; private set; }
        public static int frameSize { get; private set; }
        public static int bytesInBuffer { get; private set; } = 0;
        public static int frameQuality { get; private set; } = 1;

        public static void Init() {
            frameSize = outputWidth * outputHeight * 3;
            frameBuffer = new byte[frameSize];
            lastFrameBuffer = new byte[frameSize];
        }

        public static void StartProcess() {
            ProcessStartInfo psi = new ProcessStartInfo {
                FileName = ffmpegPath,
                Arguments = ffmpegArgs,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
                WorkingDirectory = Path.Combine("Resources", "ffmpeg")
            };

            process = new Process { StartInfo = psi };
            process.Start();

            new Thread(async () => await ReadFramesAsync(process.StandardOutput.BaseStream).ConfigureAwait(false)).Start();
        }

        public static void SelectQuality(in int quality) {
            frameQuality = quality;
        }

        [SkipLocalsInit]
        private static async Task ReadFramesAsync(Stream stream) {
            while (!process.HasExited) {
                try {
                    int bytesRead = await stream.ReadAsync(tempBuffer).ConfigureAwait(false);
                    if (bytesRead == 0) {
                        continue;
                    }

                    int offset = 0;
                    while (bytesRead > 0) {
                        int bytesNeeded = frameSize - bytesInBuffer;
                        int bytesToCopy = Math.Min(bytesRead, bytesNeeded);
                        Buffer.BlockCopy(tempBuffer, offset, frameBuffer, bytesInBuffer, bytesToCopy);

                        bytesInBuffer += bytesToCopy;
                        offset += bytesToCopy;
                        bytesRead -= bytesToCopy;

                        if (bytesInBuffer == frameSize) {
                            QuantizeFrameSIMD();
                            Buffer.BlockCopy(frameBuffer, 0, lastFrameBuffer, 0, frameBuffer.Length);
                            bytesInBuffer = 0;
                        }
                    }
                }
                catch (Exception ex) {
                }
            }
        }

        private static void QuantizeFrameSIMD() {
            if (!Sse2.IsSupported) {
                // fallback to scalar
                unsafe {
                    fixed (byte* ptr = frameBuffer) {
                        for (int i = 0; i < frameBuffer.Length; i++) {
                            ptr[i] = (byte)((ptr[i] & ~(frameQuality - 1)));
                        }
                    }
                }
                return;
            }

            int alignedLength = frameBuffer.Length - (frameBuffer.Length % 16);
            unsafe {
                fixed (byte* ptr = frameBuffer) {
                    byte* p = ptr;
                    Vector128<byte> mask = Vector128.Create((byte)(~(frameQuality - 1)));

                    for (int i = 0; i < alignedLength; i += 16) {
                        Vector128<byte> data = Sse2.LoadVector128(p + i);
                        Vector128<byte> result = Sse2.And(data, mask);
                        Sse2.Store(p + i, result);
                    }

                    // scalar tail
                    for (int i = alignedLength; i < frameBuffer.Length; i++) {
                        ptr[i] = (byte)((ptr[i] & ~(frameQuality - 1)));
                    }
                }
            }
        }

        public static WriteableBitmap MakeWriteableMipMap() {
            return new WriteableBitmap(outputWidth, outputHeight, 2, 2, PixelFormats.Bgr24, BitmapPalettes.WebPaletteTransparent);
        }
    }
}
