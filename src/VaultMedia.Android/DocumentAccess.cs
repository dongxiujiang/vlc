using Android.Content;
using Android.Provider;
using Microsoft.Win32.SafeHandles;
using VaultMedia.Library;
using Uri = Android.Net.Uri;
namespace VaultMedia.AndroidClient;

internal sealed class DocumentAccess(ContentResolver resolver)
{
    public MediaSource Original(Uri uri)
    {
        var (name, size) = Describe(uri);
        return new(uri.ToString()!, name, size, () => resolver.OpenInputStream(uri) ?? throw new IOException("无法读取文件。"));
    }
    public MediaSource Encrypted(Uri uri)
    {
        var (name, size) = Describe(uri);
        return new(uri.ToString()!, name, size, () => OpenSeekable(uri));
    }
    public IEnumerable<MediaSource> ScanTree(Uri tree, bool recursive, CancellationToken token)
    {
        var pending = new Queue<string>(); var seen = new HashSet<string>();
        pending.Enqueue(DocumentsContract.GetTreeDocumentId(tree)!);
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested(); var parent = pending.Dequeue(); if (!seen.Add(parent)) continue;
            var children = DocumentsContract.BuildChildDocumentsUriUsingTree(tree, parent)!;
            using var cursor = resolver.Query(children, new[] { DocumentsContract.Document.ColumnDocumentId, DocumentsContract.Document.ColumnDisplayName, DocumentsContract.Document.ColumnMimeType, DocumentsContract.Document.ColumnSize }, null, null, null);
            if (cursor is null) throw new IOException("文件夹暂时不可读取。");
            while (cursor.MoveToNext())
            {
                token.ThrowIfCancellationRequested(); var id = cursor.GetString(0)!; var name = cursor.GetString(1) ?? "media";
                if (cursor.GetString(2) == DocumentsContract.Document.MimeTypeDir) { if (recursive) pending.Enqueue(id); continue; }
                if (!name.EndsWith(".vmedia", StringComparison.OrdinalIgnoreCase)) continue;
                var uri = DocumentsContract.BuildDocumentUriUsingTree(tree, id)!;
                var captured = uri; var size = cursor.IsNull(3) ? 0 : cursor.GetLong(3);
                yield return new(uri.ToString()!, name, size, () => OpenSeekable(captured));
            }
        }
    }
    private (string Name, long Size) Describe(Uri uri)
    {
        using var cursor = resolver.Query(uri, new[] { IOpenableColumns.DisplayName!, IOpenableColumns.Size! }, null, null, null);
        if (cursor?.MoveToFirst() != true || cursor.IsNull(1)) throw new IOException("文件来源没有提供大小，请先保存到本机。");
        return (cursor.GetString(0) ?? "media", cursor.GetLong(1));
    }
    private Stream OpenSeekable(Uri uri)
    {
        using var descriptor = resolver.OpenFileDescriptor(uri, "r") ?? throw new IOException("无法读取密文。");
        var handle = new SafeFileHandle((nint)descriptor.DetachFd(), ownsHandle: true);
        try
        {
            var file = new FileStream(handle, FileAccess.Read, 1, false);
            if (file.CanSeek) return file;
            file.Dispose(); throw new IOException("此来源不能随机读取，请将密文复制到本机文件夹后重新选择。");
        }
        catch { handle.Dispose(); throw; }
    }
}
