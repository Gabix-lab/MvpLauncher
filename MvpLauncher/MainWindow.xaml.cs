using CmlLib.Core;
using CmlLib.Core.Auth;
using CmlLib.Core.Auth.Microsoft;
using CmlLib.Core.ModLoaders.FabricMC;
using CmlLib.Core.ProcessBuilder;
using MvpLauncher.Infrastructure;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Velopack;
using Velopack.Sources;

namespace MvpLauncher
{
    public partial class MainWindow : Window, INotifyPropertyChanged
    {
        private const int MaxMultiLaunchClients = 10;
        private const string SingleInstanceName = "Single Launch";
        private const string MultiInstanceName = "Multi Launch";
        private const int MaxLevenshteinDistance = 2;
        private const string SupportedLoader = "fabric";
        private const string GithubRepoUrl = "https://github.com/Gabix-lab/MvpLauncher";

        private static readonly TimeSpan FailedDependencyRetryDelay = TimeSpan.FromMinutes(5);

        public static readonly string AppVersion =
            Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";

        private readonly string _sharedBasePath;
        private readonly CacheModManager _cacheManager;
        private readonly AppSettings _settings;
        private readonly ModMetadataCache _metadataCache = new();
        private readonly SemaphoreSlim _modLoadLock = new(1, 1);

        private MinecraftPath _minecraftPath;
        private string _modsFolder;
        private string _gameVersion;

        private readonly Dictionary<string, string> _resolvedDepCache =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ModrinthProject> _projectResolutionCache =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _failedDependencyAttempts =
            new(StringComparer.OrdinalIgnoreCase);

        private readonly ModrinthService _modrinth = new();

        private bool _isUpdatingMods;
        private bool _isLoadingProfiles;
        private bool _isLoadingSettings;
        private bool _updatingMultiCount;
        private bool _updatingMultiDelay;
        private bool _restoringMultiLaunch;
        private bool _applyingInstance;
        private bool _isLoadingInstanceSelector = true;
        private bool _isLoadingGameVersion = true;
        private bool _isClosed;
        private int _viewTransitionToken;
        private bool _marcsiMode;
        private bool _isProcessingDeps;
        private bool _dependencyProcessingQueued;
        private bool _refreshCategoriesQueued;

        private JELoginHandler? _loginHandler;
        private System.Windows.Threading.DispatcherTimer? _updateTimer;
        private System.Windows.Threading.DispatcherTimer? _searchDebounceTimer;
        private System.Windows.Threading.DispatcherTimer? _saveDebounceTimer;
        private System.Windows.Threading.DispatcherTimer? _discordSyncDebounceTimer;
        private readonly DiscordTokenStore _discordTokenStore = new();
        private readonly DiscordSyncService _discordSync = new();
        private DiscordAuthState? _discordAuth;
        private bool _discordSyncReady;
        private bool _isApplyingRemoteSettings;
        private bool _discordBusy;
        private bool _discordPushRunning;
        private bool _discordPushQueued;
        private string? _javaPath;
        private UpdateManager? _velopack;
        private string? _cachedFabricVersionName;
        private string? _cachedAssetsVersionName;

        private string _searchText = "";
        private ModrinthItem? _selectedModrinthItem;
        private int _versionLoadToken;
        private int _modrinthSearchToken;

        public ObservableRangeCollection<ModItem> AllMods { get; } = new();
        public ObservableRangeCollection<ModItem> EnabledMods { get; } = new();
        public ObservableRangeCollection<ModItem> MandatoryMods { get; } = new();
        public ObservableRangeCollection<ModItem> DisabledMods { get; } = new();
        public ObservableRangeCollection<ModrinthItem> ModrinthResults { get; } = new();
        public ObservableRangeCollection<ModrinthVersion> ModrinthVersions { get; } = new();
        public ObservableCollection<MultiLaunchInstance> MultiLaunchInstances { get; } = new();

        public ObservableCollection<InstanceProfile> InstanceProfiles => _settings.InstanceProfiles;

        public string SearchText
        {
            get => _searchText;
            set
            {
                if (_searchText == value) return;

                if (!string.IsNullOrEmpty(value) &&
                    value.Trim().Equals("marcsi", StringComparison.OrdinalIgnoreCase) &&
                    !_marcsiMode)
                {
                    _marcsiMode = true;
                    _searchText = "";
                    OnPropertyChanged(nameof(SearchText));

                    foreach (var mod in AllMods)
                    {
                        mod.IsLocked = false;
                        mod.LockReason = null;
                    }

                    RefreshModCategories();

                    if (lblStatus != null)
                        lblStatus.Text = "Marcsi mód aktiválva – minden mod kikapcsolható!";
                    return;
                }

                _searchText = value ?? "";
                OnPropertyChanged();
                RefreshModCategories();
            }
        }

        public ModrinthItem? SelectedModrinthItem
        {
            get => _selectedModrinthItem;
            set
            {
                if (ReferenceEquals(_selectedModrinthItem, value)) return;
                _selectedModrinthItem = value;
                OnPropertyChanged();

                if (value != null)
                    _ = LoadVersionsForSelectedAsync(value);
                else
                {
                    _versionLoadToken++;
                    ModrinthVersions?.Clear();
                }
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public MainWindow() : this(AppSettings.Load())
        {
        }

        public MainWindow(AppSettings settings)
        {
            _settings = settings;

            InitializeComponent();

            // Háttér-teszt: az ablak ne jelenjen meg a taskbarban, ne lopja
            // el a fókuszt, és ne villanjon fel a felhasználó képernyőjén.
            // A képernyőn kívülre kerül, így láthatatlan, de lefotózható.
            if (TestMode.Enabled)
            {
                ShowInTaskbar = false;
                ShowActivated = false;
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = -20000;
                Top = 0;
            }

            Opacity = 0;
            IsVisibleChanged += MainWindow_IsVisibleChanged;

            DataContext = this;

            var customPath = TestMode.ResolveDataDirectory(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                ".mvplauncher"));
            _sharedBasePath = customPath;
            _gameVersion = GameInstance.Normalize(_settings.SelectedGameVersion);
            _settings.SelectedGameVersion = _gameVersion;
            GameInstance.EnsureInstanceLayout(_sharedBasePath, _gameVersion);
            _minecraftPath = GameInstance.CreateMinecraftPath(_sharedBasePath, _gameVersion);
            _modsFolder = Path.Combine(_minecraftPath.BasePath, "mods");

            _cacheManager = new CacheModManager(
                Path.Combine(Path.GetTempPath(), "mvplauncher-cache"));
            _cacheManager.Mods.Add(new CacheMod
            {
                FileName = "mvp.jar",
                GitHubRepo = "Gabix-lab/Actionbar-Snapshot"
            });
            _cacheManager.VersionChanged += (_, _) =>
                _ = Dispatcher.InvokeAsync(UpdateCachedModVersion);

            JavaManager.JavaReady += (_, path) =>
            {
                if (!string.IsNullOrEmpty(path))
                    _ = Dispatcher.InvokeAsync(() => _javaPath = path);
            };

            JavaManager.InstallProgress += (_, pct) =>
            {
                _ = Dispatcher.InvokeAsync(() =>
                {
                    SetProgress(pct);
                    if (JavaManager.IsInstalling && lblStatus != null)
                        lblStatus.Text = $"Java letöltése... ({pct}%)";
                });
            };

            JavaManager.InstallStateChanged += (_, running) =>
            {
                _ = Dispatcher.InvokeAsync(() =>
                {
                    if (lblStatus != null && running && string.IsNullOrEmpty(_javaPath))
                        lblStatus.Text = "Java 17 automatikus előkészítése...";
                });
            };

            _searchDebounceTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(500)
            };
            _searchDebounceTimer.Tick += async (_, _) =>
            {
                _searchDebounceTimer.Stop();
                await ModrinthSearchAsync(txtModrinthSearch.Text.Trim());
            };

            long totalRamMb = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024L * 1024L);
            sldRam.Maximum = Math.Max(totalRamMb, 2048);

            // Lightweight setup only. Java discovery, mod scanning, account
            // enumeration and bundled-mod syncing all run after the first paint.
            PopulateProfileCombo();
            LoadSettingsIntoUI();
            InitializeGameVersionSelector();
            InitializeInstanceSelector();

            _discordAuth = _discordTokenStore.Load();
            UpdateDiscordUi();
            if (_discordAuth != null)
                SetDiscordStatus("Beállítások betöltése a felhőből...");

            Loaded += OnLoaded;
            Closing += OnClosing;
        }

