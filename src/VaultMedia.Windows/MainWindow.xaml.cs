using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using Microsoft.Win32;
using VaultMedia.Library;
using VaultMedia.Playback;

namespace VaultMedia.Windows;
public partial class MainWindow : Window
{
    private readonly ObservableCollection<MediaRow> _rows = [];
    private readonly string _data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VaultMedia");
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private LibVLC? _vlc; private PlaybackController? _playback; private PreviewCache? _cache; private PreviewService? _previews;
    private VaultMedia.Core.MediaKeyCache? _keyCache;
    private object? _playIcon, _pauseIcon;
    private Exception? _reportedInputError;
    private char[] _password = []; private CancellationTokenSource _previewCts = new(); private CancellationTokenSource? _operation;
    private readonly HashSet<MediaRow> _visible = []; private bool _dragging, _closing, _ready, _fullScreen, _allowClose;
    private readonly List<Task> _pending = []; private int _generation;
    private bool _wasPlaying, _muted;
    private int _volumeBeforeMute = 100;
    private MediaRow? _currentRow;
    private bool _listBeforeFullScreen;
    private WindowState _windowBeforeFullScreen;
    private PlaybackPreferences _preferences = new(); private string SettingsPath => Path.Combine(_data, "settings.json");

    public MainWindow()
    {
        InitializeComponent(); _preferences = PlaybackPreferences.Load(SettingsPath);
        _playIcon = FindResource("PlayIcon"); _pauseIcon = FindResource("PauseIcon");
        MediaList.ItemsSource = _rows;
        Recursive.IsChecked = _preferences.RecursiveFolders;
        ((System.Collections.Specialized.INotifyCollectionChanged)MediaList.Items).CollectionChanged += (_, _) => UpdateLibrarySummary();
        Speed.ItemsSource = PlaybackPreferences.Rates; Speed.SelectedItem = _preferences.Rate;
        SkipStep.ItemsSource = PlaybackPreferences.SeekSteps; SkipStep.SelectedItem = _preferences.SeekSeconds; UpdateSkipLabels();
        Volume.Value = _preferences.Volume;
        RebuildRecentEncryptionMenu();
        CollectionViewSource.GetDefaultView(_rows).Filter = item => item is MediaRow row && row.Name.Contains(SearchBox.Text, StringComparison.OrdinalIgnoreCase);
        _timer.Tick += Tick; Loaded += Initialize;
    }
    private async void Initialize(object sender, RoutedEventArgs e)
    {
        try
        {
            var vlc = await Task.Run(() => { LibVLCSharp.Shared.Core.Initialize(); return new LibVLC("--no-video-title-show", "--no-osd", "--no-snapshot-preview", "--avcodec-hw=any"); });
            if (_closing) { vlc.Dispose(); return; }
            _vlc = vlc;
            _playback = new(_vlc) { Preferences = _preferences }; Video.MediaPlayer = _playback.Player;
            _playback.Player.Volume = (int)Volume.Value; _ready = true; _timer.Start();
            if (_preferences.LastFolder is { } folder) await Scan(folder);
        }
        catch (Exception error) { ShowError(error); }
    }
    private async void FolderClick(object sender, RoutedEventArgs e)
    {
        if (!_ready || _operation is not null) return;
        var picker = new OpenFolderDialog { Title = "选择包含加密媒体的文件夹" };
        if (Directory.Exists(_preferences.LastFolder)) picker.InitialDirectory = _preferences.LastFolder;
        if (picker.ShowDialog(this) == true) await Scan(picker.FolderName);
    }
    private async Task Scan(string folder)
    {
        using var op = new CancellationTokenSource(); _operation = op; Busy(true); CancelPreviews();
        try
        {
            var recursive = Recursive.IsChecked == true;
            if (!Directory.Exists(folder)) { Status.Text = $"文件夹不可用，请重新选择：{folder}"; return; }
            var sources = await Task.Run(() => FolderScanner.Scan(folder, recursive, op.Token)
                .OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Id, StringComparer.OrdinalIgnoreCase).ToList(), op.Token);
            _rows.Clear();
            for (int i = 0; i < sources.Count; i++)
            {
                op.Token.ThrowIfCancellationRequested(); _rows.Add(new(sources[i]));
                if (i % 128 == 127) await Dispatcher.Yield(DispatcherPriority.Background);
            }
            UpdateLibrarySummary();
            var fullFolder = Path.GetFullPath(folder);
            _preferences = _preferences with { LastFolder = fullFolder, RecursiveFolders = recursive };
            if (sources.Count > 0) _preferences = _preferences.RememberEncryptionFolder(fullFolder);
            UpdateTrackButtons();
            Status.Text = $"已扫描 {_rows.Count} 个加密媒体（{Path.GetFileName(fullFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))}）。输入密码并点击解锁。";
            SavePreferences();
            RebuildRecentEncryptionMenu();
            if (_password.Length > 0) foreach (var row in _visible.ToArray()) RequestPreview(row);
        }
        catch (OperationCanceledException) { Status.Text = "已取消扫描。"; }
        catch (Exception error) { ShowError(error); }
        finally { _operation = null; Busy(false); }
    }
    private void OpenClick(object sender, RoutedEventArgs e)
    {
        if (!_ready || _operation is not null) return;
        var picker = new OpenFileDialog { Filter = "加密媒体|*.dx", Multiselect = true };
        if (picker.ShowDialog(this) != true) return;
        AddSources(picker.FileNames.Select(MediaSource.FromPath));
    }
    private void AddSources(IEnumerable<MediaSource> sources)
    {
        var ids = _rows.Select(r => r.Source.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources) if (ids.Add(source.Id)) _rows.Add(new(source));
        UpdateLibrarySummary();
    }
    private async void UnlockClick(object sender, RoutedEventArgs e)
    {
        if (!_ready || _vlc is null || _operation is not null) return;
        using var operation = new CancellationTokenSource(); _operation = operation; Busy(true);
        var typed = LibraryPassword.Password.ToCharArray(); LibraryPassword.Clear();
        CancelPreviews(); _previews = null;
        var previous = _password; _password = [];
        foreach (var row in _rows) { row.Image = null; row.Detail = $"{row.Source.Size / 1048576.0:F1} MiB · 待验证"; }
        try
        {
            if (_playback is { HasMedia: true })
            {
                Video.Visibility = Visibility.Hidden; EmptyVideo.Visibility = Visibility.Visible;
                _currentRow = null; NowPlaying.Text = "尚未播放"; UpdateTrackButtons();
                await _playback.StopAsync();
            }
            await Task.WhenAll(_pending.ToArray());
            _cache?.Dispose(); _cache = null;
            _keyCache?.Dispose(); _keyCache = null;
            if (typed.Length == 0) { Status.Text = "请输入文件密码。"; LibraryPassword.Focus(); return; }
            operation.Token.ThrowIfCancellationRequested();
            if (_closing) return;
            var secret = typed;
            _cache = await Task.Run(() => new PreviewCache(Path.Combine(_data, "previews"), secret));
            if (operation.IsCancellationRequested || _closing)
            {
                _cache.Dispose(); _cache = null;
                operation.Token.ThrowIfCancellationRequested();
                return;
            }
            _password = typed; _keyCache = new(); _previews = new(_vlc, _cache, _keyCache);
            foreach (var row in _visible.ToArray()) RequestPreview(row);
            Status.Text = _rows.Count == 0 ? "请打开 .dx 文件或密文文件夹。" : "预览将逐项验证密码。点击已验证的媒体即可播放。";
        }
        catch (OperationCanceledException) { Status.Text = "已取消解锁。"; }
        catch (Exception error) { ShowError(error); }
        finally { Array.Clear(previous); if (!ReferenceEquals(typed, _password)) Array.Clear(typed); _operation = null; Busy(false); }
    }
    private void RowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ListBoxItem item) return;
        item.DataContextChanged -= RowContextChanged; item.DataContextChanged += RowContextChanged;
        if (item.DataContext is MediaRow row) { _visible.Add(row); RequestPreview(row); }
    }
    private void RowUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ListBoxItem item) return; item.DataContextChanged -= RowContextChanged;
        if (item.DataContext is MediaRow row) { _visible.Remove(row); row.Image = null; }
    }
    private void RowContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is MediaRow old) { _visible.Remove(old); old.Image = null; }
        if (e.NewValue is MediaRow row) { _visible.Add(row); RequestPreview(row); }
    }
    private void RequestPreview(MediaRow row)
    {
        if (_closing || row.LoadingGeneration == _generation || _previews is null || _password.Length == 0 || _playback?.Player.IsPlaying == true) return;
        _pending.RemoveAll(t => t.IsCompleted); _pending.Add(LoadPreview(row));
    }
    private async Task LoadPreview(MediaRow row)
    {
        var generation = _generation; var token = _previewCts.Token; var secret = _password; var service = _previews!; row.LoadingGeneration = generation;
        try
        {
            var preview = await service.GetAsync(row.Source, secret, token);
            if (token.IsCancellationRequested || !_visible.Contains(row)) { CryptographicOperations.ZeroMemory(preview.Pixels); return; }
            row.Detail = $"{Format(preview.DurationMs)} · {(preview.Kind == "audio" ? "音频" : "视频")} · {row.Source.Size / 1048576.0:F1} MiB";
            if (preview.Pixels.Length > 0)
            {
                var image = BitmapSource.Create(preview.Width, preview.Height, 96, 96, PixelFormats.Bgra32, null, preview.Pixels, preview.Width * 4);
                image.Freeze(); row.Image = image; CryptographicOperations.ZeroMemory(preview.Pixels);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!token.IsCancellationRequested) row.Detail = error is CryptographicException ? "密码不同或文件已损坏" : "预览暂不可用"; }
        finally { if (row.LoadingGeneration == generation) row.LoadingGeneration = -1; }
    }
    private async void RowClicked(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { DataContext: MediaRow row }) await PlayRow(row);
    }
    private async Task PlayRow(MediaRow row)
    {
        if (_playback is null || _operation is not null || _closing) return;
        if (_password.Length == 0) { Status.Text = "请先输入文件密码并点击解锁。"; LibraryPassword.Focus(); return; }
        using var op = new CancellationTokenSource(); _operation = op; Busy(true); CancelPreviews();
        try
        {
            Video.Visibility = Visibility.Visible; EmptyVideo.Visibility = Visibility.Collapsed;
            _reportedInputError = null;
            await _playback.PlayAsync(row.Source, _password, op.Token, keyCache: _keyCache);
            _currentRow = row; MediaList.SelectedItem = row; UpdateTrackButtons();
            NowPlaying.Text = row.Name; Status.Text = "内部解密播放中，磁盘文件保持密文。";
            if (!_fullScreen) FullScreenClick(this, new RoutedEventArgs());
            PauseButton.Focus();
        }
        catch (Exception error) { if (!_playback.HasMedia) { Video.Visibility = Visibility.Hidden; EmptyVideo.Visibility = Visibility.Visible; _currentRow = null; UpdateTrackButtons(); } ShowError(error); }
        finally { _operation = null; Busy(false); }
    }
    private async void ImportClick(object sender, RoutedEventArgs e)
    {
        if (_operation is not null) return;
        if (LibraryPassword.Password.Length < 8) { Status.Text = "先在列表上方输入至少 8 位加密密码，再选择多选加密。"; LibraryPassword.Focus(); return; }
        var picker = new OpenFileDialog { Title = "多选需要加密的音视频", Multiselect = true, Filter = "音视频|*.mp4;*.mkv;*.avi;*.mov;*.webm;*.mp3;*.flac;*.wav;*.m4a;*.aac;*.ogg;*.opus;*.ts|所有文件|*.*" };
        if (Directory.Exists(_preferences.LastEncryptionSourceFolder)) picker.InitialDirectory = _preferences.LastEncryptionSourceFolder;
        if (picker.ShowDialog(this) != true) return;
        var folder = new OpenFolderDialog { Title = "选择密文输出文件夹" };
        var defaultOutput = Directory.Exists(_preferences.EncryptionOutputFolder) ? _preferences.EncryptionOutputFolder
            : Directory.Exists(_preferences.LastFolder) ? _preferences.LastFolder : null;
        if (defaultOutput is not null) folder.InitialDirectory = defaultOutput;
        if (folder.ShowDialog(this) != true) return;
        var sourceDir = picker.FileNames.Length > 0 ? Path.GetDirectoryName(picker.FileNames[0]) : null;
        var outputDir = Path.GetFullPath(folder.FolderName);
        _preferences = (_preferences with
        {
            LastEncryptionSourceFolder = string.IsNullOrWhiteSpace(sourceDir) ? _preferences.LastEncryptionSourceFolder : Path.GetFullPath(sourceDir),
            EncryptionOutputFolder = outputDir,
            ChoseEncryptionDestination = true
        }).RememberEncryptionFolder(outputDir);
        SavePreferences();
        RebuildRecentEncryptionMenu();
        var password = LibraryPassword.Password.ToCharArray(); LibraryPassword.Clear();
        if (password.Length < 8) { Array.Clear(password); Status.Text = "请在密码框输入至少 8 位密码后再批量加密。"; return; }
        using var op = new CancellationTokenSource(); _operation = op; Busy(true); CancelPreviews();
        int succeeded = 0;
        try
        {
            var progress = new Progress<BatchProgress>(p => { Progress.Value = p.TotalBytes == 0 ? 0 : 100.0 * p.CompletedBytes / p.TotalBytes; Status.Text = $"加密 {p.Index}/{p.Count} · {p.Name} · {Progress.Value:F0}%"; });
            int workers = Math.Clamp(Environment.ProcessorCount, 1, 4);
            var result = await BatchEncryptor.RunAsync(picker.FileNames.Select(MediaSource.FromPath).ToArray(), outputDir, password, progress, op.Token, maxWorkers: workers);
            AddSources(result.Where(r => r.OutputPath is not null).Select(r => MediaSource.FromPath(r.OutputPath!)));
            succeeded = result.Count(r => r.Error is null);
            var failures = result.Where(r => r.Error is not null).Select(r => Path.GetFileName(r.InputId) + ": " + r.Error).ToArray();
            Status.Text = failures.Length == 0
                ? $"完成 {succeeded}/{result.Count} 项，已保存到 {outputDir}（原文件保留）。"
                : $"完成 {succeeded}/{result.Count} 项，原文件保留。失败项：{string.Join("；", failures)}";
        }
        catch (OperationCanceledException) { Status.Text = "已取消。已完成的密文保留，当前未完成文件已清理。"; }
        catch (Exception error) { ShowError(error); }
        finally { Array.Clear(password); _operation = null; Busy(false); }
        if (!_closing && succeeded > 0 && !string.Equals(_preferences.LastFolder, outputDir, StringComparison.OrdinalIgnoreCase))
        {
            var answer = MessageBox.Show(this, $"已完成 {succeeded} 项加密并记录路径：\n{outputDir}\n\n是否立即切换到该目录查看密文？", "加密完成", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (answer == MessageBoxResult.Yes) await Scan(outputDir);
        }
    }
    private void Tick(object? sender, EventArgs e)
    {
        if (_playback is null) return;
        var playing = _playback.Player.IsPlaying;
        if (playing != _wasPlaying)
        {
            PauseButton.Content = playing ? _pauseIcon : _playIcon;
            if (!playing) foreach (var row in _visible.ToArray()) RequestPreview(row);
            _wasPlaying = playing;
        }
        if (!_dragging) Timeline.Value = Math.Clamp(_playback.Player.Position * 1000.0, 0, 1000);
        Clock.Text = $"{Format(_playback.Player.Time)} / {Format(_playback.Player.Length)}";
        if (_playback.InputError is { } error && !ReferenceEquals(error, _reportedInputError))
        {
            _reportedInputError = error;
            ShowError(error);
        }
    }
    private static string Format(long ms) => ms <= 0 ? "00:00" : TimeSpan.FromMilliseconds(ms).ToString(ms >= 3600000 ? @"hh\:mm\:ss" : @"mm\:ss");
    private void SpeedChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || Speed.SelectedItem is not float rate) return;
        if (_playback is not null && !_playback.SetRate(rate)) { Status.Text = "该媒体无法应用所选倍速。"; return; }
        _preferences = _preferences with { Rate = rate }; SavePreferences();
    }
    private void SkipChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || SkipStep.SelectedItem is not int seconds) return; _preferences = _preferences with { SeekSeconds = seconds };
        if (_playback is not null) _playback.Preferences = _preferences; UpdateSkipLabels(); SavePreferences();
    }
    private void SavePreferences()
    {
        try { _preferences.Save(SettingsPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { Status.Text = "设置已在本次应用，无法写入设置文件：" + e.Message; }
    }
    private void UpdateSkipLabels() { BackButton.ToolTip = $"后退 {_preferences.SeekSeconds} 秒（←）"; ForwardButton.ToolTip = $"快进 {_preferences.SeekSeconds} 秒（→）"; }
    private void VolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        int volume = Math.Clamp((int)Math.Round(e.NewValue), 0, 100);
        if (volume > 0) _muted = false;
        if (_playback is not null) _playback.Player.Volume = volume;
        if (_ready) _preferences = _preferences with { Volume = volume };
    }
    private void AdjustVolumeBy(int delta)
    {
        int next = Math.Clamp((int)Math.Round(Volume.Value) + delta, 0, 100);
        _muted = next == 0;
        Volume.Value = next;
        SavePreferences();
        Status.Text = _muted ? "已静音（音量 0%）" : $"音量 {next}%";
    }
    private void ToggleMute()
    {
        if (_muted || (int)Math.Round(Volume.Value) == 0)
        {
            int restored = _volumeBeforeMute > 0 ? _volumeBeforeMute : 50;
            _muted = false;
            Volume.Value = restored;
            SavePreferences();
            Status.Text = $"已取消静音（音量 {restored}%）";
        }
        else
        {
            _volumeBeforeMute = Math.Max(1, (int)Math.Round(Volume.Value));
            _muted = true;
            Volume.Value = 0;
            SavePreferences();
            Status.Text = "已静音";
        }
    }
    private void StepSpeed(int delta)
    {
        var rates = PlaybackPreferences.Rates;
        int current = Array.IndexOf(rates, _preferences.Rate);
        if (current < 0) current = Array.IndexOf(rates, 1f);
        int next = Math.Clamp(current + delta, 0, rates.Length - 1);
        if (next == current) return;
        Speed.SelectedItem = rates[next];
        Status.Text = $"播放倍速 {rates[next]:0.##}×";
    }
    private void VolumeUpClick(object sender, RoutedEventArgs e) => AdjustVolumeBy(5);
    private void VolumeDownClick(object sender, RoutedEventArgs e) => AdjustVolumeBy(-5);
    private void MuteClick(object sender, RoutedEventArgs e) => ToggleMute();
    private void SpeedDownClick(object sender, RoutedEventArgs e) => StepSpeed(-1);
    private void SpeedUpClick(object sender, RoutedEventArgs e) => StepSpeed(1);
    private void VolumeCommit(object sender, MouseButtonEventArgs e)
    {
        if (_ready) SavePreferences();
    }
    private void RebuildRecentEncryptionMenu()
    {
        if (RecentEncryptionMenu is null) return;
        RecentEncryptionMenu.Items.Clear();
        var folders = _preferences.RecentEncryptionFolders ?? [];
        if (folders.Length == 0)
        {
            RecentEncryptionMenu.Items.Add(new MenuItem { Header = "暂无已记录的加密路径", IsEnabled = false });
            if (RecentFolderButton is not null) RecentFolderButton.IsEnabled = false;
            return;
        }
        if (RecentFolderButton is not null) RecentFolderButton.IsEnabled = true;
        foreach (var path in folders)
        {
            bool exists = Directory.Exists(path);
            bool isDefault = string.Equals(path, _preferences.EncryptionOutputFolder, StringComparison.OrdinalIgnoreCase);
            var item = new MenuItem
            {
                Header = (isDefault ? "[默认输出] " : "") + path + (exists ? "" : "（不存在）"),
                IsEnabled = exists,
                ToolTip = path
            };
            var target = path;
            item.Click += async (_, _) => { if (_ready && _operation is null) await Scan(target); };
            RecentEncryptionMenu.Items.Add(item);
        }
        RecentEncryptionMenu.Items.Add(new Separator());
        var prune = new MenuItem { Header = "清理失效路径" };
        prune.Click += (_, _) =>
        {
            _preferences = _preferences.RetainEncryptionFolders(p => Directory.Exists(p) ? p : null);
            SavePreferences();
            RebuildRecentEncryptionMenu();
            Status.Text = "已清理不存在的加密路径记录。";
        };
        RecentEncryptionMenu.Items.Add(prune);
    }
    private void RecentFolderButtonClick(object sender, RoutedEventArgs e)
    {
        if (!_ready || _operation is not null) return;
        var folders = _preferences.RecentEncryptionFolders ?? [];
        if (folders.Length == 0) { Status.Text = "暂无已记录的加密路径。"; return; }
        var menu = new ContextMenu();
        foreach (var path in folders)
        {
            bool exists = Directory.Exists(path);
            bool isDefault = string.Equals(path, _preferences.EncryptionOutputFolder, StringComparison.OrdinalIgnoreCase);
            var item = new MenuItem
            {
                Header = (isDefault ? "[默认输出] " : "") + path + (exists ? "" : "（不存在）"),
                IsEnabled = exists
            };
            var target = path;
            item.Click += async (_, _) => { if (_ready && _operation is null) await Scan(target); };
            menu.Items.Add(item);
        }
        menu.PlacementTarget = RecentFolderButton;
        menu.IsOpen = true;
    }
    private void BackClick(object sender, RoutedEventArgs e) => _playback?.Skip(-1);
    private void ForwardClick(object sender, RoutedEventArgs e) => _playback?.Skip(1);
    private int CurrentIndex => _currentRow is null ? -1 : MediaList.Items.IndexOf(_currentRow);
    private void UpdateTrackButtons()
    {
        var index = CurrentIndex;
        PreviousButton.IsEnabled = index > 0;
        NextButton.IsEnabled = index >= 0 && index + 1 < MediaList.Items.Count;
    }
    private async Task PlayAdjacent(int direction)
    {
        var index = CurrentIndex;
        var target = index + direction;
        if (index >= 0 && target >= 0 && target < MediaList.Items.Count && MediaList.Items[target] is MediaRow row) await PlayRow(row);
    }
    private async void PreviousClick(object sender, RoutedEventArgs e) => await PlayAdjacent(-1);
    private async void NextClick(object sender, RoutedEventArgs e) => await PlayAdjacent(1);
    private void PauseClick(object sender, RoutedEventArgs e) { _playback?.Pause(); if (_playback?.Player.IsPlaying != true) foreach (var row in _visible.ToArray()) RequestPreview(row); }
    private async void StopClick(object sender, RoutedEventArgs e) { if (_playback is not null) await _playback.StopAsync(); _currentRow = null; UpdateTrackButtons(); if (_fullScreen) FullScreenClick(sender, e); Video.Visibility = Visibility.Hidden; EmptyVideo.Visibility = Visibility.Visible; NowPlaying.Text = "尚未播放"; foreach (var row in _visible.ToArray()) RequestPreview(row); }
    private void SeekStart(object sender, MouseButtonEventArgs e) => _dragging = true;
    private void SeekEnd(object sender, MouseButtonEventArgs e) { _dragging = false; if (_playback?.Player.IsSeekable == true) _playback.Player.Position = (float)(Timeline.Value / 1000); }
    private void CancelPreviews() { _generation++; _previewCts.Cancel(); _previewCts.Dispose(); _previewCts = new(); }
    private void CancelClick(object sender, RoutedEventArgs e) => _operation?.Cancel();
    private void UpdateLibrarySummary()
    {
        int count = MediaList.Items.Count;
        EmptyLibrary.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        bool filtered = SearchBox.Text.Length > 0 && _rows.Count > 0;
        CountLabel.Text = filtered ? $"{count} / {_rows.Count} 项" : $"{_rows.Count} 项";
        EmptyTitle.Text = filtered ? "没有匹配的文件" : "媒体库还是空的";
        EmptyHint.Text = filtered ? "清空搜索框可查看全部文件。" : "打开加密文件夹，或导入音视频进行加密。";
    }
    private void PasswordKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; UnlockClick(sender, e); }
    }
    private void SearchChanged(object sender, TextChangedEventArgs e) { if (MediaList is not null) { CollectionViewSource.GetDefaultView(_rows)?.Refresh(); UpdateLibrarySummary(); UpdateTrackButtons(); } }
    private void ToggleListClick(object sender, RoutedEventArgs e)
    {
        var show = LibraryPane.Visibility != Visibility.Visible; LibraryPane.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        LibraryColumn.MinWidth = show ? 280 : 0; LibraryColumn.Width = new(show ? 330 : 0); SplitterColumn.Width = new(show ? 5 : 0);
    }
    private void FullScreenClick(object sender, RoutedEventArgs e)
    {
        if (!_fullScreen)
        {
            _listBeforeFullScreen = LibraryPane.Visibility == Visibility.Visible; _windowBeforeFullScreen = WindowState;
            if (_listBeforeFullScreen) ToggleListClick(sender, e); MenuBar.Visibility = Visibility.Collapsed;
        }
        else
        {
            if ((LibraryPane.Visibility == Visibility.Visible) != _listBeforeFullScreen) ToggleListClick(sender, e);
            MenuBar.Visibility = Visibility.Visible;
        }
        _fullScreen = !_fullScreen; WindowStyle = _fullScreen ? WindowStyle.None : WindowStyle.SingleBorderWindow;
        WindowState = _fullScreen ? WindowState.Maximized : _windowBeforeFullScreen;
    }
    private void WindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11 || (e.Key == Key.Escape && _fullScreen)) { e.Handled = true; FullScreenClick(sender, e); return; }
        if (LibraryPassword.IsKeyboardFocusWithin || SearchBox.IsKeyboardFocusWithin || Speed.IsKeyboardFocusWithin || SkipStep.IsKeyboardFocusWithin || Volume.IsKeyboardFocusWithin || Timeline.IsKeyboardFocusWithin) return;
        if (e.Key == Key.Enter && MediaList.IsKeyboardFocusWithin && MediaList.SelectedItem is MediaRow row) { e.Handled = true; _ = PlayRow(row); return; }
        if (e.Key == Key.Left) { _playback?.Skip(-1); e.Handled = true; }
        if (e.Key == Key.Right) { _playback?.Skip(1); e.Handled = true; }
        if (e.Key == Key.Up && !MediaList.IsKeyboardFocusWithin) { AdjustVolumeBy(5); e.Handled = true; }
        if (e.Key == Key.Down && !MediaList.IsKeyboardFocusWithin) { AdjustVolumeBy(-5); e.Handled = true; }
        if (e.Key == Key.M) { ToggleMute(); e.Handled = true; }
        if (e.Key == Key.OemOpenBrackets) { StepSpeed(-1); e.Handled = true; }
        if (e.Key == Key.OemCloseBrackets) { StepSpeed(1); e.Handled = true; }
        if (e.Key == Key.Space && Keyboard.FocusedElement is not Button) { _playback?.Pause(); e.Handled = true; }
    }
    private async void FilesDropped(object sender, DragEventArgs e)
    {
        if (_operation is not null || e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        if (paths.Length == 1 && Directory.Exists(paths[0])) await Scan(paths[0]);
        else AddSources(paths.Where(p => string.Equals(Path.GetExtension(p), ".dx", StringComparison.OrdinalIgnoreCase)).Select(MediaSource.FromPath));
    }
    private void Busy(bool busy) { ImportButton.IsEnabled = FolderButton.IsEnabled = !busy; CancelButton.Visibility = Progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed; }
    private void ShowError(Exception e) => Status.Text = e is CryptographicException ? "密码错误或密文损坏。" : e.Message;
    private async void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        IsEnabled = false;
        _timer.Stop(); _operation?.Cancel(); CancelPreviews();
        while (_operation is not null) await Task.Delay(50);
        await Task.WhenAll(_pending.ToArray());
        if (_playback is not null) { await _playback.StopAsync(); Video.MediaPlayer = null; await _playback.DisposeAsync(); } Video.Dispose();
        SavePreferences();
        _cache?.Dispose(); _keyCache?.Dispose(); _keyCache = null; _vlc?.Dispose(); Array.Clear(_password);
        // WPF must finish processing the cancelled Closing event before the final Close.
        await Dispatcher.InvokeAsync(() =>
        {
            _allowClose = true;
            Close();
        });
    }
}
