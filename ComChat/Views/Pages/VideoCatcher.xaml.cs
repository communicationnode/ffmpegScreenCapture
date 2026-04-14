using ComChat.Services;
using ComChat.ViewModels.Pages;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Wpf.Ui.Abstractions.Controls;

namespace ComChat.Views.Pages {
    public partial class VideoCatcher : INavigableView<DataViewModel> {


        // Variables
        // -------------------------
        public DataViewModel ViewModel { get; }
        private WriteableBitmap writeableBitmap;
        


        System.Timers.Timer frameUpdateTimer = new System.Timers.Timer(15);



        // Constructor
        // -------------------------
        public VideoCatcher(DataViewModel viewModel) {
            ViewModel = viewModel;
            DataContext = this;
            InitializeComponent();



            writeableBitmap = FFMPEGProcessService.MakeWriteableMipMap();
            imgs.Source = writeableBitmap;

            FFMPEGProcessService.Init();
            FFMPEGProcessService.StartProcess();
            StartFrameUpdateTimer();
            BindQualityButtons();
        }


        // Methods
        // -------------------------
        

        [SkipLocalsInit]
        public void StartFrameUpdateTimer() {
            frameUpdateTimer.Start();
            frameUpdateTimer.Elapsed += async (obj, args) => {

                await Dispatcher.InvokeAsync(() => {
                    writeableBitmap.Lock();

                    unsafe {
                        fixed (byte* sourcePtr = FFMPEGProcessService.lastFrameBuffer) {
                            IntPtr destPtr = writeableBitmap.BackBuffer;
                            int size = FFMPEGProcessService.frameSize;

                            // Более эффективная копировка через указатели
                            Buffer.MemoryCopy(sourcePtr, destPtr.ToPointer(), size, size);
                        }
                    }

                    writeableBitmap.AddDirtyRect(new Int32Rect(0, 0, FFMPEGProcessService.outputWidth, FFMPEGProcessService.outputHeight));
                    writeableBitmap.Unlock();

                    debug.Text =
                    $"({FFMPEGProcessService.outputWidth}x{FFMPEGProcessService.outputHeight})," +
                    $"frame: {Math.Round(FFMPEGProcessService.frameBuffer.Length / 1024.0f, 2)} Kb, " +
                    $"compr: {Math.Round(/*compressed.Result.Length*/1 / 1024.0f, 2)} Kb {DateTime.Now} | {(FFMPEGProcessService.frameBuffer.Length % 3 == 0 ? "true" : "false")}";
                });

            };
        }

        public void BindQualityButtons() {
            btn_quality_1_to_1.Click += (obj, args) => { FFMPEGProcessService.SelectQuality(1); };
            btn_quality_2_to_1.Click += (obj, args) => { FFMPEGProcessService.SelectQuality(2); };
            btn_quality_4_to_1.Click += (obj, args) => { FFMPEGProcessService.SelectQuality(4); };
            btn_quality_8_to_1.Click += (obj, args) => { FFMPEGProcessService.SelectQuality(8); };
            btn_quality_16_to_1.Click += (obj, args) => { FFMPEGProcessService.SelectQuality(16); };
            btn_quality_32_to_1.Click += (obj, args) => { FFMPEGProcessService.SelectQuality(32); };
        }
        
    }
}