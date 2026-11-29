using Android.Content;
using Android.Views;
using Android.Widget;

namespace VaultMedia.AndroidClient;

internal sealed class SwipeMediaList(Context context, MediaAdapter media, Func<bool> canSwipe) : ListView(context)
{
    private readonly int _slop = ViewConfiguration.Get(context)!.ScaledTouchSlop;
    private float _startX, _startY;
    private string? _row;
    private bool _horizontal;

    public override bool DispatchTouchEvent(MotionEvent? e)
    {
        if (e is null) return false;
        var dx = e.GetX() - _startX;
        var dy = e.GetY() - _startY;
        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                _startX = e.GetX(); _startY = e.GetY(); _horizontal = false;
                int pos = PointToPosition((int)_startX, (int)_startY);
                _row = canSwipe() && pos >= 0 && pos < media.Count ? media[pos].Id : null;
                break;
            case MotionEventActions.Move when _row is not null && !_horizontal:
                if (Math.Abs(dy) > _slop && Math.Abs(dy) >= Math.Abs(dx)) _row = null;
                else if (Math.Abs(dx) > _slop * 2 && Math.Abs(dx) > 1.5f * Math.Abs(dy))
                {
                    using var cancel = MotionEvent.Obtain(e)!;
                    cancel.Action = MotionEventActions.Cancel;
                    base.DispatchTouchEvent(cancel);
                    _horizontal = true;
                }
                break;
            case MotionEventActions.Up when _horizontal:
                if (canSwipe() && Math.Abs(dx) > 3 * _slop) media.ShowDelete(dx < 0 ? _row : null);
                _horizontal = false; _row = null;
                return true;
            case MotionEventActions.Cancel:
                if (_horizontal) { _horizontal = false; _row = null; return true; }
                _row = null;
                break;
            case MotionEventActions.PointerDown:
                _row = null;
                break;
        }
        return _horizontal || base.DispatchTouchEvent(e);
    }
}
