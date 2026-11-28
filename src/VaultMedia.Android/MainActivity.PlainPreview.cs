using Android.Graphics;
using Android.Media;
using Android.Widget;
using VaultMedia.Library;
using Uri = Android.Net.Uri;

namespace VaultMedia.AndroidClient;

public sealed partial class MainActivity
{
    private async Task PlainPreview(MediaAdapter.Holder holder, MediaSource file)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_previewCts.Token, holder.Cancellation!.Token);
        var token = linked.Token;
        Bitmap? bitmap = null;
        try
        {
            await _previewWorker.WaitAsync(token);
            try
            {
                var preview = await Task.Run(() =>
                {
                    using var reader = new MediaMetadataRetriever();
                    try
                    {
                        reader.SetDataSource(this, Uri.Parse(file.Id));
                        bool video = reader.ExtractMetadata(MetadataKey.HasVideo) == "yes";
                        long.TryParse(reader.ExtractMetadata(MetadataKey.Duration), out long ms);
                        Bitmap? frame = null;
                        if (video && OperatingSystem.IsAndroidVersionAtLeast(27))
                            frame = reader.GetScaledFrameAtTime(-1, Option.ClosestSync, 256, 144);
                        else if (video)
                        {
                            using var full = reader.GetFrameAtTime(-1, Option.ClosestSync);
                            if (full is not null) frame = Android.Media.ThumbnailUtils.ExtractThumbnail(full, 256, 144);
                            if (ReferenceEquals(frame, full)) frame = full!.Copy(Bitmap.Config.Argb8888!, false);
                        }
                        return (frame, video, ms);
                    }
                    finally { reader.Release(); }
                }, token);
                bitmap = preview.frame;
                if (_destroyed || token.IsCancellationRequested || holder.SourceId != file.Id) return;
                holder.PreviewReady = true;
                holder.Detail.Text = $"{Format(preview.ms)} · 普通{(preview.video ? "视频" : "音频")}";
                if (bitmap is not null)
                {
                    holder.Image.SetScaleType(ImageView.ScaleType.CenterCrop); holder.Image.SetImageBitmap(bitmap);
                    holder.Bitmap = bitmap; bitmap = null;
                }
            }
            finally { _previewWorker.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* Keep the playable row when the provider has no thumbnail. */ }
        finally { bitmap?.Dispose(); }
    }
}
