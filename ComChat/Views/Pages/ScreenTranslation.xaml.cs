using ComChat.ViewModels.Pages;

using Wpf.Ui.Abstractions.Controls;

namespace ComChat.Views.Pages {
    /// <summary>
    /// Логика взаимодействия для ScreenTranslation.xaml
    /// </summary>
    public partial class ScreenTranslation : INavigableView<DataViewModel> {

        public DataViewModel ViewModel { get; }
        public ScreenTranslation(DataViewModel viewModel) {
            ViewModel = viewModel;
            DataContext = this;
            InitializeComponent();
            
        }
    }
}
