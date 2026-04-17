using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ComChat.Services;

internal enum FFmpegMode {
    RawVideo = 0,
    H264 = 1
}

internal sealed class FFMPEGProcessService {

    // --------------------------------------------------------------
    // Variables
    // --------------------------------------------------------------
    private Process? process;

    // process parameters
    public int outputWidth { get; private init; }
    public int outputHeight { get; private init; }
    public string ffmpegPath { get; private init; }
    public string ffmpegArgs { get; private init; }

    // frame
    public int frameSize { get; private set; }

    // frame parameters
    public int frameQuality { get; private set; } = 1;
    public event Action<int, Memory<byte>> OnStreamDataReceived = delegate { };


    // --------------------------------------------------------------
    // Constructor
    // --------------------------------------------------------------
    public FFMPEGProcessService(in FFmpegMode mode = FFmpegMode.RawVideo, in int outputWidth = 1360, in int outputHeight = 768) {


        this.outputWidth = outputWidth;
        this.outputHeight = outputHeight;

        // configuration construct
        ffmpegPath = Path.Combine("Resources", "ffmpeg", "ffmpeg.exe");
        ffmpegArgs = GetMode(mode, outputWidth, outputHeight);
        frameSize = outputWidth * outputHeight * 3;

        AppDomain.CurrentDomain.ProcessExit += (obj, args) => { process?.Kill(); };
    }

    // --------------------------------------------------------------
    // Methods
    // --------------------------------------------------------------
    [SkipLocalsInit]
    public void StartProcess() {
        unchecked {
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
            process.PriorityClass = ProcessPriorityClass.BelowNormal;

            //THIS SHIT FIX BASESTREAM BUFFER OVERFLOW <-------- !!!!!
            Stream pipeStream = process.StandardOutput.BaseStream;

            Memory<byte> readBuffer = new byte[64 * 1024]; //64kb

            while (!process.HasExited) {
                ValueTask<int> readedBytes = pipeStream.ReadAsync(readBuffer);

                if (readedBytes.Result == 0) {
                    return;
                }

                OnStreamDataReceived(readedBytes.Result, readBuffer.Slice(0, readedBytes.Result));
            }
        }
    }
    public void SelectQuality(in int quality) {
        frameQuality = quality;
    }
    public WriteableBitmap MakeWriteableMipMap() {
        return new WriteableBitmap(outputWidth, outputHeight, 96, 96, PixelFormats.Bgr24, BitmapPalettes.WebPalette);
    }

    private string GetMode(in FFmpegMode mode, in int outputWidth, in int outputHeight) {
        switch (mode) {

            case FFmpegMode.RawVideo:
                return $@"-filter_complex ""ddagrab=framerate=30:draw_mouse=1,hwdownload,format=bgra,scale={outputWidth}:{outputHeight}"" " +
                        @"-avioflags direct -flush_packets 1 -fps_mode vfr -fflags nobuffer -flags low_delay " +
                        @"-f rawvideo -pix_fmt bgr24 " +
                        @"pipe:1";

            case FFmpegMode.H264:
                return $@"-filter_complex ""ddagrab=framerate=30:draw_mouse=1,hwdownload,format=bgra,scale={outputWidth}:{outputHeight}"" " +
                        @"-avioflags direct -flush_packets 1 -fps_mode vfr -fflags nobuffer -flags low_delay " +
                        @"-f rawvideo -pix_fmt bgr24 " +
                        @"pipe:1";

            default:
                return $@"-filter_complex ""ddagrab=framerate=30:draw_mouse=1,hwdownload,format=bgra,scale={outputWidth}:{outputHeight}"" " +
                        @"-avioflags direct -flush_packets 1 -fps_mode vfr -fflags nobuffer -flags low_delay " +
                        @"-f rawvideo -pix_fmt bgr24 " +
                        @"pipe:1";
        }
    }

    ~FFMPEGProcessService() {
        try {
            process?.Kill();
        }
        catch { }
    }
}
