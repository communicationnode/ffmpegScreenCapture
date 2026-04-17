using ComChat.ViewModels.Pages;
using System.IO;
using Wpf.Ui.Abstractions.Controls;

namespace ComChat.Views.Pages {
    /// <summary>
    /// Логика взаимодействия для ScreenTranslation.xaml
    /// </summary>
    public partial class ScreenTranslation : INavigableView<DataViewModel> {

        public DataViewModel ViewModel { get; }
        private string ffmpegDirectory = Path.Combine("Resources", "ffmpeg"/*, "ffmpeg.exe"*/);


        public ScreenTranslation(DataViewModel viewModel) {
            ViewModel = viewModel;
            DataContext = this;
            InitializeComponent();
            
        }
    }
}
