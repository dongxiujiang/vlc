using Android.Graphics;
using Android.Graphics.Drawables;
using GPath = Android.Graphics.Path;
namespace VaultMedia.AndroidClient;

internal enum PlayerSymbol { Play, Pause, Stop, Previous, Next, Back, Forward, Folder, Import, List, Lock, Unlock, Rotate, File, Search, Close, Chevron, More }

/// <summary>Resolution-independent controls; avoids font-dependent transport glyphs.</summary>
internal sealed class PlayerIcon(PlayerSymbol symbol, Color color, int size) : Drawable
{
    private readonly Paint _paint = new(PaintFlags.AntiAlias) { Color = color, StrokeWidth = 1.8f, StrokeCap = Paint.Cap.Round, StrokeJoin = Paint.Join.Round };
    public override int IntrinsicWidth => size;
    public override int IntrinsicHeight => size;
    public override void Draw(Canvas canvas)
    {
        canvas.Save(); canvas.Translate(Bounds.Left, Bounds.Top); canvas.Scale(Bounds.Width() / 24f, Bounds.Height() / 24f);
        using var path = new GPath(); _paint.SetStyle(Paint.Style.Stroke);
        switch (symbol)
        {
            case PlayerSymbol.Previous:
            case PlayerSymbol.Next:
                if (symbol == PlayerSymbol.Previous) canvas.Scale(-1, 1, 12, 12);
                _paint.SetStyle(Paint.Style.Fill); path.MoveTo(5, 4); path.LineTo(16, 12); path.LineTo(5, 20); path.Close();
                path.AddRect(17, 4, 20, 20, GPath.Direction.Cw!); break;
            case PlayerSymbol.Play: _paint.SetStyle(Paint.Style.Fill); path.MoveTo(7, 3); path.LineTo(21, 12); path.LineTo(7, 21); path.Close(); break;
            case PlayerSymbol.Pause: _paint.SetStyle(Paint.Style.Fill); path.AddRect(6, 4, 10, 20, GPath.Direction.Cw!); path.AddRect(14, 4, 18, 20, GPath.Direction.Cw!); break;
            case PlayerSymbol.Stop: _paint.SetStyle(Paint.Style.Fill); path.AddRect(5, 5, 19, 19, GPath.Direction.Cw!); break;
            case PlayerSymbol.Back: path.MoveTo(12, 5); path.LineTo(4, 12); path.LineTo(12, 19); path.MoveTo(21, 5); path.LineTo(13, 12); path.LineTo(21, 19); break;
            case PlayerSymbol.Forward: path.MoveTo(3, 5); path.LineTo(11, 12); path.LineTo(3, 19); path.MoveTo(12, 5); path.LineTo(20, 12); path.LineTo(12, 19); break;
            case PlayerSymbol.Folder: path.MoveTo(3, 6); path.LineTo(10, 6); path.LineTo(12, 8); path.LineTo(21, 8); path.LineTo(21, 20); path.LineTo(3, 20); path.Close(); break;
            case PlayerSymbol.Import: path.MoveTo(12, 3); path.LineTo(12, 15); path.MoveTo(7, 10); path.LineTo(12, 15); path.LineTo(17, 10); path.MoveTo(4, 16); path.LineTo(4, 21); path.LineTo(20, 21); path.LineTo(20, 16); break;
            case PlayerSymbol.List: for (int y = 6; y <= 18; y += 6) { path.MoveTo(3, y); path.LineTo(5, y); path.MoveTo(9, y); path.LineTo(21, y); } break;
            case PlayerSymbol.Lock: path.AddRoundRect(5, 10, 19, 22, 2, 2, GPath.Direction.Cw!); path.MoveTo(8, 10); path.LineTo(8, 6); path.CubicTo(8, 1, 16, 1, 16, 6); path.LineTo(16, 10); path.MoveTo(12, 15); path.LineTo(12, 18); break;
            case PlayerSymbol.Unlock: path.AddRoundRect(5, 10, 19, 22, 2, 2, GPath.Direction.Cw!); path.MoveTo(8, 10); path.LineTo(8, 6); path.CubicTo(8, 1, 16, 1, 16, 5); path.MoveTo(12, 15); path.LineTo(12, 18); break;
            case PlayerSymbol.Rotate:
                path.AddArc(new RectF(4.5f, 4.5f, 19.5f, 19.5f), -50, 285);
                path.MoveTo(17.5f, 4.5f); path.LineTo(17.5f, 9.2f); path.LineTo(12.8f, 9.2f);
                break;
            case PlayerSymbol.File: path.MoveTo(5, 2); path.LineTo(15, 2); path.LineTo(20, 7); path.LineTo(20, 22); path.LineTo(5, 22); path.Close(); path.MoveTo(15, 2); path.LineTo(15, 8); path.LineTo(20, 8); break;
            case PlayerSymbol.Search: path.AddCircle(10, 10, 6, GPath.Direction.Cw!); path.MoveTo(15, 15); path.LineTo(21, 21); break;
            case PlayerSymbol.Close: path.MoveTo(6, 6); path.LineTo(18, 18); path.MoveTo(18, 6); path.LineTo(6, 18); break;
            case PlayerSymbol.More: _paint.SetStyle(Paint.Style.Fill); foreach (int x in new[] { 5, 12, 19 }) path.AddCircle(x, 12, 1.7f, GPath.Direction.Cw!); break;
            case PlayerSymbol.Chevron: path.MoveTo(15, 5); path.LineTo(8, 12); path.LineTo(15, 19); break;
        }
        canvas.DrawPath(path, _paint); canvas.Restore();
    }
    public override void SetAlpha(int alpha) { _paint.Alpha = alpha; InvalidateSelf(); }
    public override void SetColorFilter(ColorFilter? filter) { _paint.SetColorFilter(filter); InvalidateSelf(); }
    public override int Opacity => (int)Format.Translucent;
}
