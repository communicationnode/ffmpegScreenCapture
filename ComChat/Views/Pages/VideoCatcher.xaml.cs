using ComChat.ViewModels.Pages;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Wpf.Ui.Abstractions.Controls;

namespace ComChat.Views.Pages {
    public partial class VideoCatcher : INavigableView<DataViewModel> {

        public DataViewModel ViewModel { get; }

        // Capture at 1080p but scale down in FFmpeg (saves bandwidth!)
        public static int captureWidth = 1920;
        public static int captureHeight = 1080;
        public static int outputWidth = 960;
        public static int outputHeight = 540;

        string ffmpegPath = Path.Combine("Resources", "ffmpeg", "ffmpeg.exe");

        // FFmpeg does the scaling - this is the KEY optimization!
        string ffmpegArgs = $"-filter_complex ddagrab=framerate=30:draw_mouse=1,hwdownload,format=bgra,scale={outputWidth}:{outputHeight} " +
                            $"-f rawvideo -pix_fmt bgr24 " +
                            $"pipe:1";

        WriteableBitmap writeableBitmap;
        Process process;
        byte[] frameBuffer;
        int frameSize;
        int bytesInBuffer = 0;
        byte[] tempBuffer = new byte[1024 * 1024]; // 1 MB buffer

        // For FPS stats
        DateTime lastFrameTime = DateTime.Now;
        int frameCount = 0;

        public VideoCatcher(DataViewModel viewModel) {
            ViewModel = viewModel;
            DataContext = this;
            InitializeComponent();

            frameSize = outputWidth * outputHeight * 3;
            frameBuffer = new byte[frameSize];

            writeableBitmap = new WriteableBitmap(outputWidth, outputHeight, 96, 96, PixelFormats.Bgr24, null);
            imgs.Source = writeableBitmap;

            StartProcess();
        }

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

        private async Task ReadFramesAsync(Stream stream) {
            while (!process.HasExited) {
                try {
                    int bytesRead = await stream.ReadAsync(tempBuffer, 0, tempBuffer.Length);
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
                            await Dispatcher.InvokeAsync(() => {
                                try {
                                    writeableBitmap.Lock();
                                    Marshal.Copy(frameBuffer, 0, writeableBitmap.BackBuffer, frameSize);
                                    writeableBitmap.AddDirtyRect(new Int32Rect(0, 0, outputWidth, outputHeight));
                                    writeableBitmap.Unlock();

                                    frameCount++;
                                    DateTime now = DateTime.Now;
                                    if ((now - lastFrameTime).TotalSeconds >= 1) {
                                        double mbPerFrame = frameSize / 1024.0 / 1024.0;
                                        debug.Text = $"FPS: {frameCount} | Frame: {mbPerFrame:F2} MB (scaled to {outputWidth}x{outputHeight})";
                                        frameCount = 0;
                                        lastFrameTime = DateTime.Now;
                                    }
                                }
                                catch (Exception ex) {
                                    debug.Text = $"Write Error: {ex.Message}";
                                }
                            });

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