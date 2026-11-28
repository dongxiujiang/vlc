using Android.App;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Text;
using Android.Views;
using Android.Widget;
using VaultMedia.Library;
namespace VaultMedia.AndroidClient;

internal sealed class MediaAdapter(Activity activity, Action<MediaAdapter.Holder, MediaSource> request, Action<MediaSource>? export = null) : BaseAdapter<MediaSource>
{
    public List<MediaSource> Items { get; } = [];
    private readonly List<MediaSource> _visible = [];
    private string _query = "";
    public event Action? Changed;
    public override int Count => _visible.Count;
    public override MediaSource this[int position] => _visible[position];
    public int IndexOf(string? id) => _visible.FindIndex(item => item.Id == id);
    public void SetQuery(string query) { _query = query; NotifyDataSetChanged(); }
    public new void NotifyDataSetChanged()
    {
        _visible.Clear(); _visible.AddRange(Items.Where(s => s.DisplayName.Contains(_query, StringComparison.OrdinalIgnoreCase)));
        base.NotifyDataSetChanged(); Changed?.Invoke();
    }
    public override long GetItemId(int position) => position;
    public override View GetView(int position, View? convertView, ViewGroup? parent)
    {
        Holder holder;
        if (convertView?.Tag is Holder old) holder = old;
        else
        {
            var root = new LinearLayout(activity) { Orientation = Orientation.Horizontal }; root.SetGravity(GravityFlags.CenterVertical);
            root.SetPadding(Dp(18), Dp(10), Dp(6), Dp(10));
            var background = new GradientDrawable(); background.SetColor(Color.Rgb(239, 240, 242)); background.SetCornerRadius(Dp(5));
            var image = new ImageView(activity) { Background = background, ClipToOutline = true }; image.SetScaleType(ImageView.ScaleType.CenterCrop);
            root.AddView(image, new LinearLayout.LayoutParams(Dp(104), Dp(64)));
            var labels = new LinearLayout(activity) { Orientation = Orientation.Vertical }; labels.SetPadding(Dp(12), 0, 0, 0);
            var title = new TextView(activity) { TextSize = 14, Ellipsize = TextUtils.TruncateAt.End }; title.SetMaxLines(2); title.SetTextColor(Color.Rgb(40, 42, 46));
            var detail = new TextView(activity) { TextSize = 11 }; detail.SetTextColor(Color.Rgb(121, 126, 134)); detail.SetPadding(0, Dp(5), 0, 0); labels.AddView(title); labels.AddView(detail);
            root.AddView(labels, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));
            var more = new ImageButton(activity) { ContentDescription = "导出加密文件", Background = null, Focusable = false };
            more.SetImageDrawable(new PlayerIcon(PlayerSymbol.Import, Color.Rgb(138, 143, 150), Dp(19))); more.SetPadding(Dp(14), Dp(14), Dp(14), Dp(14)); root.AddView(more, new LinearLayout.LayoutParams(Dp(48), Dp(48)));
            var created = new Holder(root, image, title, detail); more.Click += (_, _) => { if (created.Source is { } source) export?.Invoke(source); };
            holder = created; root.Tag = holder;
        }
        holder.Cancellation?.Cancel(); holder.Cancellation?.Dispose(); holder.Cancellation = new();
        var item = _visible[position]; holder.Source = item;
        holder.Image.SetImageDrawable(new PlayerIcon(PlayerSymbol.Play, Color.Rgb(190, 195, 202), Dp(24))); holder.Image.SetScaleType(ImageView.ScaleType.CenterInside); holder.Bitmap?.Dispose(); holder.Bitmap = null;
        holder.SourceId = item.Id; holder.Title.Text = item.DisplayName;
        holder.Detail.Text = $"已加密 · {item.Size / 1048576.0:F1} MiB";
        request(holder, item); return holder.Root;
    }
    private int Dp(int n) => (int)(n * activity.Resources!.DisplayMetrics!.Density);
    internal sealed class Holder(View root, ImageView image, TextView title, TextView detail) : Java.Lang.Object
    {
        public MediaSource? Source { get; set; }
        public View Root { get; } = root; public ImageView Image { get; } = image; public TextView Title { get; } = title; public TextView Detail { get; } = detail;
        public string SourceId { get; set; } = ""; public CancellationTokenSource? Cancellation { get; set; } public Bitmap? Bitmap { get; set; }
    }
}
