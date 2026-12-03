using Android.App;
using Android.Views;
using Android.Widget;
using Color = Android.Graphics.Color;

namespace VaultMedia.AndroidClient;

public sealed partial class MainActivity
{
    private View? _privacyCurtain;
    private readonly HashSet<AlertDialog> _dialogs = new(ReferenceEqualityComparer.Instance);
    private bool _resumed, _away, _lockingVault, _promptOnReturn;
    private int _visit;
    private float? _navigationStartY;
    private bool _edgeRelocked;
    private TaskCompletionSource? _operationFinished;
    private CancellationTokenSource? _activeOperation, _biometricOperation;
    private CancellationTokenSource? _operation
    {
        get => _activeOperation;
        set
        {
            _activeOperation = value;
            if (value is null)
            {
                var finished = _operationFinished;
                _operationFinished = null;
                finished?.TrySetResult();
            }
        }
    }

    private void InstallPrivacyCurtain(LinearLayout content)
    {
        var frame = new FrameLayout(this);
        frame.AddView(content, new FrameLayout.LayoutParams(-1, -1));
        _privacyCurtain = new View(this) { Clickable = true, Focusable = true };
        _privacyCurtain.SetBackgroundColor(Color.Black);
        frame.AddView(_privacyCurtain, new FrameLayout.LayoutParams(-1, -1));
        SetContentView(frame);
        UpdatePrivacyCurtain();
    }

    private void UpdatePrivacyCurtain()
    {
        if (_privacyCurtain is null || _destroyed) return;
        bool cover = !_resumed || _away || _lockingVault || !HasWindowFocus;
        _privacyCurtain.Visibility = cover ? ViewStates.Visible : ViewStates.Gone;
        _root.ImportantForAccessibility = cover ? ImportantForAccessibility.NoHideDescendants : ImportantForAccessibility.Auto;
    }

    internal void TrackDialog(AlertDialog dialog)
    {
        _dialogs.Add(dialog);
        // Let the dialog install its layout and request window features before accessing DecorView.
        dialog.ShowEvent += (_, _) =>
        {
            if (_destroyed || !_dialogs.Contains(dialog) || !dialog.IsShowing) return;
            var decor = dialog.Window!.DecorView;
            decor.ViewTreeObserver!.WindowFocusChange += (_, e) =>
            {
                if (_destroyed || !_dialogs.Contains(dialog)) return;
                if (decor.FindViewById(Android.Resource.Id.Content) is { } content)
                    content.Visibility = e.HasFocus ? ViewStates.Visible : ViewStates.Invisible;
                if (e.HasFocus) return;
                decor.Post(() =>
                {
                    if (_away || _destroyed || !_dialogs.Contains(dialog) || !dialog.IsShowing || HasWindowFocus ||
                        _biometricOperation is not null || _dialogs.Any(d => d.IsShowing && d.Window!.DecorView.HasWindowFocus)) return;
                    if (!RevokeVault()) return;
                    _promptOnReturn = true;
                    foreach (var open in _dialogs.ToArray()) open.Dismiss();
                });
            };
        };
        dialog.DismissEvent += (_, _) => _dialogs.Remove(dialog);
    }

    private void ProtectOnFocusLoss()
    {
        // App-owned dialogs and the system fingerprint prompt take window focus themselves.
        if (_away || _destroyed || _biometricOperation is not null || _dialogs.Any(d => d.IsShowing)) return;
        if (RevokeVault()) _promptOnReturn = true;
    }

    public override bool DispatchTouchEvent(MotionEvent? ev)
    {
        // Some launchers send the bottom-edge drag to us before taking over the gesture.
        // Observe it without consuming events belonging to system navigation.
        if (ev is not null && _vaultMode && !_away && !_destroyed)
        {
            switch (ev.ActionMasked)
            {
                case MotionEventActions.Down:
                    _edgeRelocked = false;
                    _navigationStartY = ev.GetY() >= Window!.DecorView.Height - Dp(24) ? ev.GetY() : null;
                    break;
                case MotionEventActions.Move:
                case MotionEventActions.Cancel:
                    if (_navigationStartY is float start &&
                        (ev.ActionMasked == MotionEventActions.Cancel || start - ev.GetY() > Dp(12)))
                    {
                        _navigationStartY = null;
                        _edgeRelocked = RevokeVault();
                    }
                    break;
                case MotionEventActions.Up:
                    _navigationStartY = null;
                    break;
            }
        }
        return base.DispatchTouchEvent(ev);
    }

    protected override void OnUserLeaveHint()
    {
        LeavePrivateScreen();
        base.OnUserLeaveHint();
    }

    protected override void OnResume()
    {
        base.OnResume();
        _resumed = true;
        _away = false;
        UpdatePrivacyCurtain();
        PromptAfterReturn();
    }

    private void PromptAfterReturn()
    {
        if (!_resumed || _away || _lockingVault || !HasWindowFocus || _destroyed) return;
        if (_keyOnReturn is { } action)
        {
            _keyOnReturn = null; _promptOnReturn = false;
            action();
            return;
        }
        if (!_promptOnReturn) return;
        _promptOnReturn = false;
        if (_vaultMode && VaultTree is not null && ActiveBinding is not null) _ = UnlockVisibleFiles();
    }

    private void LeavePrivateScreen()
    {
        if (_destroyed || _away || _privacyCurtain is null) return;
        _away = true;
        _inspectionUris = null;
        _visit++;
        UpdatePrivacyCurtain();
        foreach (var dialog in _dialogs.ToArray()) dialog.Dismiss();
        _biometricOperation?.Cancel();
        _navigationStartY = null;
        bool revoked = RevokeVault();
        _promptOnReturn |= _edgeRelocked || revoked;
        _edgeRelocked = false;
    }

    private bool RevokeVault()
    {
        if (!_vaultMode || _lockingVault || (!_authenticated && _password.Length == 0 && _operation is null)) return false;

        _visit++;
        _lockingVault = true;
        UpdatePrivacyCurtain();
        _authenticated = false;
        _search.Text = "";
        _playingTitle.Text = "";
        _scannedTree = null;
        _failedFiles.Clear();
        _adapter.Items.Clear();
        _encryptedFiles.Clear();
        _adapter.NotifyDataSetChanged();
        CancelPreviews();
        var active = _operation;
        var finished = active is null ? null : new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _operationFinished = finished;
        active?.Cancel();
        _ = FinishRelock(finished?.Task ?? Task.CompletedTask);
        return true;
    }

    private async Task FinishRelock(Task operation)
    {
        try
        {
            await operation;
            if (_destroyed) return;
            await ClearUnlock();
            if (_destroyed) return;
            _encryptedFiles.Clear();
            _scannedTree = null;
            _playingTitle.Text = "";
            _status.Text = "已锁定，请重新验证。";
            RefreshLibrary();
            _lockingVault = false;
            UpdatePrivacyCurtain();
            PromptAfterReturn();
        }
        catch (Exception)
        {
            // If releasing the old player or session fails, rebuild from locked state.
            if (!_destroyed) Recreate();
        }
    }
}
