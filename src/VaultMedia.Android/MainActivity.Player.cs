using Android.App;
using Android.Content.PM;
using ColorStateList = Android.Content.Res.ColorStateList;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;
using VaultMedia.Library;
using LibVLCSharp.Shared;
using VideoView = LibVLCSharp.Platforms.Android.VideoView;

namespace VaultMedia.AndroidClient;

public sealed partial class MainActivity
{
    private long _hideAt, _swipeStart, _knownLength;
    private long? _restartTarget;
    private int? _pendingSeekProgress;
    private long _seekReadyDeadline;
    private TextView _seekHint = null!;
    private float _touchX, _touchY;
    private bool _horizontal, _vertical, _ignoreTouch;
    private bool _adjustBrightness;
    private int _levelAtTouch;
    private const Android.Media.Stream MediaStream = Android.Media.Stream.Music;
    private Android.Media.AudioManager _audio = null!;
    private Action? _refreshVolumePanel;
    private View _gestureSurface = null!;
    private int _lastVolumePercent;
    private long _hintUntil;
    private Java.Lang.Runnable _startHold = null!;
    private Java.Lang.Runnable _singleTapRunnable = null!;
    private long _lastTapTime;
    private float _lastTapX, _lastTapY;
    private bool _singleTapPending;
    private float? _rateBeforeHold;
    private FrameLayout _videoViewport = null!;
    private int _renderWidth, _renderHeight;
    private bool _videoGeometryKnown;
    private ImageButton _orientationLockButton = null!, _rotateButton = null!;
    private Button _stepBackButton = null!, _stepForwardButton = null!, _speedButton = null!;
    private const long ControlHideTimeoutMs = 4000;
    private const long DoubleTapWindowMs = 260;

    // Keep VLC's buffer geometry stable and let Android composite it at the fitted size.
    // Resizing the decoder surface during rotation can leave the previous frame in a corner.
    private void FitVideo()
    {
        if (_renderWidth <= 0 || _videoViewport.Width <= 0 || _videoViewport.Height <= 0) return;
        float scale = Math.Min(_videoViewport.Width / (float)_renderWidth, _videoViewport.Height / (float)_renderHeight);
        _video.ScaleX = _video.ScaleY = scale;
    }

