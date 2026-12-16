using Android.App;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Text;
using Android.Views;
using Android.Widget;
using VaultMedia.Library;
namespace VaultMedia.AndroidClient;

internal sealed class MediaAdapter(Activity activity, Action<MediaAdapter.Holder, MediaSource> request, Action<MediaSource> export, Action<MediaSource> delete) : BaseAdapter<MediaSource>
{
    private string? _deleteId;
    public void ShowDelete(string? id) { _deleteId = id; NotifyDataSetChanged(); }
    public bool CloseDelete() { if (_deleteId is null) return false; ShowDelete(null); return true; }
    public IReadOnlySet<string>? Selection { get; set; }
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
        if (Selection is not null || IndexOf(_deleteId) < 0) _deleteId = null;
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
            var check = new CheckBox(activity) { Focusable = false }; root.AddView(check);
            var background = new GradientDrawable(); background.SetColor(Color.Rgb(239, 240, 242)); background.SetCornerRadius(Dp(5));
            var image = new ImageView(activity) { Background = background, ClipToOutline = true }; image.SetScaleType(ImageView.ScaleType.CenterCrop);
            root.AddView(image, new LinearLayout.LayoutParams(Dp(104), Dp(64)));
            var labels = new LinearLayout(activity) { Orientation = Orientation.Vertical }; labels.SetPadding(Dp(12), 0, 0, 0);
            var title = new TextView(activity) { TextSize = 14, Ellipsize = TextUtils.TruncateAt.End }; title.SetMaxLines(2); title.SetTextColor(Color.Rgb(40, 42, 46));
            var detail = new TextView(activity) { TextSize = 11 }; detail.SetTextColor(Color.Rgb(121, 126, 134)); detail.SetPadding(0, Dp(5), 0, 0); labels.AddView(title); labels.AddView(detail);
            root.AddView(labels, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));
            var more = new ImageButton(activity) { ContentDescription = "导出加密文件", Background = null, Focusable = false };
            more.SetImageDrawable(new PlayerIcon(PlayerSymbol.Import, Color.Rgb(138, 143, 150), Dp(19))); more.SetPadding(Dp(14), Dp(14), Dp(14), Dp(14)); root.AddView(more, new LinearLayout.LayoutParams(Dp(48), Dp(48)));
            var remove = new Button(activity) { Text = "删除", Focusable = false, Visibility = ViewStates.Gone };
            remove.SetTextColor(Color.White); remove.SetBackgroundColor(Color.Rgb(179, 38, 30)); root.AddView(remove, new LinearLayout.LayoutParams(Dp(76), Dp(56)));
            var importIcon = new PlayerIcon(PlayerSymbol.Import, Color.Rgb(95, 98, 105), Dp(19));
            var lockIcon = new PlayerIcon(PlayerSymbol.Lock, Color.Rgb(95, 98, 105), Dp(19));
            var placeholderIcon = new PlayerIcon(PlayerSymbol.Play, Color.Rgb(190, 195, 202), Dp(24));
            var created = new Holder(root, image, title, detail, more, check, remove, importIcon, lockIcon, placeholderIcon); more.Click += (_, _) => { if (created.Source is { } source) export(source); };
            remove.Click += (_, _) => { if (created.Source is { } source && source.Id == _deleteId) delete(source); };
            check.Click += (_, _) => { if (created.Source is { IsEncrypted: false } file && Selection is not null) export?.Invoke(file); };
            holder = created; root.Tag = holder;
        }
        var item = _visible[position];
        bool reusePreview = ReferenceEquals(holder.Source, item) && holder.PreviewReady;
        holder.Source = item;
        holder.Check.Visibility = Selection is not null && !item.IsEncrypted ? ViewStates.Visible : ViewStates.Gone;
        holder.Check.Checked = Selection?.Contains(item.Id) == true;
        holder.Delete.Visibility = _deleteId == item.Id ? ViewStates.Visible : ViewStates.Gone;
        holder.Action.Visibility = Selection is null && _deleteId != item.Id ? ViewStates.Visible : ViewStates.Gone;
        holder.Check.ContentDescription = $"选择 {item.DisplayName}";
        holder.Action.SetImageDrawable(item.IsEncrypted ? holder.ImportIcon : holder.LockIcon);
        holder.Action.ContentDescription = item.IsEncrypted ? "导出加密文件" : "加密此文件";
        if (reusePreview) return holder.Root;
        holder.Cancellation?.Cancel(); holder.Cancellation?.Dispose(); holder.Cancellation = new();
        holder.PreviewReady = false;
        holder.Image.SetImageDrawable(holder.PlaceholderIcon); holder.Image.SetScaleType(ImageView.ScaleType.CenterInside); holder.Bitmap?.Dispose(); holder.Bitmap = null;
        holder.SourceId = item.Id; holder.Title.Text = item.DisplayName;
        var kind = item.IsEncrypted ? "已加密" : "普通媒体 · 点按播放";
        holder.Detail.Text = item.Size >= 0 ? $"{kind} · {item.Size / 1048576.0:F1} MiB" : kind;
        request(holder, item); return holder.Root;
    }
    private int Dp(int n) => (int)(n * activity.Resources!.DisplayMetrics!.Density);
    internal sealed class Holder(View root, ImageView image, TextView title, TextView detail, ImageButton action, CheckBox check, Button deleteButton, Drawable importIcon, Drawable lockIcon, Drawable placeholderIcon) : Java.Lang.Object
    {
        public Button Delete { get; } = deleteButton;
        public Drawable ImportIcon { get; } = importIcon;
        public Drawable LockIcon { get; } = lockIcon;
        public Drawable PlaceholderIcon { get; } = placeholderIcon;
        public bool PreviewReady { get; set; }
        public MediaSource? Source { get; set; }
        public CheckBox Check { get; } = check;
        public ImageButton Action { get; } = action;
        public View Root { get; } = root; public ImageView Image { get; } = image; public TextView Title { get; } = title; public TextView Detail { get; } = detail;
        public string SourceId { get; set; } = ""; public CancellationTokenSource? Cancellation { get; set; } public Bitmap? Bitmap { get; set; }
    }
}
