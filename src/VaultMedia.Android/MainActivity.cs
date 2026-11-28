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
    private DocumentAccess _documents = null!; private VideoView _video = null!; private MediaAdapter _adapter = null!; private ListView _list = null!;
    private TextView _status = null!, _clock = null!; private EditText _passwordBox = null!; private Button _back = null!, _forward = null!, _import = null!;
    private SeekBar _seek = null!; private ProgressBar _progress = null!;
    private LinearLayout _passwordRow = null!;
    private MediaSource? _exportSource;
    private readonly Dictionary<string, MediaSource> _encryptedFiles = [];
    private readonly SemaphoreSlim _previewWorker = new(1);
    private readonly Handler _handler = new(Looper.MainLooper!); private readonly List<Task> _pending = [];
    private CancellationTokenSource _previewCts = new(); private CancellationTokenSource? _operation;
    private char[] _password = []; private bool _destroyed, _dragging; private PlaybackPreferences _preferences = new();
    private bool _wasPlaying;
    private LinearLayout _appBar = null!, _navigation = null!, _playerPane = null!, _miniPlayer = null!;
    private FrameLayout _libraryPane = null!;
    private View _emptyState = null!;
    private TextView _libraryCount = null!, _playingTitle = null!, _miniTitle = null!;
    private ImageButton _playToggle = null!, _miniToggle = null!;
    private Button _cancelTask = null!, _folderButton = null!;
    private MediaSource? _currentSource;
    private bool _playerExpanded;
    private bool _controlsVisible = true;
    private View[] _playerControls = [];
    private View _statusRow = null!;
    private ImageButton _previous = null!, _next = null!;
    private string _query = "";
    private string DataPath => FilesDir!.AbsolutePath; private string SettingsPath => Path.Combine(DataPath, "settings.json");

    protected override async void OnCreate(Bundle? saved)
    {
        base.OnCreate(saved);
        VaultMedia.Core.PasswordKeyDerivation.Pbkdf2Sha256 = AndroidPasswordKey.Derive;
        _preferences = PlaybackPreferences.Load(SettingsPath); _documents = new(ContentResolver!);
        _adapter = new(this, RequestPreview, file => { if (_selecting) ToggleSelected(file); else BeginExport(file); }); _adapter.Changed += RefreshLibrary; BuildLayout();
        try
        {
            LibVLCSharp.Shared.Core.Initialize(); _vlc = new("--no-video-title-show", "--no-osd", "--no-snapshot-preview", "--avcodec-hw=any");
            _playback = new(_vlc) { Preferences = _preferences };
            Directory.CreateDirectory(Path.Combine(DataPath, "media")); Add(FolderScanner.Scan(Path.Combine(DataPath, "media"), true));
            _handler.PostDelayed(Tick, 250);
            if (_preferences.LastFolder is { } savedFolder && Uri.Parse(savedFolder) is { } tree)
                await ScanFolder(tree, remember: false);
        }
        catch (Exception error) { Error(error); }
    }

    private static readonly Color Accent = Color.Rgb(239, 121, 0), Ink = Color.Rgb(42, 44, 48), Muted = Color.Rgb(120, 125, 132);

    private void BuildLayout()
    {
        var root = new LinearLayout(this) { Orientation = Android.Widget.Orientation.Vertical }; root.SetBackgroundColor(Color.White);
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(35)) Window!.SetDecorFitsSystemWindows(false);
            root.SetOnApplyWindowInsetsListener(new MediaInsets());
        }
        _appBar = new LinearLayout(this) { Orientation = Android.Widget.Orientation.Horizontal }; _appBar.SetGravity(GravityFlags.CenterVertical); _appBar.SetPadding(Dp(18), 0, Dp(6), 0);
        var brand = new ImageView(this); brand.SetImageDrawable(new PlayerIcon(PlayerSymbol.Play, Accent, Dp(24))); _appBar.AddView(brand, new LinearLayout.LayoutParams(Dp(25), Dp(25)));
        var titles = new LinearLayout(this) { Orientation = Android.Widget.Orientation.Vertical }; titles.SetPadding(Dp(12), 0, 0, 0);
        var heading = Label("媒体库", 21); heading.SetTypeface(null, TypefaceStyle.Bold); titles.AddView(heading); titles.AddView(Label("VaultMedia", 11, Muted));
        _appBar.AddView(titles, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));
        _appBar.AddView(IconButton(PlayerSymbol.File, "打开媒体文件", () => Pick(PickMedia)));
        _appBar.AddView(IconButton(PlayerSymbol.Lock, "文件密码", () => { _passwordRow.Visibility = _passwordRow.Visibility == ViewStates.Visible ? ViewStates.Gone : ViewStates.Visible; }));
        root.AddView(_appBar, new LinearLayout.LayoutParams(-1, Dp(68)));

        _passwordRow = new LinearLayout(this) { Orientation = Android.Widget.Orientation.Horizontal, Visibility = ViewStates.Gone };
        _passwordRow.SetPadding(Dp(16), Dp(4), Dp(16), Dp(10));
        _passwordBox = new EditText(this) { Hint = "输入文件密码", TextSize = 14, InputType = InputTypes.ClassText | InputTypes.TextVariationPassword, ImportantForAutofill = ImportantForAutofill.NoExcludeDescendants };
        _passwordBox.SetSingleLine(true); _passwordBox.SetTextColor(Ink); _passwordBox.SetHintTextColor(Muted);
        _passwordRow.AddView(_passwordBox, new LinearLayout.LayoutParams(0, Dp(48), 1));
        _passwordRow.AddView(Button("解锁", () => _ = Unlock(), true), new LinearLayout.LayoutParams(Dp(72), Dp(48)));
        _passwordRow.AddView(Button("指纹", FingerprintOptions), new LinearLayout.LayoutParams(Dp(66), Dp(48)));
        root.AddView(_passwordRow);

        var body = new FrameLayout(this);
        _playerPane = new LinearLayout(this) { Orientation = Android.Widget.Orientation.Vertical }; _playerPane.SetBackgroundColor(Color.White);
        var playerHeader = new LinearLayout(this) { Orientation = Android.Widget.Orientation.Horizontal }; playerHeader.SetGravity(GravityFlags.CenterVertical);
        playerHeader.AddView(IconButton(PlayerSymbol.Chevron, "返回媒体库", ShowLibrary)); _playingTitle = Label(_currentSource?.DisplayName ?? "正在播放", 14); _playingTitle.SetSingleLine(true); _playingTitle.Ellipsize = TextUtils.TruncateAt.End;
        playerHeader.AddView(_playingTitle, new LinearLayout.LayoutParams(0, Dp(48), 1)); _playerPane.AddView(playerHeader);
        var videoSurface = new FrameLayout(this); videoSurface.SetBackgroundColor(Color.Black);
        _video = new VideoView(this);
        videoSurface.AddView(_video, new FrameLayout.LayoutParams(-1, -1)); _playerPane.AddView(videoSurface, new LinearLayout.LayoutParams(-1, 0, 1));
        var tapArea = new View(this) { ContentDescription = "显示或隐藏播放控件" };
        tapArea.Click += (_, _) => { _controlsVisible = !_controlsVisible; UpdatePresentation(); };
        videoSurface.AddView(tapArea, new FrameLayout.LayoutParams(-1, -1));
        _seek = new SeekBar(this) { Max = 1000, ContentDescription = "播放进度" }; _seek.ProgressTintList = ColorStateList.ValueOf(Accent); _seek.ThumbTintList = ColorStateList.ValueOf(Accent);
        _seek.StartTrackingTouch += (_, _) => _dragging = true;
        _seek.StopTrackingTouch += (_, _) => { _dragging = false; if (_playback?.Player.IsSeekable == true) _playback.Player.Position = _seek.Progress / 1000f; }; _playerPane.AddView(_seek, new LinearLayout.LayoutParams(-1, Dp(30)));
        var controls = new LinearLayout(this) { Orientation = Android.Widget.Orientation.Horizontal }; controls.SetGravity(GravityFlags.Center);
        _back = Button($"−{_preferences.SeekSeconds} s", () => _playback?.Skip(-1)); _forward = Button($"+{_preferences.SeekSeconds} s", () => _playback?.Skip(1));
        _previous = IconButton(PlayerSymbol.Previous, "上一项", () => PlayAdjacent(-1)); controls.AddView(_previous);
        controls.AddView(_back, new LinearLayout.LayoutParams(Dp(68), Dp(48)));
        _playToggle = IconButton(PlayerSymbol.Play, "播放或暂停", () => _playback?.Pause(), true); controls.AddView(_playToggle);
        controls.AddView(_forward, new LinearLayout.LayoutParams(Dp(68), Dp(48)));
        _next = IconButton(PlayerSymbol.Next, "下一项", () => PlayAdjacent(1)); controls.AddView(_next);
        playerHeader.AddView(IconButton(PlayerSymbol.Stop, "停止播放", () => _ = Stop())); _playerPane.AddView(controls);
        var options = new LinearLayout(this) { Orientation = Android.Widget.Orientation.Horizontal }; options.SetPadding(Dp(16), 0, Dp(12), Dp(8)); options.SetGravity(GravityFlags.CenterVertical);
        _clock = Label("00:00 / 00:00", 11, Muted); options.AddView(_clock, new LinearLayout.LayoutParams(0, Dp(48), 1));
        var speed = new Spinner(this) { ContentDescription = "播放倍速" }; speed.Adapter = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleSpinnerDropDownItem, PlaybackPreferences.Rates.Select(x => $"{x:0.##}×").ToArray());
        speed.SetSelection(Array.IndexOf(PlaybackPreferences.Rates, _preferences.Rate)); speed.ItemSelected += (_, e) =>
        {
            var rate = PlaybackPreferences.Rates[e.Position];
            if (_playback is not null && !_playback.SetRate(rate)) { _status.Text = "该媒体不支持所选倍速。"; return; }
            _preferences = _preferences with { Rate = rate }; _preferences.Save(SettingsPath);
        };
        options.AddView(speed, new LinearLayout.LayoutParams(Dp(86), Dp(48)));
        var skip = new Spinner(this) { ContentDescription = "快进后退秒数" }; skip.Adapter = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleSpinnerDropDownItem, new[] { "5 秒", "10 秒", "15 秒" }); skip.SetSelection(Array.IndexOf(PlaybackPreferences.SeekSteps, _preferences.SeekSeconds));
        skip.ItemSelected += (_, e) => { var n = PlaybackPreferences.SeekSteps[e.Position]; _preferences = _preferences with { SeekSeconds = n }; if (_playback is not null) _playback.Preferences = _preferences; _back.Text = $"−{n} s"; _forward.Text = $"+{n} s"; _preferences.Save(SettingsPath); };
        options.AddView(skip, new LinearLayout.LayoutParams(Dp(84), Dp(48))); _playerPane.AddView(options);
        _playerControls = [playerHeader, _seek, controls, options];

        _libraryPane = new FrameLayout(this) { Clickable = true };
        _libraryPane.SetBackgroundColor(Color.White);
        var library = new LinearLayout(this) { Orientation = Android.Widget.Orientation.Vertical };
        var searchRow = new LinearLayout(this) { Orientation = Android.Widget.Orientation.Horizontal }; searchRow.SetGravity(GravityFlags.CenterVertical); searchRow.SetPadding(Dp(18), Dp(4), Dp(18), Dp(8));
        var searchIcon = new ImageView(this); searchIcon.SetImageDrawable(new PlayerIcon(PlayerSymbol.Search, Muted, Dp(20))); searchRow.AddView(searchIcon, new LinearLayout.LayoutParams(Dp(24), Dp(24)));
        var search = new EditText(this) { Hint = "搜索媒体库", Text = _query, TextSize = 14, Background = null, ContentDescription = "搜索媒体库" }; search.SetSingleLine(true); search.SetTextColor(Ink); search.SetHintTextColor(Muted); search.SetPadding(Dp(10), 0, 0, 0);
        search.TextChanged += (_, _) => { _query = search.Text ?? ""; _adapter.SetQuery(_query); };
        searchRow.AddView(search, new LinearLayout.LayoutParams(0, Dp(48), 1)); library.AddView(searchRow);
        var section = new LinearLayout(this) { Orientation = Android.Widget.Orientation.Horizontal }; section.SetPadding(Dp(18), Dp(4), Dp(18), Dp(10)); section.SetGravity(GravityFlags.CenterVertical);
        var sectionLabel = Label("全部媒体", 14, Accent); sectionLabel.SetTypeface(null, TypefaceStyle.Bold); section.AddView(sectionLabel, new LinearLayout.LayoutParams(0, Dp(28), 1)); _libraryCount = Label("0 项", 12, Muted); section.AddView(_libraryCount); library.AddView(section);
        _list = new ListView(this) { Adapter = _adapter, DividerHeight = 0, Background = null }; _list.SetClipToPadding(false); _list.SetPadding(0, 0, 0, Dp(12));
        _list.ItemClick += (_, e) => { var file = _adapter[e.Position]; if (_selecting) ToggleSelected(file); else _ = Play(file); };
        _list.ItemLongClick += (_, e) => { if (_selecting) ToggleSelected(_adapter[e.Position]); else BeginExport(_adapter[e.Position]); e.Handled = true; };
        var listArea = new FrameLayout(this); listArea.AddView(_list, new FrameLayout.LayoutParams(-1, -1));
        var empty = new LinearLayout(this) { Orientation = Android.Widget.Orientation.Vertical }; empty.SetGravity(GravityFlags.Center); empty.SetPadding(Dp(28), Dp(20), Dp(28), Dp(20));
        var emptyIcon = new ImageView(this); emptyIcon.SetImageDrawable(new PlayerIcon(PlayerSymbol.Folder, Color.Rgb(201, 205, 210), Dp(56))); empty.AddView(emptyIcon, new LinearLayout.LayoutParams(Dp(60), Dp(60)));
        var emptyTitle = Label("添加你的媒体", 19); emptyTitle.Gravity = GravityFlags.Center; emptyTitle.SetPadding(0, Dp(20), 0, Dp(8)); empty.AddView(emptyTitle);
        var emptyDetail = Label("普通音视频可直接播放；已有的加密文件用文件密码解锁。", 13, Muted); emptyDetail.Gravity = GravityFlags.Center; emptyDetail.SetPadding(0, 0, 0, Dp(16)); empty.AddView(emptyDetail);
        empty.AddView(Button("选择媒体文件夹", () => Pick(PickTree), true)); _emptyState = empty; listArea.AddView(empty, new FrameLayout.LayoutParams(-1, -1));
        library.AddView(listArea, new LinearLayout.LayoutParams(-1, 0, 1)); _libraryPane.AddView(library, new FrameLayout.LayoutParams(-1, -1));
        body.AddView(_playerPane, new FrameLayout.LayoutParams(-1, -1));
        body.AddView(_libraryPane, new FrameLayout.LayoutParams(-1, -1));
        root.AddView(body, new LinearLayout.LayoutParams(-1, 0, 1));

        _miniPlayer = new LinearLayout(this) { Orientation = Android.Widget.Orientation.Horizontal }; _miniPlayer.SetGravity(GravityFlags.CenterVertical); _miniPlayer.SetPadding(Dp(18), 0, Dp(8), 0); _miniPlayer.SetBackgroundColor(Color.Rgb(255, 246, 236));
        _miniTitle = Label(_currentSource?.DisplayName ?? "", 13); _miniTitle.SetSingleLine(true); _miniTitle.Ellipsize = TextUtils.TruncateAt.End; _miniPlayer.AddView(_miniTitle, new LinearLayout.LayoutParams(0, Dp(56), 1));
        _miniToggle = IconButton(PlayerSymbol.Play, "播放或暂停", () => _playback?.Pause()); _miniPlayer.AddView(_miniToggle); _miniPlayer.Click += (_, _) => ShowPlayer(); root.AddView(_miniPlayer);
        _progress = new ProgressBar(this, null, Android.Resource.Attribute.ProgressBarStyleHorizontal) { Max = 100, Visibility = ViewStates.Gone }; _progress.ProgressTintList = ColorStateList.ValueOf(Accent); root.AddView(_progress, new LinearLayout.LayoutParams(-1, Dp(3)));
        _status = Label("点按媒体播放，或点「多选加密」选择文件。", 11, Muted); _status.SetPadding(Dp(18), Dp(5), Dp(18), Dp(5)); _status.SetMaxLines(2);
        var statusRow = new LinearLayout(this) { Orientation = Android.Widget.Orientation.Horizontal }; statusRow.SetGravity(GravityFlags.CenterVertical);
        _statusRow = statusRow;
        statusRow.AddView(_status, new LinearLayout.LayoutParams(0, -2, 1)); _cancelTask = Button("取消", () => { if (_selecting) EndSelection(); else _operation?.Cancel(); }); _cancelTask.Visibility = ViewStates.Gone;
        statusRow.AddView(_cancelTask, new LinearLayout.LayoutParams(Dp(72), Dp(48))); root.AddView(statusRow);
        _navigation = new LinearLayout(this) { Orientation = Android.Widget.Orientation.Horizontal }; _navigation.SetBackgroundColor(Color.Rgb(250, 250, 250));
        _navigation.AddView(NavigationButton("媒体库", PlayerSymbol.List, ShowLibrary, true), new LinearLayout.LayoutParams(0, Dp(64), 1));
        _folderButton = NavigationButton("选择文件夹", PlayerSymbol.Folder, () => Pick(_selecting ? PickOriginal : PickTree));
        _navigation.AddView(_folderButton, new LinearLayout.LayoutParams(0, Dp(64), 1));
        _import = NavigationButton("多选加密", PlayerSymbol.Import, SelectForEncryption); _navigation.AddView(_import, new LinearLayout.LayoutParams(0, Dp(64), 1)); root.AddView(_navigation);
        SetContentView(root); root.RequestApplyInsets(); _adapter.SetQuery(_query); RefreshLibrary(); UpdatePresentation();
    }
    private void BeginExport(MediaSource source)
    {
        if (_operation is not null) return;
        if (!source.IsEncrypted) { StartSelection([source]); return; }
        _exportSource = source;
        var export = new Intent(Intent.ActionCreateDocument); export.AddCategory(Intent.CategoryOpenable); export.SetType("application/octet-stream"); export.PutExtra(Intent.ExtraTitle, source.DisplayName); export.AddFlags(ActivityFlags.GrantWriteUriPermission); StartActivityForResult(export, ExportCiphertext);
    }
    private void RefreshLibrary()
    {
        if (_emptyState is null) return; _libraryCount.Text = $"{_adapter.Count} 项";
        _emptyState.Visibility = _adapter.Items.Count == 0 ? ViewStates.Visible : ViewStates.Gone;
        if (_adapter.Items.Count > 0 && _adapter.Count == 0) _libraryCount.Text = "没有匹配项";
        UpdateTrackButtons();
    }
    private void ShowLibrary() { _playerExpanded = false; UpdatePresentation(); _adapter.NotifyDataSetChanged(); }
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
        _playerExpanded = true;
        _controlsVisible = true;
        UpdatePresentation();
    }
    public override void OnBackPressed()
    {
        if (_selecting) EndSelection();
        else if (_playerExpanded) ShowLibrary();
        else if (OperatingSystem.IsAndroidVersionAtLeast(33)) FinishAfterTransition();
        else base.OnBackPressed();
    }
    private void UpdateTrackButtons()
    {
        if (_import is not null) _import.Text = _selecting ? $"确认 ({_selected.Count})" : "多选加密";
        if (_folderButton is not null) _folderButton.Text = _selecting ? "添加文件" : "选择文件夹";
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
        // Keep VLC's native surface attached while the library covers a playing video.
        _playerPane.ImportantForAccessibility = _playerExpanded ? ImportantForAccessibility.Auto : ImportantForAccessibility.NoHideDescendants;
        _libraryPane.Visibility = _playerExpanded ? ViewStates.Gone : ViewStates.Visible;
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            var bars = WindowInsets.Type.SystemBars();
            if (_playerExpanded) Window!.InsetsController?.Hide(bars);
            else Window!.InsetsController?.Show(bars);
        }
        else Window!.DecorView.SystemUiFlags = _playerExpanded
            ? SystemUiFlags.Fullscreen | SystemUiFlags.HideNavigation | SystemUiFlags.ImmersiveSticky : SystemUiFlags.LightStatusBar | SystemUiFlags.LightNavigationBar;
        foreach (var control in _playerControls) control.Visibility = _controlsVisible ? ViewStates.Visible : ViewStates.Gone;
        if (_playerExpanded) _passwordRow.Visibility = ViewStates.Gone;
        _statusRow.Visibility = _playerExpanded ? ViewStates.Gone : ViewStates.Visible;
        UpdateTrackButtons();
        _miniPlayer.Visibility = !_playerExpanded && _currentSource is not null ? ViewStates.Visible : ViewStates.Gone;
        _appBar.Visibility = _playerExpanded ? ViewStates.Gone : ViewStates.Visible;
        _navigation.Visibility = _playerExpanded ? ViewStates.Gone : ViewStates.Visible;
    }
    private GradientDrawable Surface(Color fill, float radius = 5)
    { var drawable = new GradientDrawable(); drawable.SetColor(fill); drawable.SetCornerRadius(Dp((int)radius)); return drawable; }
    private Button Button(string label, Action action, bool primary = false)
    {
        var button = new Button(this) { Text = label, TextSize = 13 }; button.SetAllCaps(false);
        button.SetPadding(Dp(16), 0, Dp(16), 0); button.SetMinWidth(0); button.SetMinimumWidth(0); button.SetMinimumHeight(Dp(48));
        button.SetTextColor(primary ? Color.White : Ink); button.Background = new RippleDrawable(ColorStateList.ValueOf(Color.Rgb(255, 219, 182)), Surface(primary ? Accent : Color.Transparent), null);
        button.Click += (_, _) => action(); return button;
    }
    private ImageButton IconButton(PlayerSymbol symbol, string label, Action action, bool primary = false)
    {
        var button = new ImageButton(this) { ContentDescription = label }; button.SetPadding(Dp(13), Dp(13), Dp(13), Dp(13));
        button.SetImageDrawable(new PlayerIcon(symbol, primary ? Color.White : Ink, Dp(22)));
        button.Background = new RippleDrawable(ColorStateList.ValueOf(Color.Rgb(255, 219, 182)), Surface(primary ? Accent : Color.Transparent, primary ? 24 : 5), null);
        button.LayoutParameters = new LinearLayout.LayoutParams(Dp(48), Dp(48)); button.Click += (_, _) => action(); return button;
    }
    private Button NavigationButton(string text, PlayerSymbol symbol, Action action, bool selected = false)
    {
        var button = Button(text, action); button.TextSize = 11; button.SetTextColor(selected ? Accent : Muted);
        var icon = new PlayerIcon(symbol, selected ? Accent : Muted, Dp(22)); icon.SetBounds(0, 0, Dp(22), Dp(22)); button.SetCompoundDrawables(null, icon, null, null); button.CompoundDrawablePadding = Dp(4); button.SetPadding(0, Dp(9), 0, Dp(5)); return button;
    }
    private TextView Label(string text, int size, Color? color = null)
    { var view = new TextView(this) { Text = text, TextSize = size, Gravity = GravityFlags.CenterVertical }; view.SetTextColor(color ?? Ink); return view; }
    private int Dp(int n) => (int)(n * Resources!.DisplayMetrics!.Density);

    private void Pick(int request)
    {
        if (_operation is not null) return;
        var intent = new Intent(request == PickTree ? Intent.ActionOpenDocumentTree : Intent.ActionOpenDocument);
        intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantPersistableUriPermission);
        if (request == PickTree) intent.AddFlags(ActivityFlags.GrantWriteUriPermission);
        if (request != PickTree)
        {
            intent.AddCategory(Intent.CategoryOpenable); intent.SetType("*/*"); intent.PutExtra(Intent.ExtraAllowMultiple, true);
        }
        StartActivityForResult(intent, request);
    }
    protected override async void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == PickOutput && resultCode != Result.Ok) { _choosingOutput = []; Array.Clear(_draftPassword); _draftPassword = []; return; }
        if (resultCode != Result.Ok || data is null || _operation is not null) return;
        try
        {
            if (requestCode == ExportCiphertext && data.Data is { } output) { await Export(output); return; }
            if (requestCode == PickOutput && data.Data is { } folder)
            {
                var inputs = _choosingOutput; _choosingOutput = [];
                if (inputs.Length > 0) AskEncryptionPassword(inputs, Android.Provider.DocumentsContract.BuildDocumentUriUsingTree(folder, Android.Provider.DocumentsContract.GetTreeDocumentId(folder)));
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
                var files = uris.Select(_documents.Media).ToArray();
                if (requestCode == PickOriginal || (_selecting && requestCode == PickMedia)) StartSelection(files);
                else if (requestCode == PickMedia)
                {
                    Add(files);
                    if (files.Length == 1) await Play(files[0]);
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
        if (_encryptedFiles.Count > 0 && _password.Length == 0) _passwordRow.Visibility = ViewStates.Visible;
    }

    private async Task ScanFolder(Uri tree, bool remember)
    {
        using var op = new CancellationTokenSource(); _operation = op;
        CancelPreviews(); _progress.Visibility = ViewStates.Visible;
        try
        {
            var sources = await Task.Run(() => _documents.ScanTree(tree, true, op.Token)
                .OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Id, StringComparer.Ordinal).ToList(), op.Token);
            if (_destroyed) return;
            if (_selecting) EndSelection();
            if (remember)
            {
                var oldFolder = _preferences.LastFolder;
                if (oldFolder != tree.ToString()) await ClearUnlock();
                _preferences = _preferences with { LastFolder = tree.ToString() }; _preferences.Save(SettingsPath);
                if (oldFolder != null && oldFolder != _preferences.LastFolder && Uri.Parse(oldFolder) is { } oldTree)
                    try { ContentResolver!.ReleasePersistableUriPermission(oldTree, ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission); } catch (Java.Lang.SecurityException) { }
            }
            _adapter.Items.Clear(); _encryptedFiles.Clear();
            Add(sources);
            if (_password.Length > 0) await RevealEncrypted(op.Token);
            else _status.Text = $"普通媒体 {_adapter.Items.Count} 项，加密文件 {_encryptedFiles.Count} 项。输入文件密码可显示加密项。";
        }
        catch (OperationCanceledException) { if (!_destroyed) _status.Text = "已取消扫描。"; }
        catch (Exception e) { if (!_destroyed) _status.Text = "无法读取文件夹，请重新选择。" + e.Message; }
        finally { _operation = null; if (!_destroyed) _progress.Visibility = ViewStates.Gone; }
    }

    private async Task Export(Uri output)
    {
        var source = _exportSource; _exportSource = null; if (source is null) return;
        if (source.Id == output.ToString()) throw new IOException("请选择不同的导出位置。");
        using var op = new CancellationTokenSource(); _operation = op;
        try
        {
            _status.Text = "正在导出密文，不进行解密…";
            using var input = source.Open();
            using var destination = ContentResolver!.OpenOutputStream(output, "w") ?? throw new IOException("无法写入导出位置。");
            await input.CopyToAsync(destination, 1024 * 1024, op.Token); await destination.FlushAsync(op.Token);
            if (!_destroyed) _status.Text = "密文已导出，可复制到 Windows 用相同密码播放。";
        }
        finally { _operation = null; }
    }

    private async Task Unlock(char[]? devicePassword = null)
    {
        if (_vlc is null || _operation is not null) return;
        var typed = devicePassword ?? (_passwordBox.Text ?? "").ToCharArray(); _passwordBox.Text = "";
        if (typed.Length == 0) { _status.Text = "请输入文件密码。"; return; }

        using var op = new CancellationTokenSource(); _operation = op;
        try
        {
            await ClearUnlock();
            _password = typed;
            var secret = _password; _cache = await Task.Run(() => new PreviewCache(Path.Combine(DataPath, "previews"), secret));
            if (_destroyed) { _cache.Dispose(); return; }
            _previews = new(_vlc, _cache); await RevealEncrypted(op.Token);
            bool matched = _adapter.Items.Any(s => s.IsEncrypted);
            if (!matched) await ClearUnlock();
            _passwordRow.Visibility = matched ? ViewStates.Gone : ViewStates.Visible;
        }
        catch (Exception error) { Error(error); }
        finally { if (!ReferenceEquals(typed, _password)) Array.Clear(typed); _operation = null; }
    }
    private async Task ClearUnlock()
    {
        _previews = null;
        CancelPreviews();
        _adapter.Items.RemoveAll(s => s.IsEncrypted);
        if (_currentSource?.IsEncrypted == true) await Stop();
        await Task.WhenAll(_pending.ToArray());
        _cache?.Dispose(); _cache = null;
        Array.Clear(_password); _password = [];
        _adapter.NotifyDataSetChanged();
    }
    private void RequestPreview(MediaAdapter.Holder holder, MediaSource source)
    {
        if (_destroyed || _playerExpanded) return;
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
            if (_destroyed || token.IsCancellationRequested || holder.SourceId != source.Id) return;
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
    private async Task Play(MediaSource source)
    {
        if (_playback is null || _operation is not null) return;
        if (source.IsEncrypted && _password.Length == 0) { _passwordRow.Visibility = ViewStates.Visible; _passwordBox.RequestFocus(); _status.Text = "请先输入密码并解锁。"; return; }
        using var op = new CancellationTokenSource(); _operation = op; CancelPreviews();
        try
        {
            _currentSource = source;
            _playingTitle.Text = _miniTitle.Text = source.DisplayName;
            ShowPlayer();
            // The encrypted preview decoder stops asynchronously and shares the VLC engine.
            // Release it before the foreground player opens the selected media.
            await Task.WhenAll(_pending.ToArray());
            op.Token.ThrowIfCancellationRequested();
            await _playback.PlayAsync(source, _password, op.Token);
            if (!_destroyed) _status.Text = source.DisplayName + (source.IsEncrypted ? " · 内部解密播放" : " · 正在播放");
        }
        catch (Exception error) { _currentSource = null; ShowLibrary(); Error(error); }
        finally { _operation = null; }
    }
    private async Task Stop() { if (_playback is not null) await _playback.StopAsync(); if (!_destroyed) { _currentSource = null; ShowLibrary(); } }
    private void Tick()
    {
        if (_destroyed) return;
        _cancelTask.Visibility = _operation is null && !_selecting ? ViewStates.Gone : ViewStates.Visible;
        if (_playback is not null)
        {
            var playing = _playback.Player.IsPlaying;
            if (_wasPlaying != playing)
            {
                _playToggle.SetImageDrawable(new PlayerIcon(playing ? PlayerSymbol.Pause : PlayerSymbol.Play, Color.White, Dp(22)));
                _miniToggle.SetImageDrawable(new PlayerIcon(playing ? PlayerSymbol.Pause : PlayerSymbol.Play, Ink, Dp(22)));
            }
            if (_wasPlaying && !playing) _adapter.NotifyDataSetChanged();
            _wasPlaying = playing;
            if (_playerExpanded && _controlsVisible)
            {
                var position = Math.Clamp((int)(_playback.Player.Position * 1000), 0, 1000);
                if (!_dragging && _seek.Progress != position) _seek.Progress = position;
                var time = $"{Format(_playback.Player.Time)} / {Format(_playback.Player.Length)}";
                if (_clock.Text != time) _clock.Text = time;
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
        if (_playback is null) return;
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
        _video.MediaPlayer = null;
        base.OnStop();
    }

    protected override void OnPause() { if (_playback?.Player.IsPlaying == true) _playback.Player.SetPause(true); base.OnPause(); }
    protected override void OnDestroy()
    {
        _destroyed = true; Array.Clear(_draftPassword); _operation?.Cancel(); CancelPreviews(); _handler.RemoveCallbacksAndMessages(null); _ = Shutdown(); base.OnDestroy();
    }
    private async Task Shutdown()
    {
        while (_operation is not null) await Task.Delay(50);
        await Task.WhenAll(_pending.ToArray());
        if (_playback is not null) { await _playback.StopAsync(); _video.MediaPlayer = null; await _playback.DisposeAsync(); } _video.Dispose(); _cache?.Dispose(); _vlc?.Dispose(); Array.Clear(_password); _handler.Dispose();
    }
}
