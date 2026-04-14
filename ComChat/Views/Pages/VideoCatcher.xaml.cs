using ComChat.Resources;
using ComChat.ViewModels.Pages;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Wpf.Ui.Abstractions.Controls;

namespace ComChat.Views.Pages {
    public partial class VideoCatcher : INavigableView<DataViewModel> {


        // Variables
        // -------------------------
        public DataViewModel ViewModel { get; }
        private WriteableBitmap writeableBitmap;
        private Process process;

        // Capture at 1080p but scale down in FFmpeg (saves bandwidth!)
        public static int captureWidth = 1920;
        public static int captureHeight = 1080;
        public static int outputWidth = 1920;
        public static int outputHeight = 1080;

        string ffmpegPath = Path.Combine("Resources", "ffmpeg", "ffmpeg.exe");
        // FFmpeg does the scaling - this is the KEY optimization!
        string ffmpegArgs = $"-filter_complex ddagrab=framerate=30:draw_mouse=1,hwdownload,format=bgra,scale={outputWidth}:{outputHeight} " +
                            $"-f rawvideo -pix_fmt bgr24 " +
                            $"pipe:1";

        byte[] frameBuffer;
        byte[] tempBuffer = new byte[1024 * 1024]; // 1 MB buffer
        byte[] lastFrameBuffer;
        int frameSize;
        int bytesInBuffer = 0;
        int frameQuality = 1;

        System.Timers.Timer frameUpdateTimer = new System.Timers.Timer(48);



        // Constructor
        // -------------------------
        public VideoCatcher(DataViewModel viewModel) {
            ViewModel = viewModel;
            DataContext = this;
            InitializeComponent();

            frameSize = outputWidth * outputHeight * 3;
            frameBuffer = new byte[frameSize];
            lastFrameBuffer = new byte[frameSize];

            writeableBitmap = new WriteableBitmap(outputWidth, outputHeight, 96, 96, PixelFormats.Bgr24, BitmapPalettes.WebPaletteTransparent);
            imgs.Source = writeableBitmap;

            StartProcess();
            StartFrameUpdateTimer();
            BindQualityButtons();
        }


        // Methods
        // -------------------------
        public void StartProcess() {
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

            Task.Run(() => ReadFramesAsync(process.StandardOutput.BaseStream));
        }

        [SkipLocalsInit]
        public void StartFrameUpdateTimer() {
            frameUpdateTimer.Start();
            frameUpdateTimer.Elapsed += (obj, args) => {

                for (int i = 0; i < lastFrameBuffer.Length; i++) {

                    //lastFrameBuffer[i] = (byte)((lastFrameBuffer[i] / frameQuality) * frameQuality);
                    lastFrameBuffer[i] = (byte)(lastFrameBuffer[i] & ~(frameQuality-1));
                }


                Task<Memory<byte>> compressed = Compressor.Compress(lastFrameBuffer.AsMemory(), System.IO.Compression.CompressionLevel.Optimal);

                Dispatcher.Invoke(() => {
                    writeableBitmap.Lock();
                    Marshal.Copy(lastFrameBuffer.ToArray(), 0, writeableBitmap.BackBuffer, frameSize);
                    writeableBitmap.AddDirtyRect(new Int32Rect(0, 0, outputWidth, outputHeight));
                    writeableBitmap.Unlock();

                    debug.Text = 
                    $"({outputWidth}x{outputHeight})," +
                    $"frame: {Math.Round(frameBuffer.Length / 1024.0f / 1024.0f, 2)} MiB, " +
                    $"compr: {Math.Round(compressed.Result.Length / 1024.0f / 1024.0f, 2)} MiB {DateTime.Now}";
                });
            };
        }

        public void BindQualityButtons() {
            btn_quality_1_to_1.Click += (obj, args) => { frameQuality = 1; };
            btn_quality_2_to_1.Click += (obj, args) => { frameQuality = 2; };
            btn_quality_4_to_1.Click += (obj, args) => { frameQuality = 4; };
            btn_quality_8_to_1.Click += (obj, args) => { frameQuality = 8; };
            btn_quality_16_to_1.Click += (obj, args) => { frameQuality = 16; };
        }

        [SkipLocalsInit]
        private async Task ReadFramesAsync(Stream stream) {
            while (!process.HasExited) {
                try {
                    int bytesRead = await stream.ReadAsync(tempBuffer);
                    if (bytesRead == 0) {
                        await Task.Delay(1);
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
                            Buffer.BlockCopy(frameBuffer, 0, lastFrameBuffer, 0, frameBuffer.Length);
                            bytesInBuffer = 0;
                        }
                    }
                }
                catch (Exception ex) {
                    await Dispatcher.InvokeAsync(() => {
                        debug.Text = $"Read Error: {ex.Message}";
                    });
                }
            }
        }
    }
}