    private void ReadVideoGeometry()
    {
        if (_videoGeometryKnown || _playback is null || !_playback.HasMedia) return;
        uint width = 0, height = 0;
        if (!_playback.Player.Size(0, ref width, ref height) || width == 0 || height == 0) return;
        using var media = _playback.Player.Media;
        var track = media?.Tracks.FirstOrDefault(t => t.TrackType == TrackType.Video);
        double aspect = (double)width / height;
        if (track is { TrackType: TrackType.Video } stream)
        {
            var video = stream.Data.Video;
            if (video.Width > 0 && video.Height > 0)
            {
                aspect = (double)video.Width / video.Height;
                if (video.SarNum > 0 && video.SarDen > 0) aspect *= (double)video.SarNum / video.SarDen;
                if (video.Orientation is VideoOrientation.LeftTop or VideoOrientation.LeftBottom
                    or VideoOrientation.RightTop or VideoOrientation.RightBottom) aspect = 1 / aspect;
            }
        }
        // Bound the intermediate surface even for very large source videos.
        int edge = (int)Math.Min(2560u, Math.Max(width, height));
        _renderWidth = Math.Max(1, (int)Math.Round(edge * Math.Min(1, aspect)));
        _renderHeight = Math.Max(1, (int)Math.Round(edge * Math.Min(1, 1 / aspect)));
        _video.LayoutParameters = new FrameLayout.LayoutParams(_renderWidth, _renderHeight, GravityFlags.Center);
        FitVideo();
        _videoGeometryKnown = true;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("android30.0")]
    private void ApplyMediaInsets(WindowInsets insets)
    {
        SetGestureBottom(insets.GetInsets(WindowInsets.Type.SystemGestures()).Bottom);
        var safe = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout() | WindowInsets.Type.Ime());
        if (!_playerExpanded)
        {
            _root.SetPadding(safe.Left, safe.Top, safe.Right, safe.Bottom);
            return;
        }
        _root.SetPadding(0, 0, 0, 0);
        if (_playerControls.Length == 2)
        {
            _playerControls[0].SetPadding(safe.Left + Dp(4), safe.Top, safe.Right + Dp(4), Dp(4));
            _playerControls[1].SetPadding(safe.Left + Dp(14), Dp(10), safe.Right + Dp(14), safe.Bottom + Dp(4));
        }
    }

    private void SetGestureBottom(int systemBottom)
    {
        if (_gestureSurface?.LayoutParameters is not FrameLayout.LayoutParams layout) return;
        int bottom = Math.Max(Dp(64), systemBottom);
        if (layout.BottomMargin == bottom) return;
        layout.BottomMargin = bottom;
        _gestureSurface.LayoutParameters = layout;
    }

    private bool AtEnd => _playback?.Player.State == VLCState.Ended;
    private long MediaLength => _playback?.Player.Length is > 0 and var duration ? duration : _knownLength;
    private bool CanSeek => MediaLength > 0 && (_restartTarget.HasValue || AtEnd || _playback?.Player.IsSeekable == true);

    private void ApplyPendingSeek()
    {
        if (_pendingSeekProgress is not int progress || _operation is not null || _currentSource is null || _playback is null) return;
        var player = _playback.Player;
        if (CanSeek && (AtEnd || player.Time > 0 || player.State == VLCState.Paused))
        {
            _pendingSeekProgress = null;
            SeekTo((long)(MediaLength * (progress / 1000d)));
        }
        else if (SystemClock.UptimeMillis() > _seekReadyDeadline)
            _pendingSeekProgress = null;
    }

    private void SeekTo(long target)
    {
        if (_currentSource is null || MediaLength <= 0) return;
        _pendingSeekProgress = null;
        target = Math.Clamp(target, 0, MediaLength - 1);
        if (_restartTarget.HasValue && _operation is not null) { _restartTarget = target; return; }
        if (!CanSeek || _operation is not null) return;
        if (AtEnd)
        {
            _restartTarget = target;
            _ = Play(_currentSource, target);
        }
        else _playback!.Player.Time = target;
    }

    private void TogglePlayback()
    {
        if (AtEnd) SeekTo(0);
        else _playback?.Pause();
    }

    private void StartHold()
    {
        if (!_playerExpanded || _operation is not null || _playback?.Player.IsPlaying != true) return;
        var player = _playback.Player;
        float previous = player.Rate;
        if (player.SetRate(2f) != 0) return;
        _rateBeforeHold = previous;
        ClearPendingSingleTap();
        _hintUntil = 0;
        _seekHint.Text = "2×";
        _seekHint.Visibility = ViewStates.Visible;
    }

    private void ShowTransientHint(string text, long durationMs = 1200)
    {
        _seekHint.Text = text;
        _seekHint.Visibility = ViewStates.Visible;
        _hintUntil = SystemClock.UptimeMillis() + durationMs;
    }

    private bool IsLandscapeNow()
        => Resources?.Configuration?.Orientation == Android.Content.Res.Orientation.Landscape
           || (_playerPane is { Width: > 0, Height: > 0 } && _playerPane.Width > _playerPane.Height);

    private string OrientationModeLabel(string mode) => mode switch
    {
        PlaybackPreferences.OrientationPortrait => "锁定竖屏",
        PlaybackPreferences.OrientationLandscape => "锁定横屏",
        _ => "自动旋转"
    };

    private void ApplyPlayerOrientation()
    {
        if (!_playerExpanded) return;
        string mode = PlaybackPreferences.NormalizeOrientation(_preferences.OrientationLock);
        RequestedOrientation = mode switch
        {
            PlaybackPreferences.OrientationPortrait => ScreenOrientation.Portrait,
            PlaybackPreferences.OrientationLandscape => ScreenOrientation.SensorLandscape,
            _ => ScreenOrientation.FullSensor
        };
        UpdateOrientationButtons();
    }

    private void SetOrientationMode(string mode, string toast)
    {
        string normalized = PlaybackPreferences.NormalizeOrientation(mode);
        _preferences = _preferences with { OrientationLock = normalized };
        _preferences.Save(SettingsPath);
        ApplyPlayerOrientation();
        ShowTransientHint(toast, 1500);
        SetControls(true);
    }

    private void ToggleOrientationLock()
    {
        if (_preferences.OrientationLock == PlaybackPreferences.OrientationAuto)
        {
            bool landscape = IsLandscapeNow();
            SetOrientationMode(
                landscape ? PlaybackPreferences.OrientationLandscape : PlaybackPreferences.OrientationPortrait,
                landscape ? "已锁定横屏" : "已锁定竖屏");
        }
        else
        {
            SetOrientationMode(PlaybackPreferences.OrientationAuto, "已恢复自动旋转");
        }
    }

    private void RotatePlayerOrientation()
    {
        bool toLandscape = !IsLandscapeNow();
        SetOrientationMode(
            toLandscape ? PlaybackPreferences.OrientationLandscape : PlaybackPreferences.OrientationPortrait,
            toLandscape ? "已切换并锁定横屏" : "已切换并锁定竖屏");
    }

    private void UpdateOrientationButtons()
    {
        if (_orientationLockButton is null) return;
        string mode = PlaybackPreferences.NormalizeOrientation(_preferences.OrientationLock);
        bool locked = mode != PlaybackPreferences.OrientationAuto;
        _orientationLockButton.SetImageDrawable(new PlayerIcon(
            locked ? PlayerSymbol.Lock : PlayerSymbol.Unlock,
            locked ? Accent : Color.White,
            Dp(22)));
        _orientationLockButton.ContentDescription = mode switch
        {
            PlaybackPreferences.OrientationLandscape => "已锁定横屏，点击恢复自动旋转",
            PlaybackPreferences.OrientationPortrait => "已锁定竖屏，点击恢复自动旋转",
            _ => "锁定当前屏幕方向"
        };
    }

    private void UpdatePlayerQuickControls()
    {
        if (_stepBackButton is not null)
        {
            _stepBackButton.Text = $"−{_preferences.SeekSeconds}s";
            _stepBackButton.ContentDescription = $"后退 {_preferences.SeekSeconds} 秒";
        }
        if (_stepForwardButton is not null)
        {
            _stepForwardButton.Text = $"+{_preferences.SeekSeconds}s";
            _stepForwardButton.ContentDescription = $"快进 {_preferences.SeekSeconds} 秒";
        }
        if (_speedButton is not null)
        {
            _speedButton.Text = $"{_preferences.Rate:0.##}×";
            _speedButton.ContentDescription = $"播放倍速 {_preferences.Rate:0.##} 倍";
        }
        UpdateOrientationButtons();
    }

    private void SeekBy(int seconds)
    {
        if (_playback is null || (AtEnd && seconds > 0)) return;
        long current = _restartTarget ?? (AtEnd ? MediaLength : _playback.Player.Time);
        SeekTo(current + seconds * 1000L);
    }

    private void ShowSpeedPicker()
    {
        new AlertDialog.Builder(this)!.SetTitle("播放倍速")!.SetItems(PlaybackPreferences.Rates.Select(x => $"{x:0.##}×").ToArray(), (_, choice) =>
        {
            float rate = PlaybackPreferences.Rates[choice.Which];
            if (_playback?.SetRate(rate) == true)
            {
                _preferences = _preferences with { Rate = rate };
                _preferences.Save(SettingsPath);
                UpdatePlayerQuickControls();
                ShowTransientHint($"倍速 {rate:0.##}×", 1000);
                SetControls(true);
            }
        })!.ShowSecure();
    }

    private Button StepButton(int direction)
    {
        var button = Button("", () =>
        {
            int delta = direction * _preferences.SeekSeconds;
            SeekBy(delta);
            ShowTransientHint(delta < 0 ? $"后退 {-delta} 秒" : $"快进 {delta} 秒", 900);
            SetControls(true);
        });
        button.SetTextColor(Color.White);
        button.SetPadding(0, 0, 0, 0);
        button.LayoutParameters = new LinearLayout.LayoutParams(Dp(48), Dp(48));
        return button;
    }

    private void BuildPlayer()
    {
        _startHold = new Java.Lang.Runnable(StartHold);
        _singleTapRunnable = new Java.Lang.Runnable(() =>
        {
            _singleTapPending = false;
            if (_playerExpanded && !_horizontal && !_vertical && !_rateBeforeHold.HasValue)
                SetControls(!_controlsVisible);
        });
        _playerPane = new FrameLayout(this);
        _playerPane.SetBackgroundColor(Color.Black);
        _videoViewport = new FrameLayout(this);
        _playerPane.AddView(_videoViewport, new FrameLayout.LayoutParams(-1, -1));
        _video = new VideoView(this);
        _video.SetSecure(true);
        _videoViewport.AddView(_video, new FrameLayout.LayoutParams(-1, -1, GravityFlags.Center));
        _videoViewport.LayoutChange += (_, _) => FitVideo();
        var touch = _gestureSurface = new View(this) { Clickable = true, ContentDescription = "显示或隐藏播放控件" };
        touch.Click += (_, _) => SetControls(!_controlsVisible);
        touch.Touch += OnVideoTouch;
        // A DOWN in the bottom strip must never start a player gesture, even if the finger moves into the video.
        _playerPane.AddView(touch, new FrameLayout.LayoutParams(-1, -1) { BottomMargin = Dp(64) });
        touch.LayoutChange += (_, _) =>
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(29) && !OperatingSystem.IsAndroidVersionAtLeast(30))
                SetGestureBottom(touch.RootWindowInsets?.SystemGestureInsets?.Bottom ?? 0);
        };

        var header = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);
        header.Background = Shade(GradientDrawable.Orientation.TopBottom!);
        header.SetPadding(Dp(4), 0, Dp(4), Dp(4));
        header.AddView(PlayerButton(PlayerSymbol.Chevron, "返回媒体库", () => _ = Stop()));
        _playingTitle = Label("", 15, Color.White);
        _playingTitle.SetSingleLine(true);
        _playingTitle.Ellipsize = TextUtils.TruncateAt.Middle;
        _playingTitle.Gravity = GravityFlags.Center;
        header.AddView(_playingTitle, new LinearLayout.LayoutParams(0, -2, 1));
        _rotateButton = PlayerButton(PlayerSymbol.Rotate, "切换横竖屏并锁定", RotatePlayerOrientation);
        _orientationLockButton = PlayerButton(PlayerSymbol.Unlock, "锁定当前屏幕方向", ToggleOrientationLock);
        header.AddView(_rotateButton);
        header.AddView(_orientationLockButton);
        header.AddView(PlayerButton(PlayerSymbol.More, "更多播放选项", ShowPlaybackOptions));
        _playerPane.AddView(header, new FrameLayout.LayoutParams(-1, -2, GravityFlags.Top));

        var bottom = new LinearLayout(this) { Orientation = Orientation.Vertical };
        bottom.SetPadding(Dp(14), Dp(10), Dp(14), Dp(4));
        bottom.Background = Shade(GradientDrawable.Orientation.BottomTop!);
        var times = new LinearLayout(this);
        _elapsed = Label("00:00", 12, Color.White);
        _duration = Label("00:00", 12, Color.White);
        times.AddView(_elapsed, new LinearLayout.LayoutParams(0, -2, 1));
        times.AddView(_duration);
        bottom.AddView(times);
        _seek = new SeekBar(this) { Max = 1000, ContentDescription = "播放进度" };
        _seek.ProgressTintList = _seek.ThumbTintList = ColorStateList.ValueOf(Accent);
        _seek.ProgressBackgroundTintList = ColorStateList.ValueOf(Color.Argb(128, 255, 255, 255));
        _seek.SetPadding(Dp(5), 0, Dp(5), 0);
        _seek.StartTrackingTouch += (_, _) => _dragging = true;
        _seek.ProgressChanged += (_, e) =>
        {
            if (e.FromUser && _playback is not null)
                _elapsed.Text = Format((long)(MediaLength * (e.Progress / 1000d)));
        };
        _seek.StopTrackingTouch += (_, _) =>
        {
            _pendingSeekProgress = _seek.Progress;
            _seekReadyDeadline = SystemClock.UptimeMillis() + 15000;
            ApplyPendingSeek();
            _dragging = false; SetControls(true);
        };
        bottom.AddView(_seek, new LinearLayout.LayoutParams(-1, Dp(36)));
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.Center);
        _previous = PlayerButton(PlayerSymbol.Previous, "上一项", () => { PlayAdjacent(-1); SetControls(true); });
        _next = PlayerButton(PlayerSymbol.Next, "下一项", () => { PlayAdjacent(1); SetControls(true); });
        _playToggle = PlayerButton(PlayerSymbol.Play, "播放或暂停", () => { TogglePlayback(); SetControls(true); });
        var ring = Surface(Color.Transparent, 24); ring.SetStroke(Dp(2), Color.White);
        _playToggle.Background = new RippleDrawable(ColorStateList.ValueOf(Color.Argb(90,255,255,255)), ring, null);
        _stepBackButton = StepButton(-1);
        _stepForwardButton = StepButton(1);
        _speedButton = Button("1×", () => { SetControls(true); ShowSpeedPicker(); });
        _speedButton.SetTextColor(Color.White);
        _speedButton.SetPadding(Dp(6), 0, Dp(6), 0);
        _speedButton.LayoutParameters = new LinearLayout.LayoutParams(Dp(48), Dp(48));
        row.AddView(_previous); row.AddView(_stepBackButton); row.AddView(_playToggle); row.AddView(_stepForwardButton); row.AddView(_next); row.AddView(_speedButton);
        bottom.AddView(row);
        _playerPane.AddView(bottom, new FrameLayout.LayoutParams(-1, -2, GravityFlags.Bottom));
        _playerControls = [header, bottom];
        UpdatePlayerQuickControls();

        _seekHint = Label("", 18, Color.White);
        _seekHint.Background = Surface(Color.Argb(180, 18, 18, 18), 10);
        _seekHint.SetPadding(Dp(16), Dp(8), Dp(16), Dp(8));
        _seekHint.Visibility = ViewStates.Gone;
        _playerPane.AddView(_seekHint, new FrameLayout.LayoutParams(-2, -2, GravityFlags.Center));
    }

    private static GradientDrawable Shade(GradientDrawable.Orientation direction)
        => new(direction, [Color.Argb(185, 0, 0, 0).ToArgb(), Color.Transparent.ToArgb()]);

    private ImageButton PlayerButton(PlayerSymbol symbol, string label, Action action)
    {
        var button = IconButton(symbol, label, action);
        button.SetImageDrawable(new PlayerIcon(symbol, Color.White, Dp(22)));
        return button;
    }

    private void SetControls(bool visible)
    {
        _controlsVisible = visible;
        _hideAt = SystemClock.UptimeMillis() + ControlHideTimeoutMs;
        foreach (var control in _playerControls)
            control.Visibility = visible && _playerExpanded ? ViewStates.Visible : ViewStates.Gone;
    }

    private void TickPlayer(bool playing)
    {
        if (_playback!.Player.Length is > 0 and var durationMs) _knownLength = durationMs;
        if (_refreshVolumePanel is { } refresh) refresh();
        else if (HasWindowFocus)
        {
            int volume = PreviewLevel(false);
            if (volume != _lastVolumePercent && !_vertical && !_horizontal && !_rateBeforeHold.HasValue)
                ShowTransientHint($"音量 {volume}%", 1200);
            else if (_hintUntil > 0 && SystemClock.UptimeMillis() >= _hintUntil && !_vertical && !_horizontal && !_rateBeforeHold.HasValue)
            {
                _hintUntil = 0;
                _seekHint.Visibility = ViewStates.Gone;
            }
            _lastVolumePercent = volume;
        }
        if (!_controlsVisible || _dragging) return;
        if (playing && SystemClock.UptimeMillis() >= _hideAt)
        {
            SetControls(false);
            return;
        }
        var player = _playback!.Player;
        if (_restartTarget is { } target)
        {
            // Opening an encrypted stream may briefly leave VLC reporting the previous EOF.
            _seek.Enabled = true;
            _seek.Progress = (int)(1000d * target / Math.Max(MediaLength, 1));
            _elapsed.Text = Format(target);
            return;
        }
        _seek.Enabled = CanSeek || _openingPlayback is not null ||
            (player.Time <= 0 && SystemClock.UptimeMillis() < _seekReadyDeadline);
        if (_pendingSeekProgress is int requested)
        {
            _seek.Progress = requested;
            return;
        }
        int position = AtEnd ? 1000 : Math.Clamp((int)(player.Position * 1000), 0, 1000);
        if (_seek.Progress != position) _seek.Progress = position;
        var elapsed = Format(AtEnd ? MediaLength : player.Time); var duration = Format(MediaLength);
        if (_elapsed.Text != elapsed) _elapsed.Text = elapsed;
        if (_duration.Text != duration) _duration.Text = duration;
    }

    private void OnVideoTouch(object? sender, View.TouchEventArgs e)
    {
        if (sender is not View view || e.Event is not { } motion) return;
        e.Handled = true;
        if (!_playerExpanded) return;
        if (motion.ActionMasked == MotionEventActions.Down) _ignoreTouch = false;
        if (_ignoreTouch) return;
        float dx = motion.GetX() - _touchX, dy = motion.GetY() - _touchY;
        switch (motion.ActionMasked)
        {
            case MotionEventActions.Down:
                CancelScrub(clearTap: false); _touchX = motion.GetX(); _touchY = motion.GetY();
                _handler.PostDelayed(_startHold, ViewConfiguration.LongPressTimeout);
                _swipeStart = _restartTarget ?? (AtEnd ? MediaLength : Math.Max(0, _playback?.Player.Time ?? 0));
                break;
            case MotionEventActions.Move:
                if (_rateBeforeHold.HasValue) break;
                if (!_horizontal && !_vertical && Math.Max(Math.Abs(dx), Math.Abs(dy)) > ViewConfiguration.Get(this)!.ScaledTouchSlop)
                {
                    _handler.RemoveCallbacks(_startHold);
                    ClearPendingSingleTap();
                    _horizontal = Math.Abs(dx) > Math.Abs(dy);
                    _vertical = !_horizontal;
                    if (_vertical)
                    {
                        _adjustBrightness = _touchX < view.Width / 2f;
                        _levelAtTouch = PreviewLevel(_adjustBrightness);
                    }
                }
                if (_vertical)
                {
                    int target = _levelAtTouch - (int)Math.Round(125f * dy / Math.Max(1, view.Height));
                    int level = SetPreviewLevel(_adjustBrightness, target);
                    _hintUntil = 0;
                    _seekHint.Text = $"{(_adjustBrightness ? "亮度" : "音量")} {level}%";
                    _seekHint.Visibility = ViewStates.Visible;
                }
                else if (_horizontal && CanSeek)
                {
                    _dragging = true;
                    _hintUntil = 0;
                    long target = SwipeTime(dx, view.Width);
                    long deltaSec = (long)Math.Round((target - _swipeStart) / 1000d);
                    string deltaText = deltaSec > 0 ? $" (+{deltaSec}s)" : deltaSec < 0 ? $" ({deltaSec}s)" : "";
                    _seekHint.Text = $"{Format(target)}{deltaText} / {Format(MediaLength)}";
                    _seekHint.Visibility = ViewStates.Visible;
                    _elapsed.Text = Format(target);
                    _seek.Progress = (int)(1000d * target / MediaLength);
                }
                break;
            case MotionEventActions.Up:
                if (_dragging && CanSeek)
                {
                    SeekTo(SwipeTime(dx, view.Width));
                    SetControls(true);
                    CancelScrub();
                }
                else if (_vertical && !_adjustBrightness)
                {
                    AdjustMediaVolume(Android.Media.Adjust.Same, Android.Media.VolumeNotificationFlags.ShowUi);
                    CancelScrub();
                }
                else if (!_rateBeforeHold.HasValue && !_horizontal && !_vertical)
                {
                    CancelScrub(clearTap: false);
                    HandleVideoTap(view, motion.GetX(), motion.GetY());
                }
                else
                {
                    CancelScrub();
                }
                break;
            case MotionEventActions.PointerDown:
            case MotionEventActions.Cancel:
                CancelScrub(); _ignoreTouch = true;
                break;
        }
    }

    private long SwipeTime(float dx, int width)
    {
        long length = MediaLength;
        double window = Math.Min(length, 120_000);
        return Math.Clamp(_swipeStart + (long)(dx * window / Math.Max(1, width)), 0, Math.Max(0, length - 1));
    }

    private void ClearPendingSingleTap()
    {
        if (_singleTapRunnable is not null) _handler.RemoveCallbacks(_singleTapRunnable);
        _singleTapPending = false;
    }

    private void HandleVideoTap(View view, float x, float y)
    {
        long now = SystemClock.UptimeMillis();
        int slop = ViewConfiguration.Get(this)!.ScaledDoubleTapSlop;
        float tapDx = x - _lastTapX, tapDy = y - _lastTapY;
        if (_singleTapPending && (now - _lastTapTime) <= DoubleTapWindowMs
            && (tapDx * tapDx + tapDy * tapDy) <= (float)slop * slop)
        {
            ClearPendingSingleTap();
            float ratio = x / Math.Max(1f, view.Width);
            if (ratio < 1f / 3f)
            {
                SeekBy(-_preferences.SeekSeconds);
                ShowTransientHint($"后退 {_preferences.SeekSeconds} 秒", 1000);
            }
            else if (ratio > 2f / 3f)
            {
                SeekBy(_preferences.SeekSeconds);
                ShowTransientHint($"快进 {_preferences.SeekSeconds} 秒", 1000);
            }
            else
            {
                bool wasPlaying = _playback?.Player.IsPlaying == true;
                TogglePlayback();
                ShowTransientHint(wasPlaying ? "已暂停" : "播放", 900);
            }
            return;
        }
        _lastTapTime = now;
        _lastTapX = x;
        _lastTapY = y;
        _singleTapPending = true;
        _handler.RemoveCallbacks(_singleTapRunnable);
        _handler.PostDelayed(_singleTapRunnable, DoubleTapWindowMs);
    }

    private void CancelScrub(bool clearTap = true)
    {
        _handler.RemoveCallbacks(_startHold);
        if (clearTap) ClearPendingSingleTap();
        if (_rateBeforeHold is { } previous)
        {
            _playback?.Player.SetRate(previous);
            _rateBeforeHold = null;
        }
        _horizontal = _vertical = _dragging = false;
        if (_hintUntil <= SystemClock.UptimeMillis())
        {
            _hintUntil = 0;
            _seekHint.Visibility = ViewStates.Gone;
        }
    }

    private int PreviewLevel(bool brightness)
    {
        if (!brightness)
        {
            int maximum = _audio.GetStreamMaxVolume(MediaStream);
            return maximum > 0 ? (int)Math.Round(100d * _audio.GetStreamVolume(MediaStream) / maximum) : 0;
        }
        float level = Window!.Attributes!.ScreenBrightness;
        if (level < 0)
            level = Android.Provider.Settings.System.GetInt(ContentResolver, Android.Provider.Settings.System.ScreenBrightness, 128) / 255f;
        return Math.Clamp((int)Math.Round(level * 100), 1, 100);
    }

    private static void SetWindowBrightness(Window window, float value)
    {
        var attributes = window.Attributes!;
        if (attributes.ScreenBrightness == value) return;
        attributes.ScreenBrightness = value;
        window.Attributes = attributes;
    }

    private int SetPreviewLevel(bool brightness, int percent)
    {
        int level = Math.Clamp(percent, brightness ? 1 : 0, 100);
        if (brightness) SetWindowBrightness(Window!, level / 100f);
        else if (!_audio.IsVolumeFixed)
        {
            int maximum = _audio.GetStreamMaxVolume(MediaStream);
            int minimum = OperatingSystem.IsAndroidVersionAtLeast(28) ? _audio.GetStreamMinVolume(MediaStream) : 0;
            int step = Math.Clamp((int)Math.Round(maximum * level / 100d), minimum, maximum);
            // The hardware-key increment can be larger than one (for example, on a 150-step stream).
            if (step != _audio.GetStreamVolume(MediaStream))
            {
                try { _audio.SetStreamVolume(MediaStream, step, 0); }
                catch (Java.Lang.SecurityException) { /* Reflect the permitted level via readback. */ }
            }
        }
        return PreviewLevel(brightness);
    }

    private bool AdjustMediaVolume(Android.Media.Adjust direction, Android.Media.VolumeNotificationFlags flags)
    {
        try { _audio.AdjustStreamVolume(MediaStream, direction, flags); return true; }
        catch (Java.Lang.SecurityException) { return false; }
    }

    private bool HandlePreviewVolumeKey(KeyEvent? key)
    {
        if (!_playerExpanded || key is null || key.KeyCode is not (Keycode.VolumeUp or Keycode.VolumeDown))
            return false;
        if (key.Action == KeyEventActions.Up) return true;
        return key.Action == KeyEventActions.Down && AdjustMediaVolume(
            key.KeyCode == Keycode.VolumeUp ? Android.Media.Adjust.Raise : Android.Media.Adjust.Lower,
            Android.Media.VolumeNotificationFlags.ShowUi);
    }

    public override bool DispatchKeyEvent(KeyEvent? e) => HandlePreviewVolumeKey(e) || base.DispatchKeyEvent(e);

    private void ShowPreviewLevels()
    {
        var panel = new LinearLayout(this) { Orientation = Orientation.Vertical };
        panel.SetPadding(Dp(22), Dp(12), Dp(22), 0);
        AlertDialog? dialog = null;
        foreach (bool brightness in new[] { false, true })
        {
            string name = brightness ? "亮度" : "音量";
            int level = PreviewLevel(brightness);
            var label = Label($"{name} {level}%", 15);
            var slider = new SeekBar(this) { Max = 100, Progress = level, ContentDescription = name };
            if (brightness) slider.Min = 1;
            else
            {
                slider.Enabled = !_audio.IsVolumeFixed;
                _refreshVolumePanel = () =>
                {
                    int current = PreviewLevel(false);
                    if (!slider.Pressed && slider.Progress != current) slider.Progress = current;
                    string text = $"音量 {current}%";
                    if (label.Text != text) label.Text = text;
                };
            }
            slider.ProgressChanged += (_, e) =>
            {
                if (!e.FromUser) return;
                int actual = SetPreviewLevel(brightness, e.Progress);
                label.Text = $"{name} {actual}%";
                if (brightness && dialog?.Window is { } window)
                    SetWindowBrightness(window, Window!.Attributes!.ScreenBrightness);
            };
            panel.AddView(label);
            panel.AddView(slider, new LinearLayout.LayoutParams(-1, Dp(48)));
        }
        panel.AddView(Label("画面右侧上下滑可调手机媒体音量，左侧上下滑可调亮度。", 13));
        dialog = new AlertDialog.Builder(this)!.SetTitle("音量与亮度")!.SetView(panel)!
            .SetNeutralButton("跟随系统亮度", (_, _) => SetWindowBrightness(Window!, -1f))!
            .SetPositiveButton("完成", (_, _) => { })!.ShowSecure();
        if (dialog is not null)
        {
            dialog.VolumeControlStream = MediaStream;
            dialog.KeyPress += (_, e) => e.Handled = HandlePreviewVolumeKey(e.Event);
            dialog.DismissEvent += (_, _) => _refreshVolumePanel = null;
        }
        if (dialog?.Window is { } dialogWindow) SetWindowBrightness(dialogWindow, Window!.Attributes!.ScreenBrightness);
    }

    private void ShowPlaybackOptions()
    {
        string[] items = [$"播放倍速  ·  {_preferences.Rate:0.##}×", $"跳转间隔  ·  {_preferences.SeekSeconds} 秒",
            $"屏幕方向  ·  {OrientationModeLabel(_preferences.OrientationLock)}",
            $"后退 {_preferences.SeekSeconds} 秒", $"快进 {_preferences.SeekSeconds} 秒", "停止播放", "音量与亮度"];
        new AlertDialog.Builder(this)!.SetItems(items, (_, e) =>
        {
            switch (e.Which)
            {
                case 0:
                    ShowSpeedPicker();
                    break;
                case 1:
                    new AlertDialog.Builder(this)!.SetTitle("跳转间隔")!.SetItems(PlaybackPreferences.SeekSteps.Select(x => $"{x} 秒").ToArray(), (_, choice) =>
                    {
                        _preferences = _preferences with { SeekSeconds = PlaybackPreferences.SeekSteps[choice.Which] };
                        if (_playback is not null) _playback.Preferences = _preferences;
                        _preferences.Save(SettingsPath);
                        UpdatePlayerQuickControls();
                        ShowTransientHint($"跳转间隔 {_preferences.SeekSeconds} 秒", 1000);
                        SetControls(true);
                    })!.ShowSecure();
                    break;
                case 2:
                    new AlertDialog.Builder(this)!.SetTitle("屏幕方向")!.SetItems(["自动旋转", "锁定横屏", "锁定竖屏"], (_, choice) =>
                    {
                        string mode = choice.Which switch
                        {
                            1 => PlaybackPreferences.OrientationLandscape,
                            2 => PlaybackPreferences.OrientationPortrait,
                            _ => PlaybackPreferences.OrientationAuto
                        };
                        SetOrientationMode(mode, $"屏幕方向：{OrientationModeLabel(mode)}");
                    })!.ShowSecure();
                    break;
                case 3: SeekTo(_preferences.SeekTarget(AtEnd ? MediaLength : _playback!.Player.Time, MediaLength, -1)); break;
                case 4: _playback?.Skip(1); break;
                case 5: _ = Stop(); break;
                case 6: ShowPreviewLevels(); break;
            }
        })!.ShowSecure();
    }
}
