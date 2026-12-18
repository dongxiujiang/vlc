using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;
using LibVLCSharp.Platforms.Android;
using LibVLCSharp.Shared;
using VaultMedia.Library;
using VaultMedia.Playback;
using Color = Android.Graphics.Color;
using Uri = Android.Net.Uri;
using VideoView = LibVLCSharp.Platforms.Android.VideoView;
using Path = System.IO.Path;
using OperationCanceledException = System.OperationCanceledException;

namespace VaultMedia.AndroidClient;
[Activity(Label = "VaultMedia", MainLauncher = true, Exported = true, ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.KeyboardHidden)]
public sealed partial class MainActivity : Activity
{
    private const int PickOriginal = 100, PickTree = 101, PickMedia = 102, ExportCiphertext = 103;
    private LibVLC? _vlc; private PlaybackController? _playback; private PreviewCache? _cache; private PreviewService? _previews;
    private VaultMedia.Core.MediaKeyCache? _keyCache;
    private DocumentAccess _documents = null!; private VideoView _video = null!; private MediaAdapter _adapter = null!; private ListView _list = null!;
    private TextView _status = null!, _elapsed = null!, _duration = null!;
    private SeekBar _seek = null!; private ProgressBar _progress = null!;
    private MediaSource? _exportSource;
    private readonly Dictionary<string, MediaSource> _encryptedFiles = [];
    private readonly SemaphoreSlim _previewWorker = new(1);
    private readonly Handler _handler = new(Looper.MainLooper!); private readonly List<Task> _pending = [];
    private CancellationTokenSource _previewCts = new();
    private char[] _password = []; private bool _destroyed, _dragging; private PlaybackPreferences _preferences = new();
    private bool _wasPlaying;
    private LinearLayout _appBar = null!, _navigation = null!;
    private FrameLayout _playerPane = null!, _libraryPane = null!;
    private View _emptyState = null!;
    private TextView _libraryCount = null!, _playingTitle = null!;
    private ImageButton _playToggle = null!;
    private Button _cancelTask = null!, _cancelSelection = null!, _historyTab = null!;
    private TextView _emptyTitle = null!, _emptyDetail = null!;
    private Button _emptyPick = null!;
    private MediaSource? _currentSource;
    private CancellationTokenSource? _openingPlayback;
    private bool _playerExpanded;
    private LinearLayout _root = null!;
    private bool _controlsVisible = true;
    private View[] _playerControls = [];
    private View _statusRow = null!;
    private ImageButton _previous = null!, _next = null!;
    private string _query = "";
    private string DataPath => FilesDir!.AbsolutePath; private string SettingsPath => Path.Combine(DataPath, "settings.json");

    protected override async void OnCreate(Bundle? saved)
    {
        base.OnCreate(saved);
        Window!.AddFlags(WindowManagerFlags.Secure);
        if (OperatingSystem.IsAndroidVersionAtLeast(33)) SetRecentsScreenshotEnabled(false);
        string stage = "S1";
        try
        {
            _audio = (Android.Media.AudioManager)GetSystemService(AudioService)!;
            VolumeControlStream = MediaStream;
            VaultMedia.Core.PasswordKeyDerivation.Pbkdf2Sha256 = AndroidPasswordKey.Derive;
            _preferences = PlaybackPreferences.Load(SettingsPath);
            _preferences = (_preferences with
            {
                LastFolder = RestoreTree(_preferences.LastFolder),
                EncryptionOutputFolder = RestoreTree(_preferences.EncryptionOutputFolder)
            }).RetainEncryptionFolders(RestoreTree, StringComparison.Ordinal);
            _vaultMode = _preferences.BrowseCiphertext ?? true;
            _documents = new(ContentResolver!);
            _originalNames = new(Path.Combine(NoBackupFilesDir!.AbsolutePath, "original-names"));
            LoadHistory();
            stage = "S2";
            _adapter = new(this, RequestPreview, file => { if (_selecting) ToggleSelected(file); else BeginExport(file); }, ConfirmDelete);
            BuildLayout();
            _adapter.Changed += RefreshLibrary;
            _layoutReady = true;
            _handler.PostDelayed(Tick, 250);
            stage = "S3";
            if (!_vaultMode && _preferences.LastFolder is { } savedFolder)
                await ScanFolder(Uri.Parse(savedFolder)!, remember: false);
            stage = "S4";
            if (!_destroyed && !_away) StartFingerprintFlow();
        }
        catch (Exception error)
        {
            if (_destroyed) return;
            string code = $"{stage} · {error.GetType().Name}";
            if (_layoutReady) _status.Text = $"启动恢复未完成（{code}），可手动选择目录或解锁。";
            else
            {
                var notice = new TextView(this) { Text = $"VaultMedia 启动未完成\n错误码：{code}", TextSize = 18, Gravity = GravityFlags.Center };
                SetContentView(notice);
            }
        }
    }

    private bool _layoutReady;

    private static string? RestoreTree(string? saved)
    {
        if (saved is null || Uri.Parse(saved) is not { Scheme: "content", Authority.Length: > 0 } uri ||
            !Android.Provider.DocumentsContract.IsTreeUri(uri) ||
            string.IsNullOrWhiteSpace(Android.Provider.DocumentsContract.GetTreeDocumentId(uri))) return null;
        return saved;
    }

    private LibVLC MediaEngine()
    {
        if (_vlc is not null) return _vlc;
        LibVLCSharp.Shared.Core.Initialize();
        return _vlc = new("--no-video-title-show", "--no-osd", "--no-snapshot-preview", "--avcodec-hw=any");
    }

    private static readonly Color Accent = Color.Rgb(239, 121, 0), Ink = Color.Rgb(42, 44, 48), AccentText = Color.Rgb(145, 64, 26), Muted = Color.Rgb(98, 104, 111);

