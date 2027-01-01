using ComChat.Services;
using ComChat.ViewModels.Pages;
using ComChat.ViewModels.Windows;
using ComChat.Views.Pages;
using ComChat.Views.Windows;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Threading;
using Wpf.Ui;
using Wpf.Ui.DependencyInjection;

namespace ComChat {
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App {

        public App() {
            // Отладка падений: необработанные исключения пишутся в crashlog.txt.
            AppDomain.CurrentDomain.UnhandledException += (obj, args) =>
                CrashLog.Write("AppDomain: " + args.ExceptionObject);
            TaskScheduler.UnobservedTaskException += (obj, args) => {
                CrashLog.Write("TaskScheduler: " + args.Exception);
                args.SetObserved();
            };
        }

        // The.NET Generic Host provides dependency injection, configuration, logging, and other services.
        // https://docs.microsoft.com/dotnet/core/extensions/generic-host
        // https://docs.microsoft.com/dotnet/core/extensions/dependency-injection
        // https://docs.microsoft.com/dotnet/core/extensions/configuration
        // https://docs.microsoft.com/dotnet/core/extensions/logging
        private static readonly IHost _host = Host
            .CreateDefaultBuilder()
            .ConfigureAppConfiguration(c => { c.SetBasePath(Path.GetDirectoryName(AppContext.BaseDirectory)); })
            .ConfigureServices((context, services) => {
                unchecked {
                    services.AddNavigationViewPageProvider();

                    services.AddHostedService<ApplicationHostService>();

                    // Theme manipulation
                    services.AddSingleton<IThemeService, ThemeService>();
                    // TaskBar manipulation
                    services.AddSingleton<ITaskBarService, TaskBarService>();
                    // Service containing navigation, same as INavigationWindow... but without window
                    services.AddSingleton<INavigationService, NavigationService>();
                    // Main window with navigation
                    services.AddSingleton<INavigationWindow, MainWindow>();
                    services.AddSingleton<MainWindowViewModel>();

                    // Настройки LAN-трансляции (VLC, MPEG-TS over UDP).
                    services.AddSingleton<LanStreamSettings>();
                    services.AddSingleton<LanDeviceScanner>();

                    services.AddSingleton<DashboardPage>();
                    services.AddSingleton<DashboardViewModel>();
                    services.AddSingleton<DataPage>();
                    services.AddSingleton<VideoCatcher>();
                    services.AddSingleton<UdpVideoPage>();
                    services.AddSingleton<ScreenTranslation>();
                    services.AddSingleton<DataViewModel>();
                    services.AddSingleton<SettingsPage>();
                    services.AddSingleton<SettingsViewModel>();
                }

            }).Build();

        /// <summary>
        /// Gets services.
        /// </summary>
        public static IServiceProvider Services {
            get { return _host.Services; }
        }

        /// <summary>
        /// Occurs when the application is loading.
        /// </summary>
        private async void OnStartup(object sender, StartupEventArgs e) {
            unchecked {
                await _host.StartAsync();
            }

            // Видеопоток (захват/кодирование/декодирование) должен получать CPU
            // сразу: Idle-приоритет задыхал пайплайн и destabilизировал fps.
            Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.Normal;
        }

        /// <summary>
        /// Occurs when the application is closing.
        /// </summary>
        private async void OnExit(object sender, ExitEventArgs e) {
            await _host.StopAsync();

            _host.Dispose();
        }

        /// <summary>
        /// Occurs when an exception is thrown by an application but not handled.
        /// </summary>
        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e) {
            // For more info see https://docs.microsoft.com/en-us/dotnet/api/system.windows.application.dispatcherunhandledexception?view=windowsdesktop-6.0
            CrashLog.Write("Dispatcher: " + e.Exception);
            e.Handled = true;
        }
    }
}
