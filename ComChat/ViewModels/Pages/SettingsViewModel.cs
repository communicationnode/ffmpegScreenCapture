using System.Collections.ObjectModel;
using System.Reflection;
using System.Threading;
using ComChat.Services;
using Wpf.Ui.Abstractions.Controls;
using Wpf.Ui.Appearance;

namespace ComChat.ViewModels.Pages
{
    public partial class SettingsViewModel : ObservableObject, INavigationAware
    {
        private readonly LanStreamSettings _lanSettings;
        private readonly LanDeviceScanner _scanner;
        private bool _isInitialized = false;
        private bool _syncing = false;
        private CancellationTokenSource? _scanCts;

        [ObservableProperty]
        private string _appVersion = String.Empty;

        [ObservableProperty]
        private ApplicationTheme _currentTheme = ApplicationTheme.Unknown;

        // Разрешение на дополнительную LAN-трансляцию MPEG-TS/UDP для VLC.
        [ObservableProperty]
        private bool _vlcStreamEnabled;

        // Адрес назначения: пусто = broadcast по LAN-интерфейсам, иначе IP (например, IP телефона) или список через запятую.
        [ObservableProperty]
        private string _vlcTargetHost = String.Empty;

        [ObservableProperty]
        private string _vlcPort = LanStreamSettings.DefaultPort.ToString();

        // Устройства LAN, найденные сканером.
        [ObservableProperty]
        private ObservableCollection<LanDeviceInfo> _lanDevices = new();

        [ObservableProperty]
        private LanDeviceInfo? _selectedLanDevice;

        [ObservableProperty]
        private bool _isScanning;

        [ObservableProperty]
        private string _scanStatus = String.Empty;

        public SettingsViewModel(LanStreamSettings lanSettings, LanDeviceScanner scanner)
        {
            _lanSettings = lanSettings;
            _scanner = scanner;
        }

        partial void OnIsScanningChanged(bool value)
        {
            ScanLanCommand.NotifyCanExecuteChanged();
        }

        partial void OnSelectedLanDeviceChanged(LanDeviceInfo? value)
        {
            if (_syncing || value == null) {
                return;
            }
            // Выбор устройства из списка = адрес назначения VLC.
            VlcTargetHost = value.Address;
        }

        private bool CanScanLan() => !IsScanning;

        [RelayCommand(CanExecute = nameof(CanScanLan))]
        private async Task ScanLanAsync()
        {
            if (IsScanning) {
                return;
            }
            _scanCts?.Cancel();
            _scanCts = new CancellationTokenSource();
            CancellationToken ct = _scanCts.Token;

            _syncing = true;
            SelectedLanDevice = null;
            _syncing = false;
            LanDevices.Clear();
            IsScanning = true;
            ScanStatus = "Сканирование LAN...";
            try {
                List<LanDeviceInfo> devices = await _scanner.ScanAsync(ct);
                if (ct.IsCancellationRequested) {
                    return;
                }
                string currentHost = (VlcTargetHost ?? String.Empty).Trim();
                _syncing = true;
                try {
                    foreach (LanDeviceInfo device in devices) {
                        LanDevices.Add(device);
                    }
                    // Подсветить уже выбранный адрес, если он есть среди найденных.
                    if (!string.IsNullOrEmpty(currentHost)) {
                        foreach (LanDeviceInfo device in LanDevices) {
                            if (string.Equals(device.Address, currentHost, StringComparison.OrdinalIgnoreCase)) {
                                SelectedLanDevice = device;
                                break;
                            }
                        }
                    }
                }
                finally {
                    _syncing = false;
                }
                ScanStatus = devices.Count == 0
                    ? "Устройства не найдены (проверьте Wi-Fi/LAN)"
                    : $"Найдено устройств: {devices.Count}. Кликните по телефону в списке - его IP станет адресом VLC.";
            }
            catch (OperationCanceledException) {
                ScanStatus = "Сканирование отменено";
            }
            catch (Exception ex) {
                CrashLog.Write("lan scan: " + ex);
                ScanStatus = "Ошибка сканирования: " + ex.Message;
            }
            finally {
                IsScanning = false;
            }
        }

        partial void OnVlcStreamEnabledChanged(bool value)
        {
            if (_syncing) {
                return;
            }
            if (value != _lanSettings.VlcStreamEnabled)
            {
                _lanSettings.SetVlcStreamEnabled(value);
            }
        }

        partial void OnVlcTargetHostChanged(string value)
        {
            if (_syncing) {
                return;
            }
            ApplyTargetFromUi();
        }

        partial void OnVlcPortChanged(string value)
        {
            if (_syncing) {
                return;
            }
            ApplyTargetFromUi();
        }

        private void ApplyTargetFromUi()
        {
            int port = int.TryParse((VlcPort ?? String.Empty).Trim(), out int parsed) && parsed > 0 && parsed <= 65535
                ? parsed
                : LanStreamSettings.DefaultPort;
            string host = (VlcTargetHost ?? String.Empty).Trim();
            if (host != _lanSettings.VlcTargetHost || port != _lanSettings.VlcPort) {
                _lanSettings.SetVlcTarget(host, port);
            }
        }

        public Task OnNavigatedToAsync()
        {
            if (!_isInitialized)
                InitializeViewModel();

            // Настройка могла измениться в другом месте - синхронизируем UI.
            SyncFromSettings();

            return Task.CompletedTask;
        }

        public Task OnNavigatedFromAsync()
        {
            _scanCts?.Cancel();
            return Task.CompletedTask;
        }

        private void SyncFromSettings()
        {
            _syncing = true;
            try {
                VlcStreamEnabled = _lanSettings.VlcStreamEnabled;
                VlcTargetHost = _lanSettings.VlcTargetHost;
                VlcPort = _lanSettings.VlcPort.ToString();
                SelectedLanDevice = null;
                foreach (LanDeviceInfo device in LanDevices) {
                    if (string.Equals(device.Address, VlcTargetHost.Trim(), StringComparison.OrdinalIgnoreCase)) {
                        SelectedLanDevice = device;
                        break;
                    }
                }
            }
            finally {
                _syncing = false;
            }
        }

        private void InitializeViewModel()
        {
            CurrentTheme = ApplicationThemeManager.GetAppTheme();
            AppVersion = $"{Assembly.GetEntryAssembly().GetName().ToString().Split(',')[0]} - {GetAssemblyVersion()}";
            SyncFromSettings();

            _isInitialized = true;
        }

        private string GetAssemblyVersion()
        {
            return System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString()
                ?? String.Empty;
        }

        [RelayCommand]
        private void OnChangeTheme(string parameter)
        {
            switch (parameter)
            {
                case "theme_light":
                    if (CurrentTheme == ApplicationTheme.Light)
                        break;

                    ApplicationThemeManager.Apply(ApplicationTheme.Light);
                    CurrentTheme = ApplicationTheme.Light;

                    break;

                default:
                    if (CurrentTheme == ApplicationTheme.Dark)
                        break;

                    ApplicationThemeManager.Apply(ApplicationTheme.Dark);
                    CurrentTheme = ApplicationTheme.Dark;

                    break;
            }
        }
    }
}