    private void BuildLayout()
    {
        var root = _root = new LinearLayout(this) { Orientation = Android.Widget.Orientation.Vertical }; root.SetBackgroundColor(Color.White);
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            var attributes = Window!.Attributes!;
            attributes.LayoutInDisplayCutoutMode = LayoutInDisplayCutoutMode.ShortEdges;
            Window.Attributes = attributes;
        }
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(35)) Window!.SetDecorFitsSystemWindows(false);
            root.SetOnApplyWindowInsetsListener(new MediaInsets(ApplyMediaInsets));
        }
        _appBar = new LinearLayout(this) { Orientation = Android.Widget.Orientation.Horizontal }; _appBar.SetGravity(GravityFlags.CenterVertical); _appBar.SetPadding(Dp(18), 0, Dp(6), 0);
        var brand = new ImageView(this); brand.SetImageDrawable(new PlayerIcon(PlayerSymbol.Play, Accent, Dp(24))); _appBar.AddView(brand, new LinearLayout.LayoutParams(Dp(25), Dp(25)));
        var titles = new LinearLayout(this) { Orientation = Android.Widget.Orientation.Vertical }; titles.SetPadding(Dp(12), 0, 0, 0);
        var heading = Label("媒体库", 21); heading.SetTypeface(null, TypefaceStyle.Bold); titles.AddView(heading); titles.AddView(Label($"VaultMedia · {PackageManager!.GetPackageInfo(PackageName!, 0)!.VersionName}", 11, Muted));
        _appBar.AddView(titles, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));
        _openFile = Button("打开文件", () => Pick(PickMedia)); _appBar.AddView(_openFile);
        _appBar.AddView(IconButton(PlayerSymbol.Lock, "指纹与文件密码", () => FingerprintOptions(false)));
        root.AddView(_appBar, new LinearLayout.LayoutParams(-1, Dp(60)));

        var body = new FrameLayout(this);
        BuildPlayer();
        _libraryPane = new FrameLayout(this) { Clickable = true };
        _libraryPane.SetBackgroundColor(Color.White);
        var library = new LinearLayout(this) { Orientation = Android.Widget.Orientation.Vertical };
        var searchRow = new LinearLayout(this) { Orientation = Android.Widget.Orientation.Horizontal }; searchRow.SetGravity(GravityFlags.CenterVertical); searchRow.SetPadding(Dp(18), Dp(4), Dp(18), Dp(8));
        var searchIcon = new ImageView(this); searchIcon.SetImageDrawable(new PlayerIcon(PlayerSymbol.Search, Muted, Dp(20))); searchRow.AddView(searchIcon, new LinearLayout.LayoutParams(Dp(24), Dp(24)));
        var search = _search = new EditText(this) { Hint = "搜索媒体库", Text = _query, TextSize = 14, Background = null, ContentDescription = "搜索媒体库" }; search.SetSingleLine(true); search.SetTextColor(Ink); search.SetHintTextColor(Muted); search.SetPadding(Dp(10), 0, 0, 0);
        search.TextChanged += (_, _) => { _query = search.Text ?? ""; _adapter.SetQuery(_query); };
        searchRow.AddView(search, new LinearLayout.LayoutParams(0, Dp(48), 1)); library.AddView(searchRow);
        _failedButton = Button("查看未解锁文件", ShowFailedFiles); library.AddView(_failedButton);
        var section = new LinearLayout(this) { Orientation = Android.Widget.Orientation.Horizontal }; section.SetPadding(Dp(18), Dp(4), Dp(18), Dp(10)); section.SetGravity(GravityFlags.CenterVertical);
        var sectionLabel = _folderLabel = Label("", 13, AccentText);
        sectionLabel.SetSingleLine(true); sectionLabel.Ellipsize = TextUtils.TruncateAt.Middle; sectionLabel.SetTypeface(null, TypefaceStyle.Bold); section.AddView(sectionLabel, new LinearLayout.LayoutParams(0, Dp(28), 1));
        _folderOptions = Button("更改", DirectoryOptions); section.AddView(_folderOptions);
        _randomNames = Button("批量随机命名", ConfirmRandomNames);
        section.AddView(_randomNames);
        _libraryCount = Label("0 项", 12, Muted); section.AddView(_libraryCount); library.AddView(section);
        _list = new SwipeMediaList(this, _adapter, () => !_selecting && _operation is null) { Adapter = _adapter, DividerHeight = 0, Background = null }; _list.SetClipToPadding(false); _list.SetPadding(0, 0, 0, Dp(12));
        _list.ItemClick += (_, e) => { var file = _adapter[e.Position]; if (_adapter.CloseDelete()) return; if (_selecting) ToggleSelected(file); else _ = Play(file); };
        _list.ItemLongClick += (_, e) => { FileActions(_adapter[e.Position]); e.Handled = true; };
        var listArea = new FrameLayout(this); listArea.AddView(_list, new FrameLayout.LayoutParams(-1, -1));
        var empty = new LinearLayout(this) { Orientation = Android.Widget.Orientation.Vertical }; empty.SetGravity(GravityFlags.Center); empty.SetPadding(Dp(28), Dp(20), Dp(28), Dp(20));
        var emptyIcon = new ImageView(this); emptyIcon.SetImageDrawable(new PlayerIcon(PlayerSymbol.Folder, Color.Rgb(201, 205, 210), Dp(56))); empty.AddView(emptyIcon, new LinearLayout.LayoutParams(Dp(60), Dp(60)));
        _emptyTitle = Label("", 19); _emptyTitle.Gravity = GravityFlags.Center; _emptyTitle.SetPadding(0, Dp(20), 0, Dp(8)); empty.AddView(_emptyTitle);
        _emptyDetail = Label("", 13, Muted); _emptyDetail.Gravity = GravityFlags.Center; _emptyDetail.SetPadding(0, 0, 0, Dp(16)); empty.AddView(_emptyDetail);
        _emptyPick = Button("选择目录", EmptyLibraryAction, true);
        empty.AddView(_emptyPick); _emptyState = empty; listArea.AddView(empty, new FrameLayout.LayoutParams(-1, -1));
        library.AddView(listArea, new LinearLayout.LayoutParams(-1, 0, 1)); _libraryPane.AddView(library, new FrameLayout.LayoutParams(-1, -1));
        body.AddView(_playerPane, new FrameLayout.LayoutParams(-1, -1));
        body.AddView(_libraryPane, new FrameLayout.LayoutParams(-1, -1));
        root.AddView(body, new LinearLayout.LayoutParams(-1, 0, 1));

        _progress = new ProgressBar(this, null, Android.Resource.Attribute.ProgressBarStyleHorizontal) { Max = 100, Visibility = ViewStates.Gone }; _progress.ProgressTintList = ColorStateList.ValueOf(Accent); root.AddView(_progress, new LinearLayout.LayoutParams(-1, Dp(3)));
        _status = Label(_vaultMode ? "解锁后读取目录。" : "点按预览，长按多选。", 11, Muted); _status.SetPadding(Dp(18), Dp(5), Dp(18), Dp(5)); _status.SetMaxLines(2);
        var statusRow = new LinearLayout(this) { Orientation = Android.Widget.Orientation.Horizontal }; statusRow.SetGravity(GravityFlags.CenterVertical);
        _statusRow = statusRow;
        statusRow.AddView(_status, new LinearLayout.LayoutParams(0, -2, 1)); _cancelTask = Button("取消任务", () => _operation?.Cancel()); _cancelTask.Visibility = ViewStates.Gone;
        statusRow.AddView(_cancelTask, new LinearLayout.LayoutParams(Dp(90), Dp(48))); root.AddView(statusRow);
        _recentButton = Button("查看刚加密的文件", () => _ = ChangeMode(true, _recentVault)); root.AddView(_recentButton);
        _navigation = new LinearLayout(this) { Orientation = Android.Widget.Orientation.Horizontal }; _navigation.SetBackgroundColor(Color.Rgb(250, 250, 250));
        _sourceTab = NavigationButton("加密文件", PlayerSymbol.Folder, () => _ = ChangeMode(false));
        _vaultTab = NavigationButton("查看密文", PlayerSymbol.Lock, () => _ = ChangeMode(true));
        _historyTab = NavigationButton("播放历史", PlayerSymbol.List, ShowHistory);
        _cancelSelection = Button("取消", EndSelection);
        _allFiles = Button("全选", ToggleAll);
        _mainAction = Button("解锁", () => _ = LibraryAction(), true);
        _navigation.SetGravity(GravityFlags.CenterVertical);
        _navigation.SetPadding(Dp(4), Dp(4), Dp(4), Dp(4));
        foreach (var button in new[] { _sourceTab, _vaultTab, _historyTab, _cancelSelection, _allFiles, _mainAction })
        {
            button.SetPadding(Dp(2), Dp(4), Dp(2), Dp(4));
            button.SetMinimumHeight(Dp(56));
            _navigation.AddView(button, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));
        }
        root.AddView(_navigation);
        InstallPrivacyCurtain(root); root.RequestApplyInsets(); _adapter.SetQuery(_query); RefreshLibrary(); UpdatePresentation();
    }
    private void BeginExport(MediaSource source)
    {
        if (_operation is not null) return;
        if (!source.IsEncrypted) { StartSelection([source]); return; }
        _exportSource = _encryptedFiles.GetValueOrDefault(source.Id) ?? source;
        var export = new Intent(Intent.ActionCreateDocument); export.AddCategory(Intent.CategoryOpenable); export.SetType("application/octet-stream"); export.PutExtra(Intent.ExtraTitle, _encryptedFiles.GetValueOrDefault(source.Id)?.DisplayName ?? source.DisplayName); export.AddFlags(ActivityFlags.GrantWriteUriPermission); StartActivityForResult(export, ExportCiphertext);
    }
    private void RefreshLibrary()
    {
        if (_emptyState is null) return; _libraryCount.Text = $"{_adapter.Count} 项";
        var eligible = _selecting ? VisibleOriginals() : [];
        UpdateBottomActions(eligible.Length);
        _allFiles.Text = eligible.Length > 0 && eligible.All(s => _selected.Contains(s.Id)) ? "取消全选" : "全选";
        _randomNames.Visibility = !_selecting && _scannedTree is not null && _adapter.Items.Any(s => s.IsEncrypted) ? ViewStates.Visible : ViewStates.Gone;
        _emptyState.Visibility = _adapter.Count == 0 ? ViewStates.Visible : ViewStates.Gone;
        UpdateModeUi();
        _failedButton.Visibility = !_checkLibraryOnReturn && _vaultMode && _authenticated && _failedFiles.Count > 0 ? ViewStates.Visible : ViewStates.Gone;
        if (_failedButton.Visibility == ViewStates.Visible) _failedButton.Text = $"未解锁文件 ({_failedFiles.Count}) · 查看与清理";
        if (_adapter.Items.Count > 0 && _adapter.Count == 0) _libraryCount.Text = "没有匹配项";
        UpdateTrackButtons();
    }
    private void ShowLibrary() { SetWindowBrightness(Window!, -1f); _playerExpanded = false; RequestedOrientation = ScreenOrientation.Unspecified; CancelScrub(); UpdatePresentation(); _adapter.NotifyDataSetChanged(); }
    private void ShowPlayer()
    {
        if (_currentSource is null) return;
        // Search and password fields can leave the keyboard covering the video on phones.
        if (Window?.DecorView.WindowToken is { } token)
        {
            var keyboard = GetSystemService(InputMethodService) as Android.Views.InputMethods.InputMethodManager;
            keyboard?.HideSoftInputFromWindow(token, Android.Views.InputMethods.HideSoftInputFlags.None);
        }
        CurrentFocus?.ClearFocus();
        _lastVolumePercent = PreviewLevel(false);
        _playerExpanded = true;
        ApplyPlayerOrientation();
        UpdatePlayerQuickControls();
        SetControls(true);
        UpdatePresentation();
    }
    public override void OnBackPressed()
    {
        if (_encryptingBatch)
        {
            var batch = _operation;
            new AlertDialog.Builder(this)!.SetMessage("批量加密正在进行，要取消剩余文件吗？已完成的密文会保留。")!
                .SetNegativeButton("继续处理", (_, _) => { })!
                .SetPositiveButton("取消剩余文件", (_, _) => { if (_operation == batch) _operation?.Cancel(); })!.ShowSecure();
        }
        else if (_playerExpanded) _ = Stop();
        else if (_selecting) EndSelection();
        else if (OperatingSystem.IsAndroidVersionAtLeast(33)) FinishAfterTransition();
        else base.OnBackPressed();
    }
    private void UpdateTrackButtons()
    {
        var index = _adapter.IndexOf(_currentSource?.Id);
        _previous.Enabled = index > 0;
        _next.Enabled = index >= 0 && index + 1 < _adapter.Count;
    }
    private void PlayAdjacent(int direction)
    {
        var index = _adapter.IndexOf(_currentSource?.Id);
        var target = index + direction;
        if (index >= 0 && target >= 0 && target < _adapter.Count) _ = Play(_adapter[target]);
    }
    private void UpdatePresentation()
    {
        // Keep the native surface attached across transitions between the player and library.
        _playerPane.ImportantForAccessibility = _playerExpanded ? ImportantForAccessibility.Auto : ImportantForAccessibility.NoHideDescendants;
        _libraryPane.Visibility = _playerExpanded ? ViewStates.Gone : ViewStates.Visible;
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            _root.SetBackgroundColor(_playerExpanded ? Color.Black : Color.White);
            _root.RequestApplyInsets();
            var bars = WindowInsets.Type.SystemBars();
            if (_playerExpanded) Window!.InsetsController?.Hide(bars);
            else Window!.InsetsController?.Show(bars);
        }
        else Window!.DecorView.SystemUiFlags = _playerExpanded
            ? SystemUiFlags.Fullscreen | SystemUiFlags.HideNavigation | SystemUiFlags.ImmersiveSticky : SystemUiFlags.LightStatusBar | SystemUiFlags.LightNavigationBar;
        foreach (var control in _playerControls) control.Visibility = _playerExpanded && _controlsVisible ? ViewStates.Visible : ViewStates.Gone;
        _recentButton.Visibility = !_vaultMode && !_playerExpanded && _recentVault is not null ? ViewStates.Visible : ViewStates.Gone;
        _statusRow.Visibility = _playerExpanded ? ViewStates.Gone : ViewStates.Visible;
        UpdateTrackButtons();
        _appBar.Visibility = _playerExpanded ? ViewStates.Gone : ViewStates.Visible;
        _navigation.Visibility = _playerExpanded ? ViewStates.Gone : ViewStates.Visible;
    }
    private GradientDrawable Surface(Color fill, float radius = 5)
    { var drawable = new GradientDrawable(); drawable.SetColor(fill); drawable.SetCornerRadius(Dp((int)radius)); return drawable; }
    private Button Button(string label, Action action, bool primary = false)
    {
        var button = new Button(this) { Text = label, TextSize = 13 }; button.SetAllCaps(false);
        button.SetPadding(Dp(16), 0, Dp(16), 0); button.SetMinWidth(0); button.SetMinimumWidth(0); button.SetMinimumHeight(Dp(48));
        button.SetTextColor(Ink); button.Background = new RippleDrawable(ColorStateList.ValueOf(Color.Rgb(255, 219, 182)), Surface(primary ? Accent : Color.Transparent), null);
        button.Click += (_, _) => action(); return button;
    }
    private ImageButton IconButton(PlayerSymbol symbol, string label, Action action, bool primary = false)
    {
        var button = new ImageButton(this) { ContentDescription = label }; button.SetPadding(Dp(13), Dp(13), Dp(13), Dp(13));
        button.SetImageDrawable(new PlayerIcon(symbol, Ink, Dp(22)));
        button.Background = new RippleDrawable(ColorStateList.ValueOf(Color.Rgb(255, 219, 182)), Surface(primary ? Accent : Color.Transparent, primary ? 24 : 5), null);
        button.LayoutParameters = new LinearLayout.LayoutParams(Dp(48), Dp(48)); button.Click += (_, _) => action(); return button;
    }
    private Button NavigationButton(string text, PlayerSymbol symbol, Action action, bool selected = false)
    {
        var button = Button(text, action); button.TextSize = 12; button.SetTextColor(selected ? AccentText : Muted);
        var icon = new PlayerIcon(symbol, selected ? Accent : Muted, Dp(22)); icon.SetBounds(0, 0, Dp(22), Dp(22)); button.SetCompoundDrawables(null, icon, null, null); button.CompoundDrawablePadding = Dp(4); button.SetPadding(0, Dp(9), 0, Dp(5)); return button;
    }
    private TextView Label(string text, int size, Color? color = null)
    { var view = new TextView(this) { Text = text, TextSize = size, Gravity = GravityFlags.CenterVertical }; view.SetTextColor(color ?? Ink); return view; }
    private int Dp(int n) => (int)(n * Resources!.DisplayMetrics!.Density);

    private async Task OpenFolderPicker(int request, string? saved)
    {
        if (_operation is not null || _destroyed || _away) return;
        int visit = _visit;
        using var op = new CancellationTokenSource(); _operation = op;
        try
        {
            var current = saved is null ? null : await Task.Run(() => _documents.PickerDirectory(saved), op.Token);
            if (_destroyed || _away || op.IsCancellationRequested || visit != _visit) return;
            var intent = new Intent(Intent.ActionOpenDocumentTree);
            if (current is not null)
                intent.PutExtra(Android.Provider.DocumentsContract.ExtraInitialUri, current);
            else if (OperatingSystem.IsAndroidVersionAtLeast(29) &&
                GetSystemService(StorageService) is Android.OS.Storage.StorageManager manager &&
                manager.PrimaryStorageVolume.CreateOpenDocumentTreeIntent() is { } volumeIntent)
                intent = volumeIntent;
            else
                intent.PutExtra(Android.Provider.DocumentsContract.ExtraInitialUri,
                    Android.Provider.DocumentsContract.BuildDocumentUri("com.android.externalstorage.documents", "primary:"));
            intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission | ActivityFlags.GrantPersistableUriPermission);
            StartActivityForResult(intent, request);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!_destroyed && !_away) Error(error); }
        finally { _operation = null; }
    }

    private void Pick(int request)
    {
        if (_operation is not null) return;
        if (request is PickTree or PickDefaultOutput or PickVaultTree)
        {
            string? saved = request switch
            {
                PickTree => _preferences.LastFolder,
                PickDefaultOutput => _preferences.EncryptionOutputFolder,
                _ => VaultTree
            };
            _ = OpenFolderPicker(request, saved);
            return;
        }
        var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantPersistableUriPermission);
        intent.AddFlags(ActivityFlags.GrantWriteUriPermission);
        if (request is (PickProof or PickInspect) && VaultTree is { } initial)
            intent.PutExtra(Android.Provider.DocumentsContract.ExtraInitialUri, Uri.Parse(initial));
        intent.AddCategory(Intent.CategoryOpenable); intent.SetType("*/*"); intent.PutExtra(Intent.ExtraAllowMultiple, request != PickProof);
        if (request is (PickProof or PickInspect) && new Intent(Intent.ActionOpenDocumentTree).ResolveActivity(PackageManager!) is { } picker)
        {
            // Use the document provider UI that granted the folder, preserving the document ID on OEM pickers.
            intent.SetPackage(picker.PackageName);
            if (intent.ResolveActivity(PackageManager!) is null) intent.SetPackage(null);
        }
        StartActivityForResult(intent, request);
    }
    protected override async void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode is PickKeyFolder or PickRecoveryKey or PickRecoverySample)
        {
            try { KeyPickerResult(requestCode, resultCode, data); }
            catch (Exception error) { _keyOnReturn = _afterKeyFolder = null; _importKey = null; Error(error); }
            return;
        }
        if (requestCode == ExportCiphertext && resultCode != Result.Ok) _exportSource = null;
        if (requestCode == PickOutput && resultCode != Result.Ok) { _choosingOutput = []; return; }
        if (resultCode != Result.Ok || data is null || _operation is not null) return;
        try
        {
            if (requestCode == PickInspect) { await AcceptInspectionSelection(data); return; }
            if (requestCode == PickProof && data.Data is { } proof) { SelectProof(proof); return; }
            if (requestCode == PickVaultTree && data.Data is { } other)
            {
                var grants = data.Flags & (ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission);
                if (grants != 0)
                {
                    try { ContentResolver!.TakePersistableUriPermission(other, grants); }
                    catch (Java.Lang.SecurityException) { }
                }
                RecordEncryptionFolder(other.ToString());
                await ChangeMode(true, other.ToString(), force: true);
                return;
            }
            if (requestCode == ExportCiphertext && data.Data is { } output) { await Export(output); return; }
            if (requestCode == PickDefaultOutput && data.Data is { } dest)
            {
                var flags = data.Flags & (ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission);
                if (!flags.HasFlag(ActivityFlags.GrantWriteUriPermission)) throw new IOException("所选目录未授予写入权限。");
                ContentResolver!.TakePersistableUriPermission(dest, flags);
                SaveOutput(dest.ToString());
                return;
            }
            if (requestCode == PickOutput && data.Data is { } folder)
            {
                ContentResolver!.TakePersistableUriPermission(folder, data.Flags & (ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission));
                SaveOutput(folder.ToString());
                var inputs = _choosingOutput; _choosingOutput = [];
                if (inputs.Length > 0) ConfirmEncryption(inputs, Android.Provider.DocumentsContract.BuildDocumentUriUsingTree(folder, Android.Provider.DocumentsContract.GetTreeDocumentId(folder)), _deleteOutput, _outputWorkers);
                return;
            }
            if (requestCode == PickTree && data.Data is { } tree)
            {
                var grants = data.Flags & (ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission);
                ContentResolver!.TakePersistableUriPermission(tree, grants);
                await ScanFolder(tree, remember: true);
            }
            else
            {
                var uris = data.ClipData is { } clips ? Enumerable.Range(0, clips.ItemCount).Select(i => clips.GetItemAt(i)!.Uri!).ToArray() : data.Data is { } uri ? new[] { uri } : [];
                if (uris.Length == 0) return;
                var files = uris.Select(_documents.Media).Where(f => !f.IsEncrypted).ToArray();
                if (files.Length == 0) { _status.Text = "请到「查看密文」解锁加密文件。"; return; }
                if (requestCode == PickMedia && data.Flags.HasFlag(ActivityFlags.GrantPersistableUriPermission))
                    foreach (var uriToKeep in uris)
                        try { ContentResolver!.TakePersistableUriPermission(uriToKeep, data.Flags & (ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission)); }
                        catch (Java.Lang.SecurityException) { }
                if (requestCode == PickOriginal || (_selecting && requestCode == PickMedia)) StartSelection(files);
                else if (requestCode == PickMedia)
                {
                    Add(files);
                    if (files.Length == 1) await Play(files[0]);
                    else if (_password.Length == 0 && files.Any(s => s.IsEncrypted)) await UnlockVisibleFiles();
                    else if (_password.Length > 0 && files.Any(s => s.IsEncrypted)) await UnlockCurrentSelection();
                }
            }
        }
        catch (OperationCanceledException) { if (!_destroyed) _status.Text = "已取消。"; }
        catch (Exception error) { Error(error); }
    }
    private void Add(IEnumerable<MediaSource> sources)
    {
        var ids = _adapter.Items.Select(s => s.Id).ToHashSet();
        foreach (var source in sources)
        {
            if (source.IsEncrypted) _encryptedFiles[source.Id] = source;
            else if (ids.Add(source.Id)) _adapter.Items.Add(source);
        }
        _adapter.NotifyDataSetChanged();

    }

    private bool _checkLibraryOnReturn;

    private async Task CheckCurrentLibrary()
    {
        if (_operation is not null || !_layoutReady || _away || _destroyed || _lockingVault) return;
        if (_vaultMode && !_authenticated) { _checkLibraryOnReturn = false; return; }
        _checkLibraryOnReturn = true;
        RefreshLibrary();
        using var op = new CancellationTokenSource(); _operation = op;
        int visit = _visit;
        try
        {
            var files = _vaultMode ? _encryptedFiles.Values.ToArray() : _adapter.Items.ToArray();
            var absent = await Task.Run(() =>
            {
                var ids = new HashSet<string>();
                foreach (var file in files)
                {
                    op.Token.ThrowIfCancellationRequested();
                    if (!_documents.CanReadFile(file.Id)) ids.Add(file.Id);
                }
                return ids;
            }, op.Token);
            op.Token.ThrowIfCancellationRequested();
            if (_destroyed || _away || visit != _visit || absent.Count == 0) return;
            CancelPreviews();
            if (_currentSource is { } current && absent.Contains(current.Id)) await Stop();
            if (_destroyed || _away || visit != _visit) return;
            _adapter.Items.RemoveAll(f => absent.Contains(f.Id));
            _selected.ExceptWith(absent);
            _failedFiles.RemoveAll(f => absent.Contains(f.File.Id));
            foreach (var id in absent) _encryptedFiles.Remove(id);
            _adapter.NotifyDataSetChanged();
            _status.Text = "列表已刷新，已隐藏删除或暂时无法访问的文件。";
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!_destroyed && !_away) Error(error); }
        finally
        {
            if (visit == _visit) _checkLibraryOnReturn = false;
            _operation = null;
            if (!_destroyed) RefreshLibrary();
        }
    }

    private async Task ScanFolder(Uri tree, bool remember)
    {
        using var op = new CancellationTokenSource(); _operation = op;
        CancelPreviews(); _progress.Visibility = ViewStates.Visible;
        if (_selecting) EndSelection();
        _scannedTree = null; _adapter.Items.Clear(); _encryptedFiles.Clear();
        _adapter.NotifyDataSetChanged();
        try
        {
            var sources = await Task.Run(() => _documents.ScanTree(tree, true, op.Token, encrypted: false)
                .OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Id, StringComparer.Ordinal).ToList(), op.Token);
            op.Token.ThrowIfCancellationRequested();
            if (_destroyed) return;
            if (remember)
            {
                var oldFolder = _preferences.LastFolder;
                if (oldFolder != tree.ToString()) await ClearUnlock();
                _preferences = _preferences with { LastFolder = tree.ToString() }; _preferences.Save(SettingsPath);
                ReleaseUnusedFolder(oldFolder);
            }
            _scannedTree = tree;
            Add(sources);
            _status.Text = "点按预览，长按多选。";
        }
        catch (OperationCanceledException) { if (!_destroyed) _status.Text = "已取消扫描。"; }
        catch (Exception e) { if (!_destroyed) _status.Text = "无法读取文件夹，请重新选择。" + e.Message; }
        finally { _operation = null; if (!_destroyed) _progress.Visibility = ViewStates.Gone; }

    }

    private async Task Export(Uri output)
    {
        var source = _exportSource; _exportSource = null; if (source is null) return;
        var inputUri = Uri.Parse(source.Id)!;
        if (inputUri.Equals(output) || (inputUri.Authority == output.Authority &&
            Android.Provider.DocumentsContract.IsDocumentUri(this, inputUri) && Android.Provider.DocumentsContract.IsDocumentUri(this, output) &&
            Android.Provider.DocumentsContract.GetDocumentId(inputUri) == Android.Provider.DocumentsContract.GetDocumentId(output)))
            throw new IOException("导出位置与原文件相同。请选择其他文件名或文件夹。");
        using var op = new CancellationTokenSource(); _operation = op;
        try
        {
            _status.Text = "正在导出密文，不进行解密…";
            using var input = source.Open();
            using var destination = ContentResolver!.OpenOutputStream(output, "wt") ?? throw new IOException("无法写入导出位置。");
            await input.CopyToAsync(destination, 1024 * 1024, op.Token); await destination.FlushAsync(op.Token);
            if (!_destroyed) _status.Text = "密文副本已导出。";
        }
        finally { _operation = null; }
    }

    private async Task Unlock(char[] typed)
    {
        if (_away || _lockingVault || _operation is not null || !_vaultMode || VaultTree is not { } folder)
        {
            Array.Clear(typed);
            return;
        }
        using var op = new CancellationTokenSource(); _operation = op;
        try
        {
            await ClearUnlock();
            _encryptedFiles.Clear();
            op.Token.ThrowIfCancellationRequested();
            var picked = _inspectionUris; _inspectionUris = null;
            if (_destroyed || (picked is null && !await VerifyDirectory(folder, typed, op.Token))) return;
            op.Token.ThrowIfCancellationRequested();
            _status.Text = "正在读取已验证的目录…";
            var tree = Uri.Parse(folder)!;
            var candidates = await Task.Run(() => (picked is null ? _documents.ScanTree(tree, true, op.Token, encrypted: true) : InspectPicked(tree, picked, op.Token))
                .OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray(), op.Token);
            op.Token.ThrowIfCancellationRequested();
            foreach (var file in candidates) _encryptedFiles[file.Id] = file;
            _scannedTree = picked is null ? tree : null;
            _password = typed;
            _keyCache = new();
            await RevealEncrypted(op.Token);
            op.Token.ThrowIfCancellationRequested();
            if (_adapter.Items.Any(f => f.IsEncrypted))
            {
                _cache = await Task.Run(() => new PreviewCache(Path.Combine(DataPath, "previews"), typed), op.Token);
                op.Token.ThrowIfCancellationRequested();
                _previews = new(MediaEngine(), _cache, _keyCache);
            }
            _authenticated = true;
            _adapter.NotifyDataSetChanged();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { Error(error); }
        finally
        {
            try
            {
                if (!_authenticated && !_destroyed && ReferenceEquals(typed, _password))
                {
                    _encryptedFiles.Clear();
                    await ClearUnlock();
                }
            }
            finally
            {
                if (!ReferenceEquals(typed, _password)) Array.Clear(typed);
                _operation = null;
                if (!_destroyed) RefreshLibrary();
            }
        }
    }
    private async Task ClearUnlock()
    {
        _authenticated = false; _failedFiles.Clear(); _previews = null;
        CancelPreviews();
        _adapter.Items.RemoveAll(s => s.IsEncrypted);
        if (_currentSource?.IsEncrypted == true) await Stop();
        await Task.WhenAll(_pending.ToArray());
        _cache?.Dispose(); _cache = null;
        _keyCache?.Dispose(); _keyCache = null;
        Array.Clear(_password); _password = [];
        _adapter.NotifyDataSetChanged();
    }
    private void RequestPreview(MediaAdapter.Holder holder, MediaSource source)
    {
        if (_destroyed || _playerExpanded || (source.IsEncrypted && (_away || _lockingVault))) return;
        if (source.IsEncrypted && (_previews is null || _password.Length == 0)) return;
        _pending.RemoveAll(t => t.IsCompleted); var task = source.IsEncrypted ? LoadPreview(holder, source) : PlainPreview(holder, source); _pending.Add(task);
    }
    private async Task LoadPreview(MediaAdapter.Holder holder, MediaSource source)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_previewCts.Token, holder.Cancellation!.Token);
        var token = linked.Token; var service = _previews!; var secret = _password;
        try
        {
            var preview = await service.GetAsync(source, secret, token);
            if (_destroyed || token.IsCancellationRequested || holder.SourceId != source.Id)
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(preview.Pixels);
                return;
            }
            holder.PreviewReady = true;
            holder.Detail.Text = $"{Format(preview.DurationMs)} · {(preview.Kind == "audio" ? "音频" : "视频")} · {source.Size / 1048576.0:F1} MiB";
            if (preview.Pixels.Length > 0)
            {
                var bitmap = Bitmap.CreateBitmap(preview.Width, preview.Height, Bitmap.Config.Argb8888!)!;
                using var buffer = Java.Nio.ByteBuffer.Wrap(preview.Pixels)!; bitmap.CopyPixelsFromBuffer(buffer);
                holder.Image.SetScaleType(ImageView.ScaleType.CenterCrop); holder.Image.SetImageBitmap(bitmap); holder.Bitmap = bitmap; System.Security.Cryptography.CryptographicOperations.ZeroMemory(preview.Pixels);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (!_destroyed && !token.IsCancellationRequested && holder.SourceId == source.Id) holder.Detail.Text = "密码不同、来源不支持定位或预览失败"; }
    }
    private async Task Play(MediaSource source, long? startTimeMs = null)
    {
        if (_destroyed || _operation is not null || (source.IsEncrypted && (_away || _lockingVault))) return;
        if (source.IsEncrypted && !_adapter.Items.Any(s => s.Id == source.Id && s.IsEncrypted))
        {
            if (_password.Length > 0) await UnlockCurrentSelection();
            if (!_adapter.Items.Any(s => s.Id == source.Id && s.IsEncrypted)) await UnlockVisibleFiles();
            if (_destroyed || !_adapter.Items.Any(s => s.Id == source.Id && s.IsEncrypted)) return;
        }
        SavePosition();
        _historyKey = null;
        using var op = new CancellationTokenSource(); _operation = _openingPlayback = op; CancelPreviews();
        try
        {
            _playback ??= new(MediaEngine()) { Preferences = _preferences };
            _video.MediaPlayer = _playback.Player;
            source = _adapter.Items.FirstOrDefault(s => s.Id == source.Id) ?? source;
            string key = await Task.Run(() => HistoryKey(source), op.Token);
            op.Token.ThrowIfCancellationRequested();
            long start = startTimeMs ?? Math.Max(0, PositionFor(key));
            if (_currentSource?.Id != source.Id) _knownLength = 0;
            CancelScrub();
            _pendingSeekProgress = null;
            _seekReadyDeadline = SystemClock.UptimeMillis() + 15000;
            _seek.Enabled = true;
            _seek.Progress = 0;
            _videoGeometryKnown = false;
            _currentSource = source;
            _playingTitle.Text = source.DisplayName;
            ShowPlayer();
            // The encrypted preview decoder stops asynchronously and shares the VLC engine.
            // Release it before the foreground player opens the selected media.
            await Task.WhenAll(_pending.ToArray());
            op.Token.ThrowIfCancellationRequested();
            await _playback.PlayAsync(source, _password, op.Token, start, _keyCache);
            op.Token.ThrowIfCancellationRequested();
            if (_restartTarget is { } latest && latest != start) _playback.Player.Time = latest;
            if (!_destroyed)
            {
                _status.Text = source.DisplayName + (start > 0 ? $" · 从 {Format(start)} 继续播放" : " · 正在播放");
                BeginHistory(key, source, _restartTarget ?? start);
            }
        }
        catch (OperationCanceledException) when (op.IsCancellationRequested)
        {
            _currentSource = null;
            if (!_destroyed) ShowLibrary();
        }
        catch (Exception error) { _currentSource = null; ShowLibrary(); Error(error); }
        finally { _restartTarget = null; _openingPlayback = null; _operation = null; }
    }
    private async Task Stop()
    {
        if (_destroyed) return;
        SavePosition();
        _historyKey = null;
        _openingPlayback?.Cancel();
        _pendingSeekProgress = null;
        _currentSource = null;
        _knownLength = 0;
        ShowLibrary();
        try
        {
            if (_playback is not null) await _playback.StopAsync();
            if (!_destroyed && _currentSource is null) _status.Text = "已停止播放";
        }
        catch (Exception error) { if (!_destroyed) Error(error); }
    }
    private void Tick()
    {
        if (_destroyed) return;
        if (_checkLibraryOnReturn && _resumed && HasWindowFocus && _dialogs.Count == 0)
            _ = CheckCurrentLibrary();
        _cancelTask.Visibility = _operation is null ? ViewStates.Gone : ViewStates.Visible;
        if (_playback is not null)
        {
            var playing = _playback.Player.IsPlaying;
            if (SystemClock.UptimeMillis() >= _nextHistorySave)
            {
                _nextHistorySave = SystemClock.UptimeMillis() + 3000;
                SavePosition();
            }
            ApplyPendingSeek();
            if (_wasPlaying != playing)
            {
                _playToggle.SetImageDrawable(new PlayerIcon(playing ? PlayerSymbol.Pause : PlayerSymbol.Play, Color.White, Dp(22)));
            }
            if (_wasPlaying && !playing) _adapter.NotifyDataSetChanged();
            _wasPlaying = playing;
            if (_playerExpanded)
            {
                if (_operation is null) ReadVideoGeometry();
                TickPlayer(playing);
            }
            if (_playback.InputError is { } error) Error(error);
        }
        _handler.PostDelayed(Tick, 250);
    }
    private static string Format(long ms) => ms <= 0 ? "00:00" : TimeSpan.FromMilliseconds(ms).ToString(ms >= 3600000 ? @"hh\:mm\:ss" : @"mm\:ss");
    private void CancelPreviews() { _previewCts.Cancel(); _previewCts.Dispose(); _previewCts = new(); }
    private void Error(Exception e) { if (!_destroyed) _status.Text = e is System.Security.Cryptography.CryptographicException ? "密码错误或密文损坏。" : e.Message; }
    // The document picker and the home screen can destroy the native SurfaceView.
    // Rebind the VLC output when this activity becomes visible again.
    private int _suspendedVideoTrack = -1;

    protected override void OnStart()
    {
        base.OnStart();
        if (!_layoutReady || _playback is null || _currentSource is null) return;
        _video.MediaPlayer = _playback.Player;
        if (_suspendedVideoTrack >= 0)
        {
            _playback.Player.SetVideoTrack(_suspendedVideoTrack);
            _suspendedVideoTrack = -1;
        }
    }

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        if (!_layoutReady) return;
        UpdatePrivacyCurtain();
        if (hasFocus) PromptAfterReturn();
        else ProtectOnFocusLoss();
        if (!hasFocus && !_destroyed && _startHold is not null) CancelScrub();
        if (!hasFocus || _destroyed || _playback is null) return;
        if (_playerExpanded) UpdatePresentation();
        // Reattached output needs the measured size even when no layout bounds changed.
        _video.Post(_video.TriggerLayoutChangeListener);
    }

    protected override void OnStop()
    {
        if (_playback is { HasMedia: true } && _playback.Player.VideoTrack >= 0)
        {
            _suspendedVideoTrack = _playback.Player.VideoTrack;
            _playback.Player.SetVideoTrack(-1);
        }
        if (_video is not null) _video.MediaPlayer = null;
        base.OnStop();
    }

    protected override void OnPause()
    {
        _resumed = false;
        if (_layoutReady)
        {
            _checkLibraryOnReturn = true;
            RefreshLibrary();
            LeavePrivateScreen(); SavePosition(); CancelScrub();
            if (_playback?.Player.IsPlaying == true) _playback.Player.SetPause(true);
        }
        base.OnPause();
    }
    protected override void OnDestroy()
    {
        SavePosition(); _destroyed = true; if (_layoutReady) CancelScrub(); _operation?.Cancel(); CancelPreviews(); _handler.RemoveCallbacksAndMessages(null); _ = Shutdown(); base.OnDestroy();
    }
    private async Task Shutdown()
    {
        while (_operation is not null) await Task.Delay(50);
        await Task.WhenAll(_pending.ToArray());
        if (_playback is not null) { await _playback.StopAsync(); _video.MediaPlayer = null; await _playback.DisposeAsync(); } _video?.Dispose(); _cache?.Dispose(); _keyCache?.Dispose(); _keyCache = null; _vlc?.Dispose(); Array.Clear(_password); _handler.Dispose();
    }
}
