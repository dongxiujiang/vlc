using Android.Content;
using Android.Provider;
using Microsoft.Win32.SafeHandles;
using VaultMedia.Library;
using Uri = Android.Net.Uri;
namespace VaultMedia.AndroidClient;

internal sealed class DocumentAccess(ContentResolver resolver)
{
    public MediaSource Media(Uri uri)
    {
        var (name, size) = Describe(uri);
        return Source(uri, name, size, resolver.GetType(uri)) ?? throw new IOException($"不支持此文件：{name}。请选择音视频或 .dx 文件。");
    }
    private MediaSource? Source(Uri uri, string name, long size, string? mime)
    {
        if (name.EndsWith(".vmedia", StringComparison.OrdinalIgnoreCase)) return null;
        bool encrypted = name.EndsWith(".dx", StringComparison.OrdinalIgnoreCase);
        if (!encrypted && mime?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) != true &&
            mime?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) != true &&
            Path.GetExtension(name).ToLowerInvariant() is not (".mp4" or ".m4v" or ".mkv" or ".mov" or ".avi" or ".webm" or ".mp3" or ".m4a" or ".flac" or ".wav" or ".aac" or ".ogg")) return null;
        return new(uri.ToString()!, name, size, () => OpenDocument(uri, encrypted)) { IsEncrypted = encrypted };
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
                var uri = DocumentsContract.BuildDocumentUriUsingTree(tree, id)!;
                var source = Source(uri, name, cursor.IsNull(3) ? -1 : cursor.GetLong(3), cursor.GetString(2));
                if (source is not null) yield return source with { ParentId = DocumentsContract.BuildDocumentUriUsingTree(tree, parent)!.ToString() };
            }
        }
    }
    public async Task<MediaSource> WriteEncrypted(string path, Uri directory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var name = AvailableDocumentName(directory, Path.GetFileName(path), token);
        var output = DocumentsContract.CreateDocument(resolver, directory, "application/octet-stream", name)
            ?? throw new IOException("无法在所选目录创建加密文件，请选择可写的输出目录。");
        try
        {
            // Check the actual provider name before copying a potentially large video.
            if (!Describe(output).Name.EndsWith(".dx", StringComparison.OrdinalIgnoreCase))
                throw new IOException("输出文件名已被占用或被存储服务更改，请重试或选择其他目录。");
            using var input = File.OpenRead(path);
            using (var target = resolver.OpenOutputStream(output, "w") ?? throw new IOException("无法写入输出目录。"))
            {
                await input.CopyToAsync(target, 1048576, token);
                await target.FlushAsync(token);
            }
            return Media(output) with { ParentId = directory.ToString() };
        }
        catch
        {
            DocumentsContract.DeleteDocument(resolver, output);
            throw;
        }
    }
    public void DeleteOriginal(MediaSource original)
    {
        var uri = Uri.Parse(original.Id);
        if (uri?.Scheme != "content" || !DocumentsContract.DeleteDocument(resolver, uri))
            throw new IOException("存储服务未允许删除源文件。");
    }

    private string AvailableDocumentName(Uri directory, string name, CancellationToken token)
    {
        var children = DocumentsContract.BuildChildDocumentsUriUsingTree(directory, DocumentsContract.GetDocumentId(directory)!)!;
        using var cursor = resolver.Query(children, new[] { DocumentsContract.Document.ColumnDisplayName }, null, null, null)
            ?? throw new IOException("无法读取输出目录。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (cursor.MoveToNext())
        {
            token.ThrowIfCancellationRequested();
            if (cursor.GetString(0) is string child) names.Add(child);
        }
        string stem = Path.GetFileNameWithoutExtension(name), candidate = name;
        for (int suffix = 1; names.Contains(candidate); suffix++)
            candidate = $"{stem} ({suffix}).dx";
        return candidate;
    }
    private (string Name, long Size) Describe(Uri uri)
    {
        using var cursor = resolver.Query(uri, new[] { IOpenableColumns.DisplayName!, IOpenableColumns.Size! }, null, null, null);
        if (cursor?.MoveToFirst() != true) throw new IOException("无法读取所选文件的信息，请重新选择。");
        return (cursor.GetString(0) ?? "media", cursor.IsNull(1) ? -1 : cursor.GetLong(1));
    }
    private Stream OpenDocument(Uri uri, bool encrypted)
    {
        // Sliced assets must use the provider stream so their offsets are respected.
        using var asset = resolver.OpenAssetFileDescriptor(uri, "r") ?? throw new IOException("无法读取所选文件。");
        if (asset.StartOffset != 0 || (asset.DeclaredLength >= 0 && asset.DeclaredLength != asset.ParcelFileDescriptor?.StatSize))
            return !encrypted ? resolver.OpenInputStream(uri) ?? throw new IOException("无法打开媒体流。")
                : throw new IOException("请将密文复制到本机文件夹后重新选择。");
        using var descriptor = Android.OS.ParcelFileDescriptor.Dup(asset.FileDescriptor!)!;
        var handle = new SafeFileHandle((nint)descriptor.DetachFd(), ownsHandle: true);
        try
        {
            var file = new FileStream(handle, FileAccess.Read, 1, false);
            if (file.CanSeek || !encrypted) return file;
            file.Dispose(); throw new IOException("此来源不能随机读取，请将密文复制到本机文件夹后重新选择。");
        }
        catch { handle.Dispose(); throw; }
    }
}