        private async void OnLoaded(object sender, RoutedEventArgs e)        {
            try
            {
                // Paint the main window before doing any remaining startup work.
                // Background priority runs after the render pass.
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);

                App.StartupStopwatch.Stop();
                if (lblStartupTime != null)
                    lblStartupTime.Text = $"Indulási idő: {App.StartupStopwatch.ElapsedMilliseconds} ms";
                if (lblHeaderVersion != null)
                    lblHeaderVersion.Text = $"v{AppVersion}";
                if (lblAboutVersion != null)
                    lblAboutVersion.Text = $"Verzió: {AppVersion}";

                await InitializeLoginAsync();

                RestoreMultiLaunchFromSettings();

                JavaManager.StartBackgroundInstallIfNeeded();

                StartUpdateTimer();
                _ = CheckForUpdatesAfterDelayAsync();

                await LoadModsAsync(processDependencies: false);
                await EnsureRequiredModsAsync();

                // The cloud settings may change the selected instance profile
                // or game version, so apply them after the initial mod scan.
                await InitializeDiscordSyncAsync();

                // Ha nincs párosítva, indításkor bekérjük. A beállítások
                // betöltése után fut, hogy párosított esetben ne villanjon fel.
                await ShowDiscordGateAsync();

                QueueDependencyProcessing();

                if (lblStatus != null && _isProcessingDeps)
                    lblStatus.Text = "Függőségek ellenőrzése...";
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Loaded] Hiba: {ex}");
                if (lblStatus != null)
                    lblStatus.Text = $"Hiba: {ex.Message}";
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await _cacheManager.FetchVersionAsync();
                    await Dispatcher.InvokeAsync(UpdateCachedModVersion);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[CacheMod] FetchVersion hiba: {ex.Message}");
                }
            });
        }

        private async Task InitializeLoginAsync()
        {
            try
            {
                _loginHandler = await Task.Run(() =>
                {
                    try
                    {
                        return JELoginHandlerBuilder.BuildDefault();
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[Microsoft] Init hiba: {ex.Message}");
                        return null;
                    }
                });
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Microsoft] Init hiba: {ex.Message}");
                _loginHandler = null;
            }

            LoadProfiles();
        }

        private async Task EnsureRequiredModsAsync()
        {
            var installed = false;
            try
            {
                var progress = new Progress<string>(message =>
                {
                    if (message.EndsWith("már telepítve", StringComparison.Ordinal)) return;
                    if (lblStatus != null) lblStatus.Text = message;
                });

                installed = await AutoModInstaller.EnsureRequiredModsAsync(
                    _modsFolder, _gameVersion, progress);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[AutoMod] Hiba: {ex.Message}");
            }

            // Only reload when a required mod was actually downloaded, so the
            // mod list and its scroll position stay untouched on normal starts.
            if (installed && !_isClosed)
                await LoadModsAsync(processDependencies: false);
        }

        private async Task CheckForUpdatesAfterDelayAsync()
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2.5));
                if (_isClosed) return;

                await CheckForUpdatesAsync(showPopup: false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Velopack] Késleltetett ellenőrzés hiba: {ex.Message}");
            }
        }

        private void OnClosing(object? sender, CancelEventArgs e)
        {
            _isClosed = true;
            try
            {
                SaveCurrentSettings();
                SaveMultiLaunchToSettings();
                FlushPendingSave();
                FlushPendingDiscordPush();
                _metadataCache.SaveIfDirty();
                _updateTimer?.Stop();
                _searchDebounceTimer?.Stop();
                _saveDebounceTimer?.Stop();
                _discordSyncDebounceTimer?.Stop();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Closing] Hiba: {ex.Message}");
            }
        }

        private void MainWindow_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.NewValue is bool visible && visible)
            {
                BeginAnimation(OpacityProperty, new DoubleAnimation
                {
                    From = 0,
                    To = 1,
                    Duration = TimeSpan.FromMilliseconds(220),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
            }
        }

        private void ScheduleSave()
        {
            if (_isClosed) { _settings.Save(); return; }

            if (_saveDebounceTimer == null)
            {
                _saveDebounceTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(400)
                };
                _saveDebounceTimer.Tick += (_, _) =>
                {
                    _saveDebounceTimer?.Stop();
                    try { _settings.Save(); } catch { }
                };
            }

            _saveDebounceTimer.Stop();
            _saveDebounceTimer.Start();

            ScheduleDiscordSettingsSync();
        }

        private void FlushPendingSave()
        {
            _saveDebounceTimer?.Stop();
            _settings.Save();
        }

        private void SetProgress(double pct, bool smooth = true)
        {
            pct = Math.Clamp(pct, 0, 100);

            if (lblPercent != null)
                lblPercent.Text = $"{(int)pct}%";

            if (progressBar == null) return;

            if (smooth)
            {
                progressBar.BeginAnimation(RangeBase.ValueProperty, new DoubleAnimation
                {
                    To = pct,
                    Duration = TimeSpan.FromMilliseconds(250),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
            }
            else
            {
                progressBar.BeginAnimation(RangeBase.ValueProperty, null);
                progressBar.Value = pct;
            }
        }

        private UIElement? GetVisibleView()
        {
            if (MainView?.Visibility == Visibility.Visible) return MainView;
            if (ModsView?.Visibility == Visibility.Visible) return ModsView;
            if (SettingsView?.Visibility == Visibility.Visible) return SettingsView;
            return null;
        }

        private async Task ShowOnlyAsync(UIElement target)
        {
            // Latest request wins: a new navigation while a fade is in flight
            // supersedes the older one instead of being silently ignored.
            var token = ++_viewTransitionToken;
            var previous = GetVisibleView();
            if (previous == target) return;

            if (previous != null)
            {
                var tcs = new TaskCompletionSource();
                var fadeOut = new DoubleAnimation
                {
                    To = 0,
                    Duration = TimeSpan.FromMilliseconds(90),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
                };
                fadeOut.Completed += (_, _) => tcs.TrySetResult();
                previous.BeginAnimation(OpacityProperty, fadeOut);
                await Task.WhenAny(tcs.Task, Task.Delay(140));

                if (token != _viewTransitionToken) return;

                previous.Visibility = Visibility.Collapsed;
                previous.BeginAnimation(OpacityProperty, null);
                previous.Opacity = 1;
            }

            if (token != _viewTransitionToken) return;

            target.Opacity = 0;

            var translate = target.RenderTransform as TranslateTransform;
            if (translate == null)
            {
                translate = new TranslateTransform(0, 12);
                target.RenderTransform = translate;
            }
            else
            {
                translate.Y = 12;
            }

            target.Visibility = Visibility.Visible;

            target.BeginAnimation(OpacityProperty, new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = TimeSpan.FromMilliseconds(150),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
            translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation
            {
                From = 12,
                To = 0,
                Duration = TimeSpan.FromMilliseconds(180),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }

        private void UpdateCachedModVersion()
        {
            var cacheItem = AllMods.FirstOrDefault(m => m.IsFromCache);
            if (cacheItem != null && !string.IsNullOrEmpty(_cacheManager.CurrentVersion))
                cacheItem.Version = _cacheManager.CurrentVersion;
        }

        private string GetFabricMarkerPath() =>
            Path.Combine(_minecraftPath.BasePath, "fabric-version.marker");

        private string GetAssetsMarkerPath() =>
            Path.Combine(_minecraftPath.BasePath, "assets-checked.marker");

        private async Task<string> GetOrInstallFabricVersionAsync()
        {
            if (!string.IsNullOrEmpty(_cachedFabricVersionName))
                return _cachedFabricVersionName;

            var markerPath = GetFabricMarkerPath();

            try
            {
                if (File.Exists(markerPath))
                {
                    var cached = File.ReadAllText(markerPath).Trim();
                    if (!string.IsNullOrEmpty(cached))
                    {
                        var versionsDir = Path.Combine(_minecraftPath.Versions, cached);
                        if (Directory.Exists(versionsDir))
                        {
                            _cachedFabricVersionName = cached;
                            return cached;
                        }
                    }
                }
            }
            catch { }

            var fabricInstaller = new FabricInstaller(HttpClients.Shared);
            var versionName = await fabricInstaller.Install(_gameVersion, _minecraftPath);

            try
            {
                var dir = Path.GetDirectoryName(markerPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(markerPath, versionName);
            }
            catch { }

            _cachedFabricVersionName = versionName;
            return versionName;
        }

        private bool ShouldSkipAssetProgress(string versionName)
        {
            if (string.Equals(_cachedAssetsVersionName, versionName, StringComparison.OrdinalIgnoreCase))
                return true;

            var markerPath = GetAssetsMarkerPath();
            try
            {
                if (File.Exists(markerPath))
                {
                    var cached = File.ReadAllText(markerPath).Trim();
                    if (string.Equals(cached, versionName, StringComparison.OrdinalIgnoreCase))
                    {
                        _cachedAssetsVersionName = cached;
                        return true;
                    }
                }
            }
            catch { }

            return false;
        }

        private void MarkAssetsChecked(string versionName)
        {
            _cachedAssetsVersionName = versionName;
            var markerPath = GetAssetsMarkerPath();
            try
            {
                var dir = Path.GetDirectoryName(markerPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(markerPath, versionName);
            }
            catch { }
        }

        private void InitializeGameVersionSelector()
        {
            _isLoadingGameVersion = true;
            try
            {
                cmbGameVersion.Items.Clear();
                foreach (var version in GameInstance.SupportedGameVersions)
                    cmbGameVersion.Items.Add(version);

                cmbGameVersion.SelectedItem = _gameVersion;
                if (cmbGameVersion.SelectedIndex < 0 && cmbGameVersion.Items.Count > 0)
                    cmbGameVersion.SelectedIndex = 0;
            }
            finally
            {
                _isLoadingGameVersion = false;
            }

            UpdateGameVersionLabels();
        }

        private void UpdateGameVersionLabels()
        {
            var text = $"{_gameVersion} Fabric";

            if (lblHeaderGameVersion != null)
                lblHeaderGameVersion.Text = text;

            if (lblGameVersionDisplay != null)
                lblGameVersionDisplay.Text = text;
        }

        private async void CmbGameVersion_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded || _isLoadingGameVersion) return;
            if (cmbGameVersion.SelectedItem is not string selectedVersion) return;

            var normalized = GameInstance.Normalize(selectedVersion);
            if (string.Equals(normalized, _gameVersion, StringComparison.OrdinalIgnoreCase))
                return;

            await SwitchGameVersionAsync(normalized);
        }

        private async Task SwitchGameVersionAsync(string gameVersion)
        {
            var normalized = GameInstance.Normalize(gameVersion);
            if (string.Equals(normalized, _gameVersion, StringComparison.OrdinalIgnoreCase))
                return;

            // Persist the current version's enabled mods before the mods folder
            // changes to the new instance.
            SyncCurrentInstanceFromMods();

            _settings.SelectedGameVersion = normalized;
            ScheduleSave();

            _gameVersion = normalized;
            GameInstance.EnsureInstanceLayout(_sharedBasePath, _gameVersion);
            _minecraftPath = GameInstance.CreateMinecraftPath(_sharedBasePath, _gameVersion);
            _modsFolder = Path.Combine(_minecraftPath.BasePath, "mods");

            // Fabric loader and asset markers are version specific.
            _cachedFabricVersionName = null;
            _cachedAssetsVersionName = null;

            // Dependency failures and Modrinth search results belong to the
            // previously selected game version.
            _failedDependencyAttempts.Clear();
            _modrinthSearchToken++;
            ModrinthResults.Clear();
            SelectedModrinthItem = null;

            UpdateGameVersionLabels();
            UpdateCurrentInstanceLabel();

            if (cmbGameVersion.SelectedItem is not string currentSelection ||
                !string.Equals(currentSelection, _gameVersion, StringComparison.Ordinal))
            {
                _isLoadingGameVersion = true;
                try { cmbGameVersion.SelectedItem = _gameVersion; }
                finally { _isLoadingGameVersion = false; }
            }

            if (lblStatus != null)
                lblStatus.Text = $"Váltás: {_gameVersion}...";

            SetUIEnabled(false);
            try
            {
                await LoadModsAsync(processDependencies: false);
                await EnsureRequiredModsAsync();
                QueueDependencyProcessing();

                if (lblStatus != null && !_isClosed)
                    lblStatus.Text = $"Aktív verzió: {_gameVersion}";
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[GameVersion] Váltási hiba: {ex}");
                if (lblStatus != null)
                    lblStatus.Text = $"Hiba a verzióváltás közben: {ex.Message}";
            }
            finally
            {
                SetUIEnabled(true);
            }
        }

        private void InitializeInstanceSelector()
        {
            _isLoadingInstanceSelector = true;
            cmbInstanceSelector.SelectedIndex =
                _settings.SelectedInstanceProfile == MultiInstanceName ? 1 : 0;
            _isLoadingInstanceSelector = false;

            UpdateCurrentInstanceLabel();
        }

        private void EnsureDefaultInstances()
        {
            var toRemove = _settings.InstanceProfiles
                .Where(p => p.Name != SingleInstanceName && p.Name != MultiInstanceName)
                .ToList();
            foreach (var p in toRemove)
                _settings.InstanceProfiles.Remove(p);

            var currentEnabled = AllMods
                .Where(m => m.IsEnabled && !m.IsMandatory && !m.IsFromCache)
                .Select(m => m.DisplayName)
                .ToList();

            if (!_settings.InstanceProfiles.Any(p => p.Name == SingleInstanceName))
            {
                var newProfile = new InstanceProfile { Name = SingleInstanceName };
                SetVersionEnabledMods(newProfile, _gameVersion, new List<string>(currentEnabled));
                _settings.InstanceProfiles.Add(newProfile);
            }

            if (!_settings.InstanceProfiles.Any(p => p.Name == MultiInstanceName))
            {
                var newProfile = new InstanceProfile { Name = MultiInstanceName };
                SetVersionEnabledMods(newProfile, _gameVersion, new List<string>(currentEnabled));
                _settings.InstanceProfiles.Add(newProfile);
            }

            if (_settings.SelectedInstanceProfile != SingleInstanceName &&
                _settings.SelectedInstanceProfile != MultiInstanceName)
            {
                _settings.SelectedInstanceProfile = SingleInstanceName;
            }

            ScheduleSave();

            _isLoadingInstanceSelector = true;
            cmbInstanceSelector.SelectedIndex =
                _settings.SelectedInstanceProfile == MultiInstanceName ? 1 : 0;
            _isLoadingInstanceSelector = false;

            UpdateCurrentInstanceLabel();

            var profile = _settings.InstanceProfiles
                .First(p => p.Name == _settings.SelectedInstanceProfile);
            ApplyInstanceProfile(profile);
        }

        private void UpdateCurrentInstanceLabel()
        {
            if (lblCurrentInstance != null)
            {
                var instanceName = _settings.SelectedInstanceProfile == MultiInstanceName
                    ? "Multi Launch"
                    : "Single Launch";

                lblCurrentInstance.Text = $"{instanceName} · {_gameVersion}";
            }
        }

        private void SwitchToInstance(string instanceName)
        {
            if (_settings.SelectedInstanceProfile == instanceName) return;

            var profile = _settings.InstanceProfiles.FirstOrDefault(p => p.Name == instanceName);
            if (profile == null) return;

            SyncCurrentInstanceFromMods();

            _settings.SelectedInstanceProfile = instanceName;
            ScheduleSave();

            _isLoadingInstanceSelector = true;
            cmbInstanceSelector.SelectedIndex = instanceName == MultiInstanceName ? 1 : 0;
            _isLoadingInstanceSelector = false;

            UpdateCurrentInstanceLabel();
            ApplyInstanceProfile(profile);
        }

        private void CmbInstanceSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded) return;
            if (_isLoadingInstanceSelector) return;
            if (cmbInstanceSelector.SelectedItem is not ComboBoxItem item) return;
            if (item.Tag is not string tag) return;

            var newProfileName = tag == "Multi" ? MultiInstanceName : SingleInstanceName;
            if (_settings.SelectedInstanceProfile == newProfileName) return;

            SyncCurrentInstanceFromMods();

            _settings.SelectedInstanceProfile = newProfileName;
            ScheduleSave();

            UpdateCurrentInstanceLabel();

            var profile = _settings.InstanceProfiles.FirstOrDefault(p => p.Name == newProfileName);
            if (profile == null) return;

            ApplyInstanceProfile(profile);
            QueueDependencyProcessing();
        }

        private static List<string> GetVersionEnabledMods(InstanceProfile profile, string gameVersion)
        {
            profile.EnabledModsByVersion ??= new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            if (profile.EnabledModsByVersion.TryGetValue(gameVersion, out var mods) && mods != null)
                return mods;

            // Profiles created before version instances existed only have the
            // flat list, which belongs to the default game version.
            if (string.Equals(gameVersion, GameInstance.DefaultGameVersion, StringComparison.OrdinalIgnoreCase))
            {
                mods = profile.EnabledMods ?? new List<string>();
            }
            else
            {
                mods = new List<string>();
            }

            profile.EnabledModsByVersion[gameVersion] = mods;
            return mods;
        }

        private static void SetVersionEnabledMods(
            InstanceProfile profile,
            string gameVersion,
            List<string> mods)
        {
            profile.EnabledModsByVersion ??= new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            profile.EnabledModsByVersion[gameVersion] = mods;

            if (string.Equals(gameVersion, GameInstance.DefaultGameVersion, StringComparison.OrdinalIgnoreCase))
                profile.EnabledMods = mods;
        }

        private void ApplyInstanceProfile(InstanceProfile profile)
        {
            if (_applyingInstance) return;
            _applyingInstance = true;
            _isUpdatingMods = true;
            try
            {
                var enabledSet = new HashSet<string>(
                    GetVersionEnabledMods(profile, _gameVersion),
                    StringComparer.OrdinalIgnoreCase);

                foreach (var mod in AllMods)
                {
                    if (mod.IsMandatory || mod.IsFromCache) continue;
                    if (enabledSet.Contains(mod.DisplayName)) continue;
                    if (!mod.IsEnabled) continue;

                    var wasLocked = mod.IsLocked;
                    mod.IsLocked = false;
                    mod.IsEnabled = false;
                    mod.IsLocked = wasLocked;
                }

                UpdateLocks();

                var resolver = new ModDependencyResolver(AllMods);

                foreach (var mod in AllMods)
                {
                    if (mod.IsMandatory || mod.IsFromCache) continue;
                    if (!enabledSet.Contains(mod.DisplayName)) continue;

                    if (!mod.IsEnabled)
                    {
                        mod.IsLocked = false;
                        mod.IsEnabled = true;
                    }

                    resolver.EnableRequiredDependencies(mod, new HashSet<ModItem>());
                }

                UpdateLocks();
                RefreshModCategories();
            }
            finally
            {
                _isUpdatingMods = false;
                _applyingInstance = false;
            }

            SyncCurrentInstanceFromMods();
        }

        private void SyncCurrentInstanceFromMods()
        {
            if (_applyingInstance) return;
            if (AllMods.Count == 0) return;

            var profile = _settings.InstanceProfiles
                .FirstOrDefault(p => p.Name == _settings.SelectedInstanceProfile);
            if (profile == null) return;

            SetVersionEnabledMods(
                profile,
                _gameVersion,
                AllMods
                    .Where(m => m.IsEnabled && !m.IsMandatory && !m.IsFromCache)
                    .Select(m => m.DisplayName)
                    .ToList());

            ScheduleSave();
        }

        private void AddModsToCurrentInstance(IEnumerable<string> modNames)
        {
            var profile = _settings.InstanceProfiles
                .FirstOrDefault(p => p.Name == _settings.SelectedInstanceProfile);
            if (profile == null) return;

            var enabledMods = GetVersionEnabledMods(profile, _gameVersion);

            foreach (var name in modNames)
            {
                if (!enabledMods.Any(n =>
                    string.Equals(n, name, StringComparison.OrdinalIgnoreCase)))
                {
                    enabledMods.Add(name);
                }
            }

            ScheduleSave();
        }

        private void EnsureModsFolderExists()
        {
            try
            {
                if (!Directory.Exists(_modsFolder))
                    Directory.CreateDirectory(_modsFolder);
            }
            catch { }
        }

        private void SyncBundledModsToModsFolder()
        {
            try
            {
                var bundledPath = Path.Combine(
                    AppDomain.CurrentDomain.BaseDirectory,
                    "BundledMods");

                if (!Directory.Exists(bundledPath)) return;

                foreach (var bundledFile in Directory.GetFiles(bundledPath, "*.jar"))
                {
                    var fileName = Path.GetFileName(bundledFile);
                    var destEnabled = Path.Combine(_modsFolder, fileName);
                    var destDisabled = destEnabled + ".disabled";

                    if (File.Exists(destEnabled) || File.Exists(destDisabled))
                        continue;

                    File.Copy(bundledFile, destEnabled, true);
                }
            }
            catch { }
        }

        private async Task<List<ModItem>> LoadModItemsFromDiskAsync()
        {
            return await Task.Run(() =>
            {
                EnsureModsFolderExists();
                SyncBundledModsToModsFolder();
                LoadDepAliasCache();
                _metadataCache.Preload();
                return LoadModItems();
            });
        }

        private async Task ApplyLoadedModsAsync(List<ModItem> items)
        {
            foreach (var mod in AllMods)
                mod.PropertyChanged -= OnModPropertyChanged;

            var all = new List<ModItem>(items);
            var cacheItem = _cacheManager.GetCacheModItem();
            if (cacheItem != null) all.Add(cacheItem);

            // One reset notification instead of one layout pass per mod.
            AllMods.ReplaceAll(all);

            foreach (var mod in AllMods)
                mod.PropertyChanged += OnModPropertyChanged;

            var names = items.Select(i => i.DisplayName).ToList();
            await Task.Run(() =>
            {
                _metadataCache.PruneMissing(names);
                _metadataCache.SaveIfDirty();
            });
        }

        private async Task LoadModsAsync(bool processDependencies = true)
        {
            await _modLoadLock.WaitAsync();
            try
            {
                var items = await LoadModItemsFromDiskAsync();
                await ApplyLoadedModsAsync(items);

                BuildDependencyGraph();
                RefreshModCategories();
                EnsureDefaultInstances();

                if (processDependencies)
                    QueueDependencyProcessing();
            }
            finally
            {
                _modLoadLock.Release();
            }
        }

        private async Task ReloadModsForDependencyAsync()
        {
            await _modLoadLock.WaitAsync();
            try
            {
                var items = await LoadModItemsFromDiskAsync();
                await ApplyLoadedModsAsync(items);

                BuildDependencyGraph();
                RefreshModCategories();

                var profile = _settings.InstanceProfiles
                    .FirstOrDefault(p => p.Name == _settings.SelectedInstanceProfile);
                if (profile != null)
                {
                    var enabledSet = new HashSet<string>(
                        GetVersionEnabledMods(profile, _gameVersion),
                        StringComparer.OrdinalIgnoreCase);

                    _applyingInstance = true;
                    _isUpdatingMods = true;
                    try
                    {
                        foreach (var mod in AllMods)
                        {
                            if (mod.IsMandatory || mod.IsFromCache) continue;
                            var shouldBeEnabled = enabledSet.Contains(mod.DisplayName);
                            if (mod.IsEnabled != shouldBeEnabled)
                                mod.IsEnabled = shouldBeEnabled;
                        }
                    }
                    finally
                    {
                        _isUpdatingMods = false;
                        _applyingInstance = false;
                    }
                }
            }
            finally
            {
                _modLoadLock.Release();
            }
        }

        private List<ModItem> LoadModItems()
        {
            var result = new List<ModItem>();

            if (!Directory.Exists(_modsFolder)) return result;

            var files = new List<(string Path, bool Enabled)>();
            foreach (var path in Directory.GetFiles(_modsFolder, "*.jar"))
                files.Add((path, true));
            foreach (var path in Directory.GetFiles(_modsFolder, "*.jar.disabled"))
                files.Add((path, false));

            if (files.Count == 0) return result;

            var items = new ModItem?[files.Count];

            Parallel.For(
                0,
                files.Count,
                new ParallelOptions { MaxDegreeOfParallelism = 4 },
                i =>
                {
                    try
                    {
                        items[i] = CreateModItemFromFile(files[i].Path, files[i].Enabled);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[LoadMods] {ex.Message}");
                    }
                });

            foreach (var item in items)
            {
                if (item != null) result.Add(item);
            }

            return result;
        }

        private ModItem? CreateModItemFromFile(string path, bool enabled)
        {
            var fileName = Path.GetFileName(path);
            var actualBase = enabled
                ? fileName
                : fileName.Substring(0, fileName.Length - ".disabled".Length);

            var fullPath = Path.Combine(_modsFolder, actualBase);

            var modItem = new ModItem
            {
                DisplayName = actualBase,
                BaseName = actualBase,
                ModsFolder = _modsFolder,
                IsEnabled = enabled
            };

            var isMandatory =
                actualBase.StartsWith("fabric-api-", StringComparison.OrdinalIgnoreCase) ||
                actualBase.StartsWith("satin-", StringComparison.OrdinalIgnoreCase);

            if (isMandatory)
            {
                modItem.IsMandatory = true;
                modItem.IsLocked = true;

                if (!enabled)
                {
                    try
                    {
                        var disabledPath = fullPath + ".disabled";
                        if (File.Exists(disabledPath))
                        {
                            File.Move(disabledPath, fullPath, overwrite: true);
                            modItem.IsEnabled = true;
                        }
                    }
                    catch { }
                }
            }

            var targetPath = File.Exists(fullPath) ? fullPath : path;
            var fi = new FileInfo(targetPath);

            FabricModInfo? info;
            if (!_metadataCache.TryGet(actualBase, fi, out var cachedInfo))
            {
                info = FabricMetadataReader.Read(targetPath);
                if (info != null) _metadataCache.Set(actualBase, fi, info);
            }
            else
            {
                info = cachedInfo;
            }

            if (info != null)
            {
                modItem.ModId = info.Id;
                modItem.Version = info.Version;
                modItem.Author = info.Author;
                modItem.Description = info.Description;

                foreach (var dep in info.Depends)
                    modItem.Dependencies.Add(dep);

                foreach (var prov in info.Provides)
                    modItem.Provides.Add(prov);

                if (!modItem.IsMandatory && IsMandatoryMod(info.Id))
                {
                    modItem.IsMandatory = true;
                    modItem.IsLocked = true;

                    if (!enabled)
                    {
                        try
                        {
                            var disabledPath = fullPath + ".disabled";
                            if (File.Exists(disabledPath))
                            {
                                File.Move(disabledPath, fullPath, overwrite: true);
                                modItem.IsEnabled = true;
                            }
                        }
                        catch { }
                    }
                }
            }

            return modItem;
        }

        private static bool IsMandatoryMod(string modId)
        {
            var normalized = ModDependencyResolver.Normalize(modId);
            return normalized == "fabric-api" || normalized == "satin";
        }

        private void BuildDependencyGraph()
        {
            var resolver = new ModDependencyResolver(AllMods);
            resolver.BuildGraph();

            UpdateDependencyStatus(resolver);
            UpdateLocks();
        }

        private void UpdateDependencyStatus(ModDependencyResolver resolver)
        {
            var missing = resolver.GetMissingDependencies();
            if (missing.Count == 0) return;

            Debug.WriteLine("[Dep] Hiányzó függőségek: " + string.Join(", ", missing));

            if (lblStatus != null)
            {
                var list = string.Join(", ", missing.Take(6));
                if (missing.Count > 6)
                    list += $" (+{missing.Count - 6})";

                lblStatus.Text = $"Hiányzó függőség: {list}";
            }
        }

        private void UpdateLocks()
        {
            if (_marcsiMode)
            {
                foreach (var mod in AllMods)
                {
                    mod.IsLocked = false;
                    mod.LockReason = null;
                }
                return;
            }

            var byName = new Dictionary<string, ModItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var mod in AllMods)
            {
                if (!string.IsNullOrEmpty(mod.DisplayName))
                    byName[mod.DisplayName] = mod;
            }

            foreach (var mod in AllMods)
            {
                if (mod.IsFromCache)
                {
                    mod.IsLocked = true;
                    mod.LockReason = "Cache mod — automatikusan töltődik, nem kapcsolható ki.";
                    continue;
                }

                if (mod.IsMandatory)
                {
                    mod.IsLocked = true;
                    mod.LockReason = "Kötelező mod — a játék működéséhez szükséges, nem kapcsolható ki.";
                    continue;
                }

                var enabledDependents = new List<string>();
                foreach (var dependentName in mod.Dependents)
                {
                    if (byName.TryGetValue(dependentName, out var dependent) && dependent.IsEnabled)
                        enabledDependents.Add(dependent.DisplayName);
                }

                if (enabledDependents.Count > 0)
                {
                    mod.IsLocked = true;
                    mod.LockReason = $"Ezek a modok igénylik, ezért nem kapcsolható ki: {string.Join(", ", enabledDependents)}";
                }
                else
                {
                    mod.IsLocked = false;
                    mod.LockReason = null;
                }
            }
        }

        private void RefreshModCategories()
        {
            if (_refreshCategoriesQueued) return;

            _refreshCategoriesQueued = true;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _refreshCategoriesQueued = false;
                DoRefreshModCategories();
            }), System.Windows.Threading.DispatcherPriority.Background);
        }

        private void DoRefreshModCategories()
        {
            var filtered = AllMods
                .Where(m => string.IsNullOrWhiteSpace(_searchText) ||
                            m.DisplayName.Contains(_searchText, StringComparison.OrdinalIgnoreCase))
                .OrderBy(m => m.DisplayName)
                .ToList();

            var mandatory = filtered.Where(m => m.IsLocked || m.IsFromCache).ToList();
            var enabled = filtered.Where(m => !m.IsLocked && !m.IsFromCache && m.IsEnabled).ToList();
            var disabled = filtered.Where(m => !m.IsLocked && !m.IsFromCache && !m.IsEnabled).ToList();

            SyncCollection(MandatoryMods, mandatory);
            SyncCollection(EnabledMods, enabled);
            SyncCollection(DisabledMods, disabled);
        }

        private static void SyncCollection(ObservableCollection<ModItem> target, List<ModItem> desired)
        {
            if (target.Count == 0)
            {
                if (target is ObservableRangeCollection<ModItem> range)
                    range.AddRange(desired);
                else
                    foreach (var item in desired) target.Add(item);
                return;
            }

            var desiredSet = new HashSet<ModItem>(desired);
            for (var i = target.Count - 1; i >= 0; i--)
            {
                if (!desiredSet.Contains(target[i]))
                    target.RemoveAt(i);
            }

            for (var i = 0; i < desired.Count; i++)
            {
                if (i < target.Count && ReferenceEquals(target[i], desired[i]))
                    continue;

                var existing = target.IndexOf(desired[i]);
                if (existing >= 0)
                    target.Move(existing, i);
                else
                    target.Insert(i, desired[i]);
            }
        }

        private void OnModPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(ModItem.IsEnabled)) return;
            if (_isUpdatingMods) return;

            _isUpdatingMods = true;
            try
            {
                if (sender is ModItem { IsEnabled: true } mod)
                {
                    var resolver = new ModDependencyResolver(AllMods);
                    resolver.EnableRequiredDependencies(mod, new HashSet<ModItem>());
                    QueueDependencyProcessing();
                }

                UpdateLocks();
                SyncCurrentInstanceFromMods();
                RefreshModCategories();
            }
            finally
            {
                _isUpdatingMods = false;
            }
        }

        private void ModItemToggle_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not CheckBox cb) return;
            if (cb.DataContext is not ModItem mod) return;
            e.Handled = true;

            if (mod.IsFromCache && !_marcsiMode && mod.IsEnabled)
            {
                if (lblStatus != null)
                    lblStatus.Text = mod.LockReason ?? "Ez a mod nem kapcsolható ki.";
                cb.IsChecked = mod.IsEnabled;
                return;
            }

            if (mod.IsLocked && !_marcsiMode)
            {
                if (lblStatus != null)
                    lblStatus.Text = mod.LockReason ?? "Ez a mod nem kapcsolható ki.";
                cb.IsChecked = mod.IsEnabled;
                return;
            }

            if (!mod.TryToggleEnabled(out var error))
            {
                cb.IsChecked = mod.IsEnabled;

                if (!string.IsNullOrEmpty(error))
                {
                    MessageBox.Show(error, "Mod állapotváltás sikertelen",
                        MessageBoxButton.OK, MessageBoxImage.Warning);

                    if (lblStatus != null)
                        lblStatus.Text = "A mod állapotát nem sikerült megváltoztatni.";
                }
            }
        }

        private string GetDepAliasCachePath() =>
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                ".mvplauncher",
                "dep-aliases.json");

        private void LoadDepAliasCache()
        {
            try
            {
                var path = GetDepAliasCachePath();
                if (!File.Exists(path)) return;

                var d = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
                if (d == null) return;

                foreach (var kv in d)
                {
                    if (!string.IsNullOrEmpty(kv.Key) && !string.IsNullOrEmpty(kv.Value))
                        _resolvedDepCache[kv.Key] = kv.Value;
                }
            }
            catch { }
        }

        private void SaveDepAliasCache()
        {
            try
            {
                var path = GetDepAliasCachePath();
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                File.WriteAllText(path, JsonSerializer.Serialize(
                    _resolvedDepCache,
                    new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }

        private static int LevenshteinDistance(string a, string b)
        {
            if (string.IsNullOrEmpty(a)) return b?.Length ?? 0;
            if (string.IsNullOrEmpty(b)) return a.Length;

            var d = new int[a.Length + 1, b.Length + 1];
            for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
            for (var j = 0; j <= b.Length; j++) d[0, j] = j;

            for (var i = 1; i <= a.Length; i++)
            {
                for (var j = 1; j <= b.Length; j++)
                {
                    var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    d[i, j] = Math.Min(
                        Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1),
                        d[i - 1, j - 1] + cost);
                }
            }
            return d[a.Length, b.Length];
        }

        private void QueueDependencyProcessing()
        {
            if (_isProcessingDeps)
            {
                _dependencyProcessingQueued = true;
                return;
            }

            _ = RunDependencyProcessingAsync();
        }

        private async Task RunDependencyProcessingAsync()
        {
            if (_isProcessingDeps)
            {
                _dependencyProcessingQueued = true;
                return;
            }

            _isProcessingDeps = true;
            try
            {
                do
                {
                    _dependencyProcessingQueued = false;
                    await ProcessDependenciesAsync();
                }
                while (_dependencyProcessingQueued);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Dep] Feldolgozási hiba: {ex.Message}");
            }
            finally
            {
                _isProcessingDeps = false;
            }
        }

        private async Task ProcessDependenciesAsync()
        {
            const int maxIterations = 6;

            var processingGameVersion = _gameVersion;
            var downloadedCount = 0;
            var unresolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var attempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (var iteration = 0; iteration < maxIterations; iteration++)
            {
                // The user switched versions while dependencies were being
                // processed. The new instance gets its own processing run.
                if (!string.Equals(processingGameVersion, _gameVersion, StringComparison.OrdinalIgnoreCase))
                    return;

                var resolver = new ModDependencyResolver(AllMods);
                var missing = resolver.GetMissingDependencies();

                if (missing.Count == 0)
                {
                    unresolved.Clear();
                    break;
                }

                var retryable = missing
                    .Where(id => !attempted.Contains(id) && ShouldRetryDependency(id))
                    .ToList();

                if (retryable.Count == 0)
                {
                    unresolved.UnionWith(missing);
                    break;
                }

                if (lblStatus != null)
                    lblStatus.Text = $"{retryable.Count} hiányzó függőség letöltése...";

                var downloadedFiles = new List<string>();

                foreach (var dependencyId in retryable)
                {
                    if (!string.Equals(processingGameVersion, _gameVersion, StringComparison.OrdinalIgnoreCase))
                        return;

                    attempted.Add(dependencyId);
                    var file = await DownloadDependencyAsync(dependencyId);
                    if (!string.IsNullOrEmpty(file))
                    {
                        downloadedFiles.Add(file!);
                        _failedDependencyAttempts.Remove(dependencyId);
                        downloadedCount++;
                    }
                    else
                    {
                        unresolved.Add(dependencyId);
                        _failedDependencyAttempts[dependencyId] = DateTime.UtcNow;
                    }
                }

                if (!string.Equals(processingGameVersion, _gameVersion, StringComparison.OrdinalIgnoreCase))
                    return;

                var uniqueFiles = downloadedFiles
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (uniqueFiles.Count == 0) break;

                AddModsToCurrentInstance(uniqueFiles);
                await ReloadModsForDependencyAsync();

                if (lblStatus != null)
                    lblStatus.Text = $"{uniqueFiles.Count} függőség letöltve.";
            }

            var finalResolver = new ModDependencyResolver(AllMods);
            unresolved.UnionWith(finalResolver.GetMissingDependencies());

            if (unresolved.Count > 0)
            {
                var list = FormatDependencyList(unresolved);
                Debug.WriteLine($"[Dep] Nem sikerült letölteni: {list}");

                if (lblStatus != null)
                {
                    lblStatus.Text = unresolved.Count == 1
                        ? $"Figyelem: hiányzó függőség ({list}) – telepítsd manuálisan."
                        : $"Figyelem: {unresolved.Count} hiányzó függőség ({list}) – telepítsd manuálisan.";
                }
            }
            else if (downloadedCount > 0 && lblStatus != null)
            {
                lblStatus.Text = $"{downloadedCount} függőség telepítve.";
            }
        }

        private bool ShouldRetryDependency(string dependencyId)
        {
            if (!_failedDependencyAttempts.TryGetValue(dependencyId, out var lastAttempt))
                return true;

            return DateTime.UtcNow - lastAttempt >= FailedDependencyRetryDelay;
        }

        private static string FormatDependencyList(IEnumerable<string> dependencyIds)
        {
            var list = dependencyIds
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var text = string.Join(", ", list.Take(8));
            return list.Count > 8 ? $"{text} (+{list.Count - 8})" : text;
        }

        private async Task<ModrinthProject?> ResolveProjectAsync(string dependencyId, string gameVersion)
        {
            if (string.IsNullOrWhiteSpace(dependencyId)) return null;
            if (_projectResolutionCache.TryGetValue(dependencyId, out var cachedProject))
                return cachedProject;

            var candidates = new List<string>();

            if (_resolvedDepCache.TryGetValue(dependencyId, out var cachedSlug) &&
                !string.IsNullOrWhiteSpace(cachedSlug))
            {
                candidates.Add(cachedSlug);
            }

            candidates.AddRange(ModDependencyResolver.GetProjectCandidates(dependencyId));

            foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var project = await _modrinth.GetProjectAsync(candidate);
                if (project == null) continue;

                if (!string.IsNullOrWhiteSpace(project.ProjectType) &&
                    !project.ProjectType.Equals("mod", StringComparison.OrdinalIgnoreCase))
                    continue;

                return RememberResolvedProject(dependencyId, project);
            }

            if (lblStatus != null)
                lblStatus.Text = $"Függőség keresése: {dependencyId}...";

            var hits = await _modrinth.SearchAsync(
                dependencyId, gameVersion, SupportedLoader, 10);

            var match = hits.FirstOrDefault(hit =>
                ModDependencyResolver.MatchesDependencyName(dependencyId, hit.Slug, hit.Title));

            if (match == null)
            {
                var normalizedId = ModDependencyResolver.Normalize(dependencyId);
                var bestDistance = int.MaxValue;

                foreach (var hit in hits)
                {
                    if (string.IsNullOrWhiteSpace(hit.Slug)) continue;
                    if (string.IsNullOrWhiteSpace(hit.ProjectId)) continue;

                    var normalizedSlug = ModDependencyResolver.Normalize(hit.Slug);
                    if (normalizedSlug.Length < 4) continue;

                    var distance = LevenshteinDistance(normalizedId, normalizedSlug);
                    if (distance >= bestDistance) continue;

                    bestDistance = distance;
                    match = hit;
                }

                if (match != null && bestDistance > MaxLevenshteinDistance)
                    match = null;

                if (match != null)
                {
                    Debug.WriteLine(
                        $"[Dep] Fuzzy match: '{dependencyId}' → '{match.Slug}' (dist={bestDistance})");
                }
            }

            if (match == null)
            {
                Debug.WriteLine($"[Dep] Nem található Modrinth projekt: {dependencyId}");
                return null;
            }

            if (!string.IsNullOrWhiteSpace(match.ProjectId))
            {
                var project = await _modrinth.GetProjectAsync(match.ProjectId);
                if (project != null)
                    return RememberResolvedProject(dependencyId, project);
            }

            if (!string.IsNullOrWhiteSpace(match.Slug))
            {
                var project = await _modrinth.GetProjectAsync(match.Slug);
                if (project != null)
                    return RememberResolvedProject(dependencyId, project);
            }

            return null;
        }

        private ModrinthProject RememberResolvedProject(string dependencyId, ModrinthProject project)
        {
            _projectResolutionCache[dependencyId] = project;

            var slug = !string.IsNullOrWhiteSpace(project.Slug) ? project.Slug : project.Id;
            if (!string.IsNullOrWhiteSpace(slug))
            {
                _resolvedDepCache[dependencyId] = slug;
                SaveDepAliasCache();
            }

            return project;
        }

        private async Task<string?> DownloadDependencyAsync(string dependencyId)
        {
            // Capture the instance this dependency belongs to. The user can
            // switch game versions while a dependency is being resolved, and a
            // half-finished download must not leak into the new instance.
            var gameVersion = _gameVersion;
            var modsFolder = _modsFolder;

            try
            {
                if (lblStatus != null)
                    lblStatus.Text = $"Függőség keresése: {dependencyId}...";

                var project = await ResolveProjectAsync(dependencyId, gameVersion);
                if (project == null) return null;

                if (lblStatus != null)
                    lblStatus.Text = $"Függőség verziójának keresése: {project.Title}...";

                var projectKey = !string.IsNullOrWhiteSpace(project.Id) ? project.Id : project.Slug;

                var versions = await _modrinth.GetVersionsAsync(
                    projectKey, gameVersion, SupportedLoader);

                if (versions.Count == 0 &&
                    !string.IsNullOrWhiteSpace(project.Slug) &&
                    !string.Equals(project.Slug, project.Id, StringComparison.OrdinalIgnoreCase))
                {
                    versions = await _modrinth.GetVersionsAsync(
                        project.Slug, gameVersion, SupportedLoader);
                }

                if (versions.Count == 0)
                {
                    Debug.WriteLine($"[Dep] Nincs {gameVersion} {SupportedLoader} verzió: {dependencyId}");
                    return null;
                }

                var best = versions
                    .Where(v => v.Files.Count > 0)
                    .OrderByDescending(v => v.DatePublished)
                    .FirstOrDefault();

                if (best == null) return null;

                if (lblStatus != null)
                    lblStatus.Text = $"Függőség letöltése: {project.Title} ({best.VersionNumber})...";

                var progress = new Progress<string>(message =>
                {
                    if (lblStatus != null) lblStatus.Text = message;
                });

                var path = await _modrinth.DownloadModAsync(best, modsFolder, progress);
                if (path == null) return null;

                var disabledPath = path + ".disabled";
                if (File.Exists(disabledPath))
                {
                    try { File.Delete(disabledPath); } catch { }
                }

                return Path.GetFileName(path);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Dep] Hiba ({dependencyId}): {ex.Message}");
                return null;
            }
        }

        private void LoadProfiles()
        {
            _isLoadingProfiles = true;

            if (_loginHandler != null)
            {
                try
                {
                    var accounts = _loginHandler.AccountManager.GetAccounts();
                    foreach (var account in accounts)
                    {
                        var identifier = account.Identifier;
                        if (string.IsNullOrEmpty(identifier) ||
                            _settings.Profiles.Any(p => p.Uuid == identifier))
                            continue;

                        var displayName = "";

                        try
                        {
                            var profileProp = account.GetType().GetProperty("Profile");
                            var profile = profileProp?.GetValue(account);
                            if (profile != null)
                            {
                                displayName = GetStringProperty(profile, "Gamertag");
                                if (string.IsNullOrEmpty(displayName))
                                    displayName = GetStringProperty(profile, "Name");
                            }
                        }
                        catch { }

                        if (string.IsNullOrEmpty(displayName))
                            displayName = GetStringProperty(account, "Gamertag");

                        if (string.IsNullOrEmpty(displayName))
                            displayName = GetStringProperty(account, "Name");

                        if (string.IsNullOrEmpty(displayName))
                        {
                            displayName = identifier.Length >= 8
                                ? $"MS_{identifier.Substring(0, 8)}"
                                : $"MS_{identifier}";
                        }

                        _settings.Profiles.Add(new Profile
                        {
                            Name = displayName,
                            Type = "Microsoft",
                            Uuid = identifier
                        });
                    }
                    ScheduleSave();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[Microsoft] LoadProfiles hiba: {ex.Message}");
                }
            }

            PopulateProfileCombo();
            UpdateMultiLaunchAccounts();
        }

        private void PopulateProfileCombo()
        {
            _isLoadingProfiles = true;
            try
            {
                cmbProfiles.Items.Clear();
                var sortedNames = _settings.Profiles
                    .Select(p => p.Name)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                foreach (var name in sortedNames)
                    cmbProfiles.Items.Add(name);

                if (!string.IsNullOrEmpty(_settings.SelectedProfile) &&
                    cmbProfiles.Items.Contains(_settings.SelectedProfile))
                {
                    cmbProfiles.SelectedItem = _settings.SelectedProfile;
                }
                else if (cmbProfiles.Items.Count > 0)
                {
                    cmbProfiles.SelectedIndex = 0;
                }
            }
            finally
            {
                _isLoadingProfiles = false;
            }
        }

        private void CmbProfiles_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isLoadingProfiles) return;
            if (cmbProfiles.SelectedItem is string name)
            {
                _settings.SelectedProfile = name;
                ScheduleSave();
            }
        }

        private void BtnAddProfile_Click(object sender, RoutedEventArgs e)
        {
            txtNewProfile.Text = "";
            lblNewProfileError.Text = "";
            ProfileOverlay.Visibility = Visibility.Visible;
            txtNewProfile.Focus();
        }

        private void BtnCancelProfile_Click(object sender, RoutedEventArgs e)
        {
            ProfileOverlay.Visibility = Visibility.Collapsed;
        }

        private void BtnConfirmProfile_Click(object sender, RoutedEventArgs e)
        {
            AddProfileFromInput();
        }

        private void TxtNewProfile_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
                AddProfileFromInput();
            else if (e.Key == Key.Escape)
                ProfileOverlay.Visibility = Visibility.Collapsed;
        }

        private void AddProfileFromInput()
        {
            var name = txtNewProfile.Text.Trim();

            if (string.IsNullOrEmpty(name))
            {
                if (lblNewProfileError != null) lblNewProfileError.Text = "Adj meg egy nevet!";
                return;
            }

            if (name.Length > 16)
            {
                if (lblNewProfileError != null) lblNewProfileError.Text = "A név maximum 16 karakter lehet!";
                return;
            }

            if (_settings.Profiles.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                if (lblNewProfileError != null) lblNewProfileError.Text = "Ez a név már létezik!";
                return;
            }

            _settings.Profiles.Add(new Profile { Name = name, Type = "Offline" });
            _settings.SelectedProfile = name;
            ScheduleSave();

            LoadProfiles();
            ProfileOverlay.Visibility = Visibility.Collapsed;
        }

        private void BtnDeleteProfile_Click(object sender, RoutedEventArgs e)
        {
            var selectedName = _settings.SelectedProfile;

            if (string.IsNullOrEmpty(selectedName))
            {
                MessageBox.Show("Nincs kiválasztott profil.",
                    "Törlés", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var profile = _settings.Profiles.FirstOrDefault(p => p.Name == selectedName);
            if (profile == null)
            {
                MessageBox.Show("A kiválasztott profil nem található.",
                    "Törlés", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (_settings.Profiles.Count <= 1)
            {
                MessageBox.Show("Legalább egy profilnak mindig léteznie kell.",
                    "Törlés", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var result = MessageBox.Show(
                $"Biztosan törlöd a(z) \"{selectedName}\" profilt?",
                "Profil törlése",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result != MessageBoxResult.Yes) return;

            if (profile.Type == "Microsoft" && !string.IsNullOrEmpty(profile.Uuid) && _loginHandler != null)
            {
                try
                {
                    var accounts = _loginHandler.AccountManager.GetAccounts();
                    var toRemove = accounts.FirstOrDefault(a => a.Identifier == profile.Uuid);
                    if (toRemove != null && !TryRemoveAccount(_loginHandler.AccountManager, toRemove))
                    {
                        MessageBox.Show(
                            "A Microsoft fiókot nem sikerült eltávolítani a bejelentkezett fiókok közül.\n" +
                            "A profil törlése megszakítva, különben a következő indításnál újra megjelenne.",
                            "Törlés sikertelen", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[Microsoft] Törlés hiba: {ex.Message}");
                    MessageBox.Show(
                        $"Nem sikerült eltávolítani a Microsoft fiókot:\n{ex.Message}",
                        "Hiba", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }
            }

            _settings.Profiles.Remove(profile);

            var nextProfile = _settings.Profiles.FirstOrDefault();
            _settings.SelectedProfile = nextProfile?.Name ?? "";
            ScheduleSave();

            LoadProfiles();

            if (lblStatus != null) lblStatus.Text = $"Profil törölve: {selectedName}";
        }

        private async void BtnAddMicrosoft_Click(object sender, RoutedEventArgs e)
        {
            if (_loginHandler == null)
            {
                MessageBox.Show(
                    "A Microsoft bejelentkezés nem elérhető.\n\nTelepítsd a WebView2 Runtime-ot, majd próbáld újra.",
                    "Hiba", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            try
            {
                btnAddMicrosoft.IsEnabled = false;
                if (lblStatus != null) lblStatus.Text = "Microsoft bejelentkezés...";

                var session = await _loginHandler.Authenticate();

                if (session == null)
                {
                    MessageBox.Show("A bejelentkezés nem sikerült (üres session).",
                        "Hiba", MessageBoxButton.OK, MessageBoxImage.Warning);
                    if (lblStatus != null) lblStatus.Text = "Bejelentkezés sikertelen.";
                    return;
                }

                try { _loginHandler.AccountManager.SaveAccounts(); } catch { }

                var sessionName = GetStringProperty(session, "Username");
                if (string.IsNullOrEmpty(sessionName))
                    sessionName = GetStringProperty(session, "PlayerName");
                if (string.IsNullOrEmpty(sessionName))
                    sessionName = GetStringProperty(session, "Name");
                if (string.IsNullOrEmpty(sessionName))
                    sessionName = "Microsoft";

                var identifier = session.UUID ?? string.Empty;
                if (!string.IsNullOrEmpty(identifier) && !_settings.Profiles.Any(p => p.Uuid == identifier))
                {
                    _settings.Profiles.Add(new Profile
                    {
                        Name = sessionName,
                        Type = "Microsoft",
                        Uuid = identifier
                    });
                }

                _settings.SelectedProfile = sessionName;
                ScheduleSave();

                LoadProfiles();

                if (lblStatus != null) lblStatus.Text = $"Bejelentkezve: {sessionName}";
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Hiba a Microsoft bejelentkezés közben:\n{ex.Message}",
                    "Hiba", MessageBoxButton.OK, MessageBoxImage.Error);
                if (lblStatus != null) lblStatus.Text = "Bejelentkezés sikertelen.";
            }
            finally
            {
                btnAddMicrosoft.IsEnabled = true;
            }
        }

        private void LoadSettingsIntoUI()
        {
            _isLoadingSettings = true;
            try
            {
                var ram = _settings.RamMb;
                if (ram < sldRam.Minimum) ram = (int)sldRam.Minimum;
                if (ram > sldRam.Maximum) ram = (int)sldRam.Maximum;
                sldRam.Value = ram;
                if (lblRamValue != null) lblRamValue.Text = $"{ram} MB";

                switch (_settings.Theme)
                {
                    case "Dark": if (rbThemeDark != null) rbThemeDark.IsChecked = true; break;
                    case "Light": if (rbThemeLight != null) rbThemeLight.IsChecked = true; break;
                    default: if (rbThemeSystem != null) rbThemeSystem.IsChecked = true; break;
                }

                UpdateThemeDisplay();

                switch (_settings.LauncherBehavior)
                {
                    case "Close": if (rbBehClose != null) rbBehClose.IsChecked = true; break;
                    case "Nothing": if (rbBehNothing != null) rbBehNothing.IsChecked = true; break;
                    default: if (rbBehHide != null) rbBehHide.IsChecked = true; break;
                }

                SelectJavaPreset(_settings.JavaPreset);
                if (txtJavaArgs != null) txtJavaArgs.Text = _settings.JavaArgs ?? "";

                var delay = Math.Clamp(_settings.MultiLaunchDelaySeconds, 0, 60);
                if (txtMultiDelay != null)
                    txtMultiDelay.Text = delay.ToString("0.#", CultureInfo.CurrentCulture);

                var autoJoin = _settings.AutoJoinServerEnabled;
                if (chkAutoJoinServer != null)
                    chkAutoJoinServer.IsChecked = autoJoin;
                if (txtAutoJoinServer != null)
                {
                    txtAutoJoinServer.Text = _settings.AutoJoinServerAddress ?? "";
                    txtAutoJoinServer.IsEnabled = autoJoin;
                }
            }
            finally
            {
                _isLoadingSettings = false;
            }
        }

        private void SelectJavaPreset(string preset)
        {
            for (var i = 0; i < cmbJavaPreset.Items.Count; i++)
            {
                if (cmbJavaPreset.Items[i] is ComboBoxItem item &&
                    item.Tag is string tag && tag == preset)
                {
                    cmbJavaPreset.SelectedIndex = i;
                    return;
                }
            }

            if (cmbJavaPreset.Items.Count > 0)
                cmbJavaPreset.SelectedIndex = 0;
        }

        private void UpdateThemeDisplay()
        {
            if (lblThemeDisplay == null) return;
            lblThemeDisplay.Text = _settings.Theme switch
            {
                "Dark" => "Sötét",
                "Light" => "Világos",
                _ => "Rendszer"
            };
        }

        private void SaveCurrentSettings()
        {
            _settings.RamMb = (int)sldRam.Value;
            _settings.SelectedGameVersion = _gameVersion;
            _settings.Save();
        }

        private void SldRam_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (lblRamValue != null)
                lblRamValue.Text = $"{(int)e.NewValue} MB";

            if (!IsLoaded || _isLoadingSettings) return;

            _settings.RamMb = (int)e.NewValue;
            ScheduleSave();
        }

        private void Theme_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded || _isLoadingSettings) return;
            if (sender is RadioButton rb && rb.Tag is string theme)
            {
                _settings.Theme = theme;
                ScheduleSave();
                ThemeManager.ApplyTheme(theme);
                UpdateThemeDisplay();
            }
        }

        private void Language_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded || _isLoadingSettings) return;
            if (sender is RadioButton rb && rb.Tag is string lang)
            {
                _settings.Language = lang;
                ScheduleSave();
            }
        }

        private void Behavior_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded || _isLoadingSettings) return;
            if (sender is RadioButton rb && rb.Tag is string behavior)
            {
                _settings.LauncherBehavior = behavior;
                ScheduleSave();
            }
        }

        private void CmbJavaPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded || _isLoadingSettings) return;
            if (cmbJavaPreset.SelectedItem is ComboBoxItem item && item.Tag is string preset)
            {
                _settings.JavaPreset = preset;
                ScheduleSave();
            }
        }

        private void TxtJavaArgs_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!IsLoaded || _isLoadingSettings) return;
            _settings.JavaArgs = txtJavaArgs.Text;
            ScheduleSave();
        }

        private async Task InitializeDiscordSyncAsync()
        {
            if (_discordAuth == null || string.IsNullOrWhiteSpace(_discordAuth.Token))
            {
                SetDiscordStatus("Nincs összekapcsolva. Párosítsd a launchert a Discord boton keresztül.");
                UpdateDiscordUi();
                return;
            }

            SetDiscordStatus("Beállítások betöltése a felhőből...");
            await LoadDiscordSettingsAsync();
        }

        private async Task<bool> LoadDiscordSettingsAsync()
        {
            var auth = _discordAuth;
            if (auth == null || string.IsNullOrWhiteSpace(auth.Token)) return false;

            SetDiscordBusy(true);
            var success = false;
            try
            {
                var remote = await _discordSync.GetSettingsAsync(auth.Token);
                if (_discordAuth == null) return false;

                if (remote != null)
                {
                    await ApplyRemoteSettingsAsync(remote);
                    success = true;
                    SetDiscordStatus("Beállítások betöltve a felhőből.", "ClrSuccess");
                }
                else
                {
                    // No cloud settings yet: keep the local ones and seed the
                    // backend with them.
                    _discordSyncReady = true;
                    success = await PushDiscordSettingsAsync();
                }
            }
            catch (DiscordApiException ex) when (ex.IsUnauthorized)
            {
                ClearDiscordSession("A munkamenet lejárt. Párosítsd újra a launchert.");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DiscordSync] Betöltési hiba: {ex.Message}");
                SetDiscordStatus($"Nem sikerült betölteni a beállításokat: {ex.Message}", "ClrDanger");
            }
            finally
            {
                SetDiscordBusy(false);
                if (_discordAuth != null)
                    _discordSyncReady = true;
                UpdateDiscordUi();
            }

            return success;
        }

        private async Task ApplyRemoteSettingsAsync(AppSettings remote)
        {
            _isApplyingRemoteSettings = true;
            try
            {
                _settings.CopyFrom(remote);
                _settings.Save();

                LoadSettingsIntoUI();
                ThemeManager.ApplyTheme(_settings.Theme);
                UpdateThemeDisplay();
                LoadProfiles();
                RestoreMultiLaunchFromSettings();

                // Apply the remote instance profile before a possible version
                // switch, so the outgoing version's mod list is not overwritten
                // with the local one.
                EnsureDefaultInstances();

                var targetVersion = GameInstance.Normalize(_settings.SelectedGameVersion);
                if (!string.Equals(targetVersion, _gameVersion, StringComparison.OrdinalIgnoreCase))
                    await SwitchGameVersionAsync(targetVersion);

                UpdateGameVersionLabels();
                UpdateCurrentInstanceLabel();
            }
            finally
            {
                _isApplyingRemoteSettings = false;
            }
        }

        private void ScheduleDiscordSettingsSync()
        {
            if (_isClosed || !_discordSyncReady || _isApplyingRemoteSettings || _isLoadingSettings)
                return;

            if (_discordAuth == null || string.IsNullOrWhiteSpace(_discordAuth.Token))
                return;

            if (_discordSyncDebounceTimer == null)
            {
                _discordSyncDebounceTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(DiscordSyncConfig.SettingsDebounceMs)
                };
                _discordSyncDebounceTimer.Tick += DiscordSyncDebounceTimer_Tick;
            }

            _discordSyncDebounceTimer.Stop();
            _discordSyncDebounceTimer.Start();
        }

        private async void DiscordSyncDebounceTimer_Tick(object? sender, EventArgs e)
        {
            _discordSyncDebounceTimer?.Stop();
            await PushDiscordSettingsAsync();
        }

        /// <summary>
        /// Bezáráskor a még debounce-olás alatt álló feltöltést is elküldi,
        /// hogy a legutolsó csúszkaállítás ne vesszen el. A UI szálat nem
        /// blokkolja: dispatcher-frame-et pumpál, így a státuszfrissítések
        /// továbbra is lefutnak. Legfeljebb 3 mp-et vár.
        /// </summary>
        private void FlushPendingDiscordPush()
        {
            if (_isApplyingRemoteSettings || _isLoadingSettings || !_discordSyncReady)
                return;

            if (_discordAuth == null || string.IsNullOrWhiteSpace(_discordAuth.Token))
                return;

            var pending = _discordPushQueued ||
                          _discordPushRunning ||
                          (_discordSyncDebounceTimer?.IsEnabled ?? false);
            if (!pending) return;

            _discordSyncDebounceTimer?.Stop();

            try
            {
                var push = PushDiscordSettingsAsync();
                if (push.IsCompleted) return;

                var frame = new System.Windows.Threading.DispatcherFrame();
                var timer = new System.Windows.Threading.DispatcherTimer(
                    System.Windows.Threading.DispatcherPriority.Background)
                {
                    Interval = TimeSpan.FromSeconds(3)
                };

                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    frame.Continue = false;
                };
                timer.Start();

                _ = push.ContinueWith(
                    _ => Dispatcher.BeginInvoke(() => frame.Continue = false),
                    TaskScheduler.Default);

                System.Windows.Threading.Dispatcher.PushFrame(frame);
                timer.Stop();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DiscordSync] Bezárási feltöltési hiba: {ex.Message}");
            }
        }

        private async Task<bool> PushDiscordSettingsAsync()
        {
            if (!_discordSyncReady || _discordAuth == null ||
                string.IsNullOrWhiteSpace(_discordAuth.Token))
            {
                return false;
            }

            if (_discordPushRunning)
            {
                _discordPushQueued = true;
                return true;
            }

            _discordPushRunning = true;
            var success = false;
            try
            {
                do
                {
                    _discordPushQueued = false;
                    var auth = _discordAuth;
                    if (auth == null || string.IsNullOrWhiteSpace(auth.Token))
                        return false;

                    await _discordSync.PutSettingsAsync(auth.Token, _settings);

                    if (_discordAuth == null)
                        return false;

                    success = true;
                }
                while (_discordPushQueued);
            }
            catch (DiscordApiException ex) when (ex.IsUnauthorized)
            {
                ClearDiscordSession("A munkamenet lejárt. Párosítsd újra a launchert.");
                success = false;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DiscordSync] Feltöltési hiba: {ex.Message}");
                SetDiscordStatus($"A szinkronizálás sikertelen: {ex.Message}", "ClrDanger");
                success = false;
            }
            finally
            {
                _discordPushRunning = false;
            }

            if (success && _discordAuth != null)
                SetDiscordStatus("Beállítások szinkronizálva.", "ClrSuccess");

            return success;
        }

        private void BtnDiscordLink_Click(object sender, RoutedEventArgs e)
        {
            if (_discordAuth != null || _discordBusy) return;

            pnlDiscordCode.Visibility = Visibility.Visible;
            btnDiscordLink.Visibility = Visibility.Collapsed;
            txtDiscordCode.Text = "";
            SetDiscordStatus("Írd be a kódot, amit a bot DM-ben küldött.");
            txtDiscordCode.Focus();
        }

        private void BtnDiscordCodeCancel_Click(object sender, RoutedEventArgs e)
        {
            CloseDiscordCodePanel();
            SetDiscordStatus(_discordAuth == null
                ? "Nincs összekapcsolva. Párosítsd a launchert a Discord boton keresztül."
                : "Bejelentkezve.");
        }

        private async void BtnDiscordCodeSubmit_Click(object sender, RoutedEventArgs e)
        {
            await SubmitDiscordCodeAsync();
        }

        private async void TxtDiscordCode_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await SubmitDiscordCodeAsync();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CloseDiscordCodePanel();
                SetDiscordStatus(_discordAuth == null
                    ? "Nincs összekapcsolva. Párosítsd a launchert a Discord boton keresztül."
                    : "Bejelentkezve.");
            }
        }

        private async Task SubmitDiscordCodeAsync()
        {
            if (_discordBusy || _discordAuth != null) return;

            var code = NormalizeLinkCode(txtDiscordCode.Text);
            if (!IsValidLinkCode(code))
            {
                SetDiscordStatus("A kód formátuma: XXXX-XXXX-XXXX-XXXX.", "ClrDanger");
                txtDiscordCode.Focus();
                txtDiscordCode.SelectAll();
                return;
            }

            SetDiscordBusy(true);
            SetDiscordStatus("Párosítás folyamatban...");
            var tokenSaved = false;
            try
            {
                var result = await _discordSync.LinkAsync(code);
                _discordAuth = new DiscordAuthState
                {
                    Token = result.Token,
                    DiscordId = result.DiscordId,
                    Username = result.Username
                };

                tokenSaved = _discordTokenStore.Save(_discordAuth);

                CloseDiscordCodePanel();
                UpdateDiscordUi();

                _discordSyncReady = false;
                var loaded = await LoadDiscordSettingsAsync();

                if (loaded && _discordAuth != null)
                {
                    SetDiscordStatus(
                        tokenSaved
                            ? "Sikeres párosítás! A beállítások betöltődtek."
                            : "Sikeres párosítás, de a token mentése nem sikerült. Újraindítás után újra kell párosítani.",
                        tokenSaved ? "ClrSuccess" : "ClrWarning");
                }
            }
            catch (DiscordApiException ex)
            {
                SetDiscordStatus(ex.Message, "ClrDanger");
                txtDiscordCode.Focus();
                txtDiscordCode.SelectAll();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DiscordSync] Párosítási hiba: {ex.Message}");
                SetDiscordStatus($"A párosítás nem sikerült: {ex.Message}", "ClrDanger");
            }
            finally
            {
                SetDiscordBusy(false);
                UpdateDiscordUi();
            }
        }

        private async void BtnDiscordUnlink_Click(object sender, RoutedEventArgs e)
        {
            var auth = _discordAuth;
            if (auth == null || _discordBusy) return;

            SetDiscordBusy(true);
            SetDiscordStatus("Kijelentkezés...");
            try
            {
                await _discordSync.UnlinkAsync(auth.Token);
            }
            catch (DiscordApiException ex) when (ex.IsUnauthorized)
            {
                // The token is already invalid; local logout still proceeds.
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DiscordSync] Kijelentkezési hiba: {ex.Message}");
            }
            finally
            {
                _discordTokenStore.Clear();
                _discordAuth = null;
                _discordSyncReady = false;
                _discordSyncDebounceTimer?.Stop();
                SetDiscordBusy(false);
                SetDiscordStatus("Kijelentkeztél. A helyi beállítások megmaradtak.");
                UpdateDiscordUi();
            }
        }

        /// <summary>
        /// A bot a kódot XXXX-XXXX-XXXX-XXXX formában küldi. A beillesztett
        /// kódot egységesítjük: csak az alfanumerikus karakterek maradnak meg,
        /// majd 4-es csoportokba tördelve rakjuk vissza a kötőjeleket.
        /// </summary>
        private static string NormalizeLinkCode(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";

            var chars = new StringBuilder(16);
            foreach (var c in raw.Trim())
            {
                if (char.IsLetterOrDigit(c)) chars.Append(c);
            }

            if (chars.Length == 0) return "";

            var groups = new StringBuilder(19);
            for (var i = 0; i < chars.Length; i++)
            {
                if (i > 0 && i % 4 == 0) groups.Append('-');
                groups.Append(chars[i]);
            }

            return groups.ToString();
        }

        private static bool IsValidLinkCode(string code)
        {
            // XXXX-XXXX-XXXX-XXXX → 16 alfanumerikus karakter + 3 kötőjel.
            if (code.Length != 19) return false;

            for (var i = 0; i < code.Length; i++)
            {
                var c = code[i];
                if (i is 4 or 9 or 14)
                {
                    if (c != '-') return false;
                }
                else if (!char.IsLetterOrDigit(c))
                {
                    return false;
                }
            }

            return true;
        }

        private void CloseDiscordCodePanel()
        {
            if (pnlDiscordCode != null)
                pnlDiscordCode.Visibility = Visibility.Collapsed;

            if (txtDiscordCode != null)
                txtDiscordCode.Text = "";

            UpdateDiscordUi();
        }

        private void ClearDiscordSession(string status)
        {
            _discordAuth = null;
            _discordSyncReady = false;
            _discordTokenStore.Clear();
            _discordSyncDebounceTimer?.Stop();
            SetDiscordStatus(status, "ClrWarning");
            UpdateDiscordUi();
        }

        private void SetDiscordBusy(bool busy)
        {
            _discordBusy = busy;

            if (btnDiscordLink != null) btnDiscordLink.IsEnabled = !busy;
            if (btnDiscordCodeSubmit != null) btnDiscordCodeSubmit.IsEnabled = !busy;
            if (btnDiscordCodeCancel != null) btnDiscordCodeCancel.IsEnabled = !busy;
            if (btnDiscordUnlink != null) btnDiscordUnlink.IsEnabled = !busy;
            if (txtDiscordCode != null) txtDiscordCode.IsEnabled = !busy;
        }

        private void UpdateDiscordUi()
        {
            if (btnDiscordLink == null) return;

            var linked = _discordAuth != null && !string.IsNullOrWhiteSpace(_discordAuth.Token);
            var codePanelOpen = pnlDiscordCode != null &&
                                pnlDiscordCode.Visibility == Visibility.Visible;

            btnDiscordLink.Visibility = linked || codePanelOpen
                ? Visibility.Collapsed
                : Visibility.Visible;
            btnDiscordUnlink.Visibility = linked
                ? Visibility.Visible
                : Visibility.Collapsed;

            if (linked)
            {
                if (pnlDiscordCode != null)
                    pnlDiscordCode.Visibility = Visibility.Collapsed;

                if (txtDiscordCode != null)
                    txtDiscordCode.Text = "";

                if (lblDiscordSyncUser != null)
                {
                    lblDiscordSyncUser.Text = string.IsNullOrWhiteSpace(_discordAuth!.Username)
                        ? "Discord fiók összekapcsolva"
                        : $"Bejelentkezve: {_discordAuth.Username}";
                    lblDiscordSyncUser.Visibility = Visibility.Visible;
                }
            }
            else
            {
                if (lblDiscordSyncUser != null)
                {
                    lblDiscordSyncUser.Text = "";
                    lblDiscordSyncUser.Visibility = Visibility.Collapsed;
                }
            }
        }

        private void SetDiscordStatus(string text, string brushKey = "ClrTextMuted")
        {
            if (lblDiscordSyncStatus == null) return;

            // A szinkronizáció bezáráskor háttérszálról is frissítheti a
            // státuszt, ezért ilyenkor a Dispatcherre marshalolunk.
            if (!Dispatcher.CheckAccess())
            {
                try
                {
                    Dispatcher.Invoke(() => SetDiscordStatus(text, brushKey));
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[DiscordSync] Státuszfrissítés kihagyva: {ex.Message}");
                }
                return;
            }

            lblDiscordSyncStatus.Text = text;
            lblDiscordSyncStatus.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        }

        // -----------------------------------------------------------------------
        // Indítási Discord-kapu: ha nincs párosítva, az overlay eltakarja a
        // launchert, és nem lehet bezárni. Csak sikeres párosítás után tűnik el.
        // Ha a bot nem elérhető, ezt figyelmeztetés jelzi, de a kapu marad.
        // -----------------------------------------------------------------------
        private async Task ShowDiscordGateAsync()
        {
            if (DiscordGateOverlay == null) return;

            // Ha már párosítva van, nincs mit kérni.
            if (_discordAuth != null && !string.IsNullOrWhiteSpace(_discordAuth.Token))
            {
                DiscordGateOverlay.Visibility = Visibility.Collapsed;
                TestMode.Report("GATE=hidden reason=already-linked");
                return;
            }

            SetGateStatus("", "ClrTextMuted");
            if (txtGateDiscordCode != null) txtGateDiscordCode.Text = "";

            DiscordGateOverlay.Visibility = Visibility.Visible;
            if (txtGateDiscordCode != null) txtGateDiscordCode.Focus();

            TestMode.Report("GATE=visible reason=not-linked");

            // Ha a bot nem fut, ne ígérjünk működő párosítást: jelezzük előre.
            var reachable = await _discordSync.IsServerReachableAsync();
            TestMode.Report($"GATE_SERVER={(reachable ? "reachable" : "unreachable")}");
            if (!reachable && DiscordGateOverlay.Visibility == Visibility.Visible)
            {
                SetGateStatus(
                    "A szinkron szerver jelenleg nem érhető el. Indítsd el a botot, majd próbáld újra.",
                    "ClrWarning");
            }

            SaveUiSnapshot("gate");
        }

        /// <summary>
        /// Teszt-módban a WPF saját renderelésével PNG-t ment az ablakról.
        /// Ez akkor is pontos, ha az ablak a képernyőn kívül van.
        /// </summary>
        private void SaveUiSnapshot(string tag)
        {
            if (!TestMode.Enabled) return;

            try
            {
                var dir = TestMode.DataDir!;
                var path = System.IO.Path.Combine(dir, $"snapshot-{tag}.png");

                UpdateLayout();

                var dpi = VisualTreeHelper.GetDpi(this);
                var w = (int)Math.Round(ActualWidth * dpi.DpiScaleX);
                var h = (int)Math.Round(ActualHeight * dpi.DpiScaleY);
                if (w <= 0 || h <= 0) return;

                var bmp = new RenderTargetBitmap(w, h, dpi.PixelsPerInchX, dpi.PixelsPerInchY,
                    PixelFormats.Pbgra32);
                bmp.Render(this);

                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bmp));

                using var stream = System.IO.File.Create(path);
                encoder.Save(stream);

                TestMode.Report($"SNAPSHOT={tag} {w}x{h}");
            }
            catch (Exception ex)
            {
                TestMode.Report($"SNAPSHOT_ERROR={tag} {ex.GetType().Name}");
            }
        }

        private void HideDiscordGate()
        {
            if (DiscordGateOverlay != null)
                DiscordGateOverlay.Visibility = Visibility.Collapsed;

            if (txtGateDiscordCode != null)
                txtGateDiscordCode.Text = "";
        }

        private void SetGateStatus(string text, string brushKey = "ClrTextMuted")
        {
            if (lblGateDiscordStatus == null) return;

            lblGateDiscordStatus.Text = text;
            lblGateDiscordStatus.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
            lblGateDiscordStatus.Visibility = string.IsNullOrWhiteSpace(text)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        private void SetGateBusy(bool busy)
        {
            if (btnGateDiscordLink != null) btnGateDiscordLink.IsEnabled = !busy;
            if (txtGateDiscordCode != null) txtGateDiscordCode.IsEnabled = !busy;
        }

        private async void TxtGateDiscordCode_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await SubmitGateDiscordCodeAsync();
            }
        }

        private async void BtnGateDiscordLink_Click(object sender, RoutedEventArgs e)
        {
            await SubmitGateDiscordCodeAsync();
        }

        private async Task SubmitGateDiscordCodeAsync()
        {
            if (_discordBusy || _discordAuth != null) return;

            var code = NormalizeLinkCode(txtGateDiscordCode?.Text);
            if (!IsValidLinkCode(code))
            {
                SetGateStatus("A kód formátuma: XXXX-XXXX-XXXX-XXXX.", "ClrDanger");
                txtGateDiscordCode?.Focus();
                txtGateDiscordCode?.SelectAll();
                return;
            }

            SetGateBusy(true);
            SetGateStatus("Párosítás folyamatban...", "ClrTextMuted");
            try
            {
                var result = await _discordSync.LinkAsync(code);

                _discordAuth = new DiscordAuthState
                {
                    Token = result.Token,
                    DiscordId = result.DiscordId,
                    Username = result.Username
                };

                var tokenSaved = _discordTokenStore.Save(_discordAuth);

                UpdateDiscordUi();
                _discordSyncReady = false;
                var loaded = await LoadDiscordSettingsAsync();

                if (_discordAuth == null)
                {
                    // A betöltés 401 miatt törölte a sessiont.
                    SetGateStatus("A párosítás nem maradt érvényben. Próbáld újra.", "ClrDanger");
                    TestMode.Report("GATE_RESULT=failed session-cleared");
                    return;
                }

                if (!tokenSaved)
                {
                    SetGateStatus(
                        "Sikeres párosítás, de a token mentése nem sikerült. Újraindítás után újra kell párosítani.",
                        "ClrWarning");
                    return;
                }

                HideDiscordGate();
                TestMode.Report($"GATE_RESULT=paired tokenSaved={tokenSaved} settingsLoaded={loaded}");
                SetDiscordStatus(
                    loaded
                        ? "Sikeres párosítás! A beállítások betöltődtek."
                        : "Sikeres párosítás.",
                    "ClrSuccess");
            }
            catch (DiscordApiException ex)
            {
                SetGateStatus(ex.Message, "ClrDanger");
                TestMode.Report($"GATE_RESULT=failed code={ex.ErrorCode}");
                txtGateDiscordCode?.Focus();
                txtGateDiscordCode?.SelectAll();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DiscordGate] Párosítási hiba: {ex.Message}");
                SetGateStatus($"A párosítás nem sikerült: {ex.Message}", "ClrDanger");
                TestMode.Report($"GATE_RESULT=failed error={ex.GetType().Name}");
            }
            finally
            {
                SetGateBusy(false);
            }
        }

        private List<string> BuildJavaArguments()
        {
            var args = new List<string>();

            switch (_settings.JavaPreset)
            {
                case "G1GC":
                    args.AddRange(new[]
                    {
                        "-XX:+UnlockExperimentalVMOptions", "-XX:+UseG1GC",
                        "-XX:G1NewSizePercent=30", "-XX:G1MaxNewSizePercent=40",
                        "-XX:G1HeapRegionSize=8M", "-XX:G1ReservePercent=20",
                        "-XX:G1HeapWastePercent=5", "-XX:G1MixedGCCountTarget=4",
                        "-XX:InitiatingHeapOccupancyPercent=15",
                        "-XX:G1MixedGCLiveThresholdPercent=90",
                        "-XX:G1RSetUpdatingPauseTimePercent=5", "-XX:SurvivorRatio=32",
                        "-XX:+PerfDisableSharedMem", "-XX:MaxTenuringThreshold=1",
                        "-XX:+UseStringDeduplication", "-XX:+ParallelRefProcEnabled",
                        "-XX:MaxGCPauseMillis=200"
                    });
                    break;
                case "ZGC":
                    args.AddRange(new[]
                    {
                        "-XX:+UnlockExperimentalVMOptions", "-XX:+UseZGC",
                        "-XX:+UseStringDeduplication", "-XX:+ParallelRefProcEnabled",
                        "-XX:ZCollectionInterval=5", "-XX:ZAllocationSpikeTolerance=2"
                    });
                    break;
                case "Custom":
                    if (!string.IsNullOrWhiteSpace(_settings.JavaArgs))
                    {
                        args.AddRange(_settings.JavaArgs
                            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
                    }
                    break;
            }

            return args;
        }

        private void StartUpdateTimer()
        {
            _updateTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMinutes(30)
            };

            _updateTimer.Tick += async (_, _) =>
            {
                if (_isClosed) return;
                await CheckForUpdatesAsync(showPopup: false);
            };

            _updateTimer.Start();
        }

        private async Task CheckForUpdatesAsync(bool showPopup)
        {
            try
            {
                _velopack ??= new UpdateManager(new SimpleWebSource(
                    "https://github.com/Gabix-lab/MvpLauncher/releases/latest/download"));

                if (!_velopack.IsInstalled)
                {
                    Debug.WriteLine("[Velopack] NEM TELEPITETT");
                    ShowUpdateBadge(false);
                    if (lblUpdateStatus != null)
                        lblUpdateStatus.Text = "Nem telepített verzió";

                    if (showPopup)
                    {
                        MessageBox.Show(
                            "A launcher nincs Velopack-kal telepítve.\n\n" +
                            $"Futó hely: {AppDomain.CurrentDomain.BaseDirectory}\n\n" +
                            "Telepítsd a Setup.exe-vel, hogy automatikusan frissüljön.",
                            "Frissítés info", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    return;
                }

                if (showPopup && lblUpdateStatus != null)
                    lblUpdateStatus.Text = "Frissítés keresése...";

                var newVersion = await _velopack.CheckForUpdatesAsync();

                if (newVersion == null)
                {
                    Debug.WriteLine($"[Velopack] Nincs új verzió (fut: v{AppVersion})");
                    ShowUpdateBadge(false);
                    if (lblUpdateStatus != null)
                        lblUpdateStatus.Text = "A launcher naprakész.";
                    if (lblUpdateVersion != null)
                        lblUpdateVersion.Visibility = Visibility.Collapsed;
                    if (lblUpdateBadge != null)
                        lblUpdateBadge.Visibility = Visibility.Collapsed;

                    if (showPopup)
                    {
                        MessageBox.Show(
                            $"A launcher naprakész.\n\nFutó verzió: v{AppVersion}",
                            "Frissítés", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    return;
                }

                var newVer = newVersion.TargetFullRelease.Version.ToString();
                Debug.WriteLine($"[Velopack] Új verzió elérhető: {newVer}");

                ShowUpdateBadge(true);
                if (lblUpdateStatus != null)
                    lblUpdateStatus.Text = "Új verzió elérhető";
                if (lblUpdateVersion != null)
                {
                    lblUpdateVersion.Text = $"Új verzió: {newVer}";
                    lblUpdateVersion.Visibility = Visibility.Visible;
                }
                if (lblUpdateBadge != null)
                    lblUpdateBadge.Visibility = Visibility.Visible;

                if (!showPopup) return;

                var result = MessageBox.Show(
                    $"Új verzió érhető el: {newVer}\n\nJelenlegi: v{AppVersion}\n\nTelepíted most? A launcher újraindul.",
                    "MVP Launcher frissítés",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);

                if (result != MessageBoxResult.Yes) return;

                await DownloadAndApplyAsync(newVersion);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Velopack] HIBA: {ex}");

                ShowUpdateBadge(false);
                if (lblUpdateStatus != null)
                    lblUpdateStatus.Text = "Nem sikerült ellenőrizni a frissítést.";

                if (showPopup)
                {
                    MessageBox.Show(
                        $"Frissítés ellenőrzés sikertelen:\n\n" +
                        $"Hiba: {ex.Message}\n" +
                        $"Típus: {ex.GetType().Name}\n\n" +
                        $"Ha ez ismétlődik, töltsd le kézzel:\n{GithubRepoUrl}/releases/latest",
                        "Frissítés hiba",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
        }

        private async Task DownloadAndApplyAsync(UpdateInfo veloUpdate)
        {
            if (_velopack == null) return;

            try
            {
                SetUIEnabled(false);
                if (lblStatus != null) lblStatus.Text = "Frissítés letöltése...";
                SetProgress(0, smooth: false);

                await _velopack.DownloadUpdatesAsync(veloUpdate, pct =>
                {
                    _ = Dispatcher.InvokeAsync(() => SetProgress(pct));
                });

                _velopack.ApplyUpdatesAndRestart(veloUpdate);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Frissítés letöltése sikertelen:\n\n{ex.Message}\n\n" +
                    $"Töltsd le kézzel:\n{GithubRepoUrl}/releases/latest",
                    "Hiba", MessageBoxButton.OK, MessageBoxImage.Error);
                SetUIEnabled(true);
            }
        }

        private void ShowUpdateBadge(bool visible)
        {
            try
            {
                var template = btnSettings.Template;
                if (template == null) return;

                if (template.FindName("UpdateBadge", btnSettings) is Border badge)
                    badge.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            }
            catch { }
        }

        private async void BtnCheckUpdate_Click(object sender, RoutedEventArgs e)
        {
            btnCheckUpdate.IsEnabled = false;
            try
            {
                if (lblUpdateStatus != null)
                    lblUpdateStatus.Text = "Frissítés keresése...";

                await CheckForUpdatesAsync(showPopup: true);
            }
            finally
            {
                btnCheckUpdate.IsEnabled = true;
            }
        }

        private async void BtnForceUpdate_Click(object sender, RoutedEventArgs e)
        {
            var isInstalled = false;
            try
            {
                _velopack ??= new UpdateManager(new SimpleWebSource(
                    "https://github.com/Gabix-lab/MvpLauncher/releases/latest/download"));
                isInstalled = _velopack.IsInstalled;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ForceUpdate] Telepítettség ellenőrzése sikertelen: {ex.Message}");
            }

            if (!isInstalled)
            {
                var portableAnswer = MessageBox.Show(
                    "Úgy tűnik, a launcher nincs Setup.exe-vel telepítve (portable módban fut).\n\n" +
                    "A kényszerített frissítés letölti és elindítja a legújabb telepítőt, ami feltelepíti a programot a rendszerre.\n" +
                    "A jelenlegi portable mappád érintetlen marad.\n\n" +
                    "Szeretnéd folytatni?",
                    "Portable verzió észlelve",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);

                if (portableAnswer != MessageBoxResult.Yes) return;
            }

            var result = MessageBox.Show(
                "Ez a művelet letölti és elindítja a legújabb (vagy GitHubon 'Latest'-nek jelölt) telepítőt.\n\n" +
                "A folyamat felülírja a jelenlegi telepítést. Folytatod?",
                "Kényszerített frissítés",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (result != MessageBoxResult.Yes) return;

            if (btnForceUpdate != null) btnForceUpdate.IsEnabled = false;
            if (btnCheckUpdate != null) btnCheckUpdate.IsEnabled = false;

            try
            {
                const string setupUrl =
                    "https://github.com/Gabix-lab/MvpLauncher/releases/latest/download/MvpLauncher-win-Setup.exe";
                var tempPath = Path.Combine(Path.GetTempPath(), "MvpLauncher-update-Setup.exe");

                if (lblUpdateStatus != null)
                    lblUpdateStatus.Text = "Telepítő letöltése...";

                using (var response = await HttpClients.Shared.GetAsync(
                    setupUrl, HttpCompletionOption.ResponseHeadersRead))
                {
                    response.EnsureSuccessStatusCode();
                    var totalBytes = response.Content.Headers.ContentLength ?? -1L;

                    using var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None);
                    using var stream = await response.Content.ReadAsStreamAsync();

                    var buffer = new byte[8192];
                    long totalRead = 0;
                    int read;
                    while ((read = await stream.ReadAsync(buffer)) > 0)
                    {
                        await fs.WriteAsync(buffer.AsMemory(0, read));
                        totalRead += read;
                        if (totalBytes > 0)
                        {
                            var pct = (double)totalRead / totalBytes * 100;
                            await Dispatcher.InvokeAsync(() => SetProgress(pct));
                        }
                    }
                }

                if (lblUpdateStatus != null)
                    lblUpdateStatus.Text = "Telepítő indítása...";

                await Task.Delay(500);

                _ = Process.Start(new ProcessStartInfo
                {
                    FileName = tempPath,
                    UseShellExecute = true
                });

                Application.Current.Shutdown();
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Hiba a kényszerített frissítés során:\n\n{ex.Message}\n\n" +
                    $"Ha a hiba ismétlődik, töltsd le kézzel:\n{GithubRepoUrl}/releases/latest",
                    "Hiba", MessageBoxButton.OK, MessageBoxImage.Error);

                if (lblUpdateStatus != null)
                    lblUpdateStatus.Text = "Kényszerített frissítés sikertelen.";

                if (btnForceUpdate != null) btnForceUpdate.IsEnabled = true;
                if (btnCheckUpdate != null) btnCheckUpdate.IsEnabled = true;
            }
        }

        private void BtnOpenModsFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!Directory.Exists(_modsFolder))
                    Directory.CreateDirectory(_modsFolder);

                Process.Start(new ProcessStartInfo
                {
                    FileName = _modsFolder,
                    UseShellExecute = true,
                    Verb = "open"
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Nem sikerült megnyitni a mappát: {ex.Message}",
                    "Hiba", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async void BtnInstallJava_Click(object sender, RoutedEventArgs e)
        {
            if (btnInstallJava != null) btnInstallJava.IsEnabled = false;
            try
            {
                if (!string.IsNullOrEmpty(_javaPath) && File.Exists(_javaPath))
                {
                    var version = JavaManager.GetJavaMajorVersion(_javaPath);
                    var folder = Path.GetFileName(
                        Path.GetDirectoryName(Path.GetDirectoryName(_javaPath) ?? "") ?? "");

                    if (lblStatus != null)
                    {
                        if (version.HasValue && !string.IsNullOrEmpty(folder))
                            lblStatus.Text = $"Java megtalálva: Java {version.Value} ({folder})";
                        else if (version.HasValue)
                            lblStatus.Text = $"Java megtalálva: Java {version.Value}";
                        else
                            lblStatus.Text = "Java megtalálva";
                    }
                    return;
                }

                var ok = await EnsureJavaAsync();
                if (!ok && lblStatus != null)
                    lblStatus.Text = "A Java telepítése sikertelen";
            }
            catch (Exception ex)
            {
                if (lblStatus != null) lblStatus.Text = $"Hiba: {ex.Message}";
            }
            finally
            {
                if (btnInstallJava != null) btnInstallJava.IsEnabled = true;
            }
        }

        private void Window_DragOver(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                var files = (string[])e.Data.GetData(DataFormats.FileDrop);
                e.Effects = files != null && files.Any(f =>
                    f.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                    ? DragDropEffects.Copy
                    : DragDropEffects.None;
            }
            else
            {
                e.Effects = DragDropEffects.None;
            }
            e.Handled = true;
        }

        private async void Window_Drop(object sender, DragEventArgs e)
        {
            try
            {
                if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;

                var files = (string[])e.Data.GetData(DataFormats.FileDrop);
                if (files == null || files.Length == 0) return;

                EnsureModsFolderExists();

                var imported = 0;
                var importedNames = new List<string>();

                foreach (var file in files)
                {
                    if (!file.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                        continue;

                    try
                    {
                        var fileName = Path.GetFileName(file);
                        var destPath = Path.Combine(_modsFolder, fileName);
                        File.Copy(file, destPath, true);

                        var disabledPath = destPath + ".disabled";
                        if (File.Exists(disabledPath))
                        {
                            try { File.Delete(disabledPath); } catch { }
                        }

                        imported++;
                        importedNames.Add(fileName);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[Drop] '{file}' másolási hiba: {ex.Message}");
                    }
                }

                if (imported > 0)
                {
                    AddModsToCurrentInstance(importedNames);
                    await LoadModsAsync();
                    if (lblStatus != null) lblStatus.Text = $"{imported} mod importálva";
                }
            }
            catch (Exception ex)
            {
                if (lblStatus != null) lblStatus.Text = $"Hiba: {ex.Message}";
            }
        }

        private async void BtnToggleMods_Click(object sender, RoutedEventArgs e)
        {
            if (ModsView.Visibility == Visibility.Visible)
            {
                await ShowOnlyAsync(MainView);
                txtModrinthSearch.Text = "";
                ModrinthResults.Clear();
                ModrinthVersions.Clear();
                SelectedModrinthItem = null;
            }
            else
            {
                await ShowOnlyAsync(ModsView);
            }
        }

        private async void BtnSettings_Click(object sender, RoutedEventArgs e)
        {
            if (SettingsView.Visibility == Visibility.Visible)
                await ShowOnlyAsync(MainView);
            else
                await ShowOnlyAsync(SettingsView);
        }

        private void TxtMultiCount_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!IsLoaded || _updatingMultiCount || _restoringMultiLaunch) return;

            if (!int.TryParse(txtMultiCount.Text, out var count))
            {
                SyncMultiCountBox();
                return;
            }

            count = Math.Clamp(count, 0, MaxMultiLaunchClients);

            _updatingMultiCount = true;
            if (txtMultiCount.Text != count.ToString())
                txtMultiCount.Text = count.ToString();
            _updatingMultiCount = false;

            while (MultiLaunchInstances.Count < count)
                AddMultiLaunchInstance();

            while (MultiLaunchInstances.Count > count)
                MultiLaunchInstances.RemoveAt(MultiLaunchInstances.Count - 1);

            RefreshMultiLaunchIndices();
            UpdateMultiEmptyLabel();
            SaveMultiLaunchToSettings();
        }

        private void TxtMultiDelay_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!IsLoaded || _updatingMultiDelay || _isLoadingSettings) return;

            var raw = (txtMultiDelay.Text ?? "").Trim();
            if (raw.Length == 0) return;

            if (!TryParseDelay(raw, out var seconds)) return;

            seconds = Math.Clamp(seconds, 0, 60);
            _settings.MultiLaunchDelaySeconds = seconds;
            ScheduleSave();
        }

        private void TxtMultiDelay_LostFocus(object sender, RoutedEventArgs e)
        {
            if (txtMultiDelay == null) return;

            var seconds = Math.Clamp(_settings.MultiLaunchDelaySeconds, 0, 60);
            _updatingMultiDelay = true;
            try
            {
                txtMultiDelay.Text = seconds.ToString("0.#", CultureInfo.CurrentCulture);
            }
            finally
            {
                _updatingMultiDelay = false;
            }
        }

        private static bool TryParseDelay(string raw, out double seconds)
            => LaunchInputParser.TryParseDelaySeconds(raw, out seconds);

        private void ChkAutoJoinServer_Changed(object sender, RoutedEventArgs e)
        {
            var enabled = chkAutoJoinServer?.IsChecked == true;
            if (txtAutoJoinServer != null) txtAutoJoinServer.IsEnabled = enabled;

            if (!IsLoaded || _isLoadingSettings) return;

            _settings.AutoJoinServerEnabled = enabled;
            ScheduleSave();
        }

        private void TxtAutoJoinServer_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!IsLoaded || _isLoadingSettings) return;

            _settings.AutoJoinServerAddress = (txtAutoJoinServer.Text ?? "").Trim();
            ScheduleSave();
        }

        private void BtnAddMultiInstance_Click(object sender, RoutedEventArgs e)
        {
            if (MultiLaunchInstances.Count >= MaxMultiLaunchClients) return;
            AddMultiLaunchInstance();
            RefreshMultiLaunchIndices();
            SyncMultiCountBox();
            UpdateMultiEmptyLabel();
            SaveMultiLaunchToSettings();
        }

        private void BtnRemoveMultiInstance_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement el && el.Tag is MultiLaunchInstance inst)
            {
                MultiLaunchInstances.Remove(inst);
                RefreshMultiLaunchIndices();
                SyncMultiCountBox();
                UpdateMultiEmptyLabel();
                SaveMultiLaunchToSettings();
            }
        }

        private void AddMultiLaunchInstance()
        {
            var inst = new MultiLaunchInstance();

            var sortedNames = _settings.Profiles
                .Select(p => p.Name)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var n in sortedNames)
                inst.AvailableAccounts.Add(n);

            if (inst.AvailableAccounts.Count > 0)
            {
                inst.SelectedAccount = !string.IsNullOrEmpty(_settings.SelectedProfile) &&
                                       inst.AvailableAccounts.Contains(_settings.SelectedProfile)
                    ? _settings.SelectedProfile
                    : inst.AvailableAccounts[0];
            }

            inst.PropertyChanged += (_, ev) =>
            {
                if (ev.PropertyName == nameof(MultiLaunchInstance.SelectedAccount))
                    SaveMultiLaunchToSettings();
            };

            inst.Index = MultiLaunchInstances.Count + 1;
            MultiLaunchInstances.Add(inst);
        }

        private void RefreshMultiLaunchIndices()
        {
            for (var i = 0; i < MultiLaunchInstances.Count; i++)
                MultiLaunchInstances[i].Index = i + 1;
        }

        private void SyncMultiCountBox()
        {
            _updatingMultiCount = true;
            if (txtMultiCount != null) txtMultiCount.Text = MultiLaunchInstances.Count.ToString();
            _updatingMultiCount = false;
        }

        private void UpdateMultiEmptyLabel()
        {
            if (lblMultiEmpty != null)
            {
                lblMultiEmpty.Visibility = MultiLaunchInstances.Count == 0
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }

        private void UpdateMultiLaunchAccounts()
        {
            var sortedNames = _settings.Profiles
                .Select(p => p.Name)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var inst in MultiLaunchInstances)
            {
                var prev = inst.SelectedAccount;

                inst.AvailableAccounts.Clear();
                foreach (var n in sortedNames)
                    inst.AvailableAccounts.Add(n);

                if (!string.IsNullOrEmpty(prev) && sortedNames.Contains(prev))
                    inst.SelectedAccount = prev;
                else if (sortedNames.Count > 0)
                    inst.SelectedAccount = sortedNames[0];
                else
                    inst.SelectedAccount = "";
            }
        }

        private void SaveMultiLaunchToSettings()
        {
            try
            {
                _settings.MultiLaunchAccounts = MultiLaunchInstances
                    .Select(i => i.SelectedAccount)
                    .Where(s => !string.IsNullOrEmpty(s))
                    .ToList();

                ScheduleSave();
            }
            catch { }
        }

        private void RestoreMultiLaunchFromSettings()
        {
            _restoringMultiLaunch = true;
            try
            {
                var validNames = _settings.Profiles
                    .Select(p => p.Name)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var saved = _settings.MultiLaunchAccounts ?? new List<string>();

                var restoreList = saved
                    .Where(s => !string.IsNullOrEmpty(s) && validNames.Contains(s))
                    .Take(MaxMultiLaunchClients)
                    .ToList();

                if (restoreList.Count == 0 && _settings.Profiles.Count >= 1)
                    restoreList.Add(_settings.SelectedProfile);

                MultiLaunchInstances.Clear();

                foreach (var name in restoreList)
                {
                    var inst = new MultiLaunchInstance { SelectedAccount = name };

                    var sortedNames = _settings.Profiles
                        .Select(p => p.Name)
                        .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    foreach (var n in sortedNames)
                        inst.AvailableAccounts.Add(n);

                    inst.PropertyChanged += (_, ev) =>
                    {
                        if (ev.PropertyName == nameof(MultiLaunchInstance.SelectedAccount))
                            SaveMultiLaunchToSettings();
                    };

                    inst.Index = MultiLaunchInstances.Count + 1;
                    MultiLaunchInstances.Add(inst);
                }

                SyncMultiCountBox();
                UpdateMultiEmptyLabel();
            }
            finally
            {
                _restoringMultiLaunch = false;
            }
        }

        private async void BtnModrinthSearch_Click(object sender, RoutedEventArgs e)
        {
            _searchDebounceTimer?.Stop();
            await ModrinthSearchAsync(txtModrinthSearch.Text.Trim());
        }

        private void TxtModrinthSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!IsLoaded) return;

            _searchDebounceTimer?.Stop();
            _searchDebounceTimer?.Start();
        }

        private async void TxtModrinthSearch_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                _searchDebounceTimer?.Stop();
                await ModrinthSearchAsync(txtModrinthSearch.Text.Trim());
            }
        }

        private async Task ModrinthSearchAsync(string query)
        {
            var token = ++_modrinthSearchToken;

            if (string.IsNullOrWhiteSpace(query))
            {
                ModrinthResults.ReplaceAll(Array.Empty<ModrinthItem>());
                ModrinthVersions.ReplaceAll(Array.Empty<ModrinthVersion>());
                SelectedModrinthItem = null;
                if (lblModrinthStatus != null) lblModrinthStatus.Text = "";
                if (lblModrinthEmpty != null)
                {
                    lblModrinthEmpty.Text = "Keress modokat a fenti mezővel.";
                    lblModrinthEmpty.Visibility = Visibility.Visible;
                }
                return;
            }

            if (lblModrinthStatus != null) lblModrinthStatus.Text = "Keresés...";
            ModrinthResults.ReplaceAll(Array.Empty<ModrinthItem>());
            ModrinthVersions.ReplaceAll(Array.Empty<ModrinthVersion>());
            SelectedModrinthItem = null;
            if (lblModrinthEmpty != null) lblModrinthEmpty.Visibility = Visibility.Collapsed;

            try
            {
                var hits = await _modrinth.SearchAsync(query, _gameVersion, SupportedLoader);

                // A newer search superseded this one while the request was running.
                if (token != _modrinthSearchToken) return;

                var results = hits
                    .Select(hit => new ModrinthItem
                    {
                        ProjectId = hit.ProjectId,
                        Slug = hit.Slug,
                        Title = hit.Title,
                        Description = hit.Description,
                        IconUrl = hit.IconUrl,
                        Author = hit.Author,
                        DownloadsText = FormatDownloads(hit.Downloads)
                    })
                    .ToList();

                // One reset instead of one layout pass per result card.
                ModrinthResults.ReplaceAll(results);

                if (lblModrinthStatus != null) lblModrinthStatus.Text = $"{ModrinthResults.Count} találat";
                if (lblModrinthEmpty != null)
                {
                    lblModrinthEmpty.Visibility = ModrinthResults.Count == 0
                        ? Visibility.Visible
                        : Visibility.Collapsed;
                }
            }
            catch (Exception ex)
            {
                if (token != _modrinthSearchToken) return;
                if (lblModrinthStatus != null) lblModrinthStatus.Text = $"Hiba: {ex.Message}";
            }
        }

        private static string FormatDownloads(int n)
        {
            if (n >= 1_000_000) return $"{n / 1_000_000.0:0.#}M";
            if (n >= 1_000) return $"{n / 1_000.0:0.#}k";
            return $"{n}";
        }

        private async Task LoadVersionsForSelectedAsync(ModrinthItem item)
        {
            var token = ++_versionLoadToken;
            if (lblModrinthStatus != null)
                lblModrinthStatus.Text = $"{item.Title} verzióinak betöltése...";
            ModrinthVersions.Clear();

            try
            {
                var versions = await _modrinth.GetVersionsAsync(item.ProjectId, _gameVersion, SupportedLoader);
                if (token != _versionLoadToken) return;
                ModrinthVersions.ReplaceAll(versions);
                if (lblModrinthStatus != null)
                    lblModrinthStatus.Text = $"{item.Title}: {ModrinthVersions.Count} verzió";
            }
            catch (Exception ex)
            {
                if (token != _versionLoadToken) return;
                if (lblModrinthStatus != null)
                    lblModrinthStatus.Text = $"Hiba: {ex.Message}";
            }
        }

        private async void BtnDownloadVersion_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement el) return;
            if (el.Tag is not ModrinthVersion version) return;

            var btn = el as Button;
            if (btn != null) btn.IsEnabled = false;

            try
            {
                var progress = new Progress<string>(msg =>
                {
                    if (lblModrinthStatus != null) lblModrinthStatus.Text = msg;
                });

                var downloaded = await _modrinth.DownloadModAsync(version, _modsFolder, progress);

                if (downloaded != null)
                {
                    var downloadedName = Path.GetFileName(downloaded);

                    var disabledPath = downloaded + ".disabled";
                    if (File.Exists(disabledPath))
                    {
                        try { File.Delete(disabledPath); } catch { }
                    }

                    AddModsToCurrentInstance(new[] { downloadedName });

                    if (lblModrinthStatus != null)
                        lblModrinthStatus.Text = $"Letöltve: {downloadedName}";
                    await LoadModsAsync();
                }
                else if (lblModrinthStatus != null)
                {
                    lblModrinthStatus.Text = "Letöltés sikertelen";
                }
            }
            catch (Exception ex)
            {
                if (lblModrinthStatus != null)
                    lblModrinthStatus.Text = $"Hiba: {ex.Message}";
            }
            finally
            {
                if (btn != null) btn.IsEnabled = true;
            }
        }

        private async Task<bool> EnsureJavaAsync()
        {
            // _javaPath only ever comes from JavaManager, which validates the
            // version before caching it.
            if (!string.IsNullOrEmpty(_javaPath) && File.Exists(_javaPath))
                return true;

            _javaPath = await JavaManager.FindJavaAsync();
            if (!string.IsNullOrEmpty(_javaPath) && File.Exists(_javaPath))
                return true;

            if (lblStatus != null) lblStatus.Text = "Java 17 automatikus előkészítése...";
            SetProgress(0, smooth: false);

            try
            {
                var result = await JavaManager.EnsureJavaAsync();

                if (!string.IsNullOrEmpty(result) && File.Exists(result))
                {
                    _javaPath = result;
                    if (lblStatus != null) lblStatus.Text = "Java sikeresen telepítve";
                    SetProgress(100);
                    return true;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Java] Telepítési hiba: {ex.Message}");
            }

            if (lblStatus != null) lblStatus.Text = "A Java telepítése sikertelen";
            return false;
        }

        private void BtnCopySystemInfo_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var sb = new System.Text.StringBuilder();

                sb.AppendLine("=== MVP Launcher System Info ===");
                sb.AppendLine($"Launcher version: {AppVersion}");
                sb.AppendLine($"OS: {Environment.OSVersion}");
                sb.AppendLine($"OS Architecture: {(Environment.Is64BitOperatingSystem ? "64-bit" : "32-bit")}");
                sb.AppendLine($"Machine: {Environment.MachineName}");
                sb.AppendLine($"User: {Environment.UserName}");
                sb.AppendLine($".NET: {Environment.Version}");

                try
                {
                    var totalRamMb = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024L * 1024L);
                    sb.AppendLine($"Total RAM: {totalRamMb} MB");
                }
                catch { }

                sb.AppendLine($"Java path: {_javaPath ?? "not found"}");

                if (!string.IsNullOrEmpty(_javaPath) && File.Exists(_javaPath))
                {
                    try
                    {
                        using var proc = Process.Start(new ProcessStartInfo
                        {
                            FileName = _javaPath,
                            Arguments = "-version",
                            RedirectStandardError = true,
                            UseShellExecute = false,
                            CreateNoWindow = true
                        });

                        if (proc != null)
                        {
                            var output = proc.StandardError.ReadToEnd();
                            proc.WaitForExit(3000);
                            sb.AppendLine($"Java version: {output.Trim()}");
                        }
                    }
                    catch { }
                }

                sb.AppendLine($"Minecraft path: {_minecraftPath.BasePath}");
                sb.AppendLine($"Shared path: {_sharedBasePath}");
                sb.AppendLine($"Game version: {_gameVersion}");
                sb.AppendLine($"Mods count: {AllMods.Count}");
                sb.AppendLine($"Selected profile: {_settings.SelectedProfile}");
                sb.AppendLine($"Selected instance: {_settings.SelectedInstanceProfile}");
                sb.AppendLine($"Theme: {_settings.Theme}");
                sb.AppendLine($"Language: {_settings.Language}");
                sb.AppendLine($"RAM: {_settings.RamMb} MB");

                try
                {
                    var singleProfile = _settings.InstanceProfiles
                        .FirstOrDefault(p => p.Name == SingleInstanceName);
                    var multiProfile = _settings.InstanceProfiles
                        .FirstOrDefault(p => p.Name == MultiInstanceName);
                    sb.AppendLine($"Single mods count: {(singleProfile != null ? GetVersionEnabledMods(singleProfile, _gameVersion).Count : 0)}");
                    sb.AppendLine($"Multi mods count: {(multiProfile != null ? GetVersionEnabledMods(multiProfile, _gameVersion).Count : 0)}");
                }
                catch { }

                sb.AppendLine($"Dep aliases cached: {_resolvedDepCache.Count}");
                sb.AppendLine("=== End ===");

                Clipboard.SetText(sb.ToString());
                if (lblStatus != null)
                    lblStatus.Text = "Rendszerinformáció a vágólapra másolva!";
            }
            catch (Exception ex)
            {
                if (lblStatus != null) lblStatus.Text = $"Hiba: {ex.Message}";
            }
        }

        private async Task<MSession> ResolveSessionAsync(string accountName)
        {
            var profile = _settings.Profiles.FirstOrDefault(p => p.Name == accountName);

            if (profile != null && profile.Type == "Microsoft" && _loginHandler != null)
            {
                try
                {
                    var accounts = _loginHandler.AccountManager.GetAccounts();
                    var target = accounts.FirstOrDefault(a => a.Identifier == profile.Uuid);
                    if (target != null)
                    {
                        var session = await _loginHandler.Authenticate(target);
                        if (session != null) return session;
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[Auth] '{accountName}' hiba: {ex.Message}");
                }
            }

            return MSession.CreateOfflineSession(accountName)!;
        }

        private string GetLaunchJavaPath()
        {
            var path = _javaPath ?? "";
            if (path.EndsWith("java.exe", StringComparison.OrdinalIgnoreCase))
            {
                var javaw = path[..^8] + "javaw.exe";
                if (File.Exists(javaw)) return javaw;
            }
            return path;
        }

        private MLaunchOption BuildLaunchOption(MSession session, int ramMb)
        {
            var jvmArgs = BuildJavaArguments();
            jvmArgs.Add($"-Dfabric.addMods={_cacheManager.CacheFolderPath}");

            var mArgs = new MArgument[jvmArgs.Count];
            for (var i = 0; i < jvmArgs.Count; i++)
                mArgs[i] = new MArgument(jvmArgs[i]);

            var option = new MLaunchOption
            {
                MaximumRamMb = ramMb,
                Session = session,
                JavaPath = GetLaunchJavaPath(),
                ExtraJvmArguments = mArgs
            };

            if (_settings.AutoJoinServerEnabled)
            {
                var (host, port) = LaunchInputParser.ParseServerAddress(_settings.AutoJoinServerAddress);
                if (!string.IsNullOrWhiteSpace(host))
                {
                    option.ServerIp = host;
                    if (port.HasValue) option.ServerPort = port.Value;
                }
            }

            return option;
        }

        private void AttachExitHandler(Process process, string behavior, bool showOnExit)
        {
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => _ = Dispatcher.InvokeAsync(() =>
            {
                if (_isClosed) return;

                if (behavior == "Close")
                {
                    Application.Current.Shutdown();
                }
                else if (behavior == "Hide")
                {
                    Show();
                    WindowState = WindowState.Normal;
                    Activate();
                    if (lblStatus != null) lblStatus.Text = "A játék bezárult. Cache törölve.";
                    SetUIEnabled(true);
                }
                else
                {
                    if (lblStatus != null) lblStatus.Text = "A játék bezárult. Cache törölve.";
                    SetUIEnabled(true);
                }
            });
        }

        private async Task<Process?> CreateAndStartGameAsync(
            string accountName,
            int ramMb,
            string fabricVersionName,
            bool attachExitHandler,
            string behavior,
            bool showOnExit = false)
        {
            var launcher = new MinecraftLauncher(_minecraftPath);

            var skipProgress = ShouldSkipAssetProgress(fabricVersionName);

            launcher.FileProgressChanged += (_, args) =>
            {
                if (skipProgress) return;

                var pct = args.TotalTasks > 0
                    ? (double)args.ProgressedTasks / args.TotalTasks * 100.0
                    : 0;

                _ = Dispatcher.InvokeAsync(() =>
                {
                    if (progressBar != null) progressBar.Value = pct;
                    if (lblPercent != null) lblPercent.Text = $"{pct:0}%";
                    if (lblStatus != null)
                        lblStatus.Text = string.IsNullOrEmpty(args.Name)
                            ? "Letöltés"
                            : $"Letöltés: {args.Name}";
                });
            };

            var session = await ResolveSessionAsync(accountName);
            var launchOption = BuildLaunchOption(session, ramMb);

            var process = await launcher.CreateProcessAsync(fabricVersionName, launchOption);
            if (process == null)
                throw new InvalidOperationException("Nem sikerült létrehozni a játék folyamatot.");

            if (!skipProgress)
                MarkAssetsChecked(fabricVersionName);

            try
            {
                process.StartInfo.CreateNoWindow = true;
                process.StartInfo.WindowStyle = ProcessWindowStyle.Hidden;
                process.StartInfo.UseShellExecute = false;
            }
            catch { }

            if (attachExitHandler)
                AttachExitHandler(process, behavior, showOnExit);

            process.Start();
            return process;
        }

        private void SetUIEnabled(bool enabled)
        {
            if (btnPlay != null) btnPlay.IsEnabled = enabled;
            if (btnToggleMods != null) btnToggleMods.IsEnabled = enabled;
            if (btnSettings != null) btnSettings.IsEnabled = enabled;
            if (cmbProfiles != null) cmbProfiles.IsEnabled = enabled;
            if (btnAddProfile != null) btnAddProfile.IsEnabled = enabled;
            if (btnAddMicrosoft != null) btnAddMicrosoft.IsEnabled = enabled;
            if (btnModrinthSearch != null) btnModrinthSearch.IsEnabled = enabled;
            if (btnCheckUpdate != null) btnCheckUpdate.IsEnabled = enabled;
            if (cmbInstanceSelector != null) cmbInstanceSelector.IsEnabled = enabled;
            if (cmbGameVersion != null) cmbGameVersion.IsEnabled = enabled;
            if (btnDeleteProfile != null) btnDeleteProfile.IsEnabled = enabled;
            if (btnLaunchMultiple != null) btnLaunchMultiple.IsEnabled = enabled;
            if (btnInstallJava != null) btnInstallJava.IsEnabled = enabled;
            if (btnOpenModsFolder != null) btnOpenModsFolder.IsEnabled = enabled;
        }

        private async void BtnLaunchMultiple_Click(object sender, RoutedEventArgs e)
        {
            SwitchToInstance(MultiInstanceName);

            var instances = MultiLaunchInstances
                .Where(i => !string.IsNullOrEmpty(i.SelectedAccount))
                .ToList();

            if (instances.Count == 0)
            {
                MessageBox.Show("Adj hozzá legalább egy klienst!",
                    "Hiba", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var ramMb = (int)sldRam.Value;

            SetUIEnabled(false);
            if (btnLaunchMultiple != null) btnLaunchMultiple.IsEnabled = false;
            SetProgress(0, smooth: false);
            if (lblStatus != null) lblStatus.Text = "Előkészítés...";
            if (lblGameStartupTime != null) lblGameStartupTime.Text = "";

            var gameStartupSw = Stopwatch.StartNew();

            try
            {
                if (!await EnsureJavaAsync())
                {
                    if (lblStatus != null) lblStatus.Text = "Java nem elérhető — próbáld újra pár perc múlva.";
                    return;
                }

                var cacheProgress = new Progress<string>(msg =>
                {
                    if (lblStatus != null) lblStatus.Text = msg;
                    Debug.WriteLine($"[CacheMod] {msg}");
                });

                var cacheOk = await _cacheManager.PrepareAsync(cacheProgress);

                if (!cacheOk)
                {
                    var result = MessageBox.Show(
                        "A cache mod letöltése sikertelen.\n\nEl akarod indítani a játékot cache mod nélkül?",
                        "Cache mod hiba",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning);

                    if (result == MessageBoxResult.No)
                    {
                        if (lblStatus != null) lblStatus.Text = "Indítás megszakítva.";
                        return;
                    }
                }

                if (lblStatus != null) lblStatus.Text = "Fabric loader telepítése...";
                var fabricVersionName = await GetOrInstallFabricVersionAsync();

                var launched = 0;
                var delayMs = (int)Math.Round(
                    Math.Clamp(_settings.MultiLaunchDelaySeconds, 0, 60) * 1000);

                for (var i = 0; i < instances.Count; i++)
                {
                    var inst = instances[i];
                    try
                    {
                        if (lblStatus != null) lblStatus.Text = $"Indítás: {inst.SelectedAccount}...";

                        await CreateAndStartGameAsync(
                            inst.SelectedAccount, ramMb, fabricVersionName,
                            attachExitHandler: false, behavior: "Nothing");

                        launched++;

                        // Az utolsó kliens után már nem kell várni.
                        if (i < instances.Count - 1 && delayMs > 0)
                            await Task.Delay(delayMs);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[MultiLaunch] '{inst.SelectedAccount}' indítási hiba: {ex.Message}");
                    }
                }

                gameStartupSw.Stop();
                if (lblGameStartupTime != null)
                    lblGameStartupTime.Text = $"Játék indult: {gameStartupSw.Elapsed.TotalSeconds:0.00} s";

                if (lblStatus != null) lblStatus.Text = $"{launched} kliens elindítva!";
                SetProgress(100);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Hiba történt az indításkor.:\n{ex.Message}",
                    "Hiba", MessageBoxButton.OK, MessageBoxImage.Error);
                if (lblStatus != null) lblStatus.Text = "Hiba történt az indításkor.";
            }
            finally
            {
                SetUIEnabled(true);
                if (btnLaunchMultiple != null) btnLaunchMultiple.IsEnabled = true;
            }
        }

        private async void BtnPlay_Click(object sender, RoutedEventArgs e)
        {
            SwitchToInstance(SingleInstanceName);

            var username = _settings.SelectedProfile;

            if (string.IsNullOrEmpty(username))
            {
                MessageBox.Show("Kérlek válassz vagy adj hozzá egy felhasználónevet!",
                    "Hiányzó név", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var ramMb = (int)sldRam.Value;

            SetUIEnabled(false);
            SetProgress(0, smooth: false);
            if (lblStatus != null) lblStatus.Text = "Előkészítés...";
            if (lblGameStartupTime != null) lblGameStartupTime.Text = "";

            var gameStartupSw = Stopwatch.StartNew();

            try
            {
                if (!await EnsureJavaAsync())
                {
                    if (lblStatus != null) lblStatus.Text = "Java nem elérhető — próbáld újra pár perc múlva.";
                    SetUIEnabled(true);
                    return;
                }

                var cacheProgress = new Progress<string>(msg =>
                {
                    if (lblStatus != null) lblStatus.Text = msg;
                    Debug.WriteLine($"[CacheMod] {msg}");
                });

                var cacheOk = await _cacheManager.PrepareAsync(cacheProgress);

                if (!cacheOk)
                {
                    var result = MessageBox.Show(
                        "A cache mod letöltése sikertelen.\n\nEl akarod indítani a játékot cache mod nélkül?",
                        "Cache mod hiba",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning);

                    if (result == MessageBoxResult.No)
                    {
                        if (lblStatus != null) lblStatus.Text = "Indítás megszakítva.";
                        SetUIEnabled(true);
                        return;
                    }
                }

                if (lblStatus != null) lblStatus.Text = "Fabric loader telepítése...";
                var fabricVersionName = await GetOrInstallFabricVersionAsync();

                if (lblStatus != null) lblStatus.Text = "Bejelentkezés...";

                var behavior = _settings.LauncherBehavior;

                var process = await CreateAndStartGameAsync(
                    username, ramMb, fabricVersionName,
                    attachExitHandler: true, behavior: behavior);

                gameStartupSw.Stop();
                if (lblGameStartupTime != null)
                    lblGameStartupTime.Text = $"Játék indult: {gameStartupSw.Elapsed.TotalSeconds:0.00} s";

                if (lblStatus != null) lblStatus.Text = "A játék sikeresen elindult! Jó szórakozást!";
                SetProgress(100);

                if (behavior == "Close" || behavior == "Hide")
                    Hide();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Hiba történt az indításkor.:\n{ex.Message}",
                    "Hiba", MessageBoxButton.OK, MessageBoxImage.Error);
                if (lblStatus != null) lblStatus.Text = "Hiba történt az indításkor.";
                SetUIEnabled(true);
            }
        }

        private async void BtnHome_Click(object sender, RoutedEventArgs e)
        {
            if (MainView.Visibility == Visibility.Visible) return;

            await ShowOnlyAsync(MainView);

            if (txtModrinthSearch != null) txtModrinthSearch.Text = "";
            ModrinthResults.Clear();
            ModrinthVersions.Clear();
            SelectedModrinthItem = null;
        }

        private static string GetStringProperty(object obj, string propertyName)
        {
            try
            {
                var prop = obj.GetType().GetProperty(propertyName);
                if (prop != null)
                {
                    var value = prop.GetValue(obj);
                    if (value is string s && !string.IsNullOrEmpty(s))
                        return s;
                }
            }
            catch { }
            return "";
        }

        private static bool TryRemoveAccount(object accountManager, object account)
        {
            if (accountManager == null || account == null) return false;

            var methodNames = new[] { "RemoveAccount", "Remove", "DeleteAccount", "Delete", "Unregister", "RemoveAccountAsync" };

            foreach (var methodName in methodNames)
            {
                try
                {
                    foreach (var method in accountManager.GetType().GetMethods())
                    {
                        if (method.Name != methodName) continue;
                        var parameters = method.GetParameters();
                        if (parameters.Length != 1) continue;
                        if (!parameters[0].ParameterType.IsInstanceOfType(account)) continue;

                        method.Invoke(accountManager, new[] { account });

                        try
                        {
                            accountManager.GetType().GetMethod("SaveAccounts")
                                ?.Invoke(accountManager, null);
                        }
                        catch { }

                        return true;
                    }
                }
                catch { }
            }

            return false;
        }

        protected void OnPropertyChanged(string? name = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
}